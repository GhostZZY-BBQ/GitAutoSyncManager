using System.Text;
using System.Diagnostics;
using System.Reflection;
using GasM.Core.Data;
using GasM.Core.Update;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// UpdateManager 编排测试：以注入的 API/下载处理器驱动「检查→下载→校验→安装」全链路，
/// 覆盖资源元数据透传、SHA256 不符即拒装、无声明即按大小+ZIP 结构放行、中断归类网络错误，
/// 以及自动检查调度（禁用/从未检查/刚检查过/手动检查不重置）。每个测试自建独立沙盒，互不共享状态。
/// </summary>
public sealed class UpdateManagerTests
{
    private static byte[] BuildZip()
    {
        using var ms = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true))
        {
            var entry = zip.CreateEntry("GasM.App.exe");
            using var w = new StreamWriter(entry.Open(), Encoding.UTF8);
            w.Write("NEW-APP");
        }
        return ms.ToArray();
    }

    [Test]
    public async Task CheckAsync_ParsesRelease_AndAssetMetadata()
    {
        using Sandbox box = new();
        byte[] zip = BuildZip();
        string sha = Convert.ToHexString(zip).ToLowerInvariant();
        var handler = new RoutingHandler(zip, sha);
        using UpdateManager manager = NewManager(box, handler);

        UpdateCheckResult check = await manager.CheckAsync(isAuto: false);

        Assert.Equal(UpdateCheckOutcome.Success, check.Outcome, check.ErrorDetail);
        Assert.NotNull(check.Release);
        UpdateReleaseInfo release = check.Release!;
        Assert.Equal("v2.0.0", release.TagName);
        Assert.Equal(2, release.Version.Major);
        Assert.Equal("http://local.test/dl/gasm.zip", release.DownloadAssetUrl);
        Assert.Equal("gasM-2.0.0.zip", release.DownloadAssetName);
        Assert.Equal((long)zip.Length, release.DownloadAssetSizeBytes);
        // 检查走注入的 apiBase，而非真实 GitHub
        Assert.Contains("http://local.test/repos/o/r/releases/latest", handler.LastReleaseUri ?? "");
        Assert.True(check.IsSuccess);
        Assert.True(check.IsUpdateAvailable(new UpdateVersion(1, 0, 0, null)));
        Assert.False(check.IsUpdateAvailable(new UpdateVersion(2, 0, 0, null)));
    }

    [Test]
    public async Task DownloadAndVerify_ThenInstall_CompletesFullChain()
    {
        using Sandbox box = new();
        byte[] zip = BuildZip();
        string sha = Convert.ToHexString(zip).ToLowerInvariant();
        var handler = new RoutingHandler(zip, sha);
        int shutdownCalls = 0;
        var launched = new List<ProcessStartInfo>();
        using UpdateManager manager = NewManager(box, handler,
            requestShutdown: () => shutdownCalls++,
            launcher: psi => launched.Add(psi));

        UpdateCheckResult check = await manager.CheckAsync(isAuto: false);
        Assert.True(check.IsSuccess, check.ErrorDetail);
        UpdateReleaseInfo release = check.Release!;

        UpdateDownloadResult download = await manager.DownloadAndVerifyAsync(release);
        Assert.Equal(UpdateDownloadOutcome.Success, download.Outcome, download.ErrorDetail);
        Assert.NotNull(download.FilePath);
        Assert.Equal(Path.Combine(box.UpdatesDir, "downloads", "v2.0.0", "gasM-2.0.0.zip"), download.FilePath);
        Assert.Equal((long)zip.Length, download.BytesReceived);

        UpdateInstallResult install = await manager.InstallAsync(release, download);
        Assert.Equal(UpdateInstallOutcome.RestartScheduled, install.Outcome, install.Message);
        Assert.Equal(1, shutdownCalls);
        Assert.Equal(1, launched.Count);
        // 安装只准备 staging/备份/脚本，不直接改写应用目录（交换由辅助进程在应用退出后完成）
        Assert.Equal("OLD-APP", File.ReadAllText(Path.Combine(box.AppDir, "GasM.App.exe")));
        Assert.True(File.Exists(Path.Combine(install.BackupPath!, "GasM.App.exe")));
        Assert.Equal("OLD-APP", File.ReadAllText(Path.Combine(install.BackupPath!, "GasM.App.exe")));
    }

    [Test]
    public async Task DownloadAndVerify_WrongDeclaredSha_FailsAndRemovesFile()
    {
        using Sandbox box = new();
        byte[] zip = BuildZip();
        string wrongSha = new string('0', 64);
        var handler = new RoutingHandler(zip, wrongSha);
        using UpdateManager manager = NewManager(box, handler);

        UpdateCheckResult check = await manager.CheckAsync(isAuto: false);
        UpdateDownloadResult download = await manager.DownloadAndVerifyAsync(check.Release!);

        Assert.Equal(UpdateDownloadOutcome.VerificationFailed, download.Outcome);
        Assert.Contains("SHA256 校验失败", download.ErrorDetail ?? "");
        Assert.Null(download.FilePath);
        // 校验失败的文件必须删除，不得残留待安装
        string dir = Path.Combine(box.UpdatesDir, "downloads", "v2.0.0");
        Assert.Empty(Directory.Exists(dir) ? Directory.GetFiles(dir) : Array.Empty<string>());
    }

    [Test]
    public async Task DownloadAndVerify_NoShaDeclared_PassesSizeAndZipStructure()
    {
        using Sandbox box = new();
        byte[] zip = BuildZip();
        var handler = new RoutingHandler(zip, sha: null);
        using UpdateManager manager = NewManager(box, handler);

        UpdateCheckResult check = await manager.CheckAsync(isAuto: false);
        UpdateDownloadResult download = await manager.DownloadAndVerifyAsync(check.Release!);

        Assert.Equal(UpdateDownloadOutcome.Success, download.Outcome, download.ErrorDetail);
        Assert.NotNull(download.FilePath);
    }

    [Test]
    public async Task DownloadAndVerify_StreamInterrupted_ClassifiedNetworkError()
    {
        using Sandbox box = new();
        byte[] zip = BuildZip();
        string sha = Convert.ToHexString(zip).ToLowerInvariant();
        var handler = new RoutingHandler(zip, sha, interruptDownload: true);
        using UpdateManager manager = NewManager(box, handler);

        UpdateCheckResult check = await manager.CheckAsync(isAuto: false);
        UpdateDownloadResult download = await manager.DownloadAndVerifyAsync(check.Release!);

        Assert.Equal(UpdateDownloadOutcome.NetworkError, download.Outcome);
        Assert.Null(download.FilePath);
    }

    [Test]
    public async Task RunAutoCheckIfDue_Disabled_ReturnsNull_AndMakesNoRequest()
    {
        using Sandbox box = new();
        UpdateSettings.Save(box.Settings, enabled: false, intervalHours: 24);
        var handler = new RoutingHandler(null, null);
        using UpdateManager manager = NewManager(box, handler);

        UpdateCheckResult? result = await manager.RunAutoCheckIfDueAsync();

        Assert.Null(result);
        Assert.Equal(0, handler.TotalRequests);
    }

    [Test]
    public async Task RunAutoCheckIfDue_NeverChecked_ChecksAndRecordsTimestamp()
    {
        using Sandbox box = new();
        byte[] zip = BuildZip();
        var handler = new RoutingHandler(zip, null);
        using UpdateManager manager = NewManager(box, handler);

        UpdateCheckResult? result = await manager.RunAutoCheckIfDueAsync();

        Assert.NotNull(result);
        Assert.Equal(UpdateCheckOutcome.Success, result!.Outcome);
        Assert.Equal(1, handler.TotalRequests);
        UpdateSettings s = manager.ReadSettings();
        Assert.NotNull(s.LastCheckUtc);
        Assert.Equal(DateTimeKind.Utc, s.LastCheckUtc!.Value.Kind);
    }

    [Test]
    public async Task RunAutoCheckIfDue_RecentLastCheck_SkipsRequest()
    {
        using Sandbox box = new();
        UpdateSettings.SaveLastCheckUtc(box.Settings, DateTime.UtcNow); // 刚刚检查过
        var handler = new RoutingHandler(null, null);
        using UpdateManager manager = NewManager(box, handler);

        UpdateCheckResult? result = await manager.RunAutoCheckIfDueAsync();

        Assert.Null(result, "间隔未到不得重复请求更新源");
        Assert.Equal(0, handler.TotalRequests);
    }

    [Test]
    public async Task ManualCheck_DoesNotResetAutoSchedule()
    {
        using Sandbox box = new();
        byte[] zip = BuildZip();
        var handler = new RoutingHandler(zip, null);
        using UpdateManager manager = NewManager(box, handler);

        DateTime before = DateTime.UtcNow.AddMinutes(-1);
        await manager.CheckAsync(isAuto: false); // 手动检查
        UpdateSettings afterManual = manager.ReadSettings();
        Assert.Null(afterManual.LastCheckUtc, "手动检查不得记录自动调度时间");

        UpdateSettings.SaveLastCheckUtc(box.Settings, before);
        await manager.CheckAsync(isAuto: false); // 再次手动
        UpdateSettings s = manager.ReadSettings();
        Assert.NotNull(s.LastCheckUtc);
        Assert.Equal(before.ToUniversalTime(), s.LastCheckUtc!.Value, "手动检查不得重置自动调度记录");
    }

    [Test]
    public async Task ReleaseWithoutAssets_DownloadReportsFailed()
    {
        using Sandbox box = new();
        string releaseJson =
            "{\"tag_name\":\"v3.0.0\",\"name\":\"v3.0.0\",\"body\":\"no assets\"," +
            "\"published_at\":\"2026-01-01T00:00:00Z\",\"prerelease\":false," +
            "\"html_url\":\"https://github.com/o/r/releases/tag/v3.0.0\",\"assets\":[]}";
        var handler = new RoutingHandler(null, null, releaseJson: releaseJson);
        using UpdateManager manager = NewManager(box, handler);

        UpdateCheckResult check = await manager.CheckAsync(isAuto: false);
        Assert.True(check.IsSuccess, check.ErrorDetail);
        UpdateDownloadResult download = await manager.DownloadAndVerifyAsync(check.Release!);

        Assert.Equal(UpdateDownloadOutcome.NetworkError, download.Outcome);
        Assert.Contains("不含任何可下载资源", download.ErrorDetail ?? "");
    }

    // ---------- 失败退避 + 并发保护 ----------

    [Test]
    public async Task AutoFailure_SetsBackoff_AndSuppressesImmediateRetry()
    {
        using Sandbox box = new();
        var handler = new StatusHandler(System.Net.HttpStatusCode.Forbidden); // 403 无速率信号 → HttpOther
        using UpdateManager manager = NewManager(box, handler);

        UpdateCheckResult? first = await manager.RunAutoCheckIfDueAsync();
        Assert.NotNull(first);
        Assert.Equal(UpdateCheckOutcome.HttpError, first!.Outcome);
        Assert.Equal(1, handler.TotalRequests);

        UpdateSettings afterFail = manager.ReadSettings();
        Assert.NotNull(afterFail.BackoffUntilUtc, "自动失败后必须写入退避窗口");
        Assert.Equal(1, afterFail.ConsecutiveFailures);
        Assert.True(afterFail.BackoffUntilUtc!.Value > DateTime.UtcNow, "退避窗口应在未来");

        // 立即再次自动检查：退避窗口内 → 不发请求（修复「每 10 分钟重试风暴」）
        UpdateCheckResult? second = await manager.RunAutoCheckIfDueAsync();
        Assert.Null(second, "退避窗口内不得重复请求更新源");
        Assert.Equal(1, handler.TotalRequests, "退避窗口内请求数不得增加");
    }

    [Test]
    public async Task AutoSuccess_ClearsBackoff_AndResetsFailures()
    {
        using Sandbox box = new();
        // 第一次：自动失败 → 写入退避、计数 +1
        var failHandler = new StatusHandler(System.Net.HttpStatusCode.Forbidden);
        using (UpdateManager failManager = NewManager(box, failHandler))
        {
            await failManager.RunAutoCheckIfDueAsync();
        }
        UpdateSettings afterFail = UpdateSettings.Load(box.Settings);
        Assert.NotNull(afterFail.BackoffUntilUtc);
        Assert.Equal(1, afterFail.ConsecutiveFailures);

        // 模拟退避过期（保留连续失败计数），使下一次自动检查具备资格
        UpdateSettings.SaveBackoffState(box.Settings, backoffUntilUtc: DateTime.UtcNow.AddMinutes(-5), consecutiveFailures: 1);

        // 第二次：自动成功 → 清除退避、复位计数、记录调度时间
        byte[] zip = BuildZip();
        var okHandler = new RoutingHandler(zip, null);
        using (UpdateManager okManager = NewManager(box, okHandler))
        {
            UpdateCheckResult? result = await okManager.RunAutoCheckIfDueAsync();
            Assert.NotNull(result);
            Assert.Equal(UpdateCheckOutcome.Success, result!.Outcome);
        }
        UpdateSettings afterSuccess = UpdateSettings.Load(box.Settings);
        Assert.Null(afterSuccess.BackoffUntilUtc, "成功后必须清除退避");
        Assert.Equal(0, afterSuccess.ConsecutiveFailures, "成功后必须复位连续失败计数");
        Assert.NotNull(afterSuccess.LastCheckUtc, "成功自动检查应记录调度时间");
    }

    [Test]
    public async Task ManualFailure_DoesNotSetBackoff()
    {
        using Sandbox box = new();
        var handler = new StatusHandler(System.Net.HttpStatusCode.Forbidden);
        using UpdateManager manager = NewManager(box, handler);

        UpdateCheckResult result = await manager.CheckAsync(isAuto: false); // 手动检查失败
        Assert.Equal(UpdateCheckOutcome.HttpError, result.Outcome);
        Assert.Equal(1, handler.TotalRequests);

        UpdateSettings s = manager.ReadSettings();
        Assert.Null(s.BackoffUntilUtc, "手动失败不得写入自动退避（退避仅约束自动轮询）");
        Assert.Equal(0, s.ConsecutiveFailures, "手动失败不得累加自动连续失败计数");
        Assert.Null(s.LastCheckUtc, "手动检查不记录自动调度时间");
    }

    [Test]
    public async Task Backoff_Expired_AllowsRetry()
    {
        using Sandbox box = new();
        // 预设：退避已过期 + 上次检查早已超过间隔 → 应重新发起检查
        UpdateSettings.SaveBackoffState(box.Settings, backoffUntilUtc: DateTime.UtcNow.AddMinutes(-10), consecutiveFailures: 2);
        UpdateSettings.SaveLastCheckUtc(box.Settings, DateTime.UtcNow.AddHours(-100));
        byte[] zip = BuildZip();
        var handler = new RoutingHandler(zip, null);
        using UpdateManager manager = NewManager(box, handler);

        UpdateCheckResult? result = await manager.RunAutoCheckIfDueAsync();
        Assert.NotNull(result, "退避过期且间隔达到 → 应重新发起检查");
        Assert.Equal(UpdateCheckOutcome.Success, result!.Outcome);
        Assert.Equal(1, handler.TotalRequests);
    }

    [Test]
    public async Task ConcurrentCheckAsync_SingleRequest()
    {
        using Sandbox box = new();
        // 延迟响应：确保第一个检查在第二个发起时仍在途
        var handler = new DelayedReleaseHandler(TimeSpan.FromMilliseconds(80));
        using UpdateManager manager = NewManager(box, handler);

        Task<UpdateCheckResult> t1 = manager.CheckAsync(isAuto: true);
        await Task.Delay(15); // 让 t1 进入在途状态
        Task<UpdateCheckResult> t2 = manager.CheckAsync(isAuto: true);
        UpdateCheckResult r1 = await t1;
        UpdateCheckResult r2 = await t2;

        Assert.Equal(1, handler.ReleaseRequests, "并发自动检查必须复用同一在途请求（防止突发重复请求）");
        Assert.True(r1.IsSuccess);
        Assert.True(r2.IsSuccess);
    }

    [Test]
    public async Task ConcurrentCheck_AutoAndManual_ShareRequest_AndRecordAutoState()
    {
        // 审查修正 P1.2：自动状态不应完全依赖创建者。手动检查创建在途请求后，自动检查加入同一在途；
        // 只要存在自动等待者，共享检查成功就必须记录自动调度状态（修复前：创建者是手动 → 漏记）。
        using Sandbox box = new();
        var handler = new GatedReleaseHandler();
        using UpdateManager manager = NewManager(box, handler);

        Task<UpdateCheckResult> tManual = manager.CheckAsync(isAuto: false); // 手动创建（修复前不会记录自动状态）
        await Task.Delay(20);
        Task<UpdateCheckResult> tAuto = manager.CheckAsync(isAuto: true);    // 自动加入同一在途

        handler.Release();
        UpdateCheckResult rManual = await tManual;
        UpdateCheckResult rAuto = await tAuto;

        Assert.Equal(1, handler.ReleaseRequests, "自动+手动并发必须复用同一在途请求");
        Assert.True(rManual.IsSuccess);
        Assert.True(rAuto.IsSuccess);
        UpdateSettings s = UpdateSettings.Load(box.Settings);
        Assert.NotNull(s.LastCheckUtc, "存在自动等待者时，共享检查成功应记录自动检查时间");
        Assert.Null(s.BackoffUntilUtc, "成功检查不应留下退避");
    }

    [Test]
    public async Task ConcurrentCheck_CreatorCancel_OnlyAffectsCreator()
    {
        // 审查修正 P1.2：共享任务不得继承创建者的取消令牌。创建者取消只应终止其自身等待，
        // 不得终止共享请求或其他等待者（修复前：创建者令牌流入共享任务 → 取消殃及所有等待者）。
        using Sandbox box = new();
        var handler = new GatedReleaseHandler();
        using UpdateManager manager = NewManager(box, handler);
        using CancellationTokenSource cts = new();

        Task<UpdateCheckResult> tCreator = manager.CheckAsync(isAuto: false, ct: cts.Token); // 创建者携带令牌
        await Task.Delay(20);
        Task<UpdateCheckResult> tOther = manager.CheckAsync(isAuto: false); // 另一等待者（无令牌）

        cts.Cancel(); // 创建者取消

        bool creatorCancelled = false;
        try { await tCreator; } catch (OperationCanceledException) { creatorCancelled = true; }
        Assert.True(creatorCancelled, "创建者取消应终止其自身等待");

        handler.Release();
        bool otherThrew = false;
        UpdateCheckResult? rOther = null;
        try { rOther = await tOther; } catch (OperationCanceledException) { otherThrew = true; }
        Assert.False(otherThrew, "其他等待者不应因创建者取消而收到取消异常（共享任务不得继承创建者令牌）");
        Assert.True(rOther?.IsSuccess ?? false, "其他等待者应仍能拿到成功结果");
        Assert.Equal(1, handler.ReleaseRequests, "取消不得触发重复请求");
    }

    [Test]
    public async Task ConcurrentCheck_SingleWaiterCancel_CleansUpSlotAndAllowsNewRequest()
    {
        // 审查修正 P1.2：取消单个等待者后，其余等待者仍应完成；所有等待者结束后在途槽位应清空，
        // 后续新检查发起全新请求（而非复用已完成/已取消的旧请求）。
        using Sandbox box = new();
        var handler = new GatedReleaseHandler();
        using UpdateManager manager = NewManager(box, handler);
        using CancellationTokenSource cts = new();

        Task<UpdateCheckResult> t1 = manager.CheckAsync(isAuto: false, ct: cts.Token);
        await Task.Delay(20);
        Task<UpdateCheckResult> t2 = manager.CheckAsync(isAuto: false);

        cts.Cancel(); // 取消单个等待者
        try { await t1; } catch (OperationCanceledException) { /* 预期 */ }

        handler.Release();
        bool t2Threw = false;
        UpdateCheckResult? r2 = null;
        try { r2 = await t2; } catch (OperationCanceledException) { t2Threw = true; }
        Assert.False(t2Threw, "取消单个等待者后其余等待者仍应完成");
        Assert.True(r2?.IsSuccess ?? false, "其余等待者应拿到成功结果");
        Assert.Equal(1, handler.ReleaseRequests, "取消等待者不得触发重复请求");

        // 前一批等待者全部结束后，新检查应发起全新请求（在途槽位已清理）
        UpdateCheckResult r3 = await manager.CheckAsync(isAuto: false);
        Assert.True(r3.IsSuccess);
        Assert.Equal(2, handler.ReleaseRequests, "在途槽位清理后，新检查应发起全新请求");
    }

    [Test]
    public async Task ConcurrentCheck_AllWaitersCancel_SharedRequestRemainsReusable()
    {
        // 审查修正 P1.2：全部等待者取消后，底层共享请求仍在途，在途槽位不得被提前清理；
        // 新调用者必须仍能复用同一在途请求，而不是重复发起请求。
        // 旧实现仅凭 Waiters<=0 清槽（不检查共享任务是否完成），全部取消后的新检查会重复发起请求。
        using Sandbox box = new();
        var handler = new GatedReleaseHandler();
        using UpdateManager manager = NewManager(box, handler);
        using CancellationTokenSource ctsA = new();
        using CancellationTokenSource ctsB = new();

        Task<UpdateCheckResult> tA = manager.CheckAsync(isAuto: true, ct: ctsA.Token);
        // 硬同步（不使用任意延时）：底层请求已进入处理器 → 在途窗口确立，此刻请求计数确定为 1。
        using CancellationTokenSource enteredTimeout = new(TimeSpan.FromSeconds(10));
        try
        {
            await handler.FirstRequestEntered.WaitAsync(enteredTimeout.Token);
        }
        catch (OperationCanceledException)
        {
            throw new AssertionException("底层请求应在 10 秒内进入处理器（在途窗口确立）");
        }
        Task<UpdateCheckResult> tB = manager.CheckAsync(isAuto: true, ct: ctsB.Token);

        // A、B 各自取消自身等待；共享请求不因等待者取消而终止，仍在途（门闩未放行）。
        ctsA.Cancel();
        ctsB.Cancel();
        bool aCancelled = false;
        bool bCancelled = false;
        try { await tA; } catch (OperationCanceledException) { aCancelled = true; }
        try { await tB; } catch (OperationCanceledException) { bCancelled = true; }
        Assert.True(aCancelled, "A 的取消应只终止其自身等待");
        Assert.True(bCancelled, "B 的取消应只终止其自身等待");
        Assert.Equal(1, handler.TotalRequests, "全部等待者取消后，底层应仍是唯一的在途共享请求（未被取消终止、也未被重复发起）");

        // C 的新检查：必须复用仍在途的共享请求。CheckAsync 在锁内同步完成复用决策；
        // 计数断言放在 C 取得结果之后（此刻请求计数已确定性结算）：若 C 新建了请求（旧实现：槽位被提前清理），总数将是 2。
        Task<UpdateCheckResult> tC = manager.CheckAsync(isAuto: true);
        handler.Release();
        UpdateCheckResult rC = await tC;

        Assert.True(rC.IsSuccess, "C 应能取得共享检查的结果");
        Assert.Equal(1, handler.TotalRequests,
            "全部等待者取消后，新检查必须复用仍在途的共享请求（P1.2：不得提前清槽导致重复请求）");

        // 共享请求完成后槽位应被清理：后续新检查可以发起全新请求。
        UpdateCheckResult rD = await manager.CheckAsync(isAuto: true);
        Assert.True(rD.IsSuccess);
        Assert.Equal(2, handler.TotalRequests, "共享请求完成后槽位已清理，新检查应发起全新请求");
    }

    [Test]
    public async Task Dispose_DoesNotReturn_WhileStateWriteInFlight()
    {
        // 审查修正 P2.7：确定性复现 Dispose 与自动状态持久化之间的 TOCTOU 竞态。
        // StateWriteHook 在 _checkGate 临界区内暂停 RecordAutoStateOnce（写入未提交），此刻并发调用 Dispose。
        // 旧实现：Dispose 不取 _checkGate → 立即返回，写入在 Dispose 返回之后落地（违规）。
        // 新实现：Dispose 必须取 _checkGate → 阻塞至写入完成并交锁（修正）。
        using Sandbox box = new();
        var handler = new GatedReleaseHandler();
        using UpdateManager manager = NewManager(box, handler);
        var writeReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.StateWriteHook = _ =>
        {
            writeReached.TrySetResult();
            releaseWrite.Task.Wait(); // 持锁阻塞：状态写入"在途但未提交"
        };

        Task<UpdateCheckResult> checkTask = manager.CheckAsync(isAuto: true);
        await handler.FirstRequestEntered.WaitAsync(TimeSpan.FromSeconds(10)); // 硬同步：请求已在途
        handler.Release(); // 放行检查 → 共享检查完成 → RecordAutoStateOnce 进入临界区并停在钩子

        // 有界等待：RecordAutoStateOnce 进入临界区并停在钩子（状态写入在途、未提交）。
        Task reachedTimeout = Task.Delay(TimeSpan.FromSeconds(10));
        Task reachedCompleted = await Task.WhenAny(writeReached.Task, reachedTimeout);
        if (!ReferenceEquals(reachedCompleted, writeReached.Task))
            throw new AssertionException("自动状态写入应在 10 秒内进入临界区并到达钩子");

        // 状态写入在途但未提交（钩子持锁于共享任务线程）。Dispose 必须从另一线程调用
        // （Monitor 锁跨线程不可重入；同线程调用 Dispose 会因可重入而绕过度量）。
        Task disposeTask = Task.Run(() => manager.Dispose());

        // 判别窗口（本测试唯一的观察窗口）：旧实现的 Dispose 不取锁、立即返回；
        // 新实现的 Dispose 必须等锁、窗口内不返回。窗口仅给旧实现的"提前返回"行为以暴露机会，
        // 不参与新实现正确性——断言依据的是"写入在途时 Dispose 是否返回"这一互斥事实。
        bool disposeReturnedWhileWritePending = disposeTask.Wait(TimeSpan.FromMilliseconds(500));

        releaseWrite.TrySetResult(); // 放行写入 → RecordAutoStateOnce 提交并退出临界区
        UpdateCheckResult result = await checkTask; // 检查任务完成 ⟹ RecordAutoStateOnce 已返回 ⟹ 写入已落地
        await disposeTask; // 两种实现下 Dispose 均会返回（新实现在取得锁之后）

        Assert.True(result.IsSuccess);
        Assert.False(disposeReturnedWhileWritePending,
            "Dispose 不得在状态写入仍在途时返回（必须与 RecordAutoStateOnce 的 _checkGate 临界区互斥；旧实现提前返回 → 写入落在 Dispose 之后）");

        // 守护：修正不得意外跳过写入本身——自动状态应最终落地。
        UpdateSettings settings = UpdateSettings.Load(box.Settings);
        Assert.NotNull(settings.LastCheckUtc, "自动状态写入应最终落地（修正不得跳过写入路径）");
    }

    [Test]
    public void Dispose_Twice_DoesNotThrow()
    {
        // P2.7 守护：Dispose 幂等（第二次调用无操作、不抛异常）必须保留；加锁实现不得丢失幂等性。
        using Sandbox box = new();
        UpdateManager manager = NewManager(box, new RoutingHandler(null, null));
        manager.Dispose();
        manager.Dispose(); // 第二次释放：幂等，不应抛出
    }

    [Test]
    public async Task CheckAsync_AfterDispose_RejectsWithObjectDisposed()
    {
        // P2.7 守护：既定约定——Dispose 后新检查以 ObjectDisposedException 拒绝——必须保留；修正不得改变该约定。
        using Sandbox box = new();
        UpdateManager manager = NewManager(box, new RoutingHandler(null, null));
        manager.Dispose();
        bool rejected = false;
        try
        {
            await manager.CheckAsync(isAuto: true);
        }
        catch (ObjectDisposedException)
        {
            rejected = true;
        }
        Assert.True(rejected, "Dispose 后新检查应以 ObjectDisposedException 拒绝（既定约定）");
    }

    [Test]
    public async Task Dispose_AbortsInFlight_AndNeverWritesSettings()
    {
        // 审查修正 P2.7：Dispose 应中止在途检查，且释放后绝不能再写入自动调度状态（防止释放数据库后仍写设置）。
        using Sandbox box = new();
        var handler = new GatedReleaseHandler();
        UpdateManager manager = NewManager(box, handler); // 不用 using，显式 Dispose 以测试生命周期

        Task<UpdateCheckResult> inflight = manager.CheckAsync(isAuto: true);
        await Task.Delay(20); // 进入在途

        manager.Dispose();

        // Dispose 应中止在途检查：有限时间内结束（取消），而非继续挂起等待响应。
        Task ended = await Task.WhenAny(inflight, Task.Delay(3000));
        Assert.True(ReferenceEquals(ended, inflight), "Dispose 应中止在途检查（有限时间内结束），而非继续挂起");

        bool aborted = false;
        try { await inflight; } catch (OperationCanceledException) { aborted = true; }
        Assert.True(aborted, "被 Dispose 中止的在途检查应以取消结束");

        // 关键（P2.7）：释放后不得再写入自动调度状态。
        UpdateSettings s = UpdateSettings.Load(box.Settings);
        Assert.Null(s.LastCheckUtc, "Dispose 后不得写入自动检查时间");
        Assert.Null(s.BackoffUntilUtc, "Dispose 后不得写入退避");
        Assert.Equal(0, s.ConsecutiveFailures, "Dispose 后不得累加失败计数");

        handler.Release(); // 清理：放行残余等待（不应再产生任何写入）
    }

    [Test]
    public async Task Dispose_StateFlip_And_StateWrite_ShareSameLockCoordination()
    {
        // rev.6.1 P2.7：确定性锁协调验证——核心证据不使用固定 Sleep、超时或调度运气。
        // LockCoordinationProbe 在两处关键位置（均应在锁内）被同步调用：
        //   (1) Dispose 置位 _disposed 的临界区内（site="Dispose"）；
        //   (2) RecordAutoStateOnce 的状态写入临界区内（site="RecordAutoStateOnce"）。
        // 每个观察点以 Monitor.IsEntered(gate) 确定性回答"当前线程此刻是否持有该锁"，
        // 并验证两处临界区引用的是同一锁对象（ReferenceEquals）——即两条关键路径受同一把锁协调。
        // 旧实现（Dispose 状态切换不取锁）：Dispose 观察点必然观察到 IsEntered==false → RED（真实产品实现差异）。
        // 修复实现：两观察点必然观察到 IsEntered==true 且同一锁对象 → GREEN（确定性、可复现）。
        using Sandbox box = new();
        // 有效发布 JSON（assets 空，与 GatedReleaseHandler 同源）：RoutingHandler 同步应答；
        // CheckAsync 返回 ⟹ RecordAutoStateOnce 已执行完毕（写入观察点必然已触发）。
        const string releaseJson =
            "{\"tag_name\":\"v2.0.0\",\"name\":\"v2.0.0\",\"body\":\"x\"," +
            "\"published_at\":\"2026-01-01T00:00:00Z\",\"prerelease\":false," +
            "\"html_url\":\"https://github.com/o/r/releases/tag/v2.0.0\",\"assets\":[]}";
        var handler = new RoutingHandler(null, null, releaseJson: releaseJson);
        using UpdateManager manager = NewManager(box, handler);

        var observations = new List<(string Site, bool LockHeld, object Gate)>();
        manager.LockCoordinationProbe = (site, gate) => observations.Add((site, Monitor.IsEntered(gate), gate));

        // 1) 完成一次自动检查 → RecordAutoStateOnce 进入状态写入临界区 → 触发观察点 (2)。
        UpdateCheckResult result = await manager.CheckAsync(isAuto: true);
        Assert.True(result.IsSuccess, "自动检查应成功（驱动 RecordAutoStateOnce 进入写入临界区）");

        // 2) Dispose → 触发观察点 (1)（_disposed 置位的临界区内）。
        manager.Dispose();

        // 3) 确定性断言（不涉及任何时间窗口）。
        (string Site, bool LockHeld, object Gate)? disposeObs = null;
        (string Site, bool LockHeld, object Gate)? writeObs = null;
        foreach ((string s, bool held, object g) in observations)
        {
            if (s == "Dispose") disposeObs = (s, held, g);
            else if (s == "RecordAutoStateOnce") writeObs = (s, held, g);
        }
        Assert.NotNull(disposeObs, "Dispose 观察点应已触发（Dispose 到达状态切换关键位置）");
        Assert.NotNull(writeObs, "RecordAutoStateOnce 观察点应已触发（状态写入临界区已到达）");

        Assert.True(disposeObs!.Value.LockHeld,
            "Dispose 的 _disposed 置位必须持有 _checkGate 锁（旧实现状态切换不取锁 → IsEntered==false → 本断言失败，即 RED）");
        Assert.True(writeObs!.Value.LockHeld,
            "RecordAutoStateOnce 的状态写入必须持有 _checkGate 锁（与 Dispose 的状态切换互斥）");
        Assert.True(ReferenceEquals(disposeObs.Value.Gate, writeObs.Value.Gate),
            "两处关键位置必须受同一锁对象（_checkGate）协调");
        Assert.Equal(1, observations.Count(o => o.Site == "Dispose"), "Dispose 观察点应恰好触发一次");
        Assert.Equal(1, observations.Count(o => o.Site == "RecordAutoStateOnce"), "状态写入观察点应恰好触发一次");

        // 守护：状态写入确实落地——观察点位于真实写入临界区内，而非空跑。
        UpdateSettings settings = UpdateSettings.Load(box.Settings);
        Assert.NotNull(settings.LastCheckUtc, "自动状态写入应最终落地（修正不得跳过写入路径）");
    }

    [Test]
    public async Task CheckAsync_RaceWithDispose_LockRecheck_RejectsWithoutCreatingRequest()
    {
        // rev.6.3 测试同步修正（取代 rev.6.2 的 ThreadState.WaitSleepJoin 轮询 + 有界 Thread.Yield 自旋）：
        // 竞态窗口：CheckAsync 锁外的 ObjectDisposedException.ThrowIf(_disposed) 通过 → CheckEntryProbe 观察点发信号
        //（生产恒为 null，仅测试注入）→ 取得 _checkGate 锁之前，Dispose 完成状态切换
        //（_disposed=true + 生命周期令牌取消）→ 检查线程进入锁体后必须得 ObjectDisposedException（锁内二次检查）。
        // 编排：测试线程先持有 _checkGate（反射取得）→ 启动 CheckAsync → 检查线程通过锁外检查后
        // 由观察点发信号、随后阻塞在锁等待（测试线程持锁，必然发生）→ 测试线程同线程重入 Dispose
        //（Monitor 同线程可重入）确定性置位 _disposed → 释放锁。
        // 旧实现（无锁内二次检查）：创建共享请求 → RED；
        // 修正实现（锁内二次检查）：锁内抛 ObjectDisposedException、不创建任何请求 → GREEN。
        // 同步完全条件驱动（观察点事件 + 锁互斥），无 Sleep/固定延时、不依赖调度时序。
        using Sandbox box = new();
        var handler = new RoutingHandler(null, null); // 同步响应；修正实现下绝不应到达此处（TotalRequests 保持 0）
        UpdateManager manager = NewManager(box, handler); // 不用 using：末尾显式 Dispose 以验证生命周期

        // 反射取得生产协调锁（与生产 lock (_checkGate) 为同一实例）。
        FieldInfo gateField = typeof(UpdateManager).GetField("_checkGate", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new AssertionException("_checkGate 字段应存在（协调锁）");
        object gate = gateField.GetValue(manager)
            ?? throw new AssertionException("_checkGate 应已初始化");

        // 观察点（internal 测试 seam，生产恒为 null）：检查线程通过锁外 disposed 检查后、进入锁之前发信号。
        // ManualResetEventSlim 取代 rev.6.2 的线程状态轮询——信号来自真实 CheckAsync 代码路径，而非线程状态推断。
        using var entryReached = new ManualResetEventSlim(false);
        manager.CheckEntryProbe = () => entryReached.Set();

        Task<UpdateCheckResult> checkTask = null!;
        Thread checkThread = new(() => checkTask = manager.CheckAsync(isAuto: true)) { IsBackground = true };

        Monitor.Enter(gate); // 测试线程先持锁 → CheckAsync 只能阻塞在锁等待
        try
        {
            checkThread.Start();

            // 硬同步（条件驱动，无 Sleep/固定延时）：等待观察点信号——检查线程已通过锁外 disposed 检查。
            // 其下一步必为 lock(_checkGate)：测试线程持锁，必然阻塞在锁等待，确定性形成竞态窗口。
            // 有界等待仅作防挂起的失败保护（与本文件既有惯例一致）；断言时点由事件决定，而非时长。
            if (!entryReached.Wait(TimeSpan.FromSeconds(10)))
                throw new AssertionException("CheckAsync 应在通过锁外 disposed 检查后由观察点发信号（超时——观察点未触发或检查线程挂起）");

            // 同线程重入 Dispose：Monitor 同线程可重入 → Dispose 的锁内状态切换立即执行，
            // _disposed 确定性变为 true（并取消生命周期令牌）。
            manager.Dispose();
        }
        finally
        {
            manager.CheckEntryProbe = null; // 复位观察点（卫生惯例；本实例为测试局部，无跨测试影响）
            Monitor.Exit(gate); // 释放锁 → CheckAsync 取得锁并执行锁内检查
        }

        // 有界 Join：仅作防挂起的失败保护（与本文件既有「硬同步 + 有界失败保护」惯例一致）；
        // 断言依据的是事实（是否抛 ODE、请求计数），不是时长。
        if (!checkThread.Join(TimeSpan.FromSeconds(10)))
            throw new AssertionException("CheckAsync 应在释放锁后完成（修正：锁内抛 ODE；未修正：创建请求后完成）");
        Assert.NotNull(checkTask, "CheckAsync 任务应已创建");

        // 断言 4：CheckAsync 在锁内二次检查后抛出 ObjectDisposedException（既定约定，同 CheckAsync_AfterDispose_RejectsWithObjectDisposed）。
        // 这是唯一的 RED/GREEN 区分断言：旧实现（无锁内二次检查）实际抛 TaskCanceledException 或正常完成 → 本断言失败。
        bool threwObjectDisposed = false;
        Exception? actual = null;
        try { await checkTask; }
        catch (Exception ex) { actual = ex; threwObjectDisposed = ex is ObjectDisposedException; }
        Assert.True(threwObjectDisposed,
            $"Dispose 完成状态切换后，CheckAsync 应在锁内二次检查后抛出 ObjectDisposedException（旧实现无锁内二次检查 → 本断言失败，即 RED；实际：{actual?.GetType().Name ?? "无异常（正常完成）"}）");

        // 断言 5：本场景下没有 HTTP 请求到达传输 Handler（计数断言放在 await 任务之后——此刻计数已确定性结算，同 P1.2 测试惯例）。
        // 注意：请求数为零本身不构成「从未创建共享请求对象」的证明——旧实现是否到达 Handler 取决于取消时序；
        // RED/GREEN 的区分依据是上面的异常类型断言；本断言守护修正实现「绝不进入请求流程」的行为。
        Assert.Equal(0, handler.TotalRequests,
            "Dispose 完成状态切换后，不应有任何 HTTP 请求到达传输 Handler（修正实现锁内即抛、绝不进入请求流程）");
        // 在途槽位异常后未留脏。注意：本断言同样不构成「从未创建」的证明——旧实现的槽位会先登记、
        // 再由完成驱动清理清空；RED/GREEN 的区分依据是上面的异常类型断言。
        FieldInfo slotField = typeof(UpdateManager).GetField("_inFlightCheck", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new AssertionException("_inFlightCheck 字段应存在（在途槽位）");
        Assert.Null(slotField.GetValue(manager),
            "在途槽位不应在异常后留脏（修正实现从未登记）");

        // 断言 6：重复 Dispose 安全（幂等性不因入口竞态修正而丢失）。
        manager.Dispose();
        manager.Dispose();
    }

    // ---------- 测试替身 ----------

    /// <summary>对所有请求返回固定 HTTP 状态码（可附响应延迟），用于驱动失败退避与并发在途测试。</summary>
    private sealed class StatusHandler : HttpMessageHandler
    {
        private readonly System.Net.HttpStatusCode _status;
        private readonly TimeSpan _delay;
        public int TotalRequests { get; private set; }

        public StatusHandler(System.Net.HttpStatusCode status, TimeSpan? delay = null)
        {
            _status = status;
            _delay = delay ?? TimeSpan.Zero;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            TotalRequests++;
            if (_delay > TimeSpan.Zero) await Task.Delay(_delay, cancellationToken);
            return new HttpResponseMessage(_status)
            {
                Content = new StringContent("{\"message\":\"simulated failure\"}", Encoding.UTF8, "application/json")
            };
        }
    }

    /// <summary>/releases/latest 延迟返回有效发布 JSON，用于验证并发自动检查复用在途请求。</summary>
    private sealed class DelayedReleaseHandler : HttpMessageHandler
    {
        private readonly TimeSpan _delay;
        public int ReleaseRequests { get; private set; }
        public int TotalRequests { get; private set; }

        public DelayedReleaseHandler(TimeSpan delay) => _delay = delay;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            TotalRequests++;
            if (request.RequestUri!.AbsolutePath.Contains("/releases/latest"))
            {
                ReleaseRequests++;
                await Task.Delay(_delay, cancellationToken);
                const string json =
                    "{\"tag_name\":\"v2.0.0\",\"name\":\"v2.0.0\",\"body\":\"x\"," +
                    "\"published_at\":\"2026-01-01T00:00:00Z\",\"prerelease\":false," +
                    "\"html_url\":\"https://github.com/o/r/releases/tag/v2.0.0\",\"assets\":[]}";
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        }
    }

    /// <summary>审查修正 P1.2/P2.7 测试替身：/releases/latest 阻塞直到显式 Release()（TaskCompletionSource 门控），
    /// 用于精确制造"在途请求"窗口，且不响应 HTTP 取消令牌（以便单独观察 UpdateManager 的并发/释放行为）。</summary>
    private sealed class GatedReleaseHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _firstRequestEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ReleaseRequests { get; private set; }
        public int TotalRequests { get; private set; }

        /// <summary>第一个 /releases/latest 请求进入处理器时完成：用于"在途窗口已确立"的硬同步（替代任意延时）。</summary>
        public Task FirstRequestEntered => _firstRequestEntered.Task;

        public void Release() => _gate.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            TotalRequests++;
            if (request.RequestUri!.AbsolutePath.Contains("/releases/latest"))
            {
                ReleaseRequests++;
                _firstRequestEntered.TrySetResult();
                // 等待"显式放行"或"取消令牌"，任一发生即结束等待：
                // 这样既能精确制造在途窗口，又能让调用方/生命周期的取消正确传导（避免测试挂起）。
                Task gateTask = _gate.Task;
                Task finished = await Task.WhenAny(gateTask, Task.Delay(Timeout.Infinite, cancellationToken));
                if (!ReferenceEquals(finished, gateTask))
                    cancellationToken.ThrowIfCancellationRequested();
                const string json =
                    "{\"tag_name\":\"v2.0.0\",\"name\":\"v2.0.0\",\"body\":\"x\"," +
                    "\"published_at\":\"2026-01-01T00:00:00Z\",\"prerelease\":false," +
                    "\"html_url\":\"https://github.com/o/r/releases/tag/v2.0.0\",\"assets\":[]}";
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        }
    }

    private static UpdateManager NewManager(Sandbox box, HttpMessageHandler handler,
        Action? requestShutdown = null, Action<ProcessStartInfo>? launcher = null) =>
        new UpdateManager(box.Settings, "o", "r", box.AppDir,
            updatesDirectory: box.UpdatesDir,
            apiBase: "http://local.test",
            handler: handler,
            timeout: TimeSpan.FromSeconds(10),
            requestShutdown: requestShutdown,
            helperLauncher: launcher);

    /// <summary>按路径分发：/releases/latest 返回发布 JSON，/dl/ 返回（可中断的）ZIP 下载。</summary>
    private sealed class RoutingHandler : HttpMessageHandler
    {
        private readonly byte[]? _zip;
        private readonly string _releaseJson;
        private readonly bool _interruptDownload;
        public string? LastReleaseUri { get; private set; }
        public int TotalRequests { get; private set; }
        public int ReleaseRequests { get; private set; }

        public RoutingHandler(byte[]? zip, string? sha, bool interruptDownload = false, string? releaseJson = null)
        {
            _zip = zip;
            _interruptDownload = interruptDownload;
            _releaseJson = releaseJson ?? (zip is null ? "{}" : BuildReleaseJson(zip.Length, sha));
        }

        private static string BuildReleaseJson(long assetSize, string? sha)
        {
            string bodyLine = sha is null ? "Release notes." : $"Release notes. 校验值 SHA256={sha}";
            var sb = new StringBuilder();
            sb.Append('{');
            sb.Append("\"tag_name\":\"v2.0.0\",\"name\":\"v2.0.0\",");
            sb.Append("\"body\":\"").Append(EscapeJson(bodyLine)).Append("\",");
            sb.Append("\"published_at\":\"2026-01-01T00:00:00Z\",\"prerelease\":false,");
            sb.Append("\"html_url\":\"https://github.com/o/r/releases/tag/v2.0.0\",");
            sb.Append("\"assets\":[{\"name\":\"gasM-2.0.0.zip\",\"size\":").Append(assetSize).Append(',')
              .Append("\"browser_download_url\":\"http://local.test/dl/gasm.zip\"}]}");
            return sb.ToString();
        }

        private static string EscapeJson(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            TotalRequests++;
            string path = request.RequestUri!.AbsolutePath;
            if (path.Contains("/releases/latest"))
            {
                LastReleaseUri = request.RequestUri.ToString();
                ReleaseRequests++;
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(_releaseJson, Encoding.UTF8, "application/json")
                });
            }
            if (path.StartsWith("/dl/"))
            {
                Stream content = _interruptDownload
                    ? new InterruptStream(_zip ?? Array.Empty<byte>())
                    : new MemoryStream(_zip ?? Array.Empty<byte>());
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StreamContent(content) });
            }
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        }
    }

    private sealed class InterruptStream : Stream
    {
        private readonly byte[] _data;
        private int _pos;
        public InterruptStream(byte[] data) => _data = data;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _data.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (_pos >= _data.Length) throw new IOException("connection reset (simulated)");
            int n = Math.Min(count, _data.Length - _pos);
            Array.Copy(_data, _pos, buffer, offset, n);
            _pos += n;
            return Task.FromResult(n);
        }
    }

    private sealed class Sandbox : IDisposable
    {
        public string Root { get; }
        public string AppDir { get; }
        public string UpdatesDir { get; }
        public SettingsRepository Settings { get; }
        private readonly Database _db;

        public Sandbox()
        {
            Root = Path.Combine(Path.GetTempPath(), "gasM-mgr-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            _db = Database.Open(Path.Combine(Root, "gasM.db"));
            Settings = _db.Settings;
            AppDir = Path.Combine(Root, "app");
            UpdatesDir = Path.Combine(Root, "updates");
            Directory.CreateDirectory(Path.Combine(AppDir, "data"));
            File.WriteAllText(Path.Combine(AppDir, "GasM.App.exe"), "OLD-APP");
            File.WriteAllText(Path.Combine(AppDir, "GasM.Core.dll"), "OLD-CORE");
            File.WriteAllText(Path.Combine(AppDir, "data", "config.txt"), "OLD-CONFIG");
        }

        public void Dispose()
        {
            _db.Dispose();
            try { Directory.Delete(Root, true); } catch { /* 清理失败不影响测试结果 */ }
        }
    }
}
