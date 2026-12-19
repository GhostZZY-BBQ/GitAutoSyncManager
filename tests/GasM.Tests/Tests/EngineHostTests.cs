using System.Diagnostics;
using GasM.Core.App;
using GasM.Core.Data;
using GasM.Core.Git;
using GasM.Core.Models;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// EngineHost 集成测试：真实临时仓库 + 真实 git.exe + 真实 DB + 真实 FileSystemWatcher，无 Mock。
/// 验证应用编排层能力：添加/移除/暂停/恢复/停用切换/停止清理/重启恢复。
/// </summary>
public sealed class EngineHostTests : IDisposable
{
    private readonly string _root;
    private readonly List<IDisposable> _disposables = new();

    public EngineHostTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "GasM.HostTests." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        foreach (var d in _disposables) { try { d.Dispose(); } catch { } }
        try { Directory.Delete(_root, true); } catch { }
    }

    private static Task<GitResult> Run(GitCli git, string cwd, params string[] args)
        => git.RunAsync(cwd, args, null, 30_000, default);

    private async Task<string> CreateGitRepoAsync(string name)
    {
        var git = new GitCli();
        string work = Path.Combine(_root, name + "-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        Directory.CreateDirectory(work);
        Assert.True((await Run(git, work, "init", "-q", "-b", "main")).Success);
        await File.WriteAllTextAsync(Path.Combine(work, "seed.txt"), "seed");
        Assert.True((await Run(git, work, "add", "-A")).Success);
        Assert.True((await Run(git, work, "-c", "user.name=Test", "-c", "user.email=test@local",
            "commit", "-q", "-m", "seed")).Success);
        return work;
    }

    private static async Task<string> HeadAsync(string work)
    {
        GitResult r = await Run(new GitCli(), work, "rev-parse", "HEAD");
        return r.Success ? r.StdOut.Trim() : "";
    }

    private static async Task<bool> WaitUntilAsync(Func<Task<bool>> probe, int timeoutMs = 20_000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (await probe()) return true;
            await Task.Delay(50);
        }
        return await probe();
    }

    private RepoInfo NewRepo(string work, string name) => new()
    {
        Name = name,
        Path = work,
        AutoCommit = true,
        AutoPush = false,
        DebounceSeconds = 1,
        Enabled = true,
    };

    [Test]
    public async Task AddRepo_CreatesRunningEngine_ThatAutoCommits()
    {
        string work = await CreateGitRepoAsync("add");
        string head0 = await HeadAsync(work);
        string dbPath = Path.Combine(_root, "add.db");

        var host = await EngineHost.OpenAsync(dbPath);
        _disposables.Add(host);
        RepoSession session = await host.AddRepoAsync(NewRepo(work, "add"));
        Assert.Equal(RepoState.Watching, session.Engine.State);
        Assert.Equal(1, host.Sessions.Count);

        await File.WriteAllTextAsync(Path.Combine(work, "auto.txt"), "x");
        bool moved = await WaitUntilAsync(async () => (await HeadAsync(work)) != head0);
        Assert.True(moved, "EngineHost 应驱动真实 SyncEngine 完成自动提交");
    }

    [Test]
    public async Task PauseResume_ViaHost_ReflectsEngineState()
    {
        string work = await CreateGitRepoAsync("pause");
        var host = await EngineHost.OpenAsync(Path.Combine(_root, "pause.db"));
        _disposables.Add(host);
        RepoSession session = await host.AddRepoAsync(NewRepo(work, "pause"));
        long id = session.Repo.Id;

        host.Pause(id);
        Assert.Equal(RepoState.Paused, session.Engine.State);
        host.Resume(id);
        Assert.Equal(RepoState.Watching, session.Engine.State);
    }

    [Test]
    public async Task Stop_DisposesEngines_AndRejectsFurtherOperations()
    {
        string work = await CreateGitRepoAsync("stop");
        string dbPath = Path.Combine(_root, "stop.db");
        var host = await EngineHost.OpenAsync(dbPath);
        await host.AddRepoAsync(NewRepo(work, "stop"));

        host.Stop();
        Assert.Empty(host.Sessions);

        bool threw = false;
        try { await host.AddRepoAsync(NewRepo(work, "stop2")); }
        catch (InvalidOperationException) { threw = true; }
        Assert.True(threw, "Stop 后主机应拒绝新操作（InvalidOperationException）");

        host.Stop(); // 幂等
    }

    [Test]
    public async Task Restart_RestoresReposFromDatabase_AndResumesWatching()
    {
        string work = await CreateGitRepoAsync("restart");
        string head0 = await HeadAsync(work);
        string dbPath = Path.Combine(_root, "restart.db");

        var host1 = await EngineHost.OpenAsync(dbPath);
        RepoSession s1 = await host1.AddRepoAsync(NewRepo(work, "restart"));
        Assert.Equal(RepoState.Watching, s1.Engine.State);
        host1.Stop();

        // 模拟应用重启：重新打开同一数据库
        var host2 = await EngineHost.OpenAsync(dbPath);
        _disposables.Add(host2);
        Assert.Equal(1, host2.Sessions.Count);
        RepoSession s2 = host2.Sessions[0];
        Assert.Equal(work, s2.Repo.Path);
        Assert.Equal(RepoState.Watching, s2.Engine.State);

        // 重启后仍应能自动提交
        await File.WriteAllTextAsync(Path.Combine(work, "after-restart.txt"), "y");
        bool moved = await WaitUntilAsync(async () => (await HeadAsync(work)) != head0);
        Assert.True(moved, "重启恢复后应继续自动提交");
    }

    [Test]
    public async Task RemoveRepo_StopsEngine_AndDeletesRow()
    {
        string work = await CreateGitRepoAsync("remove");
        string dbPath = Path.Combine(_root, "remove.db");
        var host = await EngineHost.OpenAsync(dbPath);
        _disposables.Add(host);
        RepoSession session = await host.AddRepoAsync(NewRepo(work, "remove"));
        long id = session.Repo.Id;

        await host.RemoveRepoAsync(id);
        Assert.Empty(host.Sessions);

        using (var db2 = Database.Open(dbPath))
            Assert.Empty(db2.Repos.GetAll());
    }

    [Test]
    public async Task UpdateRepo_DisabledRemovesEngine_EnabledRestarts()
    {
        string work = await CreateGitRepoAsync("toggle");
        var host = await EngineHost.OpenAsync(Path.Combine(_root, "toggle.db"));
        _disposables.Add(host);
        RepoSession session = await host.AddRepoAsync(NewRepo(work, "toggle"));
        long id = session.Repo.Id;

        await host.UpdateRepoAsync(id, autoCommit: true, autoPush: false, enabled: false);
        Assert.Empty(host.Sessions);

        await host.UpdateRepoAsync(id, autoCommit: true, autoPush: false, enabled: true);
        Assert.Equal(1, host.Sessions.Count);
        RepoSession? s = host.Get(id);
        Assert.NotNull(s);
        Assert.True(s!.Repo.Enabled);
        Assert.Equal(RepoState.Watching, s.Engine.State);
    }

    [Test]
    public async Task AddRepo_NonGitDirectory_ThrowsArgumentException()
    {
        string plain = Path.Combine(_root, "plain-dir");
        Directory.CreateDirectory(plain);
        var host = await EngineHost.OpenAsync(Path.Combine(_root, "bad.db"));
        _disposables.Add(host);

        bool threw = false;
        try { await host.AddRepoAsync(NewRepo(plain, "plain")); }
        catch (ArgumentException) { threw = true; }
        Assert.True(threw, "非 git 目录应被拒绝");
        Assert.Empty(host.Sessions);
    }

    [Test]
    public async Task AddRepo_DuplicatePath_ThrowsDuplicateRepoException()
    {
        string work = await CreateGitRepoAsync("dup");
        var host = await EngineHost.OpenAsync(Path.Combine(_root, "dup.db"));
        _disposables.Add(host);
        await host.AddRepoAsync(NewRepo(work, "dup"));

        bool threw = false;
        try { await host.AddRepoAsync(NewRepo(work, "dup-again")); }
        catch (DuplicateRepoException) { threw = true; }
        Assert.True(threw, "重复路径应抛出 DuplicateRepoException");
        Assert.Equal(1, host.Sessions.Count);
    }

    [Test]
    public async Task Settings_AccessibleAndPersistAcrossRestart_ViaHost()
    {
        var host = await EngineHost.OpenAsync(Path.Combine(_root, "settings.db"));
        _disposables.Add(host);

        host.Settings.Set("ui.lastPage", "dashboard");
        Assert.Equal("dashboard", host.Settings.Get("ui.lastPage"));
        Assert.Equal("fallback", host.Settings.Get("ui.notThere", "fallback"));
        Assert.Null(host.Settings.Get("ui.notThere"));

        string dbPath = Path.Combine(_root, "settings.db");
        host.Stop();

        using (var db2 = Database.Open(dbPath))
            Assert.Equal("dashboard", db2.Settings.Get("ui.lastPage"), "设置必须持久化到数据库");

        bool threw = false;
        try { _ = host.Settings; }
        catch (InvalidOperationException) { threw = true; }
        Assert.True(threw, "Stop 后主机应拒绝设置访问");
    }

    [Test]
    public async Task GetPushBacklog_NullWhenNoSession_ReadsLocalAheadWhenSessionExists()
    {
        var host = await EngineHost.OpenAsync(Path.Combine(_root, "backlog.db"));
        _disposables.Add(host);

        Assert.Null(await host.GetPushBacklogAsync(9999), "不存在的仓库应返回 null 且不抛异常");

        string work = await CreateGitRepoAsync("backlog");
        RepoSession session = await host.AddRepoAsync(NewRepo(work, "backlog"));

        // 仓库无远程 → 无推送目标 → null（本地领先数只在有推送目标时有意义）
        Assert.Null(await host.GetPushBacklogAsync(session.Repo.Id));
    }
}
