using GasM.Core.Data;
using GasM.Core.Update;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// 自动检查更新设置测试：ShouldCheckNow 为纯逻辑（关闭/从未检查/间隔矩阵），
/// 持久化走真实 SQLite settings 表（TEMP 数据库），验证默认值与往返一致。
/// </summary>
public sealed class UpdateSettingsTests : IDisposable
{
    private readonly string _dir;
    private Database? _db;

    public UpdateSettingsTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "gasM-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        _db?.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    private SettingsRepository OpenSettings()
    {
        _db = Database.Open(Path.Combine(_dir, "gasM-" + Guid.NewGuid().ToString("N") + ".db"));
        return _db.Settings;
    }

    // ---------- ShouldCheckNow 纯逻辑矩阵 ----------

    [Test]
    public void ShouldCheckNow_Disabled_NeverChecks()
    {
        Assert.False(UpdateSettings.ShouldCheckNow(null, 24, DateTime.UtcNow, enabled: false),
            "关闭时即使从未检查过也不得发起请求");
        Assert.False(UpdateSettings.ShouldCheckNow(DateTime.UtcNow.AddHours(-100), 1, DateTime.UtcNow, enabled: false));
    }

    [Test]
    public void ShouldCheckNow_NeverChecked_ChecksImmediately()
    {
        Assert.True(UpdateSettings.ShouldCheckNow(null, 24, DateTime.UtcNow, enabled: true),
            "从未检查过应立即可查（首次启动即评估）");
    }

    [Test]
    public void ShouldCheckNow_IntervalMatrix()
    {
        DateTime now = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        // 距上次 1 小时 < 24 小时间隔：不查（避免每次启动重复请求）
        Assert.False(UpdateSettings.ShouldCheckNow(now.AddHours(-1), 24, now, enabled: true));
        // 恰好达到间隔：可查
        Assert.True(UpdateSettings.ShouldCheckNow(now.AddHours(-24), 24, now, enabled: true));
        // 超过间隔：可查
        Assert.True(UpdateSettings.ShouldCheckNow(now.AddHours(-25), 24, now, enabled: true));
        // 6 小时间隔：7 小时前查过（已超过间隔）→ 可查
        Assert.True(UpdateSettings.ShouldCheckNow(now.AddHours(-7), 6, now, enabled: true));
        // 未来时间戳（时钟回拨）：间隔为负 → 不查
        Assert.False(UpdateSettings.ShouldCheckNow(now.AddHours(1), 24, now, enabled: true));
    }

    [Test]
    public void ShouldCheckNow_InvalidInterval_ClampedToValidRange()
    {
        DateTime now = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        // 非法间隔 0/负数收敛到最小 1 小时：1 小时前查过即可再查
        Assert.True(UpdateSettings.ShouldCheckNow(now.AddHours(-1), 0, now, enabled: true));
        Assert.True(UpdateSettings.ShouldCheckNow(now.AddHours(-1), -5, now, enabled: true));
        // 非法间隔 99999 收敛到最大 720 小时：719 小时前查过仍不查
        Assert.False(UpdateSettings.ShouldCheckNow(now.AddHours(-719), 99999, now, enabled: true));
        Assert.Equal(1, UpdateSettings.ClampIntervalHours(0));
        Assert.Equal(720, UpdateSettings.ClampIntervalHours(99999));
        Assert.Equal(12, UpdateSettings.ClampIntervalHours(12));
    }

    // ---------- 持久化（真实 SQLite settings 表） ----------

    [Test]
    public void Load_WithNoKeys_UsesDefaults()
    {
        SettingsRepository settings = OpenSettings();
        UpdateSettings s = UpdateSettings.Load(settings);
        Assert.True(s.AutoCheckEnabled, "默认应启用自动检查");
        Assert.Equal(UpdateSettings.DefaultIntervalHours, s.IntervalHours, "默认间隔 24 小时");
        Assert.Null(s.LastCheckUtc, "默认从未检查");
    }

