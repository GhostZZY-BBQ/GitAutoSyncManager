using GasM.Core.Data;
using GasM.Core.Models;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// user_version →3 迁移测试（v3 上传模式简化）：
/// 存量 auto_commit/auto_push 一律置 0（每仓库复选框取消，上传统一由 UploadService 执行）；
/// 删除「每天固定时间」模式的 upload.scheduled.mode / upload.scheduled.time 键；
/// interval_minutes 归一化（非法值 → 60）；写入迁移标记键，user_version 升到 3；
/// 迁移必须幂等（版本门控 + ON CONFLICT DO NOTHING，重开不重复翻转、不重写标记）。
/// </summary>
public sealed class UploadPolicyMigrationTests : IDisposable
{
    private readonly string _dir;

    public UploadPolicyMigrationTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "gasM-mig-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* 临时目录清理尽力而为 */ }
    }

    private string DbPath(string name) => Path.Combine(_dir, name + ".db");

    [Test]
    public void Migration_V3_FlipsLegacyUploadFlags_RecordsKey_BumpsVersion()
    {
        string path = DbPath("mig1");
        long repoId;
        using (var db = Database.Open(path))
        {
            Assert.Equal(3, db.UserVersion, "全新数据库应直接建到版本 3");
            var repo = new RepoInfo { Name = "old", Path = @"D:\old" };
            repo.AutoCommit = true; // 模拟旧版数据（旧默认 true）
            repo.AutoPush = true;
            repoId = db.Repos.Add(repo);

            // 手动回退到版本 1 状态：模拟旧版本写出的数据库
            db.Connection.Execute("PRAGMA user_version=1");
            db.Connection.Execute("UPDATE repositories SET auto_commit=1, auto_push=1 WHERE id=?", repoId);
            db.Connection.Execute("DELETE FROM settings WHERE key='upload.policy.migrated.v3'");
        }

        using (var db = Database.Open(path)) // 重开触发迁移
        {
            Assert.Equal(3, db.UserVersion);
            var repo = db.Repos.Get(repoId);
            Assert.NotNull(repo);
            Assert.False(repo!.AutoCommit, "迁移应把存量 auto_commit=1 置 0");
            Assert.False(repo.AutoPush, "迁移应把存量 auto_push=1 置 0");
            string? marker = db.Settings.Get("upload.policy.migrated.v3");
            Assert.NotNull(marker);
            Assert.Contains("affected=1", marker!, "迁移标记应记录受影响行数");
        }
    }

    [Test]
    public void Migration_IsIdempotent_ReopenDoesNotRelapseOrRewrite()
    {
        string path = DbPath("mig2");
        long repoId;
        using (var db = Database.Open(path))
        {
            var repo = new RepoInfo { Name = "old2", Path = @"D:\old2" };
            repo.AutoCommit = true;
            repo.AutoPush = true;
            repoId = db.Repos.Add(repo);
            db.Connection.Execute("PRAGMA user_version=1");
            db.Connection.Execute("UPDATE repositories SET auto_commit=1, auto_push=1 WHERE id=?", repoId);
            db.Connection.Execute("DELETE FROM settings WHERE key='upload.policy.migrated.v3'");
        }

        string? markerFirst;
        using (var db = Database.Open(path)) // 第一次迁移
        {
            markerFirst = db.Settings.Get("upload.policy.migrated.v3");
            Assert.NotNull(markerFirst);
        }

        using (var db = Database.Open(path)) // 第二次重开：user_version 已是 3，迁移不得重跑
        {
            var repo = db.Repos.Get(repoId);
            Assert.NotNull(repo);
            Assert.False(repo!.AutoCommit, "已迁移的仓库不得回退为 auto_commit=1");
            Assert.False(repo.AutoPush, "已迁移的仓库不得回退为 auto_push=1");
            Assert.Equal(markerFirst, db.Settings.Get("upload.policy.migrated.v3"), "迁移标记不得被重写");
        }
    }

    [Test]
    public void Migration_PreservesOtherRepoFields()
    {
        string path = DbPath("mig3");
        long repoId;
        using (var db = Database.Open(path))
        {
            var repo = new RepoInfo { Name = "keep", Path = @"D:\keep", DebounceSeconds = 30 };
            repo.AutoCommit = true;
            repo.AutoPush = true;
            repo.Enabled = false;
            repoId = db.Repos.Add(repo);
            db.Connection.Execute("PRAGMA user_version=1");
            db.Connection.Execute("UPDATE repositories SET auto_commit=1, auto_push=1 WHERE id=?", repoId);
            db.Connection.Execute("DELETE FROM settings WHERE key='upload.policy.migrated.v3'");
        }

        using (var db = Database.Open(path))
        {
            var repo = db.Repos.Get(repoId);
            Assert.NotNull(repo);
            Assert.False(repo!.AutoCommit, "v3 迁移应把 auto_commit 置 0");
            Assert.False(repo.AutoPush, "v3 迁移应把 auto_push 置 0");
            Assert.Equal(30, repo.DebounceSeconds, "其他字段不得被迁移触碰");
            Assert.False(repo.Enabled);
            Assert.Equal("keep", repo.Name);
        }
    }

    [Test]
    public void Migration_V3_RemovesDailyModeKeys_AndNormalizesInterval()
    {
        string path = DbPath("mig4");
        using (var db = Database.Open(path))
        {
            // 模拟 v2 数据库：旧「每天固定时间」模式键 + 非法间隔值
            db.Settings.Set("upload.scheduled.enabled", "true");
            db.Settings.Set("upload.scheduled.mode", "daily");
            db.Settings.Set("upload.scheduled.time", "01:00");
            db.Settings.Set("upload.scheduled.interval_minutes", "abc");
            db.Connection.Execute("PRAGMA user_version=2");
            db.Connection.Execute("DELETE FROM settings WHERE key='upload.policy.migrated.v3'");
        }

        using (var db = Database.Open(path)) // 重开触发 v3 迁移
        {
            Assert.Equal(3, db.UserVersion);
            Assert.Null(db.Settings.Get("upload.scheduled.mode"), "每天固定时间模式键应被删除");
            Assert.Null(db.Settings.Get("upload.scheduled.time"), "定时时间键应被删除");
            Assert.Equal("60", db.Settings.Get("upload.scheduled.interval_minutes"), "非法间隔应归一化为 60");
            Assert.Equal("true", db.Settings.Get("upload.scheduled.enabled"), "开关状态应保留");
            Assert.NotNull(db.Settings.Get("upload.policy.migrated.v3"));
        }

        using (var db = Database.Open(path)) // 再次重开：幂等，不得再次修改
        {
            Assert.Equal("60", db.Settings.Get("upload.scheduled.interval_minutes"));
            Assert.Equal("true", db.Settings.Get("upload.scheduled.enabled"));
            Assert.Null(db.Settings.Get("upload.scheduled.mode"));
        }
    }
}