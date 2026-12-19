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
}
