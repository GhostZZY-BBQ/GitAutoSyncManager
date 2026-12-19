using System.Diagnostics;
using GasM.Core.Data;
using GasM.Core.Git;
using GasM.Core.Models;
using GasM.Core.Sync;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// SyncEngine 集成测试：真实临时仓库 + 真实 git.exe + 真实 FileSystemWatcher + 虚拟时钟调度器，无 Mock。
/// 沙箱内可验证：自动提交 / 用户暂存暂停 / 密钥阻断 / 排除规则 / 重试耗尽 / 生命周期；
/// 推送与冲突场景依赖 git 传输（sh.exe），在非沙箱上下文验证。
/// </summary>
public sealed class SyncEngineTests : IDisposable
{
    private readonly string _root;
    private readonly List<IDisposable> _disposables = new();

    public SyncEngineTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "GasM.EngineTests." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        foreach (var d in _disposables) { try { d.Dispose(); } catch { } }
        try { Directory.Delete(_root, true); } catch { }
    }

    private sealed record Setup(
        SyncEngine Engine, string Work, string? Bare, GitCli Git,
        string InitialHead, long RepoId, Database Db, ManualScheduler Scheduler);

    private async Task<Setup> SetupRepoAsync(bool autoPush, bool withRemote)
    {
        var git = new GitCli();
        string work = Path.Combine(_root, "work-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        Directory.CreateDirectory(work);

        string? bare = null;
        if (withRemote)
        {
            bare = Path.Combine(_root, "bare-" + Path.GetFileName(work) + ".git");
            Assert.True((await Run(git, work, "init", "--bare", "-q", "-b", "main", bare)).Success);
        }

        Assert.True((await Run(git, work, "init", "-q", "-b", "main")).Success);
        await File.WriteAllTextAsync(Path.Combine(work, "seed.txt"), "seed");
        Assert.True((await Run(git, work, "add", "-A")).Success);
        Assert.True((await Run(git, work, "-c", "user.name=Test", "-c", "user.email=test@local",
            "commit", "-q", "-m", "seed")).Success);

        string initialHead = (await Run(git, work, "rev-parse", "HEAD")).StdOut.Trim();

        if (withRemote && bare != null)
        {
            Assert.True((await Run(git, work, "remote", "add", "origin", bare)).Success);
            Assert.True((await Run(git, work, "push", "-u", "origin", "main")).Success,
                "测试环境建立上游失败（需要非沙箱上下文）");
        }

        Database db = Database.Open(Path.Combine(_root,
            "data-" + Guid.NewGuid().ToString("N").Substring(0, 8), "gas.db"));
        _disposables.Add(db);
        var repo = new RepoInfo
        {
            Name = Path.GetFileName(work),
            Path = work,
            AutoCommit = true,
            AutoPush = autoPush,
            DebounceSeconds = 1,
            Enabled = true,
        };
        long repoId = db.Repos.Add(repo);

        var scheduler = new ManualScheduler();
        var engine = new SyncEngine(db, repo, git: new GitRepo(work), scheduler: scheduler,
            backoff: new BackoffPolicy(TimeSpan.FromMilliseconds(10), maxAttempts: 2));
        _disposables.Add(engine);
        return new Setup(engine, work, bare, git, initialHead, repoId, db, scheduler);
    }

    private static Task<GitResult> Run(GitCli git, string cwd, params string[] args)
        => git.RunAsync(cwd, args, null, 30_000, default);

    /// <summary>轮询直至条件满足（真实等待 git/FSW；超时返回 false，由断言报告）。</summary>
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

    /// <summary>驱动虚拟时钟并轮询结果（FSW 事件为真实异步，循环覆盖时序）。</summary>
    private static async Task DriveAsync(Setup s, Func<Task<bool>> done, int timeoutMs = 20_000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            s.Scheduler.Advance(TimeSpan.FromSeconds(2));
            if (await done()) return;
            await Task.Delay(50);
        }
    }

    private async Task<string> HeadAsync(Setup s)
        => (await Run(s.Git, s.Work, "rev-parse", "HEAD")).StdOut.Trim();

    private async Task<bool> HeadMoved(Setup s) => (await HeadAsync(s)) != s.InitialHead;

    private bool HasHistory(Setup s, HistoryKind kind)
        => s.Db.History.Query(s.RepoId, kind, 10).Count > 0;

    [Test]
    public async Task Engine_AutoCommit_CommitsNewFile()
    {
        var s = await SetupRepoAsync(autoPush: false, withRemote: false);
        await s.Engine.StartAsync();

        await File.WriteAllTextAsync(Path.Combine(s.Work, "new.txt"), "hello");
        await DriveAsync(s, async () => s.Engine.State == RepoState.Watching && await HeadMoved(s));

        Assert.True(await HeadMoved(s), "自动提交未在超时内发生");
        string head = await HeadAsync(s);
        var show = await Run(s.Git, s.Work, "-c", "core.quotepath=false",
            "show", "--name-only", "--format=", head);
        Assert.Contains("new.txt", show.StdOut);
        Assert.True(HasHistory(s, HistoryKind.Commit));
        Assert.Equal(RepoState.Watching, s.Engine.State);
    }

    [Test]
    public async Task Engine_UserStaged_PausesAndResumesAfterUnstage()
    {
        var s = await SetupRepoAsync(autoPush: false, withRemote: false);
        await File.WriteAllTextAsync(Path.Combine(s.Work, "staged.txt"), "user work");
        Assert.True((await Run(s.Git, s.Work, "add", "staged.txt")).Success); // 用户暂存

        await s.Engine.StartAsync();
        await File.WriteAllTextAsync(Path.Combine(s.Work, "unstaged.txt"), "engine should wait");

        await DriveAsync(s, () => Task.FromResult(s.Engine.State == RepoState.Paused));
        Assert.Equal(RepoState.Paused, s.Engine.State);
        Assert.Equal(s.InitialHead, await HeadAsync(s)); // 用户暂存期间绝不自动提交

        // 用户取消暂存后，引擎应恢复并自动提交剩余变更
        Assert.True((await Run(s.Git, s.Work, "restore", "--staged", "staged.txt")).Success);
        await File.WriteAllTextAsync(Path.Combine(s.Work, "after.txt"), "resume");
        await DriveAsync(s, async () => s.Engine.State == RepoState.Watching && await HeadMoved(s));

        Assert.True(await HeadMoved(s), "取消暂存后引擎未恢复自动提交");
        string head = await HeadAsync(s);
        var show = await Run(s.Git, s.Work, "-c", "core.quotepath=false",
            "show", "--name-only", "--format=", head);
        Assert.Contains("after.txt", show.StdOut);
    }

    [Test]
    public async Task Engine_SecretInFile_BlocksCommitAndPauses()
    {
        var s = await SetupRepoAsync(autoPush: false, withRemote: false);
        await s.Engine.StartAsync();

        string secret = "ghp_" + new string('a', 36);
        await File.WriteAllTextAsync(Path.Combine(s.Work, "secret.txt"),
            "token = " + secret + "\n");

        await DriveAsync(s, () => Task.FromResult(s.Engine.State == RepoState.Paused));

        Assert.Equal(RepoState.Paused, s.Engine.State);
        Assert.True(HasHistory(s, HistoryKind.SecurityBlock));
        Assert.Equal(s.InitialHead, await HeadAsync(s)); // 含密钥的文件绝不入库
    }

    [Test]
    public async Task Engine_GitignoreRenameAndNewDirectory_HandledCorrectly()
    {
        var s = await SetupRepoAsync(autoPush: false, withRemote: false);
        await File.WriteAllTextAsync(Path.Combine(s.Work, ".gitignore"), "*.tmp\n");
        await s.Engine.StartAsync();

        await File.WriteAllTextAsync(Path.Combine(s.Work, "keep.txt"), "keep");
        await File.WriteAllTextAsync(Path.Combine(s.Work, "skip.tmp"), "skip");
        Directory.CreateDirectory(Path.Combine(s.Work, "newdir", "sub"));
        await File.WriteAllTextAsync(Path.Combine(s.Work, "newdir", "a.txt"), "a");
        await File.WriteAllTextAsync(Path.Combine(s.Work, "newdir", "sub", "b.txt"), "b");
        File.Move(Path.Combine(s.Work, "seed.txt"), Path.Combine(s.Work, "renamed.txt"));

        await DriveAsync(s, async () => s.Engine.State == RepoState.Watching && await HeadMoved(s));

        Assert.True(await HeadMoved(s), "提交未在超时内发生");
        string head = await HeadAsync(s);
        var show = await Run(s.Git, s.Work, "-c", "core.quotepath=false",
            "show", "--name-only", "--format=", head);
        Assert.Contains("keep.txt", show.StdOut);
        Assert.Contains("newdir/a.txt", show.StdOut);
        Assert.Contains("newdir/sub/b.txt", show.StdOut);
        Assert.Contains("renamed.txt", show.StdOut);
        Assert.False(show.StdOut.Contains("skip.tmp"), ".tmp 应被 .gitignore 排除");

        // 重命名的删除侧也必须入库：git 的 --name-only 对纯重命名只列新路径，
        // 因此用树内容验证 seed.txt 已不在树中（删除侧已提交）。
        var tree = await Run(s.Git, s.Work, "ls-tree", "-r", "--name-only", head);
        Assert.Contains("renamed.txt", tree.StdOut);
        Assert.False(tree.StdOut.Contains("seed.txt"), "重命名后 seed.txt 不应再存在于树中");
    }

    [Test]
    public async Task Engine_PushFailure_ExhaustsRetries_ErrorState_KeepsLocalCommit()
    {
        // 远程指向不存在的路径 → push 失败（Network 类）→ 退避重试 → 耗尽 → Error，本地提交保留
        var s = await SetupRepoAsync(autoPush: true, withRemote: false);
        Assert.True((await Run(s.Git, s.Work, "remote", "add", "origin",
            Path.Combine(_root, "does-not-exist.git"))).Success);
        await s.Engine.StartAsync();

        await File.WriteAllTextAsync(Path.Combine(s.Work, "doomed.txt"), "will commit then fail push");
        await DriveAsync(s, () => Task.FromResult(s.Engine.State == RepoState.Error));

        Assert.Equal(RepoState.Error, s.Engine.State);
        Assert.True(await HeadMoved(s), "推送失败后本地提交必须保留");
        Assert.True(HasHistory(s, HistoryKind.PushFailed));
        Assert.False(HasHistory(s, HistoryKind.Push), "不应出现推送成功记录");
    }

    [Test]
    public async Task Engine_Lifecycle_StartPauseResumeStopDispose_NoCrash()
    {
        var s = await SetupRepoAsync(autoPush: false, withRemote: false);
        await s.Engine.StartAsync();
        Assert.Equal(RepoState.Watching, s.Engine.State);

        await s.Engine.SyncNowAsync(); // 无变化 → 安全空转

        s.Engine.Pause();
        Assert.Equal(RepoState.Paused, s.Engine.State);
        s.Engine.Resume();
        Assert.Equal(RepoState.Watching, s.Engine.State);

        s.Engine.Stop();
        Assert.Equal(RepoState.Idle, s.Engine.State);
        s.Engine.Dispose(); // 幂等，不得抛出
    }

    // ---------- 以下场景依赖 git 传输（sh.exe），在非沙箱上下文验证 ----------

    [Test]
    public async Task Engine_CommitAndPush_PushesToBareRemote()
    {
        var s = await SetupRepoAsync(autoPush: true, withRemote: true);
        await s.Engine.StartAsync();

        await File.WriteAllTextAsync(Path.Combine(s.Work, "pushed.txt"), "to the remote");
        await DriveAsync(s, async () => s.Engine.State == RepoState.Watching && HasHistory(s, HistoryKind.Push));

        Assert.True(HasHistory(s, HistoryKind.Push), "应产生推送成功历史");
        string workHead = await HeadAsync(s);
        string bareHead = (await Run(s.Git, s.Bare!, "rev-parse", "refs/heads/main")).StdOut.Trim();
        Assert.Equal(workHead, bareHead); // 远程与本地一致
        Assert.Equal(RepoState.Watching, s.Engine.State);
    }

    [Test]
    public async Task Engine_RemoteAhead_EntersConflict_PausesWithoutCommitting()
    {
        var s = await SetupRepoAsync(autoPush: true, withRemote: true);

        // 在 bare 仓库用底层命令制造一个远程侧新提交（不经过传输层）
        string tree = (await Run(s.Git, s.Bare!, "rev-parse", "refs/heads/main^{tree}")).StdOut.Trim();
        string bareHead = (await Run(s.Git, s.Bare!, "rev-parse", "refs/heads/main")).StdOut.Trim();
        var env = new Dictionary<string, string>
        {
            ["GIT_AUTHOR_NAME"] = "Remote", ["GIT_AUTHOR_EMAIL"] = "remote@local",
            ["GIT_COMMITTER_NAME"] = "Remote", ["GIT_COMMITTER_EMAIL"] = "remote@local",
        };
        string remoteCommit = (await s.Git.RunAsync(s.Bare!,
            new[] { "commit-tree", tree, "-p", bareHead, "-m", "remote change" }, env, 30_000, default)).StdOut.Trim();
        Assert.True((await Run(s.Git, s.Bare!, "update-ref", "refs/heads/main", remoteCommit)).Success);

        await s.Engine.StartAsync();
        await File.WriteAllTextAsync(Path.Combine(s.Work, "local.txt"), "local work");
        await DriveAsync(s, () => Task.FromResult(s.Engine.State == RepoState.Conflict));

        Assert.Equal(RepoState.Conflict, s.Engine.State);
        Assert.True(HasHistory(s, HistoryKind.Conflict));
        Assert.Equal(s.InitialHead, await HeadAsync(s)); // 分叉时不自动提交，等待人工处理
    }

    // ---------- 提交消息：自动/手动区分 + 安全回退 ----------

    [Test]
    public async Task Engine_SyncNow_CommitMessageMarkedAsManual()
    {
        var s = await SetupRepoAsync(autoPush: false, withRemote: false);
        await s.Engine.StartAsync();
        await File.WriteAllTextAsync(Path.Combine(s.Work, "manual.txt"), "manual trigger");

        await s.Engine.SyncNowAsync(); // 用户「立即同步」→ 手动触发

        Assert.True(await HeadMoved(s), "立即同步应完成提交");
        List<HistoryEvent> commits = s.Db.History.Query(s.RepoId, HistoryKind.Commit, 5);
        Assert.NotEmpty(commits);
        Assert.Contains("手动同步", commits[0].Message, "立即同步产生的提交必须与自动提交区分");
    }

    [Test]
    public async Task Engine_AutoCommit_CommitMessageMarkedAsAuto()
    {
        var s = await SetupRepoAsync(autoPush: false, withRemote: false);
        await s.Engine.StartAsync();
        await File.WriteAllTextAsync(Path.Combine(s.Work, "auto.txt"), "auto trigger");
        await DriveAsync(s, async () => s.Engine.State == RepoState.Watching && await HeadMoved(s));

        List<HistoryEvent> commits = s.Db.History.Query(s.RepoId, HistoryKind.Commit, 5);
        Assert.NotEmpty(commits);
        Assert.Contains("自动同步", commits[0].Message);
        Assert.Contains("1 个文件变更", commits[0].Message);
    }

    [Test]
    public void Engine_BuildCommitMessage_NeverEmpty_UsesPrefixes_AndFallbackIsSafe()
    {
        // 常规路径：前缀区分自动/手动，且包含文件数
        string auto = SyncEngine.BuildCommitMessage(3, manualTrigger: false);
        Assert.Contains("自动同步", auto);
        Assert.Contains("3", auto);
        string manual = SyncEngine.BuildCommitMessage(3, manualTrigger: true);
        Assert.Contains("手动同步", manual);

        // 边界输入绝不产生空消息（安全回退保证：生成失败时回退到非空默认摘要）
        foreach (int count in new[] { 0, -1, int.MinValue, int.MaxValue })
        {
            Assert.NotEmpty(SyncEngine.BuildCommitMessage(count, manualTrigger: false));
            Assert.NotEmpty(SyncEngine.BuildCommitMessage(count, manualTrigger: true));
        }
        Assert.NotEmpty(SyncEngine.FallbackCommitMessage);
    }

    [Test]
    public async Task Engine_GetLocalAheadCount_UsesLocalRemoteTrackingRef_NoTransport()
    {
        // 不启动引擎（避免 FSW 周期干扰）：纯本地 git 读取，无网络/无传输层
        var s = await SetupRepoAsync(autoPush: false, withRemote: false);
        string bare = Path.Combine(_root, "bare-ahead.git");
        Assert.True((await Run(s.Git, s.Work, "init", "--bare", "-q", "-b", "main", bare)).Success);
        Assert.True((await Run(s.Git, s.Work, "remote", "add", "origin", bare)).Success);
        // 直接写入远程跟踪引用（plumbing 命令，不经传输层）：远程停在 seed 提交
        Assert.True((await Run(s.Git, s.Work,
            "update-ref", "refs/remotes/origin/main", s.InitialHead)).Success);

        Assert.Equal(0, await s.Engine.GetLocalAheadCountAsync());

        // 本地追加一个提交 → 领先 1
        await File.WriteAllTextAsync(Path.Combine(s.Work, "ahead.txt"), "x");
        Assert.True((await Run(s.Git, s.Work, "add", "-A")).Success);
        Assert.True((await Run(s.Git, s.Work, "-c", "user.name=Test", "-c", "user.email=test@local",
            "commit", "-q", "-m", "ahead")).Success);
        Assert.Equal(1, await s.Engine.GetLocalAheadCountAsync());
    }
}
