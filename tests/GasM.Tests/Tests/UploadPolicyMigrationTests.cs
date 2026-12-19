using GasM.Core.Data;
using GasM.Core.Models;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// user_version 1→2 迁移测试（自动提交与自动上传分离）：
/// 存量 auto_push=1 必须翻转为 0（上传仅通过一键/定时上传执行），写入迁移标记键，
/// user_version 升到 2；迁移必须幂等（重开不重复翻转、不重写标记）。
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
    public void Migration_FlipsExistingAutoPush_RecordsKey_BumpsVersion()
    {
        string path = DbPath("mig1");
        long repoId;
        using (var db = Database.Open(path))
        {
            Assert.Equal(2, db.UserVersion, "全新数据库应直接建到版本 2");
            var repo = new RepoInfo { Name = "old", Path = @"D:\old" };
            repo.AutoPush = true; // 模拟旧版数据（旧默认 true）
            repoId = db.Repos.Add(repo);

            // 手动回退到版本 1 状态：模拟旧版本写出的数据库
            db.Connection.Execute("PRAGMA user_version=1");
            db.Connection.Execute("UPDATE repositories SET auto_push=1 WHERE id=?", repoId);
            db.Connection.Execute("DELETE FROM settings WHERE key='upload.policy.migrated.v2'");
        }

        using (var db = Database.Open(path)) // 重开触发迁移
        {
            Assert.Equal(2, db.UserVersion);
            var repo = db.Repos.Get(repoId);
            Assert.NotNull(repo);
            Assert.False(repo!.AutoPush, "迁移应把存量 auto_push=1 翻转为 0");
            string? marker = db.Settings.Get("upload.policy.migrated.v2");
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
            repo.AutoPush = true;
            repoId = db.Repos.Add(repo);
            db.Connection.Execute("PRAGMA user_version=1");
            db.Connection.Execute("UPDATE repositories SET auto_push=1 WHERE id=?", repoId);
            db.Connection.Execute("DELETE FROM settings WHERE key='upload.policy.migrated.v2'");
        }

        string? markerFirst;
        using (var db = Database.Open(path)) // 第一次迁移
        {
            markerFirst = db.Settings.Get("upload.policy.migrated.v2");
            Assert.NotNull(markerFirst);
        }

        using (var db = Database.Open(path)) // 第二次重开：user_version 已是 2，迁移不得重跑
        {
            var repo = db.Repos.Get(repoId);
            Assert.NotNull(repo);
            Assert.False(repo!.AutoPush, "已迁移的仓库不得回退为 auto_push=1");
            Assert.Equal(markerFirst, db.Settings.Get("upload.policy.migrated.v2"), "迁移标记不得被重写");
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
            db.Connection.Execute("UPDATE repositories SET auto_push=1 WHERE id=?", repoId);
            db.Connection.Execute("DELETE FROM settings WHERE key='upload.policy.migrated.v2'");
        }

        using (var db = Database.Open(path))
        {
            var repo = db.Repos.Get(repoId);
            Assert.NotNull(repo);
            Assert.False(repo!.AutoPush, "仅 auto_push 应被翻转");
            Assert.True(repo.AutoCommit, "auto_commit 不得被迁移触碰");
            Assert.Equal(30, repo.DebounceSeconds);
            Assert.False(repo.Enabled);
            Assert.Equal("keep", repo.Name);
        }
    }
}