    [Test]
    public void Save_ThenLoad_RoundTripsAcrossReopen()
    {
        string dbPath = Path.Combine(_dir, "rt.db");
        using (Database db1 = Database.Open(dbPath))
        {
            UpdateSettings.Save(db1.Settings, enabled: false, intervalHours: 72);
        }
        using (Database db2 = Database.Open(dbPath)) // 重开：值必须来自真实存储
        {
            UpdateSettings s = UpdateSettings.Load(db2.Settings);
            Assert.False(s.AutoCheckEnabled);
            Assert.Equal(72, s.IntervalHours);
        }
    }

    [Test]
    public void Save_WithOutOfRangeInterval_ClampsBeforePersist()
    {
        SettingsRepository settings = OpenSettings();
        UpdateSettings.Save(settings, enabled: true, intervalHours: -3);
        Assert.Equal(UpdateSettings.MinIntervalHours, UpdateSettings.Load(settings).IntervalHours);
    }

    [Test]
    public void SaveLastCheckUtc_RoundTripsAsUtc()
    {
        SettingsRepository settings = OpenSettings();
        DateTime when = new DateTime(2026, 6, 1, 8, 30, 0, DateTimeKind.Utc);
        UpdateSettings.SaveLastCheckUtc(settings, when);
        UpdateSettings s = UpdateSettings.Load(settings);
        Assert.NotNull(s.LastCheckUtc);
        Assert.Equal(when, s.LastCheckUtc!.Value);
        Assert.Equal(DateTimeKind.Utc, s.LastCheckUtc.Value.Kind, "存储必须保持 UTC");
    }

    [Test]
    public void Load_WithCorruptLastCheck_FallsBackToNever()
    {
        SettingsRepository settings = OpenSettings();
        settings.Set(UpdateSettings.KeyLastCheckUtc, "not-a-date");
        UpdateSettings s = UpdateSettings.Load(settings);
        Assert.Null(s.LastCheckUtc, "坏值应按从未检查处理（立即具备检查资格）");
    }

    // ---------- 失败退避：ComputeBackoffUntil 纯逻辑 ----------

    private static readonly DateTime BackoffNow = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public void ComputeBackoffUntil_RateLimited_RespectsRetryAfter()
    {
        var diag = new UpdateCheckDiagnostics { HttpStatusCode = 429, FailureKind = UpdateFailureKind.RateLimited, RetryAfterSeconds = 120 };
        DateTime backoff = UpdateSettings.ComputeBackoffUntil(UpdateFailureKind.RateLimited, diag, 1, BackoffNow);
        Assert.Equal(BackoffNow.AddSeconds(120), backoff, "Retry-After=120s 应被直接采用");
    }

    [Test]
    public void ComputeBackoffUntil_RateLimited_TinyRetryAfter_FlooredToOneMinute()
    {
        var diag = new UpdateCheckDiagnostics { HttpStatusCode = 429, FailureKind = UpdateFailureKind.RateLimited, RetryAfterSeconds = 5 };
        DateTime backoff = UpdateSettings.ComputeBackoffUntil(UpdateFailureKind.RateLimited, diag, 1, BackoffNow);
        Assert.Equal(BackoffNow.AddMinutes(1), backoff, "极小 Retry-After 应抬升到至少 1 分钟下限");
    }

    [Test]
    public void ComputeBackoffUntil_RateLimited_UsesQuotaReset_WhenNoRetryAfter()
    {
        DateTimeOffset reset = new DateTimeOffset(BackoffNow.AddMinutes(30), TimeSpan.Zero);
        var diag = new UpdateCheckDiagnostics { HttpStatusCode = 403, RateLimitRemaining = 0, FailureKind = UpdateFailureKind.RateLimited, RateLimitReset = reset };
        DateTime backoff = UpdateSettings.ComputeBackoffUntil(UpdateFailureKind.RateLimited, diag, 1, BackoffNow);
        Assert.Equal(reset.UtcDateTime, backoff, "无 Retry-After 时应采用配额重置时刻");
    }

