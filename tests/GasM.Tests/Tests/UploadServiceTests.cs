using GasM.Core.App;
using GasM.Core.Data;
using GasM.Core.Git;
using GasM.Core.Models;
using GasM.Core.Upload;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// UploadService 集成测试：真实临时仓库 + 真实本地裸远端 + 真实 git.exe + 真实数据库，无 Mock。
/// 覆盖：成功推送移动远端 ref 并写历史/设置；单仓库失败不中断其他仓库；
/// 无待推提交跳过且不自动提交脏工作区；远程领先阻止 Conflict 且保留本地提交；
/// 同仓库/全局并发互斥；upload.last.* 落库；HistoryKind 新增值可解析。
/// </summary>
public sealed class UploadServiceTests : IDisposable
{
    private readonly string _root;
    private readonly List<IDisposable> _disposables = new();

    public UploadServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "GasM.UploadTests." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        foreach (IDisposable d in _disposables)
        {
            try { d.Dispose(); } catch { /* 清理尽力而为 */ }
        }
        try { Directory.Delete(_root, true); } catch { /* 临时目录清理尽力而为 */ }
    }

    /// <summary>执行期望成功的 git 命令；失败时带 stderr 抛异常，便于定位环境/代码问题。</summary>
    private static async Task<GitResult> Run(GitCli git, string cwd, params string[] args)
    {
        GitResult r = await git.RunAsync(cwd, args, null, 30_000, default);
        if (!r.Success)
            throw new AssertionException(
                $"git {string.Join(" ", args)} 失败 (exit={r.ExitCode}, timedOut={r.TimedOut}): {Short(r.StdErr)}");
        return r;
    }

    private static string Short(string s) => s.Length > 400 ? s.Substring(0, 400) : s;

    private async Task<string> HeadAsync(string cwd)
    {
        GitResult r = await Run(new GitCli(), cwd, "rev-parse", "HEAD");
        return r.Success ? r.StdOut.Trim() : "";
    }

    private async Task<(string Work, string Remote)> CreateRepoWithRemoteAsync(string name)
    {
        GitCli git = new();
        string tag = Guid.NewGuid().ToString("N").Substring(0, 8);
        string work = Path.Combine(_root, name + "-work-" + tag);
        string remote = Path.Combine(_root, name + "-remote-" + tag + ".git");
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(remote); // git init --bare 的 WorkingDirectory 必须已存在
        Assert.True((await Run(git, work, "init", "-q", "-b", "main")).Success);
        Assert.True((await Run(git, remote, "init", "-q", "--bare", "-b", "main")).Success);
        await File.WriteAllTextAsync(Path.Combine(work, "seed.txt"), "seed");
        Assert.True((await Run(git, work, "add", "-A")).Success);
        Assert.True((await Run(git, work, "-c", "user.name=Test", "-c", "user.email=test@local", "commit", "-q", "-m", "seed")).Success);
        Assert.True((await Run(git, work, "remote", "add", "origin", remote)).Success);
        Assert.True((await Run(git, work, "push", "-q", "-u", "origin", "main")).Success);
        return (work, remote);
    }

    private async Task<string> CommitAsync(string work, string fileName, string content, string message)
    {
        GitCli git = new();
        await File.WriteAllTextAsync(Path.Combine(work, fileName), content);
        Assert.True((await Run(git, work, "add", "-A")).Success);
        Assert.True((await Run(git, work, "-c", "user.name=Test", "-c", "user.email=test@local", "commit", "-q", "-m", message)).Success);
        return await HeadAsync(work);
    }

    private EngineHost NewHost(string name)
    {
        EngineHost host = EngineHost.OpenAsync(Path.Combine(_root, name + ".db")).GetAwaiter().GetResult();
        _disposables.Add(host);
        return host;
    }

    [Test]
    public async Task UploadRepo_PushesExistingCommits_MovesRemoteRef_WritesHistoryAndLastInfo()
    {
        (string work, string remote) = await CreateRepoWithRemoteAsync("push");
        string remoteHead0 = await HeadAsync(remote);
        string newHead = await CommitAsync(work, "next.txt", "next", "next commit");

        EngineHost host = NewHost("push");
        RepoSession session = await host.AddRepoAsync(new RepoInfo
        {
            Name = "push", Path = work, AutoCommit = false, AutoPush = false, DebounceSeconds = 1, Enabled = true,
        });
        long repoId = session.Repo.Id;

        var seen = new List<HistoryEvent>();
        using var service = new UploadService(host, logger: null);
        service.HistoryLogged += e => seen.Add(e);

        UploadRepoOutcome outcome = await service.UploadRepoAsync(repoId, UploadTrigger.Manual);

        Assert.Equal(UploadRepoKind.Success, outcome.Kind, "有待推提交的上传应成功");
        Assert.Equal(newHead, await HeadAsync(remote), "远端 main 引用应移动到本地 HEAD");
        Assert.NotEqual(remoteHead0, await HeadAsync(remote));

        var manualRows = host.History.Query(repoId: repoId, kind: HistoryKind.ManualUpload, limit: 50);
        Assert.Equal(1, manualRows.Count, "应写入一条手动上传历史");
        Assert.Contains("手动上传", manualRows[0].Message);
        Assert.Equal(1, seen.Count(e => e.Kind == HistoryKind.ManualUpload), "HistoryLogged 事件应镜像历史写入");

        RepoInfo? reloaded = host.GetRepo(repoId);
        Assert.NotNull(reloaded);
        Assert.NotNull(reloaded!.LastSyncAt, "上传成功后应更新 last_sync_at");

        Assert.Equal("manual", host.Settings.Get("upload.last.trigger"));
        Assert.NotNull(host.Settings.Get("upload.last.at"));

        host.Stop();
        using (var db2 = Database.Open(Path.Combine(_root, "push.db")))
        {
            Assert.NotNull(db2.Settings.Get("upload.last.at"), "upload.last.* 必须持久化到数据库");
        }
    }

    [Test]
    public async Task UploadAll_UnreachableRemoteRepoDoesNotBlockOtherRepos()
    {
        (string workA, string remoteA) = await CreateRepoWithRemoteAsync("allA");
        string headA = await CommitAsync(workA, "a.txt", "a", "A commit");

        // 仓库 B：origin 指向不存在的路径 → fetch 失败
        GitCli git = new();
        string workB = Path.Combine(_root, "allB-work");
        Directory.CreateDirectory(workB);
        Assert.True((await Run(git, workB, "init", "-q", "-b", "main")).Success);
        await File.WriteAllTextAsync(Path.Combine(workB, "seed.txt"), "s");
        Assert.True((await Run(git, workB, "add", "-A")).Success);
        Assert.True((await Run(git, workB, "-c", "user.name=Test", "-c", "user.email=test@local", "commit", "-q", "-m", "seed")).Success);
        Assert.True((await Run(git, workB, "remote", "add", "origin", Path.Combine(_root, "does-not-exist.git"))).Success);

        EngineHost host = NewHost("all");
        RepoSession sA = await host.AddRepoAsync(new RepoInfo { Name = "A", Path = workA, AutoCommit = false, AutoPush = false, Enabled = true });
        RepoSession sB = await host.AddRepoAsync(new RepoInfo { Name = "B", Path = workB, AutoCommit = false, AutoPush = false, Enabled = true });

        using var service = new UploadService(host);
        UploadSummary summary = await service.UploadAllAsync(UploadTrigger.Manual);

        Assert.Equal(2, summary.Total);
        UploadRepoOutcome? oa = summary.Outcomes.FirstOrDefault(o => o.RepoId == sA.Repo.Id);
        UploadRepoOutcome? ob = summary.Outcomes.FirstOrDefault(o => o.RepoId == sB.Repo.Id);
        Assert.NotNull(oa);
        Assert.Equal(UploadRepoKind.Success, oa!.Kind, "可达远端的仓库应上传成功");
        Assert.NotNull(ob);
        Assert.Equal(UploadRepoKind.Network, ob!.Kind, "远端不可达应归类为网络类失败并中止推送");
        Assert.Equal(1, summary.Success);
        Assert.Equal(1, summary.Failed);
        Assert.Equal(headA, await HeadAsync(remoteA), "仓库 A 的远端引用应已移动");

        string headB = await HeadAsync(workB);
        Assert.Equal(40, headB.Length, "仓库 B 失败后本地提交必须保留");
    }

    [Test]
    public async Task UploadRepo_NothingToPush_SkipsWithoutAutoCommittingDirtyWorktree()
    {
        (string work, string remote) = await CreateRepoWithRemoteAsync("skip");
        string remoteHead = await HeadAsync(remote);
        string workHead = await HeadAsync(work);

        EngineHost host = NewHost("skip");
        RepoSession s = await host.AddRepoAsync(new RepoInfo { Name = "skip", Path = work, AutoCommit = false, AutoPush = false, Enabled = true });

        // 模拟用户未提交的变更
        await File.WriteAllTextAsync(Path.Combine(work, "dirty.txt"), "uncommitted");

        int historyBefore = host.History.Query(limit: 500).Count;
        using var service = new UploadService(host);
        UploadRepoOutcome outcome = await service.UploadRepoAsync(s.Repo.Id, UploadTrigger.Manual);

        Assert.Equal(UploadRepoKind.SkippedNoCommits, outcome.Kind);
        Assert.Equal(workHead, await HeadAsync(work), "跳过上传不得产生提交");
        GitResult st = await Run(new GitCli(), work, "status", "--porcelain");
        Assert.Contains("dirty.txt", st.StdOut, "未提交文件必须仍留在工作区");
        Assert.Equal(historyBefore, host.History.Query(limit: 500).Count, "无待推提交跳过不应写历史（防定时刷屏）");
        Assert.Equal(remoteHead, await HeadAsync(remote));
    }

    [Test]
    public async Task UploadRepo_RemoteAhead_BlocksConflictAndPreservesLocalCommits()
    {
        (string work, string remote) = await CreateRepoWithRemoteAsync("conflict");

        // 另一个克隆向远端推一个提交 → 本地变为落后
        GitCli git = new();
        string clone = Path.Combine(_root, "conflict-clone");
        Assert.True((await Run(git, _root, "clone", "-q", remote, clone)).Success);
        await File.WriteAllTextAsync(Path.Combine(clone, "remote-side.txt"), "r");
        Assert.True((await Run(git, clone, "add", "-A")).Success);
        Assert.True((await Run(git, clone, "-c", "user.name=Other", "-c", "user.email=other@local", "commit", "-q", "-m", "remote commit")).Success);
        Assert.True((await Run(git, clone, "push", "-q", "origin", "main")).Success);

        string remoteHeadBefore = await HeadAsync(remote);
        string workHead = await HeadAsync(work);

        EngineHost host = NewHost("conflict");
        RepoSession s = await host.AddRepoAsync(new RepoInfo { Name = "conflict", Path = work, AutoCommit = false, AutoPush = false, Enabled = true });

        using var service = new UploadService(host);
        UploadRepoOutcome outcome = await service.UploadRepoAsync(s.Repo.Id, UploadTrigger.Manual);

        Assert.Equal(UploadRepoKind.Conflict, outcome.Kind, "远程领先应阻止上传并报告 Conflict");
        Assert.Equal(workHead, await HeadAsync(work), "本地提交必须保留");
        Assert.Equal(remoteHeadBefore, await HeadAsync(remote), "不得推送覆盖远端");
        var rows = host.History.Query(repoId: s.Repo.Id, kind: HistoryKind.Conflict, limit: 50);
        Assert.Equal(1, rows.Count);
        Assert.Contains("远程有新提交", rows[0].Message);
    }

    [Test]
    public async Task UploadRepo_SameRepoConcurrent_SecondReturnsBusy_GlobalGuardAlsoBlocks()
    {
        (string work, string remote) = await CreateRepoWithRemoteAsync("busy");
        string newHead = await CommitAsync(work, "b.txt", "b", "busy commit");

        EngineHost host = NewHost("busy");
        RepoSession s = await host.AddRepoAsync(new RepoInfo { Name = "busy", Path = work, AutoCommit = false, AutoPush = false, Enabled = true });

        using var service = new UploadService(host);

        // 同仓库互斥：持有仓库级守卫 → 第二个请求立即 Busy
        Assert.True(service.TryEnterRepoGuard(s.Repo.Id));
        UploadRepoOutcome busy = await service.UploadRepoAsync(s.Repo.Id, UploadTrigger.Manual);
        Assert.Equal(UploadRepoKind.Busy, busy.Kind);
        service.ExitRepoGuard(s.Repo.Id);

        // 全局互斥：持有全局守卫 → UploadAll 返回 Busy 摘要
        Assert.True(service.TryEnterGlobalGuard());
        UploadSummary sum = await service.UploadAllAsync(UploadTrigger.Scheduled);
        Assert.Equal(0, sum.Total);
        Assert.True(sum.Outcomes.Any(o => o.Kind == UploadRepoKind.Busy), "全局守卫被持有时应返回 Busy 结果");
        service.ExitGlobalGuard();

        // 守卫释放后上传正常进行
        UploadRepoOutcome ok = await service.UploadRepoAsync(s.Repo.Id, UploadTrigger.Manual);
        Assert.Equal(UploadRepoKind.Success, ok.Kind);
        Assert.Equal(newHead, await HeadAsync(remote));
    }

    [Test]
    public async Task UploadRepo_ScheduledTrigger_UsesScheduledHistoryKind()
    {
        (string work, string remote) = await CreateRepoWithRemoteAsync("sched");
        string newHead = await CommitAsync(work, "s.txt", "s", "sched commit");

        EngineHost host = NewHost("sched");
        RepoSession s = await host.AddRepoAsync(new RepoInfo { Name = "sched", Path = work, AutoCommit = false, AutoPush = false, Enabled = true });

        using var service = new UploadService(host);
        UploadRepoOutcome outcome = await service.UploadRepoAsync(s.Repo.Id, UploadTrigger.Scheduled);

        Assert.Equal(UploadRepoKind.Success, outcome.Kind);
        Assert.Equal(newHead, await HeadAsync(remote));
        var rows = host.History.Query(repoId: s.Repo.Id, kind: HistoryKind.ScheduledUpload, limit: 50);
        Assert.Equal(1, rows.Count, "定时上传应写入 ScheduledUpload 历史");
        Assert.Contains("定时上传", rows[0].Message);
        Assert.Equal("scheduled", host.Settings.Get("upload.last.trigger"));
    }

    [Test]
    public void Host_HistoryAndReposAccessible_ThrowAfterStop()
    {
        EngineHost host = NewHost("surface");
        Assert.NotNull(host.History);
        Assert.NotNull(host.Repos);
        host.Stop();
        Assert.Throws<InvalidOperationException>(() => _ = host.History);
        Assert.Throws<InvalidOperationException>(() => _ = host.Repos);
    }
}
