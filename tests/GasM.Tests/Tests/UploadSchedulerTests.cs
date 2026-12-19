using GasM.Core.App;
using GasM.Core.Data;
using GasM.Core.Git;
using GasM.Core.Models;
using GasM.Core.Sync;
using GasM.Core.Upload;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// UploadScheduler 测试：ManualScheduler 虚拟时钟 + nowProvider 注入，确定性验证：
/// 每天固定时间到点触发；错过时间顺延次日不补执行；固定间隔周期触发；
/// 禁用不触发；改计划立即重算下次时间；重启从持久化设置恢复计划；
/// 上一次仍在运行时跳过本次触发（不重叠）；间隔锚点过期后从 now+间隔 重新起算。
/// 上传本身为真实 git 操作（临时仓库 + 本地裸远端），无 Mock。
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

    /// <summary>建好「有远端、已推送种子、另有 1 个未推提交」的仓库上下文并写入调度设置。</summary>
    private async Task<SchedTestContext> CreateContextAsync(
        string name, string? time = null, string mode = "daily", string enabled = "true", int interval = 60)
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
        // 本地再提交一个未推送的提交，供定时上传推送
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
        host.Settings.Set("upload.scheduled.mode", mode);
        if (time != null) host.Settings.Set("upload.scheduled.time", time);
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
    public async Task Daily_FiresAtConfiguredTime_UploadsThenReschedulesNextDay()
    {
        SchedTestContext ctx = await CreateContextAsync("daily1", time: "01:00");
        ctx.Scheduler.Start();
        Assert.Equal(new DateTime(2020, 1, 1, 1, 0, 0, DateTimeKind.Utc), ctx.Scheduler.NextRun, "首次下次运行应为今天 01:00");

        ctx.Manual.Advance(TimeSpan.FromHours(1));
        await AwaitTrigger(ctx);
        Assert.Equal(await HeadAsync(ctx.Remote), await HeadAsync(ctx.Work), "触发后远端应与本地一致");
        Assert.Equal(1, ctx.Host.History.Query(kind: HistoryKind.ScheduledUpload, limit: 50).Count);
        Assert.NotNull(ctx.Host.Settings.Get("upload.scheduled.last_run_at"));
        Assert.Equal(new DateTime(2020, 1, 2, 1, 0, 0, DateTimeKind.Utc), ctx.Scheduler.NextRun, "触发后应自动排到次日");
        ctx.Scheduler.Stop();
    }

    [Test]
    public async Task Daily_MissedTime_DefersToNextDay_NoBacklogCatchUp()
    {
        SchedTestContext ctx = await CreateContextAsync("daily2", time: "01:00");
        ctx.Manual.Advance(TimeSpan.FromMinutes(90)); // 虚拟时钟到 01:30，已过今天 01:00
        ctx.Scheduler.Start();
        Assert.Equal(new DateTime(2020, 1, 2, 1, 0, 0, DateTimeKind.Utc), ctx.Scheduler.NextRun, "错过的时间应顺延到次日，不补执行");

        ctx.Manual.Advance(TimeSpan.FromHours(1)); // 02:30，未到次日 01:00
        Assert.Null(ctx.Scheduler.RunningTrigger, "未到次日时间不得触发");
        Assert.Equal(0, ctx.Host.History.Query(kind: HistoryKind.ScheduledUpload, limit: 50).Count);

        ctx.Manual.Advance(TimeSpan.FromHours(23)); // 次日 01:30，已过 01:00
        await AwaitTrigger(ctx);
        Assert.Equal(1, ctx.Host.History.Query(kind: HistoryKind.ScheduledUpload, limit: 50).Count);
        ctx.Scheduler.Stop();
    }

    [Test]
    public async Task Interval_FiresEveryInterval_RecordsLastRun()
    {
        SchedTestContext ctx = await CreateContextAsync("interval1", mode: "interval", interval: 60);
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
        SchedTestContext ctx = await CreateContextAsync("disabled", enabled: "false", time: "01:00");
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
        SchedTestContext ctx = await CreateContextAsync("change", time: "02:00");
        ctx.Scheduler.Start();
        Assert.Equal(new DateTime(2020, 1, 1, 2, 0, 0, DateTimeKind.Utc), ctx.Scheduler.NextRun);

        ctx.Host.Settings.Set("upload.scheduled.time", "01:00");
        ctx.Scheduler.ApplySettings();
        Assert.Equal(new DateTime(2020, 1, 1, 1, 0, 0, DateTimeKind.Utc), ctx.Scheduler.NextRun, "改计划应立即重算下次时间");

        ctx.Manual.Advance(TimeSpan.FromMinutes(60)); // 01:00 触发（旧计划 02:00 本不会触发）
        await AwaitTrigger(ctx);
        Assert.Equal(1, ctx.Host.History.Query(kind: HistoryKind.ScheduledUpload, limit: 50).Count);
        ctx.Scheduler.Stop();
    }

    [Test]
    public async Task Restart_RestoresPlanFromPersistedSettings()
    {
        SchedTestContext ctx = await CreateContextAsync("restart", time: "01:00");
        ctx.Scheduler.Start();
        Assert.Equal(new DateTime(2020, 1, 1, 1, 0, 0, DateTimeKind.Utc), ctx.Scheduler.NextRun);
        ctx.Scheduler.Stop();

        // 模拟重启：新调度器实例从同一份持久化设置恢复计划
        UploadScheduler scheduler2 = new(ctx.Service, ctx.Manual, ctx.Host.Settings, nowProvider: () => ctx.Manual.Now);
        scheduler2.Start();
        Assert.True(scheduler2.IsEnabled);
        Assert.Equal(new DateTime(2020, 1, 1, 1, 0, 0, DateTimeKind.Utc), scheduler2.NextRun, "重启后应从持久化设置恢复计划");

        ctx.Manual.Advance(TimeSpan.FromHours(1));
        Task? t = scheduler2.RunningTrigger;
        if (t != null) await t;
        Assert.Equal(1, ctx.Host.History.Query(kind: HistoryKind.ScheduledUpload, limit: 50).Count);
        scheduler2.Stop();
    }

    [Test]
    public async Task Overlap_PreviousRunStillActive_SkipsThisTrigger()
    {
        SchedTestContext ctx = await CreateContextAsync("overlap", time: "00:30");
        Assert.True(ctx.Service.TryEnterGlobalGuard(), "测试前置：模拟上一次上传仍在运行");
        ctx.Scheduler.Start();

        ctx.Manual.Advance(TimeSpan.FromMinutes(30)); // 00:30 到点触发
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
        SchedTestContext ctx = await CreateContextAsync("interval2", mode: "interval", interval: 60);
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
        SchedTestContext ctx = await CreateContextAsync("interval3", mode: "interval", interval: 60);
        ctx.Scheduler.Start();
        ctx.Manual.Advance(TimeSpan.FromMinutes(60)); // 虚拟时刻 T 首次触发
        await AwaitTrigger(ctx);
        DateTime triggerAt = ctx.Manual.Now;
        Assert.Equal(triggerAt.AddMinutes(60), ctx.Scheduler.NextRun,
            "触发后的下次触发的触发时刻 + 间隔（不得以完成时刻为锚点产生 shadow 触发）");
        ctx.Scheduler.Stop();
    }
}
