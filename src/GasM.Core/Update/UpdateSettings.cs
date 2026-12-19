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
public sealed record UpdateSettings(bool AutoCheckEnabled, int IntervalHours, DateTime? LastCheckUtc)
{
    public const string KeyAutoEnabled = "update.auto.enabled";
    public const string KeyIntervalHours = "update.auto.interval_hours";
    public const string KeyLastCheckUtc = "update.auto.last_check_utc";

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
        return new UpdateSettings(enabled, hours, last);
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

    public static int ClampIntervalHours(int hours) =>
        hours < MinIntervalHours ? MinIntervalHours :
        hours > MaxIntervalHours ? MaxIntervalHours : hours;

    /// <summary>纯判定：此刻是否应发起一次自动检查。不读写任何存储，便于测试与推理。</summary>
    public static bool ShouldCheckNow(DateTime? lastCheckUtc, int intervalHours, DateTime nowUtc, bool enabled)
    {
        if (!enabled) return false;
        if (lastCheckUtc is null) return true; // 从未检查过：立即具备资格
        TimeSpan elapsed = nowUtc - lastCheckUtc.Value.ToUniversalTime();
        return elapsed >= TimeSpan.FromHours(ClampIntervalHours(intervalHours));
    }

    private static int ReadIntervalHours(string? raw) =>
        int.TryParse((raw ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int h)
            ? ClampIntervalHours(h)
            : DefaultIntervalHours;

    private static DateTime? ParseUtc(string? raw) =>
        // 注意：RoundtripKind 与 AdjustToUniversal/AssumeUniversal 互斥，混用会抛 ArgumentException。
        // 存储侧恒为 UTC 的 "O" 往返格式（带 Z 后缀），这里用 AdjustToUniversal|AssumeUniversal 解析回 UTC。
        DateTime.TryParse((raw ?? "").Trim(), CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime dt)
            ? dt
            : null;
}
