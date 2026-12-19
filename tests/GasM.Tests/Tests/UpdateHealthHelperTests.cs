using System.Diagnostics;
using System.Globalization;
using System.Text;
using GasM.Core.Update;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// ZIP 更新启动健康确认的“真实辅助进程”保护层测试。
/// 每个用例使用真实临时目录、真实 powershell.exe 辅助进程与真实子进程（由 PowerShell 脚本模拟新旧版本行为），
/// 实际执行文件交换、健康标记轮询、异常进程终止、备份回滚和旧版本重新启动；不以 Mock 代替文件/进程行为。
/// </summary>
public sealed class UpdateHealthHelperTests
{
    private static readonly string PowerShellExe =
        Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");

    [Test]
    public void ReadyMarker_ConfirmsHealthyUpdate_CleansUpdateState_AndKeepsBackupAndNewFiles()
    {
        using Fixture f = new();
        f.Prepare("ready");

        (int exitCode, string output) = f.RunHelperAndWait(timeoutSeconds: 6);

        Assert.Equal(0, exitCode, "健康确认成功应返回 0；" + output);
        Assert.True(File.Exists(f.NewStartedFile), "辅助进程必须真实启动新版本（带健康确认参数）");
        Assert.Equal("NEW-CORE", File.ReadAllText(Path.Combine(f.AppDir, "GasM.Core.dll")));
        Assert.Equal("NEW-CONFIG", File.ReadAllText(Path.Combine(f.AppDir, "data", "config.txt")));
        Assert.Equal("NEW-ONLY", File.ReadAllText(Path.Combine(f.AppDir, "new-only.txt")));
        Assert.False(File.Exists(Path.Combine(f.AppDir, "old-only.txt")), "新版本就绪后旧版本遗留文件应已清理");
        Assert.False(File.Exists(f.OldStartedFile), "更新成功不应启动旧版本");
        Assert.False(File.Exists(f.MarkerPath), "确认成功后应清理本次健康标记");
        Assert.False(File.Exists(f.PendingPath), "确认成功后才清理待确认更新状态");
        Assert.Equal("OLD-APP", File.ReadAllText(Path.Combine(f.BackupDir, "GasM.App.exe")),
            "确认成功不立即删除旧版本备份，仍作为回滚依据保留");
        Assert.True(File.Exists(Path.Combine(f.AppDir, "updates", "marker.txt")),
            "健康确认/清理不得删除应用目录中的 updates 工作目录；log=" + f.ReadLogIfExists() +
            "; appDirs=" + string.Join(",", Directory.GetDirectories(f.AppDir).Select(Path.GetFileName)));
        string log = File.ReadAllText(f.LogFile);
        Assert.Contains("health confirmed", log);
        Assert.Contains("pending state cleared", log);
    }

    [Test]
    public void NewVersionCrashBeforeReady_RollsBackFullOldVersion_AndRelaunchesIt()
    {
        using Fixture f = new();
        f.Prepare("crash");

        (int exitCode, string output) = f.RunHelperAndWait(timeoutSeconds: 6);

        Assert.Equal(1, exitCode, "更新失败（即使回滚成功）不得报告成功退出码；" + output);
        Assert.True(File.Exists(f.NewStartedFile), "必须真实启动过崩溃的新版本");
        AssertOldVersionRestoredAndStarted(f);
    }

    [Test]
    public void ReadyMarker_WhenAppAlreadyClearedPendingState_HelperStillConfirmsSuccessAndRemovesMarker()
    {
        using Fixture f = new();
        f.Prepare("ready-clears-pending");

        (int exitCode, string output) = f.RunHelperAndWait(timeoutSeconds: 6);

        Assert.Equal(0, exitCode, "应用确认就绪后先清理 pending 不应导致辅助进程超时误回滚；" + output);
        Assert.False(File.Exists(f.MarkerPath), "辅助进程消费 ready 标记后应清理");
        Assert.False(File.Exists(f.PendingPath), "待确认状态已由就绪的应用清理");
        Assert.False(File.Exists(f.OldStartedFile), "健康确认成功不得触发回滚");
        Assert.Equal("NEW-CORE", File.ReadAllText(Path.Combine(f.AppDir, "GasM.Core.dll")));
        Assert.True(Directory.Exists(f.BackupDir));
    }

