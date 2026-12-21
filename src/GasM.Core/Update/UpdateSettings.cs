using System.Globalization;
using GasM.Core.Data;

namespace GasM.Core.Update;

/// <summary>
/// 自动检查更新设置（settings 表键值持久化）：
/// update.auto.enabled / update.auto.interval_hours / update.auto.last_check_utc。
/// <para>
/// 自动检查调度依据 <see cref="ShouldCheckNow"/>：关闭时永不检查；从未检查过立即可查；
/// 距上次成功自动检查达到间隔即可查——避免每次启动都重复请求更新源。
/// </para>
/// </summary>
public sealed record UpdateSettings(
    bool AutoCheckEnabled,
    int IntervalHours,
    DateTime? LastCheckUtc,
    DateTime? BackoffUntilUtc = null,
    DateTime? LastFailureUtc = null,
    int ConsecutiveFailures = 0)
{
    public const string KeyAutoEnabled = "update.auto.enabled";
    public const string KeyIntervalHours = "update.auto.interval_hours";
    public const string KeyLastCheckUtc = "update.auto.last_check_utc";
    public const string KeyBackoffUntilUtc = "update.auto.backoff_until_utc";
    public const string KeyLastFailureUtc = "update.auto.last_failure_utc";
    public const string KeyConsecutiveFailures = "update.auto.consecutive_failures";

    public const int DefaultIntervalHours = 24;
    public const int MinIntervalHours = 1;
    public const int MaxIntervalHours = 720;

    /// <summary>从设置仓储读取（缺失键用默认值：启用、24 小时、从未检查）。</summary>
    public static UpdateSettings Load(SettingsRepository settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        bool enabled = settings.Get(KeyAutoEnabled, "true") == "true";
        int hours = ReadIntervalHours(settings.Get(KeyIntervalHours));
        DateTime? last = ParseUtc(settings.Get(KeyLastCheckUtc));
        DateTime? backoff = ParseUtc(settings.Get(KeyBackoffUntilUtc));
        DateTime? lastFailure = ParseUtc(settings.Get(KeyLastFailureUtc));
        int consecutive = ReadNonNegativeInt(settings.Get(KeyConsecutiveFailures));
        return new UpdateSettings(enabled, hours, last, backoff, lastFailure, consecutive);
    }

    /// <summary>持久化启用状态与检查间隔（间隔越界时收敛到合法范围）。</summary>
    public static void Save(SettingsRepository settings, bool enabled, int intervalHours)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Set(KeyAutoEnabled, enabled ? "true" : "false");
        settings.Set(KeyIntervalHours, ClampIntervalHours(intervalHours).ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>记录最近一次自动检查成功的时间（UTC，ISO 8601 往返格式）。</summary>
    public static void SaveLastCheckUtc(SettingsRepository settings, DateTime whenUtc)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Set(KeyLastCheckUtc,
            whenUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
    }

    /// <summary>持久化自动检查失败退避状态（退避窗口 + 连续失败计数）；backoffUntilUtc 为 null 表示清除退避（成功路径）。</summary>
    public static void SaveBackoffState(SettingsRepository settings, DateTime? backoffUntilUtc, int consecutiveFailures)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Set(KeyBackoffUntilUtc,
            backoffUntilUtc is null ? "" :
            backoffUntilUtc.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        settings.Set(KeyConsecutiveFailures,
            (consecutiveFailures < 0 ? 0 : consecutiveFailures).ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>持久化最近一次自动检查失败时间（UTC，诊断用；成功路径不清除，便于追溯）。</summary>
    public static void SaveLastFailureUtc(SettingsRepository settings, DateTime whenUtc)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Set(KeyLastFailureUtc,
            whenUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
    }

    public static int ClampIntervalHours(int hours) =>
        hours < MinIntervalHours ? MinIntervalHours :
        hours > MaxIntervalHours ? MaxIntervalHours : hours;

    /// <summary>纯判定（不含退避窗口）：此刻是否应发起一次自动检查。保留以兼容既有调用与测试。</summary>
    public static bool ShouldCheckNow(DateTime? lastCheckUtc, int intervalHours, DateTime nowUtc, bool enabled)
        => ShouldCheckNow(lastCheckUtc, intervalHours, null, nowUtc, enabled);

    /// <summary>纯判定（含失败退避窗口）：退避未到期一律不查；否则按间隔判定。不读写任何存储，便于测试与推理。</summary>
    public static bool ShouldCheckNow(DateTime? lastCheckUtc, int intervalHours, DateTime? backoffUntilUtc, DateTime nowUtc, bool enabled)
    {
        if (!enabled) return false;
        if (backoffUntilUtc is { } backoff && nowUtc < backoff.ToUniversalTime()) return false; // 失败退避窗口内不查（防止失败风暴）
        if (lastCheckUtc is null) return true; // 从未检查过：立即具备资格
        TimeSpan elapsed = nowUtc - lastCheckUtc.Value.ToUniversalTime();
        return elapsed >= TimeSpan.FromHours(ClampIntervalHours(intervalHours));
    }

    /// <summary>
    /// 纯计算：依据失败类别、结构化诊断与连续失败次数，推算下一次自动检查前应退避到的 UTC 时刻。
    /// <para>
    /// 速率限制（429 / 403 配额耗尽）优先原样采用服务器指定的 Retry-After 或配额重置时刻（不受上限截断），
    /// 无服务器信号时才用 15 分钟基线指数退避（上限 2 小时）；
    /// 服务端/网络/超时错误 10 分钟基线指数退避（上限 6 小时）；其余（其他 HTTP、解析失败、404）30 分钟基线指数退避（上限 6 小时）。
    /// 上限只约束程序自行计算的指数退避，不得截断服务器明确指定的等待时间。任何退避都不小于 1 分钟，避免极短间隔的无效重试。
    /// </para>
    /// </summary>
    public static DateTime ComputeBackoffUntil(UpdateFailureKind kind, UpdateCheckDiagnostics? diagnostics, int consecutiveFailures, DateTime nowUtc)
    {
        nowUtc = nowUtc.ToUniversalTime();
        int n = consecutiveFailures < 1 ? 1 : consecutiveFailures;
        (int baseMinutes, int capMinutes) = kind switch
        {
            UpdateFailureKind.RateLimited => (15, 2 * 60),
            UpdateFailureKind.ServerError => (10, 6 * 60),
            UpdateFailureKind.NetworkError => (10, 6 * 60),
            UpdateFailureKind.Timeout => (10, 6 * 60),
            _ => (30, 6 * 60), // HttpOther / ParseError / NotFound / None
        };
        // 程序自算的指数退避在此处即按 capMinutes 封顶（上限只约束这一分支）。
        int expMinutes = (int)Math.Min(baseMinutes * Math.Pow(2, n - 1), capMinutes);
        DateTime candidate;
        if (kind == UpdateFailureKind.RateLimited && diagnostics is not null && diagnostics.RetryAfterSeconds is > 0)
            candidate = nowUtc.AddSeconds(diagnostics.RetryAfterSeconds.Value); // 服务器指定的 Retry-After：原样遵守，不截断
        else if (kind == UpdateFailureKind.RateLimited && diagnostics is not null && diagnostics.RateLimitReset is { } reset && reset.UtcDateTime > nowUtc)
            candidate = reset.UtcDateTime; // 服务器指定的配额重置时刻：原样遵守，不截断
        else
            candidate = nowUtc.AddMinutes(expMinutes); // 无服务器信号：采用已封顶的指数退避
        // 审查修正 P1.1：2h/6h 上限仅约束程序自行计算的指数退避（expMinutes 已封顶），
        // 绝不截断服务器明确指定的等待时间（Retry-After / X-RateLimit-Reset），否则会违背服务端限流意图、加剧 403。
        DateTime floor = nowUtc.AddMinutes(1);
        return candidate < floor ? floor : candidate;
    }

    private static int ReadIntervalHours(string? raw) =>
        int.TryParse((raw ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int h)
            ? ClampIntervalHours(h)
            : DefaultIntervalHours;

    private static int ReadNonNegativeInt(string? raw) =>
        int.TryParse((raw ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) && v >= 0 ? v : 0;

    private static DateTime? ParseUtc(string? raw) =>
        // 注意：RoundtripKind 与 AdjustToUniversal/AssumeUniversal 互斥，混用会抛 ArgumentException。
        // 存储侧恒为 UTC 的 "O" 往返格式（带 Z 后缀），这里用 AdjustToUniversal|AssumeUniversal 解析回 UTC。
        DateTime.TryParse((raw ?? "").Trim(), CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime dt)
            ? dt
            : null;
}