    [Test]
    public void ComputeBackoffUntil_RateLimited_ExponentialAndCap_WhenNoSignals()
    {
        // 无 Retry-After/Reset：15 分钟基线指数退避，上限 2 小时
        Assert.Equal(BackoffNow.AddMinutes(15), UpdateSettings.ComputeBackoffUntil(UpdateFailureKind.RateLimited, null, 1, BackoffNow));
        Assert.Equal(BackoffNow.AddMinutes(30), UpdateSettings.ComputeBackoffUntil(UpdateFailureKind.RateLimited, null, 2, BackoffNow));
        Assert.Equal(BackoffNow.AddMinutes(60), UpdateSettings.ComputeBackoffUntil(UpdateFailureKind.RateLimited, null, 3, BackoffNow));
        Assert.Equal(BackoffNow.AddHours(2), UpdateSettings.ComputeBackoffUntil(UpdateFailureKind.RateLimited, null, 10, BackoffNow), "上限 2 小时");
    }

    [Test]
    public void ComputeBackoffUntil_RateLimited_HugeRetryAfter_RespectedNotCapped()
    {
        // 审查修正 P1.1：Retry-After 是服务器明确指定的等待时间，2 小时上限只约束程序自算的指数退避，
        // 不得截断服务器等待。10 小时的 Retry-After 应被原样遵守。
        var diag = new UpdateCheckDiagnostics { HttpStatusCode = 429, FailureKind = UpdateFailureKind.RateLimited, RetryAfterSeconds = 10 * 3600 };
        DateTime backoff = UpdateSettings.ComputeBackoffUntil(UpdateFailureKind.RateLimited, diag, 1, BackoffNow);
        Assert.Equal(BackoffNow.AddHours(10), backoff, "服务器指定的 Retry-After 不应被 2 小时上限截断");
    }

    [Test]
    public void ComputeBackoffUntil_RateLimited_HugeRateLimitReset_RespectedNotCapped()
    {
        // 审查修正 P1.1：X-RateLimit-Reset 同样是服务器指定的等待时刻，超过 2 小时也不得截断。
        DateTimeOffset reset = new DateTimeOffset(BackoffNow.AddHours(5), TimeSpan.Zero);
        var diag = new UpdateCheckDiagnostics { HttpStatusCode = 403, RateLimitRemaining = 0, FailureKind = UpdateFailureKind.RateLimited, RateLimitReset = reset };
        DateTime backoff = UpdateSettings.ComputeBackoffUntil(UpdateFailureKind.RateLimited, diag, 1, BackoffNow);
        Assert.Equal(reset.UtcDateTime, backoff, "服务器指定的配额重置时刻（>2h）不应被截断");
    }

    [Test]
    public void ComputeBackoffUntil_Transient_Exponential_10mBase_Cap6h()
    {
        foreach (UpdateFailureKind kind in new[] { UpdateFailureKind.ServerError, UpdateFailureKind.NetworkError, UpdateFailureKind.Timeout })
        {
            Assert.Equal(BackoffNow.AddMinutes(10), UpdateSettings.ComputeBackoffUntil(kind, null, 1, BackoffNow), kind.ToString());
            Assert.Equal(BackoffNow.AddMinutes(20), UpdateSettings.ComputeBackoffUntil(kind, null, 2, BackoffNow), kind.ToString());
            Assert.Equal(BackoffNow.AddMinutes(40), UpdateSettings.ComputeBackoffUntil(kind, null, 3, BackoffNow), kind.ToString());
            Assert.Equal(BackoffNow.AddHours(6), UpdateSettings.ComputeBackoffUntil(kind, null, 20, BackoffNow), kind.ToString() + " 上限 6 小时");
        }
    }

    [Test]
    public void ComputeBackoffUntil_Other_Exponential_30mBase_Cap6h()
    {
        foreach (UpdateFailureKind kind in new[] { UpdateFailureKind.HttpOther, UpdateFailureKind.ParseError, UpdateFailureKind.NotFound })
        {
            Assert.Equal(BackoffNow.AddMinutes(30), UpdateSettings.ComputeBackoffUntil(kind, null, 1, BackoffNow), kind.ToString());
            Assert.Equal(BackoffNow.AddMinutes(60), UpdateSettings.ComputeBackoffUntil(kind, null, 2, BackoffNow), kind.ToString());
            Assert.Equal(BackoffNow.AddHours(6), UpdateSettings.ComputeBackoffUntil(kind, null, 30, BackoffNow), kind.ToString() + " 上限 6 小时");
        }
    }

