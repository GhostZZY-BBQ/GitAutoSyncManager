using GasM.Core.App;
using GasM.Core.Data;
using GasM.Core.Git;
using GasM.Core.Models;
using GasM.Core.Upload;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// UploadService 集成测试（v3 统一上传流程）：真实临时仓库 + 真实本地裸远端 + 真实 git.exe + 真实数据库，无 Mock。
/// 覆盖 §9 要求：新增/修改/删除单提交推送；无变化跳过且不写历史不记日志（防刷屏）；多仓库隔离；
/// 禁用仓库不处理；推送失败保留提交且重试不重复创建提交；密钥阻断 fail-closed 且节流；
/// 用户暂存区让路但仍推送已有提交；上传后工作区干净（索引同步，无幻象暂存）；
/// 手动/自动触发提交消息前缀区分；已有待推提交移动远端引用并写历史/设置；
/// 远程领先阻止 Conflict 且保留本地提交；同仓库/全局并发互斥；upload.last.* 落库。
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

    private async Task<string> StatusPorcelainAsync(string cwd)
        => (await Run(new GitCli(), cwd, "status", "--porcelain")).StdOut;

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

    /// <summary>§9-a/b/h：新增+修改+删除三类变化由一次自动提交入库并推送；提交后工作区干净（索引同步，无幻象暂存）。</summary>
    [Test]
    public async Task UploadRepo_AutoCommitsAddModifyDelete_PushesSingleCommit_WorktreeClean()
    {
        (string work, string remote) = await CreateRepoWithRemoteAsync("amend");
        await CommitAsync(work, "todelete.txt", "d", "add todelete"); // 供删除场景
        string head0 = await HeadAsync(work);

        await File.WriteAllTextAsync(Path.Combine(work, "new.txt"), "new");           // 新增
        await File.WriteAllTextAsync(Path.Combine(work, "seed.txt"), "modified");      // 修改
        File.Delete(Path.Combine(work, "todelete.txt"));                               // 删除

        EngineHost host = NewHost("amend");
        RepoSession s = await host.AddRepoAsync(new RepoInfo { Name = "amend", Path = work, Enabled = true });

        using var service = new UploadService(host);
        UploadRepoOutcome outcome = await service.UploadRepoAsync(s.Repo.Id, UploadTrigger.Manual);

        Assert.Equal(UploadRepoKind.Success, outcome.Kind, "有变化应自动提交并推送成功");
        string head1 = await HeadAsync(work);
        Assert.NotEqual(head0, head1);
        Assert.Equal(head1, await HeadAsync(remote), "远端 main 应移动到本地 HEAD");

        // 一次提交包含三类变化
        var show = await Run(new GitCli(), work, "-c", "core.quotepath=false",
            "show", "--name-only", "--format=", head1);
        Assert.Contains("new.txt", show.StdOut, "新增文件应入库");
        Assert.Contains("seed.txt", show.StdOut, "修改文件应入库");
        Assert.Contains("todelete.txt", show.StdOut, "删除文件应入库");

        // 提交历史：消息非空且带手动前缀；一键上传写 ManualUpload 历史
        var commits = host.History.Query(repoId: s.Repo.Id, kind: HistoryKind.Commit, limit: 10);
        Assert.Equal(1, commits.Count, "应恰好产生一条自动提交历史");
        Assert.False(string.IsNullOrWhiteSpace(commits[0].Message), "提交消息必须非空");
        Assert.Contains("手动同步", commits[0].Message);
        Assert.Equal(1, host.History.Query(repoId: s.Repo.Id, kind: HistoryKind.ManualUpload, limit: 10).Count);

        // 上传后工作区干净：隔离提交后主索引已同步，不得有幻象"已暂存"或残留未提交内容
        string porcelain = await StatusPorcelainAsync(work);
        Assert.Equal("", porcelain.Trim(), "上传后工作区应干净（索引已同步）");

        Assert.NotNull(host.GetRepo(s.Repo.Id)!.LastSyncAt, "上传成功后应更新 last_sync_at");
    }

    /// <summary>§9-b/i：无变化且无待推提交 → "无需上传"；两次调用历史数不变；全程不记日志（防刷屏）。</summary>
    [Test]
    public async Task UploadRepo_NoChanges_SkipsWithoutCommit_NoHistory_NoLog()
    {
        (string work, string remote) = await CreateRepoWithRemoteAsync("clean");
        string remoteHead = await HeadAsync(remote);
        string workHead = await HeadAsync(work);

        string logDir = Path.Combine(_root, "logs-clean");
        using var logger = new JsonLineLogger(logDir);
        EngineHost host = NewHost("clean");
        RepoSession s = await host.AddRepoAsync(new RepoInfo { Name = "clean", Path = work, Enabled = true });

        using var service = new UploadService(host, logger: logger);
        UploadRepoOutcome first = await service.UploadRepoAsync(s.Repo.Id, UploadTrigger.Manual);
        UploadRepoOutcome second = await service.UploadRepoAsync(s.Repo.Id, UploadTrigger.Manual);

        Assert.Equal(UploadRepoKind.SkippedNoCommits, first.Kind, "无变化无待推提交应跳过");
        Assert.Equal(UploadRepoKind.SkippedNoCommits, second.Kind);
        Assert.Contains("无需上传", first.Message);
        Assert.Equal(workHead, await HeadAsync(work), "跳过不得产生提交");
        Assert.Equal(remoteHead, await HeadAsync(remote), "远端不得被动过");
        Assert.Equal(0, host.History.Query(repoId: s.Repo.Id, limit: 100).Count, "无变化跳过不得写历史");
        Assert.False(File.Exists(logger.CurrentFilePath), "无变化扫描不得产生任何日志行（防定时刷屏）");
    }

    /// <summary>§9-j：自动扫描触发（Scheduled）产生的提交消息带"自动同步"前缀，写 ScheduledUpload 历史。</summary>
    [Test]
    public async Task UploadRepo_ScheduledTrigger_CommitMessageAutoPrefix_UsesScheduledHistoryKind()
    {
        (string work, string remote) = await CreateRepoWithRemoteAsync("sched2");
        await File.WriteAllTextAsync(Path.Combine(work, "auto.txt"), "auto change");

        EngineHost host = NewHost("sched2");
        RepoSession s = await host.AddRepoAsync(new RepoInfo { Name = "sched2", Path = work, Enabled = true });

        using var service = new UploadService(host);
        UploadRepoOutcome outcome = await service.UploadRepoAsync(s.Repo.Id, UploadTrigger.Scheduled);

        Assert.Equal(UploadRepoKind.Success, outcome.Kind);
        var commits = host.History.Query(repoId: s.Repo.Id, kind: HistoryKind.Commit, limit: 10);
        Assert.Equal(1, commits.Count);
        Assert.Contains("自动同步", commits[0].Message, "自动扫描触发的提交必须与手动一键上传区分");
        Assert.Equal(1, host.History.Query(repoId: s.Repo.Id, kind: HistoryKind.ScheduledUpload, limit: 10).Count);
        Assert.Equal("scheduled", host.Settings.Get("upload.last.trigger"));
    }

    /// <summary>§9-e：推送失败保留本地提交；重试不得重复创建相同内容提交；远端恢复后重试成功。</summary>
    [Test]
    public async Task UploadRepo_PushFailure_KeepsCommit_RetryDoesNotDuplicateCommit()
    {
        (string work, string remote) = await CreateRepoWithRemoteAsync("retry");

        EngineHost host = NewHost("retry");
        RepoSession s = await host.AddRepoAsync(new RepoInfo { Name = "retry", Path = work, Enabled = true });
        // 第一次上传前把 origin 指向不存在的路径（模拟网络/远端故障）
        Assert.True((await Run(new GitCli(), work, "remote", "set-url", "origin",
            Path.Combine(_root, "does-not-exist.git"))).Success);

        await File.WriteAllTextAsync(Path.Combine(work, "retry.txt"), "retry me");
        using var service = new UploadService(host);

        // 第 1 次：自动提交成功，推送失败 → Network，本地提交保留
        UploadRepoOutcome o1 = await service.UploadRepoAsync(s.Repo.Id, UploadTrigger.Manual);
        Assert.Equal(UploadRepoKind.Network, o1.Kind);
        string headAfterFail = await HeadAsync(work);
        Assert.NotEqual("", headAfterFail);
        Assert.Equal(1, host.History.Query(repoId: s.Repo.Id, kind: HistoryKind.Commit, limit: 10).Count,
            "第 1 次应已产生本地提交");
        Assert.Equal("", (await StatusPorcelainAsync(work)).Trim(), "提交后工作区应干净");

        // 第 2 次：无新变化，仅重试推送 → 仍失败，但不得重复创建提交
        UploadRepoOutcome o2 = await service.UploadRepoAsync(s.Repo.Id, UploadTrigger.Manual);
        Assert.Equal(UploadRepoKind.Network, o2.Kind);
        Assert.Equal(headAfterFail, await HeadAsync(work), "重试不得产生新提交");
        Assert.Equal(1, host.History.Query(repoId: s.Repo.Id, kind: HistoryKind.Commit, limit: 10).Count,
            "重试不得重复创建相同内容提交");

        // 第 3 次：远端恢复 → 仅重试推送即成功，提交历史仍为 1
        Assert.True((await Run(new GitCli(), work, "remote", "set-url", "origin", remote)).Success);
        UploadRepoOutcome o3 = await service.UploadRepoAsync(s.Repo.Id, UploadTrigger.Manual);
        Assert.Equal(UploadRepoKind.Success, o3.Kind);
        Assert.Equal(headAfterFail, await HeadAsync(remote), "恢复后远端应与本地一致");
        Assert.Equal(1, host.History.Query(repoId: s.Repo.Id, kind: HistoryKind.Commit, limit: 10).Count,
            "整个重试链路只应有一条提交历史");
    }

    /// <summary>§9-f：候选文件含疑似密钥 → SecretBlocked fail-closed（不提交不推送）；同类事件 1 小时节流，重复调用不重复写历史。</summary>
    [Test]
    public async Task UploadRepo_SecretBlocked_FailClosed_Throttled()
    {
        (string work, string remote) = await CreateRepoWithRemoteAsync("secret");
        string remoteHead = await HeadAsync(remote);
        string workHead = await HeadAsync(work);

        string secret = "ghp_" + new string('a', 36);
        await File.WriteAllTextAsync(Path.Combine(work, "leak.txt"), "token = " + secret + "\n");

        EngineHost host = NewHost("secret");
        RepoSession s = await host.AddRepoAsync(new RepoInfo { Name = "secret", Path = work, Enabled = true });

        using var service = new UploadService(host);
        UploadRepoOutcome o1 = await service.UploadRepoAsync(s.Repo.Id, UploadTrigger.Manual);
        UploadRepoOutcome o2 = await service.UploadRepoAsync(s.Repo.Id, UploadTrigger.Manual); // 节流窗口内重复

        Assert.Equal(UploadRepoKind.SecretBlocked, o1.Kind, "检测到密钥必须阻断");
        Assert.Equal(UploadRepoKind.SecretBlocked, o2.Kind);
        Assert.Equal(workHead, await HeadAsync(work), "含密钥的文件绝不入库");
        Assert.Equal(remoteHead, await HeadAsync(remote), "远端不得被动过");
        string porcelain = await StatusPorcelainAsync(work);
        Assert.Contains("leak.txt", porcelain, "被阻断的文件必须留在工作区由用户处理");
        Assert.Equal(1, host.History.Query(repoId: s.Repo.Id, kind: HistoryKind.SecurityBlock, limit: 10).Count,
            "同仓库同类阻断事件应节流：窗口内只记录一次");
    }

    /// <summary>§9-g：用户暂存区非空 → 自动提交让路（不触碰索引），但已有待推提交仍允许推送。</summary>
    [Test]
    public async Task UploadRepo_UserStagedArea_YieldsToAutoCommit_StillPushesExistingCommits()
    {
        (string work, string remote) = await CreateRepoWithRemoteAsync("staged");
        await CommitAsync(work, "existing.txt", "existing", "unpushed commit"); // 已有待推提交
        string headBefore = await HeadAsync(work);

        // 用户暂存区放入自己的工作（不提交）
        await File.WriteAllTextAsync(Path.Combine(work, "staged.txt"), "user work");
        Assert.True((await Run(new GitCli(), work, "add", "staged.txt")).Success);

        EngineHost host = NewHost("staged");
        RepoSession s = await host.AddRepoAsync(new RepoInfo { Name = "staged", Path = work, Enabled = true });

        using var service = new UploadService(host);
        UploadRepoOutcome outcome = await service.UploadRepoAsync(s.Repo.Id, UploadTrigger.Manual);

        Assert.Equal(UploadRepoKind.Success, outcome.Kind, "已有待推提交应被推送");
        Assert.Equal(headBefore, await HeadAsync(work), "自动提交必须让路：不得产生新提交");
        Assert.Equal(headBefore, await HeadAsync(remote), "远端应收到已有提交");
        string porcelain = await StatusPorcelainAsync(work);
        Assert.Contains("staged.txt", porcelain, "用户暂存的文件必须仍在暂存区（未被破坏）");
        Assert.Equal(0, host.History.Query(repoId: s.Repo.Id, kind: HistoryKind.Commit, limit: 10).Count,
            "让路时不得写提交历史");
    }

    /// <summary>§9-d：UploadAll 只处理启用仓库；禁用仓库的文件变化不得被自动提交/上传。</summary>
    [Test]
    public async Task UploadAll_DisabledRepoNotProcessed()
    {
        (string workA, string remoteA) = await CreateRepoWithRemoteAsync("disA");
        await File.WriteAllTextAsync(Path.Combine(workA, "a.txt"), "a");

        (string workB, string remoteB) = await CreateRepoWithRemoteAsync("disB");
        await File.WriteAllTextAsync(Path.Combine(workB, "b.txt"), "b");
        string remoteHeadB = await HeadAsync(remoteB);
        string workHeadB = await HeadAsync(workB);

        EngineHost host = NewHost("dis");
        await host.AddRepoAsync(new RepoInfo { Name = "A", Path = workA, Enabled = true });
        await host.AddRepoAsync(new RepoInfo { Name = "B", Path = workB, Enabled = false }); // 用户已停用

        using var service = new UploadService(host);
        UploadSummary summary = await service.UploadAllAsync(UploadTrigger.Manual);

        Assert.Equal(1, summary.Total, "禁用仓库不应进入上传范围");
        Assert.Equal(1, summary.Success);
        Assert.Equal(await HeadAsync(workA), await HeadAsync(remoteA), "启用仓库应正常上传");
        Assert.Equal(workHeadB, await HeadAsync(workB), "禁用仓库不得被自动提交");
        Assert.Equal(remoteHeadB, await HeadAsync(remoteB), "禁用仓库远端不得被动过");
        Assert.Contains("b.txt", await StatusPorcelainAsync(workB), "禁用仓库的本地变化应原样保留");
    }

    /// <summary>§9-c：多仓库隔离——一个仓库远端不可达失败，不中断其他仓库（成功计数正确，失败仓库本地提交保留）。</summary>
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
        RepoSession sA = await host.AddRepoAsync(new RepoInfo { Name = "A", Path = workA, Enabled = true });
        RepoSession sB = await host.AddRepoAsync(new RepoInfo { Name = "B", Path = workB, Enabled = true });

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
    public async Task UploadRepo_PushesExistingCommits_MovesRemoteRef_WritesHistoryAndLastInfo()
    {
        (string work, string remote) = await CreateRepoWithRemoteAsync("push");
        string remoteHead0 = await HeadAsync(remote);
        string newHead = await CommitAsync(work, "next.txt", "next", "next commit");

        EngineHost host = NewHost("push");
        RepoSession session = await host.AddRepoAsync(new RepoInfo { Name = "push", Path = work, Enabled = true });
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
        RepoSession s = await host.AddRepoAsync(new RepoInfo { Name = "conflict", Path = work, Enabled = true });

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
        RepoSession s = await host.AddRepoAsync(new RepoInfo { Name = "busy", Path = work, Enabled = true });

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