    [Test]
    public void MissingMarker_HangsUntilTimeout_TerminatesNewProcess_ThenRollsBackAndRelaunchesOld()
    {
        using Fixture f = new();
        f.Prepare("hang");
        Stopwatch sw = Stopwatch.StartNew();

        (int exitCode, string output) = f.RunHelperAndWait(timeoutSeconds: 15, healthTimeoutSeconds: 1);
        sw.Stop();

        Assert.Equal(1, exitCode, "健康确认超时必须回滚；" + output);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(12), "超时回滚不应长期挂起，实际 " + sw.Elapsed);
        int hungPid = int.Parse(File.ReadAllText(f.NewPidFile).Trim(), CultureInfo.InvariantCulture);
        Assert.False(IsProcessRunning(hungPid), "超时后必须安全终止未确认健康的异常新进程");
        AssertOldVersionRestoredAndStarted(f);
        string log = File.ReadAllText(f.LogFile);
        Assert.Contains("health timeout", log);
        Assert.Contains("terminating abnormal new app", log);
        Assert.Contains("rolling back from backup", log);
    }

    [Test]
    public void ExplicitFailureMarker_RollsBackPromptly_AndTerminatesStillRunningNewProcess()
    {
        using Fixture f = new();
        f.Prepare("fail");
        Stopwatch sw = Stopwatch.StartNew();

        (int exitCode, string output) = f.RunHelperAndWait(timeoutSeconds: 15, healthTimeoutSeconds: 10);
        sw.Stop();

        Assert.Equal(1, exitCode, "初始化失败上报后必须回滚；" + output);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8),
            "显式 failed 标记应被立即识别，不应等待完整健康超时，实际 " + sw.Elapsed);
        int pid = int.Parse(File.ReadAllText(f.NewPidFile).Trim(), CultureInfo.InvariantCulture);
        Assert.False(IsProcessRunning(pid), "上报初始化失败但仍停留的新进程必须被终止");
        AssertOldVersionRestoredAndStarted(f);
        string log = File.ReadAllText(f.LogFile);
        Assert.Contains("reported initialization failure", log);
        Assert.Contains("rolling back from backup", log);
    }

    [Test]
    public void ResidualReadyMarkerFromAnotherToken_IsIgnored_ThenTimeoutRollsBack()
    {
        using Fixture f = new();
        f.Prepare("hang");
        Directory.CreateDirectory(Path.GetDirectoryName(f.MarkerPath)!);
        string staleToken = Guid.NewGuid().ToString("N");
        File.WriteAllText(f.MarkerPath,
            "{\"status\":\"ready\",\"token\":\"" + staleToken + "\",\"pid\":1,\"processStartTimeUtcTicks\":1}");

        (int exitCode, string output) = f.RunHelperAndWait(timeoutSeconds: 15, healthTimeoutSeconds: 1);

        Assert.Equal(1, exitCode, "令牌不匹配的残留 ready 标记绝不能使更新成功；" + output);
        AssertOldVersionRestoredAndStarted(f);
        Assert.Contains("health timeout", File.ReadAllText(f.LogFile));
    }

    [Test]
    public void ReadyMarker_WithWrongPid_IsIgnored_ThenTimeoutRollsBack()
    {
        using Fixture f = new();
        f.Prepare("wrong-pid-ready");

        (int exitCode, string output) = f.RunHelperAndWait(timeoutSeconds: 12, healthTimeoutSeconds: 1);

        Assert.Equal(1, exitCode, "PID 不匹配的 ready 标记绝不能确认更新成功；" + output);
        AssertOldVersionRestoredAndStarted(f);
        string log = File.ReadAllText(f.LogFile);
        Assert.Contains("marker process identity mismatch", log);
        Assert.Contains("health timeout", log);
        Assert.False(log.Contains("health confirmed", StringComparison.Ordinal),
            "身份不匹配的 ready 标记不得触发成功结论");
    }

    [Test]
    public void ReadyMarker_WithWrongStartTime_IsIgnored_ThenTimeoutRollsBack()
    {
        using Fixture f = new();
        f.Prepare("wrong-start-ready");

        (int exitCode, string output) = f.RunHelperAndWait(timeoutSeconds: 12, healthTimeoutSeconds: 1);

        Assert.Equal(1, exitCode, "启动时间不匹配的 ready 标记绝不能确认更新成功；" + output);
        AssertOldVersionRestoredAndStarted(f);
        string log = File.ReadAllText(f.LogFile);
        Assert.Contains("marker process identity mismatch", log);
        Assert.Contains("health timeout", log);
        Assert.False(log.Contains("health confirmed", StringComparison.Ordinal),
            "身份不匹配的 ready 标记不得触发成功结论");
    }

    [Test]
    public void FailedMarker_WithWrongPid_IsIgnored_ThenValidReadyConfirms()
    {
        using Fixture f = new();
        f.Prepare("wrong-pid-failed-then-ready");

        (int exitCode, string output) = f.RunHelperAndWait(timeoutSeconds: 10, healthTimeoutSeconds: 4);

        Assert.Equal(0, exitCode, "PID 不匹配的 failed 标记应被忽略，随后正确身份的 ready 应确认成功；" + output);
        Assert.False(File.Exists(f.OldStartedFile), "身份不匹配的 failed 标记不得触发回滚");
        Assert.False(File.Exists(f.MarkerPath));
        Assert.False(File.Exists(f.PendingPath));
        Assert.Equal("NEW-CORE", File.ReadAllText(Path.Combine(f.AppDir, "GasM.Core.dll")));
        string log = File.ReadAllText(f.LogFile);
        Assert.Contains("marker process identity mismatch", log);
        Assert.Contains("health confirmed", log);
        Assert.False(log.Contains("reported initialization failure", StringComparison.Ordinal),
            "身份不匹配的 failed 标记不得触发失败结论");
    }

    [Test]
    public void FailedMarker_WithWrongStartTime_IsIgnored_ThenValidReadyConfirms()
    {
        using Fixture f = new();
        f.Prepare("wrong-start-failed-then-ready");

        (int exitCode, string output) = f.RunHelperAndWait(timeoutSeconds: 10, healthTimeoutSeconds: 4);

        Assert.Equal(0, exitCode, "启动时间不匹配的 failed 标记应被忽略，随后正确身份的 ready 应确认成功；" + output);
        Assert.False(File.Exists(f.OldStartedFile), "身份不匹配的 failed 标记不得触发回滚");
        Assert.False(File.Exists(f.MarkerPath));
        Assert.False(File.Exists(f.PendingPath));
        Assert.Equal("NEW-CORE", File.ReadAllText(Path.Combine(f.AppDir, "GasM.Core.dll")));
        string log = File.ReadAllText(f.LogFile);
        Assert.Contains("marker process identity mismatch", log);
        Assert.Contains("health confirmed", log);
        Assert.False(log.Contains("reported initialization failure", StringComparison.Ordinal),
            "身份不匹配的 failed 标记不得触发失败结论");
    }

    [Test]
    public void DuplicateHelperForSameUpdate_IsRejected_WithoutInterferingWithOwner()
    {
        using Fixture f = new();
        f.Prepare("delayed");
        Process first = f.StartHelper(healthTimeoutSeconds: 8);
        try
        {
            Assert.True(f.WaitUntil(() => File.Exists(f.NewStartedFile), 6000),
                "第一个辅助进程应完成交换并启动新版本");

            (int duplicateExit, string duplicateOutput) = f.RunHelperAndWait(timeoutSeconds: 5);

            Assert.Equal(2, duplicateExit, "同一更新令牌的重复辅助进程必须直接退出；" + duplicateOutput);
            Assert.Contains("duplicate helper", File.ReadAllText(f.LogFile));
            int firstExit = f.Finish(first, 8000);
            Assert.Equal(0, firstExit, "重复辅助进程不得干扰首个辅助进程的健康确认");
            Assert.Equal("NEW-CORE", File.ReadAllText(Path.Combine(f.AppDir, "GasM.Core.dll")));
            Assert.False(File.Exists(f.OldStartedFile));
            Assert.False(File.Exists(f.PendingPath));
            Assert.True(Directory.Exists(f.BackupDir));
        }
        finally
        {
            if (!first.HasExited) { try { first.Kill(); } catch { } }
            first.Dispose();
        }
    }

    [Test]
    public void HelperKilledBeforeConfirmation_PreservesBackupAndPendingState_RecoveryHelperRestoresOldVersion()
    {
        using Fixture f = new();
        f.Prepare("hang");
        Process firstHelper = f.StartHelper(healthTimeoutSeconds: 60);
        try
        {
            Assert.True(f.WaitUntil(() => File.Exists(f.NewStartedFile), 6000), "辅助进程应已启动新版本");
            int newPid = int.Parse(File.ReadAllText(f.NewPidFile).Trim(), CultureInfo.InvariantCulture);
            long newStartTicks;
            using (Process newProc = Process.GetProcessById(newPid))
                newStartTicks = newProc.StartTime.ToUniversalTime().Ticks;
            firstHelper.Kill();
            Assert.True(firstHelper.WaitForExit(5000), "应成功模拟辅助进程异常退出");

            // 辅助进程异常退出后：新版本尚未确认，旧备份、待确认状态、日志与运行中的异常新进程现场都必须保留。
            Assert.False(File.Exists(f.MarkerPath), "未就绪的新进程不应产生 ready 标记");
            Assert.True(File.Exists(Path.Combine(f.BackupDir, "GasM.App.exe")), "辅助进程异常退出不得丢失旧版本备份");
            UpdatePendingState? pending = UpdateHealthHandshake.TryReadPendingState(f.PendingPath);
            Assert.NotNull(pending);
            Assert.Equal(f.Token, pending!.Token);
            Assert.Equal("launching", pending.Phase);
            Assert.Contains("health", File.ReadAllText(f.LogFile));

            // 由应用/恢复辅助进程接续：等待或终止异常新进程 → 回滚 → 重启旧版本。
            Process recovery = f.StartHelper(healthTimeoutSeconds: 20, appPid: newPid, appStartTimeUtcTicks: newStartTicks,
                recoverOnly: true);
            Thread.Sleep(250);
            try { Process.GetProcessById(newPid).Kill(); } catch { }
            int recoveryExit = f.Finish(recovery, 15000);
            Assert.Equal(1, recoveryExit, "恢复辅助进程完成回滚后应返回非零（更新未成功）");
            AssertOldVersionRestoredAndStarted(f);
            Assert.False(File.Exists(f.PendingPath), "回滚并成功重启旧版本后清理待确认状态");
            Assert.True(File.Exists(Path.Combine(f.BackupDir, "GasM.App.exe")), "回滚后仍保留备份");
            Assert.Contains("rolling back from backup", File.ReadAllText(f.LogFile));
        }
        finally
        {
            if (!firstHelper.HasExited) { try { firstHelper.Kill(); } catch { } }
            firstHelper.Dispose();
        }
    }

    [Test]
    public void RollbackFailure_PreservesBackupPendingStateAndExplicitLog_DoesNotRelaunchOld()
    {
        using Fixture f = new();
        f.Prepare("crash");
        string lockedBackupFile = Path.Combine(f.BackupDir, "data", "config.txt");
        using (FileStream _ = new(lockedBackupFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            (int exitCode, string output) = f.RunHelperAndWait(timeoutSeconds: 8, healthTimeoutSeconds: 2);
            Assert.Equal(1, exitCode, "回滚失败必须返回失败；" + output);
        }

        Assert.True(Directory.Exists(f.BackupDir), "回滚失败时绝不能删除旧版本备份");
        Assert.Equal("OLD-APP", File.ReadAllText(Path.Combine(f.BackupDir, "GasM.App.exe")));
        Assert.Equal("OLD-CONFIG", File.ReadAllText(Path.Combine(f.BackupDir, "data", "config.txt")));
        Assert.True(File.Exists(f.PendingPath), "回滚失败必须保留待恢复状态，供后续诊断/恢复");
        UpdatePendingState? pending = UpdateHealthHandshake.TryReadPendingState(f.PendingPath);
        Assert.NotNull(pending);
        Assert.Equal("rollback_failed", pending!.Phase);
        Assert.True(!string.IsNullOrWhiteSpace(pending.Error), "回滚失败状态应记录错误原因");
        Assert.False(File.Exists(f.OldStartedFile), "回滚失败时不得启动可能处于新旧混杂状态的应用");
        string log = File.ReadAllText(f.LogFile);
        Assert.Contains("rollback failed", log);
        Assert.Contains("backup preserved", log);
    }

    [Test]
    public void WatchOnly_AttachedToAlreadyRunningNewApp_AcceptsReadyMarkerAndCleansState()
    {
        using Fixture f = new();
        f.Prepare("delayed", phase: "launching", helperPid: int.MaxValue - 1);
        f.ReplaceAppWithNewPayload();
        Process newProc = f.StartFakeNewProcess();
        long startTicks;
        using (Process p = Process.GetProcessById(newProc.Id))
            startTicks = p.StartTime.ToUniversalTime().Ticks;

        Process watcher = f.StartHelper(healthTimeoutSeconds: 6, appPid: newProc.Id,
            appStartTimeUtcTicks: startTicks, watchOnly: true);
        int exit = f.Finish(watcher, 12000);

        Assert.Equal(0, exit, "原辅助进程异常退出但新版本已正常启动时，看护辅助进程应确认健康");
        Assert.Equal("NEW-CORE", File.ReadAllText(Path.Combine(f.AppDir, "GasM.Core.dll")));
        Assert.False(File.Exists(f.MarkerPath));
        Assert.False(File.Exists(f.PendingPath));
        Assert.False(File.Exists(f.OldStartedFile), "健康确认成功不应回滚/启动旧版本");
        Assert.True(Directory.Exists(f.BackupDir), "看护确认成功后仍保留旧版本备份");
    }

    [Test]
    public void WatchOnly_WrongPidReadyMarker_IsIgnored_ThenTimeoutRollsBack()
    {
        using Fixture f = new();
        f.Prepare("wrong-pid-ready", phase: "launching", helperPid: int.MaxValue - 1);
        f.ReplaceAppWithNewPayload();
        Process newProc = f.StartFakeNewProcess();
        long startTicks;
        using (Process p = Process.GetProcessById(newProc.Id))
            startTicks = p.StartTime.ToUniversalTime().Ticks;
        Assert.True(f.WaitUntil(() => File.Exists(f.MarkerPath), 5000), "伪新进程应已写出错误身份标记");

        Process watcher = f.StartHelper(healthTimeoutSeconds: 1, appPid: newProc.Id,
            appStartTimeUtcTicks: startTicks, watchOnly: true);
        int exit = f.Finish(watcher, 15000);

        Assert.Equal(1, exit, "WatchOnly 也不得接受 PID 不匹配的 ready 标记");
        Assert.False(IsProcessRunning(newProc.Id), "看护超时未确认必须终止异常新进程");
        AssertOldVersionRestoredAndStarted(f);
        string log = File.ReadAllText(f.LogFile);
        Assert.Contains("watch-only started", log);
        Assert.Contains("marker process identity mismatch", log);
        Assert.Contains("health timeout", log);
        Assert.False(log.Contains("health confirmed", StringComparison.Ordinal));
    }

    [Test]
    public void WatchOnly_WrongStartTimeReadyMarker_IsIgnored_ThenTimeoutRollsBack()
    {
        using Fixture f = new();
        f.Prepare("wrong-start-ready", phase: "launching", helperPid: int.MaxValue - 1);
        f.ReplaceAppWithNewPayload();
        Process newProc = f.StartFakeNewProcess();
        long startTicks;
        using (Process p = Process.GetProcessById(newProc.Id))
            startTicks = p.StartTime.ToUniversalTime().Ticks;
        Assert.True(f.WaitUntil(() => File.Exists(f.MarkerPath), 5000), "伪新进程应已写出错误身份标记");

        Process watcher = f.StartHelper(healthTimeoutSeconds: 1, appPid: newProc.Id,
            appStartTimeUtcTicks: startTicks, watchOnly: true);
        int exit = f.Finish(watcher, 15000);

        Assert.Equal(1, exit, "WatchOnly 也不得接受启动时间不匹配的 ready 标记");
        Assert.False(IsProcessRunning(newProc.Id), "看护超时未确认必须终止异常新进程");
        AssertOldVersionRestoredAndStarted(f);
        string log = File.ReadAllText(f.LogFile);
        Assert.Contains("watch-only started", log);
        Assert.Contains("marker process identity mismatch", log);
        Assert.Contains("health timeout", log);
        Assert.False(log.Contains("health confirmed", StringComparison.Ordinal));
    }

    [Test]
    public void WatchOnly_NewAppHangs_TimeoutKillsItAndRestoresRelaunchesOldVersion()
    {
        using Fixture f = new();
        f.Prepare("hang", phase: "launching", helperPid: int.MaxValue - 1);
        f.ReplaceAppWithNewPayload();
        Process newProc = f.StartFakeNewProcess();
        int newPid = newProc.Id;
        long startTicks;
        using (Process p = Process.GetProcessById(newPid))
            startTicks = p.StartTime.ToUniversalTime().Ticks;

        Process watcher = f.StartHelper(healthTimeoutSeconds: 1, appPid: newPid,
            appStartTimeUtcTicks: startTicks, watchOnly: true);
        int exit = f.Finish(watcher, 15000);

        Assert.Equal(1, exit, "看护超时未确认必须回滚并返回失败");
        Assert.False(IsProcessRunning(newPid), "看护必须终止未确认健康的异常新进程");
        AssertOldVersionRestoredAndStarted(f);
        string log = File.ReadAllText(f.LogFile);
        Assert.Contains("watch-only started", log);
        Assert.Contains("health timeout", log);
    }

    private static void AssertOldVersionRestoredAndStarted(Fixture f)
    {
        AssertOldVersionRestored(f);
        Assert.True(f.WaitUntil(() => File.Exists(f.OldStartedFile), 3000),
            "回滚后必须尝试并成功重新启动旧版本（旧版本启动标记缺失）");
        Assert.Contains("OLD-STARTED", File.ReadAllText(f.OldStartedFile));
    }

    private static void AssertOldVersionRestored(Fixture f)
    {
        Assert.Equal("OLD-APP", File.ReadAllText(Path.Combine(f.AppDir, "GasM.App.exe")));
        Assert.Equal("OLD-CORE", File.ReadAllText(Path.Combine(f.AppDir, "GasM.Core.dll")));
        Assert.Equal("OLD-CONFIG", File.ReadAllText(Path.Combine(f.AppDir, "data", "config.txt")));
        Assert.Equal("OLD-ONLY", File.ReadAllText(Path.Combine(f.AppDir, "old-only.txt")));
        Assert.False(File.Exists(Path.Combine(f.AppDir, "new-only.txt")), "回滚必须清除新版本新增文件");
        Assert.False(File.Exists(f.MarkerPath), "回滚成功后应清理本次健康标记");
    }

    private static bool IsProcessRunning(int pid)
    {
        try
        {
            using Process p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch { return false; }
    }

    /// <summary>独立真实临时沙盒：旧/新版本文件树、真实辅助脚本与可配置行为的新旧进程替身。</summary>
    private sealed class Fixture : IDisposable
    {
        public string Root { get; }
        public string AppDir { get; }
        public string UpdatesDir { get; }
        public string BackupDir { get; }
        public string StagingDir { get; }
        public string Token { get; } = Guid.NewGuid().ToString("N");
        public string MarkerPath { get; }
        public string PendingPath { get; }
        public string LogFile { get; }
        public string ScriptPath { get; }
        public string NewStartedFile { get; }
        public string NewPidFile { get; }
        public string OldStartedFile { get; }
        public string FakeNewScript { get; }
        public string FakeOldScript { get; }
        private readonly List<Process> _started = new();

        public Fixture()
        {
            Root = Path.Combine(Path.GetTempPath(), "gasM-health-helper-" + Guid.NewGuid().ToString("N"), "root with spaces");
            AppDir = Path.Combine(Root, "app");
            UpdatesDir = Path.Combine(Root, "updates");
            BackupDir = Path.Combine(UpdatesDir, "backup", "prev");
            StagingDir = Path.Combine(UpdatesDir, "staging", "payload");
            MarkerPath = Path.Combine(UpdatesDir, "health", Token + ".json");
            PendingPath = Path.Combine(UpdatesDir, "pending-update.json");
            LogFile = Path.Combine(UpdatesDir, "install.log");
            ScriptPath = Path.Combine(UpdatesDir, "apply_update.ps1");
            NewStartedFile = Path.Combine(Root, "new-started.txt");
            NewPidFile = Path.Combine(Root, "new.pid");
            OldStartedFile = Path.Combine(Root, "old-started.txt");
            FakeNewScript = Path.Combine(Root, "fake_new_app.ps1");
            FakeOldScript = Path.Combine(Root, "fake_old_app.ps1");

            Directory.CreateDirectory(Path.Combine(AppDir, "data"));
            Directory.CreateDirectory(Path.Combine(AppDir, "updates"));
            File.WriteAllText(Path.Combine(AppDir, "updates", "marker.txt"), "KEEP-UPDATES");
            File.WriteAllText(Path.Combine(AppDir, "GasM.App.exe"), "OLD-APP");
            File.WriteAllText(Path.Combine(AppDir, "GasM.Core.dll"), "OLD-CORE");
            File.WriteAllText(Path.Combine(AppDir, "data", "config.txt"), "OLD-CONFIG");
            File.WriteAllText(Path.Combine(AppDir, "old-only.txt"), "OLD-ONLY");

            Directory.CreateDirectory(Path.Combine(StagingDir, "data"));
            File.WriteAllText(Path.Combine(StagingDir, "GasM.App.exe"), "NEW-APP");
            File.WriteAllText(Path.Combine(StagingDir, "GasM.Core.dll"), "NEW-CORE");
            File.WriteAllText(Path.Combine(StagingDir, "data", "config.txt"), "NEW-CONFIG");
            File.WriteAllText(Path.Combine(StagingDir, "new-only.txt"), "NEW-ONLY");

            UpdateInstaller.CopyDirectoryTree(AppDir, BackupDir, skipDirectoryNames: new[] { "updates" });
            Directory.CreateDirectory(UpdatesDir);
            File.WriteAllText(ScriptPath, UpdateInstaller.BuildApplyScript(), new UTF8Encoding(true));
            File.WriteAllText(FakeOldScript,
                "$p = Get-Process -Id $PID\r\n" +
                "[IO.File]::WriteAllText('" + PsStringLiteral(OldStartedFile) + "', 'OLD-STARTED pid=' + $p.Id, (New-Object Text.UTF8Encoding($false)))\r\n" +
                "Start-Sleep -Milliseconds 200\r\n" +
                "exit 0\r\n", new UTF8Encoding(true));
        }

        public void Prepare(string behavior, bool writePending = true, string phase = "prepared", int helperPid = 0)
        {
            File.WriteAllText(FakeNewScript, BuildFakeNewScript(behavior), new UTF8Encoding(true));
            if (!writePending) return;
            UpdateHealthHandshake.WritePendingStateAtomic(PendingPath, new UpdatePendingState
            {
                Token = Token,
                Phase = phase,
                AppDir = AppDir,
                BackupDir = BackupDir,
                StagingAppDir = StagingDir,
                AppExe = Path.Combine(AppDir, "GasM.App.exe"),
                HealthMarker = MarkerPath,
                PendingState = PendingPath,
                ScriptPath = ScriptPath,
                HelperPid = helperPid,
                CreatedAtUtc = DateTime.UtcNow.ToString("O"),
                UpdatedAtUtc = DateTime.UtcNow.ToString("O"),
            });
        }

        /// <summary>模拟辅助进程已完成交换、但已异常退出时的新版本磁盘现场。</summary>
        public void ReplaceAppWithNewPayload()
        {
            Directory.Delete(AppDir, recursive: true);
            UpdateInstaller.CopyDirectoryTree(StagingDir, AppDir);
            Directory.CreateDirectory(Path.Combine(AppDir, "updates"));
            File.WriteAllText(Path.Combine(AppDir, "updates", "marker.txt"), "KEEP-UPDATES");
        }

        public Process StartFakeNewProcess()
        {
            string newPrefix = "-NoProfile -ExecutionPolicy Bypass -File " + "\"" + FakeNewScript + "\"";
            string healthArgs = "--update-health-ready " + PsQuote(MarkerPath) +
                " --update-health-token " + PsQuote(Token) +
                " --update-health-state " + PsQuote(PendingPath);
            var psi = new ProcessStartInfo
            {
                FileName = PowerShellExe,
                Arguments = newPrefix + " " + healthArgs,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Root,
            };
            Process p = Process.Start(psi) ?? throw new AssertionException("无法启动模拟新版本进程");
            _started.Add(p);
            return p;
        }

        private string BuildFakeNewScript(string behavior)
        {
            string template = """
                $ErrorActionPreference = 'Stop'
                $raw = @($args)
                $ready = $null
                $token = $null
                for ($i = 0; $i -lt $raw.Count; $i++) {
                    if ($raw[$i] -eq '--update-health-ready' -and ($i + 1) -lt $raw.Count) { $ready = $raw[$i + 1]; $i++ }
                    elseif ($raw[$i] -eq '--update-health-token' -and ($i + 1) -lt $raw.Count) { $token = $raw[$i + 1]; $i++ }
                }
                $proc = Get-Process -Id $PID
                $startTicks = $proc.StartTime.ToUniversalTime().Ticks
                [IO.File]::WriteAllText('__NEW_STARTED__', 'NEW-STARTED pid=' + $PID, (New-Object Text.UTF8Encoding($false)))
                [IO.File]::WriteAllText('__NEW_PID__', [string]$PID, (New-Object Text.UTF8Encoding($false)))
                $behavior = '__BEHAVIOR__'
                if ($behavior -eq 'crash') { exit 23 }
                if ($behavior -eq 'hang') { Start-Sleep -Seconds 120; exit 0 }
                if ($behavior -eq 'delayed') { Start-Sleep -Milliseconds 900 }
                if (-not $ready -or -not $token) { exit 91 }
                $dir = Split-Path -Parent $ready
                if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
                $markerPid = $PID
                $markerStartTicks = $startTicks
                if ($behavior -eq 'wrong-pid-ready' -or $behavior -eq 'wrong-pid-failed-then-ready') { $markerPid = $PID + 1 }
                if ($behavior -eq 'wrong-start-ready' -or $behavior -eq 'wrong-start-failed-then-ready') { $markerStartTicks = $startTicks + 1 }
                $marker = [ordered]@{ status = 'ready'; token = $token; pid = $markerPid; processStartTimeUtcTicks = $markerStartTicks; confirmedAtUtc = (Get-Date).ToUniversalTime().ToString('o') }
                if ($behavior -eq 'wrong-pid-ready' -or $behavior -eq 'wrong-start-ready') {
                    [IO.File]::WriteAllText($ready, ($marker | ConvertTo-Json -Compress), (New-Object Text.UTF8Encoding($false)))
                    Start-Sleep -Seconds 120
                    exit 0
                }
                if ($behavior -eq 'wrong-pid-failed-then-ready' -or $behavior -eq 'wrong-start-failed-then-ready') {
                    $forged = [ordered]@{ status = 'failed'; token = $token; pid = $markerPid; processStartTimeUtcTicks = $markerStartTicks; error = 'forged initialization failure' }
                    [IO.File]::WriteAllText($ready, ($forged | ConvertTo-Json -Compress), (New-Object Text.UTF8Encoding($false)))
                    Start-Sleep -Milliseconds 700
                    $marker.pid = $PID
                    $marker.processStartTimeUtcTicks = $startTicks
                    [IO.File]::WriteAllText($ready, ($marker | ConvertTo-Json -Compress), (New-Object Text.UTF8Encoding($false)))
                    exit 0
                }
                if ($behavior -eq 'fail') {
                    $marker.status = 'failed'
                    $marker.error = 'simulated initialization failure'
                    $json = $marker | ConvertTo-Json -Compress
                    [IO.File]::WriteAllText($ready, $json, (New-Object Text.UTF8Encoding($false)))
                    Start-Sleep -Seconds 30
                    exit 41
                }
                $json = $marker | ConvertTo-Json -Compress
                [IO.File]::WriteAllText($ready, $json, (New-Object Text.UTF8Encoding($false)))
                if ($behavior -eq 'ready-clears-pending') {
                    $pendingFile = '__PENDING__'
                    if (Test-Path -LiteralPath $pendingFile) { Remove-Item -LiteralPath $pendingFile -Force }
                }
                exit 0
                """;
            return template.Replace("__NEW_STARTED__", PsStringLiteral(NewStartedFile))
                .Replace("__NEW_PID__", PsStringLiteral(NewPidFile))
                .Replace("__PENDING__", PsStringLiteral(PendingPath))
                .Replace("__BEHAVIOR__", behavior);
        }

        public Process StartHelper(int healthTimeoutSeconds = 5, int appPid = 0, long appStartTimeUtcTicks = 0,
            bool recoverOnly = false, bool watchOnly = false)
        {
            _lastOutput = "";
            string newPrefix = "-NoProfile -ExecutionPolicy Bypass -File " + "\"" + FakeNewScript + "\"";
            string oldPrefix = "-NoProfile -ExecutionPolicy Bypass -File " + "\"" + FakeOldScript + "\"";
            string args = "-NoProfile -ExecutionPolicy Bypass -File " + PsQuote(ScriptPath) +
                " -AppDir " + PsQuote(AppDir) +
                " -StagingAppDir " + PsQuote(StagingDir) +
                " -BackupDir " + PsQuote(BackupDir) +
                " -AppPid " + (appPid == 0 ? int.MaxValue - 1 : appPid).ToString(CultureInfo.InvariantCulture) +
                " -AppStartTimeUtcTicks " + appStartTimeUtcTicks.ToString(CultureInfo.InvariantCulture) +
                " -AppExe " + PsQuote(PowerShellExe) +
                " -LogFile " + PsQuote(LogFile) +
                " -SkipDirName " + PsQuote("updates") +
                " -UpdateToken " + PsQuote(Token) +
                " -HealthMarker " + PsQuote(MarkerPath) +
                " -PendingState " + PsQuote(PendingPath) +
                " -HealthTimeoutSeconds " + healthTimeoutSeconds.ToString(CultureInfo.InvariantCulture) +
                " -AppArguments " + PsQuote(newPrefix) +
                " -RollbackAppArguments " + PsQuote(oldPrefix) +
                (recoverOnly ? " -RecoverOnly" : "") +
                (watchOnly ? " -WatchOnly" : "");
            var psi = new ProcessStartInfo
            {
                FileName = PowerShellExe,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Root,
            };
            Process p = Process.Start(psi) ?? throw new AssertionException("无法启动真实 PowerShell 辅助进程");
            _started.Add(p);
            return p;
        }

        public (int ExitCode, string Output) RunHelperAndWait(int timeoutSeconds, int healthTimeoutSeconds = 3)
        {
            Process p = StartHelper(healthTimeoutSeconds, recoverOnly: false);
            int exit = Finish(p, timeoutSeconds * 1000);
            return (exit, _lastOutput);
        }

        public int Finish(Process p, int timeoutMs)
        {
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(); } catch { }
                throw new AssertionException($"辅助进程在 {timeoutMs} ms 内未退出；log={ReadLogIfExists()}");
            }
            string stdout = p.StandardOutput.ReadToEnd();
            string stderr = p.StandardError.ReadToEnd();
            if (!string.IsNullOrWhiteSpace(stderr))
                _lastOutput += stderr + Environment.NewLine;
            _lastOutput += stdout;
            _lastOutput += " [exit=" + p.ExitCode + "]";
            return p.ExitCode;
        }

        private string _lastOutput = "";

        public bool WaitUntil(Func<bool> condition, int timeoutMs)
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (condition()) return true;
                Thread.Sleep(50);
            }
            return condition();
        }

        public string ReadLogIfExists() => File.Exists(LogFile) ? File.ReadAllText(LogFile) : "<no log>";

        public void Dispose()
        {
            foreach (Process p in _started)
            {
                try { if (!p.HasExited) p.Kill(); } catch { }
                try { p.Dispose(); } catch { }
            }
            try
            {
                if (File.Exists(NewPidFile) &&
                    int.TryParse(File.ReadAllText(NewPidFile).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int fakePid))
                {
                    try { using Process fake = Process.GetProcessById(fakePid); if (!fake.HasExited) fake.Kill(); } catch { }
                }
            }
            catch { }
            for (int i = 0; i < 5; i++)
            {
                try { if (Directory.Exists(Root)) Directory.Delete(Path.GetDirectoryName(Root)!, true); break; }
                catch { Thread.Sleep(150); }
            }
        }

        // Windows PowerShell -File 需要标准双引号参数；内嵌双引号（测试用 AppArguments）按 Windows 命令行规则转义。
        private static string PsQuote(string value) => "\"" + value.Replace("\"", "\\\"") + "\"";
        private static string PsStringLiteral(string value) => value.Replace("'", "''");
    }
}