    // ---------- ShouldCheckNow 5 参（含退避窗口） ----------

    [Test]
    public void ShouldCheckNow_5Arg_BackoffInFuture_SuppressesCheck()
    {
        DateTime now = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        DateTime backoff = now.AddMinutes(30);
        // 间隔早已达到，但仍在退避窗口内 → 不查（防止失败风暴）
        Assert.False(UpdateSettings.ShouldCheckNow(now.AddHours(-100), 24, backoff, now, enabled: true),
            "退避窗口内不得发起自动检查");
    }

    [Test]
    public void ShouldCheckNow_5Arg_BackoffExpired_FallsBackToInterval()
    {
        DateTime now = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        DateTime backoff = now.AddMinutes(-5); // 退避已过
        Assert.True(UpdateSettings.ShouldCheckNow(now.AddHours(-25), 24, backoff, now, enabled: true),
            "退避过期且间隔达到 → 可查");
        // 退避已过但间隔未达到 → 仍不查
        Assert.False(UpdateSettings.ShouldCheckNow(now.AddHours(-1), 24, backoff, now, enabled: true));
    }

    [Test]
    public void ShouldCheckNow_5Arg_Disabled_WithBackoff_NeverChecks()
    {
        DateTime now = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        Assert.False(UpdateSettings.ShouldCheckNow(null, 24, now.AddMinutes(30), now, enabled: false));
    }

    [Test]
    public void ShouldCheckNow_4Arg_StillWorks_EquivalentToNullBackoff()
    {
        // 既有 4 参重载行为不变（等价 backoff=null）
        DateTime now = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(UpdateSettings.ShouldCheckNow(null, 24, now, enabled: true));
        Assert.False(UpdateSettings.ShouldCheckNow(now.AddHours(-1), 24, now, enabled: true));
    }

    // ---------- 退避状态持久化（真实 SQLite） ----------

    [Test]
    public void Load_WithNoKeys_BackoffDefaultsToNullAndZero()
    {
        SettingsRepository settings = OpenSettings();
        UpdateSettings s = UpdateSettings.Load(settings);
        Assert.Null(s.BackoffUntilUtc, "默认无退避");
        Assert.Null(s.LastFailureUtc);
        Assert.Equal(0, s.ConsecutiveFailures, "默认连续失败计数为 0");
    }

    [Test]
    public void SaveBackoffState_RoundTripsAcrossReopen()
    {
        string dbPath = Path.Combine(_dir, "backoff.db");
        DateTime backoff = new DateTime(2026, 6, 2, 9, 0, 0, DateTimeKind.Utc);
        DateTime lastFailure = new DateTime(2026, 6, 2, 8, 45, 0, DateTimeKind.Utc);
        using (Database db1 = Database.Open(dbPath))
        {
            UpdateSettings.SaveBackoffState(db1.Settings, backoff, 3);
            UpdateSettings.SaveLastFailureUtc(db1.Settings, lastFailure);
        }
        using (Database db2 = Database.Open(dbPath))
        {
            UpdateSettings s = UpdateSettings.Load(db2.Settings);
            Assert.NotNull(s.BackoffUntilUtc);
            Assert.Equal(backoff, s.BackoffUntilUtc!.Value);
            Assert.Equal(DateTimeKind.Utc, s.BackoffUntilUtc.Value.Kind, "退避时刻必须保持 UTC");
            Assert.Equal(3, s.ConsecutiveFailures);
            Assert.NotNull(s.LastFailureUtc);
            Assert.Equal(lastFailure, s.LastFailureUtc!.Value);
        }
    }

    [Test]
    public void SaveBackoffState_ClearBackoff_LoadsNull()
    {
        SettingsRepository settings = OpenSettings();
        UpdateSettings.SaveBackoffState(settings, new DateTime(2026, 6, 2, 9, 0, 0, DateTimeKind.Utc), 3);
        UpdateSettings.SaveBackoffState(settings, null, 0); // 成功路径清除退避
        UpdateSettings s = UpdateSettings.Load(settings);
        Assert.Null(s.BackoffUntilUtc, "清除后应为 null");
        Assert.Equal(0, s.ConsecutiveFailures);
    }
}
