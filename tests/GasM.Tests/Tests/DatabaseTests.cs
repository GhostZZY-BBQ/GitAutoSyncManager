using GasM.Core.Data;
using GasM.Core.Models;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// SQLite 数据层测试：建库/迁移、仓库记录持久化、配置恢复、历史记录。
/// 同时充当 sqlite3.dll P/Invoke 通路的冒烟验证。
/// </summary>
public sealed class DatabaseTests : IDisposable
{
    private readonly string _dir;
    private Database? _db;

    public DatabaseTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "gasM-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        _db?.Dispose();
        try { Directory.Delete(_dir, true); } catch { /* 临时目录清理尽力而为 */ }
    }

    private Database Open() => OpenIn("gasM-" + Guid.NewGuid().ToString("N") + ".db");

    private Database OpenIn(string fileName)
    {
        _db = Database.Open(Path.Combine(_dir, fileName));
        return _db;
    }

    [Test]
    public void Open_CreatesDirectoryAndSchema()
    {
        var deep = Path.Combine(_dir, "sub", "dir", "gasM.db");
        using var db = Database.Open(deep);
        Assert.True(File.Exists(deep), "数据库文件应被创建");
        Assert.True(db.TableExists("repositories"));
        Assert.True(db.TableExists("settings"));
        Assert.True(db.TableExists("history"));
        Assert.Equal(3, db.UserVersion, "全新数据库应直接建到版本 3（v3 上传模式简化）");
    }

    [Test]
    public void AddRepository_PersistsAcrossReopen()
    {
        using (var db = OpenIn("persist.db"))
        {
            var repo = new RepoInfo { Name = "RepoA", Path = @"C:\repos\a" };
            repo.Id = db.Repos.Add(repo);
            Assert.True(repo.Id > 0);
            db.Repos.UpdateState(repo.Id, RepoState.Watching, null);
        }
        using (var db2 = OpenIn("persist.db"))
        {
            var loaded = db2.Repos.GetByPath(@"C:\repos\a");
            Assert.NotNull(loaded);
            Assert.Equal("RepoA", loaded!.Name);
            Assert.Equal(RepoState.Watching, loaded.State);
            Assert.Equal(60, loaded.DebounceSeconds);
            Assert.False(loaded.AutoCommit, "v3：新增仓库默认不自动提交（上传统一由 UploadService 执行）");
            Assert.False(loaded.AutoPush, "v3：新增仓库默认不自动推送");
            Assert.True(loaded.Enabled);
        }
    }

    [Test]
    public void AddRepository_DuplicatePath_Throws()
    {
        using var db = Open();
        db.Repos.Add(new RepoInfo { Name = "A", Path = @"D:\x" });
        Assert.Throws<DuplicateRepoException>(
            () => db.Repos.Add(new RepoInfo { Name = "B", Path = @"D:\x" }));
    }

    [Test]
    public void RemoveRepository_KeepsUserFiles()
    {
        var repoDir = Path.Combine(_dir, "userrepo");
        Directory.CreateDirectory(repoDir);
        File.WriteAllText(Path.Combine(repoDir, "keep.txt"), "data");
        long id;
        using (var db = OpenIn("remove.db"))
        {
            id = db.Repos.Add(new RepoInfo { Name = "U", Path = repoDir });
        }
        using (var db = OpenIn("remove.db"))
        {
            db.Repos.Remove(id);
            Assert.Null(db.Repos.Get(id));
        }
        Assert.True(Directory.Exists(repoDir), "移除管理记录不得删除用户目录");
        Assert.True(File.Exists(Path.Combine(repoDir, "keep.txt")), "移除管理记录不得删除用户文件");
    }

    [Test]
    public void UpdateRepository_PersistsSettings()
    {
        using var db = Open();
        var id = db.Repos.Add(new RepoInfo { Name = "A", Path = @"D:\a" });
        var r = db.Repos.Get(id)!;
        r.Name = "Renamed";
        r.DebounceSeconds = 30;
        r.AutoPush = false;
        r.Enabled = false;
        db.Repos.Update(r);
        var reloaded = db.Repos.Get(id)!;
        Assert.Equal("Renamed", reloaded.Name);
        Assert.Equal(30, reloaded.DebounceSeconds);
        Assert.False(reloaded.AutoPush);
        Assert.False(reloaded.Enabled);
    }

    [Test]
    public void Settings_PersistAcrossReopen()
    {
        using (var db = OpenIn("settings.db"))
        {
            db.Settings.Set("default_debounce", "90");
            db.Settings.Set("max_retries", "5");
        }
        using (var db = OpenIn("settings.db"))
        {
            Assert.Equal("90", db.Settings.Get("default_debounce"));
            Assert.Equal("5", db.Settings.Get("max_retries"));
            Assert.Equal("fallback", db.Settings.Get("missing", "fallback"));
        }
    }

    [Test]
    public void History_AppendQueryAndFilter()
    {
        using var db = Open();
        var id1 = db.Repos.Add(new RepoInfo { Name = "A", Path = @"D:\a" });
        var id2 = db.Repos.Add(new RepoInfo { Name = "B", Path = @"D:\b" });
        db.History.Add(new HistoryEvent { RepoId = id1, Kind = HistoryKind.Commit, Message = "commit-1" });
        db.History.Add(new HistoryEvent { RepoId = id1, Kind = HistoryKind.Push, Message = "push-1" });
        db.History.Add(new HistoryEvent { RepoId = id2, Kind = HistoryKind.Error, Message = "err-1" });

        var all = db.History.Query(limit: 100);
        Assert.Equal(3, all.Count);
        var onlyRepo1 = db.History.Query(repoId: id1, limit: 100);
        Assert.Equal(2, onlyRepo1.Count);
        var commits = db.History.Query(kind: HistoryKind.Commit, limit: 100);
        Assert.Equal(1, commits.Count);
        Assert.Equal("commit-1", commits[0].Message);
        // 最新的排最前
        Assert.Equal("err-1", all[0].Message);
    }
}
