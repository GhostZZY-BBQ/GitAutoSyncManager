using GasM.Core.App;
using GasM.Core.Data;
using GasM.Core.Git;
using GasM.Core.Models;
using GasM.Core.Sync;
using GasM.Core.Upload;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// UploadScheduler 测试（v3：仅固定间隔自动扫描）：ManualScheduler 虚拟时钟 + nowProvider 注入，确定性验证：
/// 间隔周期触发；禁用不触发；改间隔立即重算下次时间；重启从持久化设置恢复计划；
/// 上一次仍在运行时跳过本次触发（不重叠）；间隔锚点过期后从 now+间隔 重新起算；
/// 触发后下次时间 = 触发时刻 + 间隔（shadow 触发守护）。
/// 任务有耗时时 NextRun 仍等于实际触发时刻（触发时刻+间隔），不受完成时刻 last_run_at 影响。
/// 停止后 NextRun 返回 null（停止生命周期）。
/// 上传本身为真实 git 操作（临时仓库 + 本地裸远端），无 Mock。
/// v3 已删除"每天固定时间"模式，对应测试随功能一并移除。
/// </summary>
public sealed class UploadSchedulerTests : IDisposable
{
    private readonly string _root;
    private readonly List<IDisposable> _disposables = new();

    public UploadSchedulerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "GasM.UploadSched." + Guid.NewGuid().ToString("N"));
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

    private sealed record SchedTestContext(
        EngineHost Host,
        UploadService Service,
        ManualScheduler Manual,
        UploadScheduler Scheduler,
        long RepoId,
        string Work,
        string Remote,
        string RemoteHead0);

    /// <summary>建好「有远端、已推送种子、另有 1 个未推提交」的仓库上下文并写入调度设置（v3：仅间隔模式）。</summary>
    private async Task<SchedTestContext> CreateContextAsync(
        string name, string enabled = "true", int interval = 60)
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
        string remoteHead0 = await HeadAsync(remote);
        // 本地再提交一个未推送的提交，供自动扫描上传推送
        await File.WriteAllTextAsync(Path.Combine(work, "next.txt"), "next");
        Assert.True((await Run(git, work, "add", "-A")).Success);
        Assert.True((await Run(git, work, "-c", "user.name=Test", "-c", "user.email=test@local", "commit", "-q", "-m", "next")).Success);

        EngineHost host = EngineHost.OpenAsync(Path.Combine(_root, name + ".db")).GetAwaiter().GetResult();
        _disposables.Add(host);
        RepoSession s = await host.AddRepoAsync(new RepoInfo
        {
            Name = name, Path = work, AutoCommit = false, AutoPush = false, DebounceSeconds = 1, Enabled = true,
        });

        UploadService service = new(host);
        _disposables.Add(service);
        ManualScheduler manual = new();
        host.Settings.Set("upload.scheduled.enabled", enabled);
        host.Settings.Set("upload.scheduled.interval_minutes", interval.ToString());
        UploadScheduler scheduler = new(service, manual, host.Settings, nowProvider: () => manual.Now);
        return new SchedTestContext(host, service, manual, scheduler, s.Repo.Id, work, remote, remoteHead0);
    }

    /// <summary>ManualScheduler.Advance 同步触发回调；等待本次触发体完成后再断言。</summary>
    private static async Task AwaitTrigger(SchedTestContext ctx)
    {
        Task? t = ctx.Scheduler.RunningTrigger;
        if (t != null) await t;
    }

    [Test]
    public async Task Interval_FiresEveryInterval_RecordsLastRun()
    {
        SchedTestContext ctx = await CreateContextAsync("interval1", interval: 60);
        ctx.Scheduler.Start();
        Assert.Equal(ctx.Manual.Now.AddMinutes(60), ctx.Scheduler.NextRun, "无 last_run_at 时首次运行 = now + 间隔");

        ctx.Manual.Advance(TimeSpan.FromMinutes(59));
        Assert.Null(ctx.Scheduler.RunningTrigger);
        Assert.Equal(0, ctx.Host.History.Query(kind: HistoryKind.ScheduledUpload, limit: 50).Count);

        ctx.Manual.Advance(TimeSpan.FromMinutes(1)); // 满 60 分钟 → 第一次触发
        await AwaitTrigger(ctx);
        Assert.Equal(1, ctx.Host.History.Query(kind: HistoryKind.ScheduledUpload, limit: 50).Count);
        string lastRun1 = ctx.Host.Settings.Get("upload.scheduled.last_run_at") ?? "";
        Assert.NotEqual("", lastRun1);

        ctx.Manual.Advance(TimeSpan.FromMinutes(60)); // 第二次触发：已无待推提交 → 跳过但仍刷新记录
        await AwaitTrigger(ctx);
        string lastRun2 = ctx.Host.Settings.Get("upload.scheduled.last_run_at") ?? "";
        Assert.NotEqual(lastRun1, lastRun2, "第二次触发应刷新 last_run_at");
        Assert.Equal(1, ctx.Host.History.Query(kind: HistoryKind.ScheduledUpload, limit: 50).Count, "无待推提交不应再写上传历史");
        ctx.Scheduler.Stop();
    }

    [Test]
    public async Task Disabled_NeverFires()
    {
        SchedTestContext ctx = await CreateContextAsync("disabled", enabled: "false");
        ctx.Scheduler.Start();
        Assert.False(ctx.Scheduler.IsEnabled);
        Assert.Null(ctx.Scheduler.NextRun);
        ctx.Manual.Advance(TimeSpan.FromDays(10));
        Assert.Null(ctx.Scheduler.RunningTrigger);
        Assert.Equal(0, ctx.Host.History.Query(kind: HistoryKind.ScheduledUpload, limit: 50).Count);
        Assert.Equal(ctx.RemoteHead0, await HeadAsync(ctx.Remote), "禁用时远端不得被动过");
        ctx.Scheduler.Stop();
    }

    [Test]
    public async Task ApplySettings_RecomputesNextRunImmediately()
    {
        SchedTestContext ctx = await CreateContextAsync("change", interval: 60);
        ctx.Scheduler.Start();
        Assert.Equal(ctx.Manual.Now.AddMinutes(60), ctx.Scheduler.NextRun);

        ctx.Host.Settings.Set("upload.scheduled.interval_minutes", "30");
        ctx.Scheduler.ApplySettings();
        Assert.Equal(ctx.Manual.Now.AddMinutes(30), ctx.Scheduler.NextRun, "改间隔应立即重算下次时间");

        ctx.Manual.Advance(TimeSpan.FromMinutes(30)); // 30 分钟触发（旧计划 60 分钟本不会触发）
        await AwaitTrigger(ctx);
        Assert.Equal(1, ctx.Host.History.Query(kind: HistoryKind.ScheduledUpload, limit: 50).Count);
        ctx.Scheduler.Stop();
    }

    [Test]
    public async Task Restart_RestoresPlanFromPersistedSettings()
    {
        SchedTestContext ctx = await CreateContextAsync("restart", interval: 60);
        ctx.Scheduler.Start();
        Assert.Equal(ctx.Manual.Now.AddMinutes(60), ctx.Scheduler.NextRun);
        ctx.Scheduler.Stop();

        // 模拟重启：新调度器实例从同一份持久化设置恢复计划
        UploadScheduler scheduler2 = new(ctx.Service, ctx.Manual, ctx.Host.Settings, nowProvider: () => ctx.Manual.Now);
        scheduler2.Start();
        Assert.True(scheduler2.IsEnabled);
        Assert.Equal(ctx.Manual.Now.AddMinutes(60), scheduler2.NextRun, "重启后应从持久化设置恢复计划");

        ctx.Manual.Advance(TimeSpan.FromMinutes(60));
        Task? t = scheduler2.RunningTrigger;
        if (t != null) await t;
        Assert.Equal(1, ctx.Host.History.Query(kind: HistoryKind.ScheduledUpload, limit: 50).Count);
        scheduler2.Stop();
    }

    [Test]
    public async Task Overlap_PreviousRunStillActive_SkipsThisTrigger()
    {
        SchedTestContext ctx = await CreateContextAsync("overlap", interval: 60);
        Assert.True(ctx.Service.TryEnterGlobalGuard(), "测试前置：模拟上一次上传仍在运行");
        ctx.Scheduler.Start();

        ctx.Manual.Advance(TimeSpan.FromMinutes(60)); // 到点触发
        await AwaitTrigger(ctx);

        Assert.Equal(0, ctx.Host.History.Query(kind: HistoryKind.ScheduledUpload, limit: 50).Count, "忙时应跳过，不得上传");
        Assert.Equal(ctx.RemoteHead0, await HeadAsync(ctx.Remote), "忙跳过时远端不得被动过");
        string? result = ctx.Host.Settings.Get("upload.scheduled.last_result");
        Assert.NotNull(result);
        Assert.Contains("跳过", result!, "跳过原因应写入运行记录");
        ctx.Service.ExitGlobalGuard();
        ctx.Scheduler.Stop();
    }

    [Test]
    public async Task Interval_StaleAnchorAfterRestart_RestartsFromNowPlusInterval()
    {
        SchedTestContext ctx = await CreateContextAsync("interval2", interval: 60);
        // 模拟重启前最后一次运行在 5 小时前（已过期）
        ctx.Host.Settings.Set("upload.scheduled.last_run_at", ctx.Manual.Now.AddHours(-5).ToString("O"));
        ctx.Scheduler.Start();
        Assert.Equal(ctx.Manual.Now.AddMinutes(60), ctx.Scheduler.NextRun, "过期锚点应从 now+间隔 重新起算，不立即触发");

        ctx.Manual.Advance(TimeSpan.FromMinutes(60));
        await AwaitTrigger(ctx);
        Assert.Equal(1, ctx.Host.History.Query(kind: HistoryKind.ScheduledUpload, limit: 50).Count);
        ctx.Scheduler.Stop();
    }

    /// <summary>
    /// 不变量：触发后 NextRun = 触发时刻 + 间隔（而非完成时刻 + 间隔）。
    /// 背景：旧版仅以 last_run_at（完成时刻）为锚点，真实运行中上次耗时 &gt; 0 时锚点+间隔 必落在
    /// 本次触发之后约一个运行时长处，导致每周期多一次"shadow 触发"（2026-12-19 真实运行实证：
    /// 间隔 1 分钟时连续出现 13:40:53/13:40:54、13:41:54/13:41:55、13:42:55/13:42:56 成对触发且逐分钟漂移）。
    /// 修复后锚点取 max(上次运行时间, 本进程最近触发时间)。ManualScheduler 虚拟时钟在运行期间不前进，
    /// 无法复现真实耗时差，故本测试为不变量守护（触发后 NextRun 必须恰为触发时刻+间隔），
    /// shadow 消除的最终证据为修复后的真实运行观察。
    /// </summary>
    [Test]
    public async Task Interval_NextRunIsTriggerTimePlusInterval_NoShadowTrigger()
    {
        SchedTestContext ctx = await CreateContextAsync("interval3", interval: 60);
        ctx.Scheduler.Start();
        ctx.Manual.Advance(TimeSpan.FromMinutes(60)); // 虚拟时刻 T 首次触发
        await AwaitTrigger(ctx);
        DateTime triggerAt = ctx.Manual.Now;
        Assert.Equal(triggerAt.AddMinutes(60), ctx.Scheduler.NextRun,
            "触发后的下次触发的触发时刻 + 间隔（不得以完成时刻为锚点产生 shadow 触发）");
        ctx.Scheduler.Stop();
    }

    /// <summary>
    /// 不变量：任务执行耗时 &gt; 0 时，UI 显示的下次扫描时间（NextRun）必须等于定时器实际触发时刻
    /// （触发时刻 + 间隔），而不是 完成时刻(last_run_at) + 间隔。
    /// 背景（独立复查发现）：旧实现 NextRun 每次用 max(last_run_at, 触发时刻)+间隔 重算；触发体完成时
    /// last_run_at 被刷新为完成时刻，任务一旦有耗时 D，显示值就会比真实触发点晚一个 D（设置页与工作台
    /// 都会显示偏晚的"下次扫描"）。ManualScheduler 虚拟时钟在真实 git 任务执行期间不前进，无法自然产生
    /// 耗时差，故本测试把持久化的完成时刻显式置为「触发时刻 + 耗时」，确定性复现"有耗时任务完成后"的
    /// 持久化状态（等价于任务耗时 D 的真实完成结果），再验证 UI 显示与实际触发一致。
    /// </summary>
    [Test]
    public async Task Interval_TaskWithDuration_NextRunMatchesActualTriggerTime()
    {
        SchedTestContext ctx = await CreateContextAsync("duration", interval: 60);
        ctx.Scheduler.Start();
        ctx.Manual.Advance(TimeSpan.FromMinutes(60)); // 首次触发于虚拟时刻 T
        await AwaitTrigger(ctx);                       // 触发体完成；虚拟时钟在任务期间不前进
        DateTime triggerAt = ctx.Manual.Now;           // T

        // 模拟任务执行耗时 D：真实场景中触发体完成后 last_run_at 被写为「完成时刻」= 触发时刻 + D。
        TimeSpan duration = TimeSpan.FromMinutes(5);
        ctx.Host.Settings.Set("upload.scheduled.last_run_at", triggerAt.Add(duration).ToString("O"));

        // 核心断言：UI 显示 = 定时器实际触发时刻（触发时刻+间隔），绝不能是 完成时刻+间隔。
        DateTime? displayed = ctx.Scheduler.NextRun;
        Assert.Equal(triggerAt.AddMinutes(60), displayed,
            "任务有耗时时，NextRun 必须仍等于 触发时刻+间隔（实际定时器触发点），而非 完成时刻+间隔");

        // 实际触发验证：把时钟推进到 UI 显示的时刻，定时器必须在此刻真实触发（产生新的触发体）。
        Task? before = ctx.Scheduler.RunningTrigger;
        ctx.Manual.Advance(TimeSpan.FromMinutes(60)); // 推进到 触发时刻+间隔
        Assert.False(ReferenceEquals(before, ctx.Scheduler.RunningTrigger),
            "定时器应在 UI 显示的时刻（触发时刻+间隔）实际触发");
        await AwaitTrigger(ctx);
        ctx.Scheduler.Stop();
    }

    /// <summary>
    /// 停止生命周期：启动后 NextRun 有值（进程内已排定的触发时刻）；调用 Stop() 后 NextRun 必须返回
    /// null——停止后不再有任何触发，不得再向界面显示"下次扫描"时间。
    /// </summary>
    [Test]
    public async Task Stop_ClearsNextRun_ReturnsNull()
    {
        SchedTestContext ctx = await CreateContextAsync("stop", interval: 60);
        ctx.Scheduler.Start();
        Assert.NotNull(ctx.Scheduler.NextRun, "启动后 NextRun 应有值（进程内已排定的触发时刻）");

        ctx.Scheduler.Stop();
        Assert.Null(ctx.Scheduler.NextRun, "Stop 后 NextRun 必须返回 null（停止后不再有下次触发）");
    }
}
