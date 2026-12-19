using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using GasM.Core.Update;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// 更新安装器测试，分两层：
/// 1) 编排层（InstallZipAsync）：真实 ZIP/目录/文件操作 + 注入辅助进程启动器替身（绝不真启动 powershell），
///    验证安装全程不触碰运行中的应用目录、备份完整、脚本含回滚分支、各类失败不破坏当前版本。
/// 2) 保护层（BuildApplyScript 生成的脚本）：真实文件系统测试——用 powershell.exe 对真实临时目录实际运行辅助脚本，
///    验证旧版本遗留文件清理、部分安装失败回滚（恢复备份并清除新增文件）、重启失败强制回滚。
/// 注意：测试运行器对每个测试类复用同一实例，故每个测试方法自建独立沙盒（Sandbox），互不污染。
/// </summary>
public sealed class UpdateInstallerTests
{
    private static UpdateVersion V(string text)
    {
        Assert.True(UpdateVersion.TryParse(text, out UpdateVersion v));
        return v;
    }

    [Test]
    public async Task InstallZip_HappyPath_SchedulesRestart_WithoutTouchingRunningApp()
    {
        using Sandbox box = new();
        byte[] zip = BuildInstallZip();
        string zipPath = Path.Combine(box.Root, "package.zip");
        File.WriteAllBytes(zipPath, zip);

        List<ProcessStartInfo> launched = new();
        int shutdownCalls = 0;
        var installer = new UpdateInstaller(box.AppDir, box.UpdatesDir, psi => launched.Add(psi));

        UpdateInstallResult result = await installer.InstallZipAsync(zipPath, V("2.0.0"), () => shutdownCalls++);

        // 1) 结果与重启调度
        Assert.Equal(UpdateInstallOutcome.RestartScheduled, result.Outcome, result.Message);
        Assert.NotNull(result.BackupPath);
        Assert.Equal(1, shutdownCalls, "辅助进程启动后必须请求应用退出");
        Assert.Equal(1, launched.Count, "辅助进程应被启动一次");

        // 2) 运行中的应用目录绝未被触碰（进程内不覆盖运行中文件）
        Assert.Equal("OLD-APP", File.ReadAllText(Path.Combine(box.AppDir, "GasM.App.exe")));
        Assert.Equal("OLD-CONFIG", File.ReadAllText(Path.Combine(box.AppDir, "data", "config.txt")));

        // 3) 备份完整（含子目录；updates 目录自身被跳过）
        string backup = result.BackupPath!;
        Assert.True(Directory.Exists(backup));
        Assert.Equal("OLD-APP", File.ReadAllText(Path.Combine(backup, "GasM.App.exe")));
        Assert.Equal("OLD-CONFIG", File.ReadAllText(Path.Combine(backup, "data", "config.txt")));
        Assert.False(Directory.Exists(Path.Combine(backup, "updates")), "备份必须跳过 updates 目录自身");

        // 4) staging 已解压且载荷根可定位
        string staging = Directory.GetDirectories(installer.StagingRoot).Single();
        string extractRoot = Path.Combine(staging, "app");
        Assert.Equal("NEW-APP", File.ReadAllText(Path.Combine(extractRoot, "GasM.App.exe")));
        Assert.Equal("NEW-CONFIG", File.ReadAllText(Path.Combine(extractRoot, "data", "config.txt")));
        string? payloadRoot = UpdateInstaller.LocatePayloadRoot(extractRoot);
        Assert.NotNull(payloadRoot);
        Assert.Equal(extractRoot, payloadRoot);

        // 5) 辅助脚本：等待 PID、交换、失败回滚、成功重启、写日志
        string script = File.ReadAllText(Path.Combine(staging, "apply_update.ps1"));
        Assert.Contains("$AppPid", script);
        Assert.Contains("Test-AppIdentity $AppPid $AppStartTimeUtcTicks", script);
        Assert.Contains("$AppStartTimeUtcTicks", script);
        Assert.Contains("Copy-Tree $StagingAppDir $AppDir", script);
        Assert.Contains("Copy-Tree $BackupDir $AppDir", script, "脚本必须包含从备份回滚的分支");
        Assert.Contains("Start-Process -FilePath $AppExe", script);
        Assert.Contains("exit 1", script);
        Assert.Contains(box.AppDir, launched[0].Arguments);
        Assert.Contains(backup, launched[0].Arguments);
        Assert.Contains("-UpdateToken", launched[0].Arguments);
        Assert.Contains("-HealthMarker", launched[0].Arguments);
        Assert.Contains("-PendingState", launched[0].Arguments);
        Assert.Contains("-AppStartTimeUtcTicks", launched[0].Arguments);
        Assert.Contains("-HealthTimeoutSeconds " + UpdateHealthHandshake.DefaultHealthTimeoutSeconds,
            launched[0].Arguments);
        Assert.True(File.Exists(installer.PendingStatePath), "必须写入待确认更新状态供新版本确认健康");
        UpdatePendingState? pending = UpdateHealthHandshake.TryReadPendingState(installer.PendingStatePath);
        Assert.NotNull(pending);
        Assert.Equal("prepared", pending!.Phase);
        Assert.Equal(installer.HealthRoot, Path.GetDirectoryName(pending.HealthMarker));
        Assert.Equal(backup, pending.BackupDir);
        Assert.Equal(payloadRoot, pending.StagingAppDir);
        Assert.Contains(pending.Token, launched[0].Arguments);
        Assert.Contains(pending.HealthMarker, launched[0].Arguments);

        // 6) 安装日志记录关键阶段
        Assert.True(File.Exists(installer.LogFilePath));
        string log = File.ReadAllText(installer.LogFilePath);
        Assert.Contains("install-start", log);
        Assert.Contains("helper-launched", log);
        Assert.Contains(pending.Token, log);
    }

    [Test]
    public async Task InstallZip_MissingExe_Fails_AndCleansStaging_KeepsAppUntouched()
    {
        using Sandbox box = new();
        // 包结构不符：没有 GasM.App.exe
        byte[] zip = BuildZip(("readme.txt", "not an app package"));
        string zipPath = Path.Combine(box.Root, "bad-package.zip");
        File.WriteAllBytes(zipPath, zip);

        var installer = new UpdateInstaller(box.AppDir, box.UpdatesDir, _ => { });
        UpdateInstallResult result = await installer.InstallZipAsync(zipPath, V("2.0.0"), () => { });

        Assert.Equal(UpdateInstallOutcome.Failed, result.Outcome);
        Assert.Contains("GasM.App.exe", result.Message ?? "");
        Assert.Equal("OLD-APP", File.ReadAllText(Path.Combine(box.AppDir, "GasM.App.exe")), "失败时当前版本必须原样");
        Assert.Empty(Directory.GetDirectories(installer.StagingRoot), "结构不符的 staging 必须清理");
        Assert.True(!Directory.Exists(installer.BackupRoot) ||
                    Directory.GetDirectories(installer.BackupRoot).Length == 0,
            "结构不符时不应留下备份");
    }

    [Test]
    public async Task InstallZip_ZipSlipEntry_Rejected_AndNothingEscapes()
    {
        using Sandbox box = new();
        // zip-slip 攻击包：条目路径越界到应用目录之外
        byte[] zip;
        using (MemoryStream ms = new())
        {
            using (ZipArchive archive = new ZipArchive(ms, ZipArchiveMode.Create, true))
            {
                ZipArchiveEntry good = archive.CreateEntry("GasM.App.exe");
                using (Stream s = good.Open()) s.Write(Encoding.UTF8.GetBytes("NEW-APP"), 0, 7);
                ZipArchiveEntry evil = archive.CreateEntry("../evil.txt");
                using (Stream s2 = evil.Open()) s2.Write(Encoding.UTF8.GetBytes("pwned"), 0, 5);
            }
            zip = ms.ToArray();
        }
        string zipPath = Path.Combine(box.Root, "slip.zip");
        File.WriteAllBytes(zipPath, zip);

        var installer = new UpdateInstaller(box.AppDir, box.UpdatesDir, _ => { });
        UpdateInstallResult result = await installer.InstallZipAsync(zipPath, V("2.0.0"), () => { });

        Assert.Equal(UpdateInstallOutcome.Failed, result.Outcome);
        Assert.False(File.Exists(Path.Combine(box.Root, "evil.txt")), "越界文件绝不得落盘");
        Assert.Equal("OLD-APP", File.ReadAllText(Path.Combine(box.AppDir, "GasM.App.exe")));
    }

    [Test]
    public async Task InstallZip_RootedEntry_Rejected()
    {
        using Sandbox box = new();
        byte[] zip;
        using (MemoryStream ms = new())
        {
            using (ZipArchive archive = new ZipArchive(ms, ZipArchiveMode.Create, true))
            {
                ZipArchiveEntry entry = archive.CreateEntry("/abs/evil.txt");
                using Stream s = entry.Open();
                s.Write(Encoding.UTF8.GetBytes("pwned"), 0, 5);
            }
            zip = ms.ToArray();
        }
        string zipPath = Path.Combine(box.Root, "rooted.zip");
        File.WriteAllBytes(zipPath, zip);

        UpdateInstaller installer = new(box.AppDir, box.UpdatesDir, _ => { });
        UpdateInstallResult result = await installer.InstallZipAsync(zipPath, V("2.0.0"), () => { });
        Assert.Equal(UpdateInstallOutcome.Failed, result.Outcome);
    }

    [Test]
    public async Task InstallZip_LauncherFailure_Fails_AndCleansUp()
    {
        using Sandbox box = new();
        byte[] zip = BuildInstallZip();
        string zipPath = Path.Combine(box.Root, "package2.zip");
        File.WriteAllBytes(zipPath, zip);

        var installer = new UpdateInstaller(box.AppDir, box.UpdatesDir,
            _ => throw new InvalidOperationException("simulated launch failure"));
        UpdateInstallResult result = await installer.InstallZipAsync(zipPath, V("2.0.0"), () => { });

        Assert.Equal(UpdateInstallOutcome.Failed, result.Outcome);
        Assert.Contains("辅助进程", result.Message ?? "");
        Assert.Equal("OLD-APP", File.ReadAllText(Path.Combine(box.AppDir, "GasM.App.exe")));
        Assert.Empty(Directory.GetDirectories(installer.StagingRoot), "启动失败时 staging 必须清理");
        Assert.True(!Directory.Exists(installer.BackupRoot) ||
                    Directory.GetDirectories(installer.BackupRoot).Length == 0,
            "启动失败时备份应清理（当前版本未改动，无需保留）");
        Assert.False(File.Exists(installer.PendingStatePath), "辅助进程未启动时必须清理待确认状态，不能残留 pending 阻塞下次更新");
    }

    [Test]
    public async Task InstallZip_MissingFile_Fails()
    {
        using Sandbox box = new();
        var installer = new UpdateInstaller(box.AppDir, box.UpdatesDir, _ => { });
        UpdateInstallResult result = await installer.InstallZipAsync(
            Path.Combine(box.Root, "does-not-exist.zip"), V("2.0.0"), () => { });
        Assert.Equal(UpdateInstallOutcome.Failed, result.Outcome);
    }

    [Test]
    public async Task InstallZip_PendingRecoveryState_RefusesNewInstall_AndPreservesRecoveryBasis()
    {
        using Sandbox box = new();
        byte[] zip = BuildInstallZip();
        string zipPath = Path.Combine(box.Root, "package-with-pending.zip");
        File.WriteAllBytes(zipPath, zip);
        bool launched = false;
        int shutdownCalls = 0;
        var installer = new UpdateInstaller(box.AppDir, box.UpdatesDir, _ => launched = true);
        string priorBackup = Path.Combine(installer.BackupRoot, "v2.0.0_prev_prior");
        Directory.CreateDirectory(priorBackup);
        File.WriteAllText(Path.Combine(priorBackup, "GasM.App.exe"), "PRIOR-RECOVERY-BASIS");
        string token = Guid.NewGuid().ToString("N");
        string marker = Path.Combine(installer.HealthRoot, token + ".json");
        Directory.CreateDirectory(installer.HealthRoot);
        File.WriteAllText(marker, "{\"status\":\"failed\",\"token\":\"" + token + "\"}");
        UpdateHealthHandshake.WritePendingStateAtomic(installer.PendingStatePath, new UpdatePendingState
        {
            Token = token,
            Phase = "rollback_failed",
            AppDir = box.AppDir,
            BackupDir = priorBackup,
            StagingAppDir = Path.Combine(installer.StagingRoot, "prior"),
            HealthMarker = marker,
            PendingState = installer.PendingStatePath,
        });

        UpdateInstallResult result = await installer.InstallZipAsync(zipPath, V("3.0.0"), () => shutdownCalls++);

        Assert.Equal(UpdateInstallOutcome.Failed, result.Outcome);
        Assert.False(launched, "存在未完成恢复依据时不得启动新辅助进程覆盖现场");
        Assert.Equal(0, shutdownCalls);
        Assert.Equal("OLD-APP", File.ReadAllText(Path.Combine(box.AppDir, "GasM.App.exe")));
        Assert.True(File.Exists(installer.PendingStatePath), "原有待恢复状态必须保留");
        UpdatePendingState? state = UpdateHealthHandshake.TryReadPendingState(installer.PendingStatePath);
        Assert.NotNull(state);
        Assert.Equal("rollback_failed", state!.Phase);
        Assert.Equal(token, state.Token);
        Assert.True(File.Exists(Path.Combine(priorBackup, "GasM.App.exe")), "原有恢复备份必须保留");
        Assert.True(File.Exists(marker), "原有诊断标记必须保留");
        Assert.False(Directory.Exists(installer.StagingRoot) && Directory.GetDirectories(installer.StagingRoot).Length > 0,
            "拒绝安装时不应产生新的 staging");
    }

    [Test]
    public void Handoff_ReturnsHandoffRequired()
    {
        using Sandbox box = new();
        var installer = new UpdateInstaller(box.AppDir, box.UpdatesDir, _ => { });
        UpdateInstallResult result = installer.Handoff("setup.exe", Path.Combine(box.Root, "setup.exe"));
        Assert.Equal(UpdateInstallOutcome.HandoffRequired, result.Outcome);
        Assert.Contains("手动运行", result.Message ?? "");
    }

    [Test]
    public void RestoreFromBackup_RestoresPreviousVersion()
    {
        using Sandbox box = new();
        // 构造"已损坏的新版本"目录与备份，恢复后内容必须回到备份状态
        string appDir = Path.Combine(box.Root, "restore-app");
        Directory.CreateDirectory(appDir);
        File.WriteAllText(Path.Combine(appDir, "GasM.App.exe"), "BROKEN-NEW");
        string backup = Path.Combine(box.Root, "restore-backup");
        Directory.CreateDirectory(Path.Combine(backup, "data"));
        File.WriteAllText(Path.Combine(backup, "GasM.App.exe"), "GOOD-OLD");
        File.WriteAllText(Path.Combine(backup, "data", "config.txt"), "GOOD-CONFIG");

        bool ok = UpdateInstaller.RestoreFromBackup(backup, appDir);

        Assert.True(ok);
        Assert.Equal("GOOD-OLD", File.ReadAllText(Path.Combine(appDir, "GasM.App.exe")));
        Assert.Equal("GOOD-CONFIG", File.ReadAllText(Path.Combine(appDir, "data", "config.txt")));
        Assert.False(UpdateInstaller.RestoreFromBackup(Path.Combine(box.Root, "no-such-backup"), appDir),
            "备份缺失时恢复必须返回 false");
    }

    [Test]
    public void CleanupOldArtifacts_KeepsLatestBackup_RemovesOldOnesAndStaleStaging()
    {
        using Sandbox box = new();
        var installer = new UpdateInstaller(box.AppDir, box.UpdatesDir, _ => { });
        Directory.CreateDirectory(installer.BackupRoot);
        Directory.CreateDirectory(installer.StagingRoot);

        string b1 = Path.Combine(installer.BackupRoot, "v1.0.0_prev_1");
        string b2 = Path.Combine(installer.BackupRoot, "v2.0.0_prev_2");
        string b3 = Path.Combine(installer.BackupRoot, "v3.0.0_prev_3");
        Directory.CreateDirectory(b1);
        Thread.Sleep(60);
        Directory.CreateDirectory(b2);
        Thread.Sleep(60);
        Directory.CreateDirectory(b3);

        string freshStaging = Path.Combine(installer.StagingRoot, "fresh");
        string staleStaging = Path.Combine(installer.StagingRoot, "stale");
        Directory.CreateDirectory(freshStaging);
        Directory.CreateDirectory(staleStaging);
        Directory.SetCreationTimeUtc(staleStaging, DateTime.UtcNow.AddDays(-2)); // 超过 24 小时

        int removed = installer.CleanupOldArtifacts(retainBackups: 1);

        Assert.True(Directory.Exists(b3), "最新备份必须保留（回滚依据）");
        Assert.False(Directory.Exists(b1), "更早备份应被清理");
        Assert.False(Directory.Exists(b2), "更早备份应被清理");
        Assert.True(Directory.Exists(freshStaging), "未超龄 staging 不应被误删");
        Assert.False(Directory.Exists(staleStaging), "超龄 staging 应被清理");
        Assert.Equal(3, removed);
    }

    [Test]
    public void CleanupOldArtifacts_PendingUpdate_ProtectsBackupStagingAndHealthState()
    {
        using Sandbox box = new();
        var installer = new UpdateInstaller(box.AppDir, box.UpdatesDir, _ => { });
        string backup = Path.Combine(installer.BackupRoot, "v2.0.0_prev_pending");
        string staging = Path.Combine(installer.StagingRoot, "pending");
        Directory.CreateDirectory(Path.Combine(backup, "data"));
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(backup, "GasM.App.exe"), "RECOVERY-BASIS");
        Directory.SetCreationTimeUtc(backup, DateTime.UtcNow.AddDays(-3));
        Directory.SetCreationTimeUtc(staging, DateTime.UtcNow.AddDays(-3));
        string token = Guid.NewGuid().ToString("N");
        string marker = Path.Combine(installer.HealthRoot, token + ".json");
        Directory.CreateDirectory(installer.HealthRoot);
        File.WriteAllText(marker, "{\"status\":\"ready\",\"token\":\"" + token + "\"}");
        UpdateHealthHandshake.WritePendingStateAtomic(installer.PendingStatePath, new UpdatePendingState
        {
            Token = token,
            Phase = "rollback_failed",
            AppDir = box.AppDir,
            BackupDir = backup,
            StagingAppDir = staging,
            HealthMarker = marker,
            PendingState = installer.PendingStatePath,
        });

        int removed = installer.CleanupOldArtifacts(retainBackups: 0);

        Assert.Equal(0, removed, "存在待确认/回滚失败状态时不得清理任何更新产物");
        Assert.True(Directory.Exists(backup), "恢复依据备份必须保留");
        Assert.True(File.Exists(Path.Combine(backup, "GasM.App.exe")));
        Assert.True(Directory.Exists(staging), "未完成的 staging 不应被清理");
        Assert.True(File.Exists(installer.PendingStatePath), "待恢复状态必须保留");
        Assert.True(File.Exists(marker), "诊断标记不得被清理");
    }

    [Test]
    public void BuildApplyScript_ContainsWaitSwapHealthConfirmRollbackRelaunch()
    {
        string script = UpdateInstaller.BuildApplyScript();
        Assert.Contains("param(", script);
        Assert.Contains("$ErrorActionPreference = 'Stop'", script);
        Assert.Contains("while ((Get-Date) -lt $deadline)", script, "必须等待旧应用进程退出");
        Assert.Contains("still running after 120s", script);
        Assert.Contains("Test-AppIdentity $AppPid $AppStartTimeUtcTicks", script, "旧进程需按 PID+启动时间识别");
        Assert.Contains("duplicate helper rejected", script, "重复辅助进程必须被拒绝");
        Assert.Contains("awaiting health marker", script);
        Assert.Contains("Get-HealthMarkerState", script);
        Assert.Contains("health confirmed", script, "只有收到绑定令牌的 ready 标记才可成功");
        Assert.Contains("health timeout", script, "超时未确认必须失败");
        Assert.Contains("terminating abnormal new app", script, "失败时需安全终止异常新进程");
        Assert.Contains("rolling back from backup", script);
        Assert.Contains("rollback failed", script);
        Assert.Contains("backup preserved at", script, "回滚失败必须保留备份并明确记录");
        Assert.Contains("old version relaunch issued", script);
        Assert.Contains("Start-Process -FilePath $AppExe", script);
        Assert.Contains("exit 0", script);
    }

    // ---------- 安装保护：真实文件系统测试（用 powershell.exe 实际运行辅助脚本，非脚本文本断言） ----------

    [Test]
    public void ApplyScript_RealFS_SwapSuccess_RemovesOldLeftoverFiles()
    {
        using Sandbox box = new();
        string appDir = box.AppDir;
        // 旧版本遗留文件/目录：新版本包中不含，交换后必须被清理（避免新旧混杂）
        File.WriteAllText(Path.Combine(appDir, "leftover-old.txt"), "OLD-LEFTOVER");
        Directory.CreateDirectory(Path.Combine(appDir, "oldsub"));
        File.WriteAllText(Path.Combine(appDir, "oldsub", "obsolete.dll"), "OLD-OBSOLETE");

        // 新版本载荷：GasM.App.exe 用真实 PE（hostname.exe 字节），交换后真实存在于应用目录
        string staging = Path.Combine(box.Root, "staging-payload");
        Directory.CreateDirectory(Path.Combine(staging, "data"));
        File.WriteAllBytes(Path.Combine(staging, "GasM.App.exe"), RealExeBytes());
        File.WriteAllText(Path.Combine(staging, "GasM.Core.dll"), "NEW-CORE");
        File.WriteAllText(Path.Combine(staging, "data", "config.txt"), "NEW-CONFIG");

        // 备份 = 旧版本快照（跳过 updates）
        string backup = Path.Combine(box.Root, "backup");
        UpdateInstaller.CopyDirectoryTree(appDir, backup, skipDirectoryNames: new[] { "updates" });

        string scriptPath = WriteApplyScript(box);
        // 新版本用可信的 Windows PowerShell 进程模拟：收到辅助进程令牌参数后写 ready 标记；
        // 避免从用户可写目录执行刚复制的 EXE 触发杀软云查询导致环境性延迟。
        (string token, string markerPath, string pendingPath, string fakeNewApp) = PrepareHealthContext(box, readyApp: true);
        string trustedExe = PowerShellExe;
        string newAppArgs = "-NoProfile -ExecutionPolicy Bypass -File " + Q(fakeNewApp);
        int exitCode = RunApplyScript(scriptPath, appDir, staging, backup,
            GetDeadPid(), trustedExe, Path.Combine(box.Root, "install.log"),
            token, markerPath, pendingPath, healthTimeoutSeconds: 5, appArguments: newAppArgs);

        Assert.Equal(0, exitCode, "交换+真实 ready 健康确认成功应返回 0");
        Assert.False(File.Exists(Path.Combine(appDir, "leftover-old.txt")), "旧版本遗留文件必须被清理");
        Assert.False(Directory.Exists(Path.Combine(appDir, "oldsub")), "旧版本遗留空目录必须被清理");
        Assert.Equal("NEW-CORE", File.ReadAllText(Path.Combine(appDir, "GasM.Core.dll")));
        Assert.Equal("NEW-CONFIG", File.ReadAllText(Path.Combine(appDir, "data", "config.txt")));
        Assert.True(File.Exists(Path.Combine(appDir, "updates", "marker.txt")), "updates 工作目录绝不可被误删");
        Assert.False(File.Exists(pendingPath), "健康确认成功后清理待确认状态");
        Assert.False(File.Exists(markerPath), "健康确认成功后清理本次标记");
    }

    [Test]
    public void ApplyScript_RealFS_PartialSwapFailure_RestoresBackupAndRemovesNewFiles()
    {
        using Sandbox box = new();
        string appDir = box.AppDir;

        // 新版本载荷：zzz-locked.dll 在复制期间被独占锁定 → 交换中途失败（此前已有部分新文件被复制）
        string staging = Path.Combine(box.Root, "staging-payload");
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "GasM.App.exe"), "NEW-APP");
        File.WriteAllText(Path.Combine(staging, "GasM.Core.dll"), "NEW-CORE");
        string lockedFile = Path.Combine(staging, "zzz-locked.dll");
        File.WriteAllText(lockedFile, "NEW-LOCKED");

        string backup = Path.Combine(box.Root, "backup");
        UpdateInstaller.CopyDirectoryTree(appDir, backup, skipDirectoryNames: new[] { "updates" });

        string scriptPath = WriteApplyScript(box);
        (string token, string markerPath, string pendingPath, _) = PrepareHealthContext(box, readyApp: false);
        using (FileStream lockStream = new(lockedFile, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            int exitCode = RunApplyScript(scriptPath, appDir, staging, backup,
                GetDeadPid(), Path.Combine(appDir, "GasM.App.exe"), Path.Combine(box.Root, "install.log"),
                token, markerPath, pendingPath);

            Assert.Equal(1, exitCode, "交换失败应返回 1");
            // 回滚必须恢复旧版本，并清除新版本新增的文件（不能新旧混杂）
            Assert.Equal("OLD-APP", File.ReadAllText(Path.Combine(appDir, "GasM.App.exe")), "回滚必须恢复旧版本主程序");
            Assert.Equal("OLD-CORE", File.ReadAllText(Path.Combine(appDir, "GasM.Core.dll")), "回滚必须清除新版本新增文件");
            Assert.False(File.Exists(Path.Combine(appDir, "zzz-locked.dll")), "复制失败的新文件不得残留");
            Assert.Contains("swap failed", File.ReadAllText(Path.Combine(box.Root, "install.log")));
            Assert.True(File.Exists(Path.Combine(backup, "GasM.App.exe")), "已有安装回滚路径同样保留备份");
        }
    }

    [Test]
    public void ApplyScript_RealFS_RelLaunchFailure_TriggersRollback()
    {
        using Sandbox box = new();
        string appDir = box.AppDir;

        // 新版本载荷：普通文件内容（交换阶段完整成功，随后 relaunch 失败）
        string staging = Path.Combine(box.Root, "staging-payload");
        Directory.CreateDirectory(Path.Combine(staging, "data"));
        File.WriteAllText(Path.Combine(staging, "GasM.App.exe"), "NEW-APP");
        File.WriteAllText(Path.Combine(staging, "GasM.Core.dll"), "NEW-CORE");
        File.WriteAllText(Path.Combine(staging, "data", "config.txt"), "NEW-CONFIG");

        string backup = Path.Combine(box.Root, "backup");
        UpdateInstaller.CopyDirectoryTree(appDir, backup, skipDirectoryNames: new[] { "updates" });

        string scriptPath = WriteApplyScript(box);
        (string token, string markerPath, string pendingPath, _) = PrepareHealthContext(box, readyApp: false);
        // 用「不存在的目标文件」触发 relaunch 失败：Start-Process 必抛异常（系统找不到指定的文件），进入回滚分支。
        // 回滚逻辑是异常驱动的，任何启动失败（文件缺失/无效 PE/拒绝访问）都走同一分支。
        // 刻意不用「无效 PE」触发：本机启动无效 exe 会触发杀毒实时扫描，云查询在网络/TLS 异常时阻塞数分钟，
        // 导致测试不可接受地缓慢且不稳定（实测 352 秒；不存在的文件则 55ms 即失败）。
        string missingExe = Path.Combine(appDir, "missing-target.exe");
        int exitCode = RunApplyScript(scriptPath, appDir, staging, backup,
            GetDeadPid(), missingExe, Path.Combine(box.Root, "install.log"),
            token, markerPath, pendingPath, healthTimeoutSeconds: 5);

        Assert.Equal(1, exitCode, "重启失败应返回 1");
        // 关键：不能只记录日志退出——必须已回滚到旧版本并清除新版本新增文件
        Assert.Equal("OLD-APP", File.ReadAllText(Path.Combine(appDir, "GasM.App.exe")), "重启失败必须触发回滚");
        Assert.Equal("OLD-CORE", File.ReadAllText(Path.Combine(appDir, "GasM.Core.dll")), "回滚必须清除新版本新增文件");
        Assert.Equal("OLD-CONFIG", File.ReadAllText(Path.Combine(appDir, "data", "config.txt")), "回滚必须清除新版本新增文件");
        string log = File.ReadAllText(Path.Combine(box.Root, "install.log"));
        Assert.Contains("new version launch failed", log, "日志必须记录新版本启动失败");
        Assert.Contains("rolling back from backup", log, "日志必须记录已执行回滚");
        Assert.Contains("old version relaunch failed", log, "旧版本也缺失时应明确记录旧版本重启失败且保留备份");
    }

    [Test]
    public void ApplyScript_RealFS_EmptyUpdatesDirectorySurvivesCleanup()
    {
        using Sandbox box = new();
        string appDir = box.AppDir;
        // 清空 updates 工作目录（沙盒默认含 marker.txt）：即使 updates 为空，也绝不可被 Remove-EmptyDirs 删除
        File.Delete(Path.Combine(appDir, "updates", "marker.txt"));
        string updates = Path.Combine(appDir, "updates");

        // 新版本载荷
        string staging = Path.Combine(box.Root, "staging-payload");
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "GasM.App.exe"), "NEW-APP");
        File.WriteAllText(Path.Combine(staging, "GasM.Core.dll"), "NEW-CORE");

        // 备份 = 旧版本快照（跳过 updates）
        string backup = Path.Combine(box.Root, "backup");
        UpdateInstaller.CopyDirectoryTree(appDir, backup, skipDirectoryNames: new[] { "updates" });

        string scriptPath = WriteApplyScript(box);
        (string token, string markerPath, string pendingPath, string fakeNewApp) = PrepareHealthContext(box, readyApp: true);
        string newAppArgs = "-NoProfile -ExecutionPolicy Bypass -File " + Q(fakeNewApp);
        int exitCode = RunApplyScript(scriptPath, appDir, staging, backup,
            GetDeadPid(), PowerShellExe, Path.Combine(box.Root, "install.log"),
            token, markerPath, pendingPath, healthTimeoutSeconds: 5, appArguments: newAppArgs);

        Assert.Equal(0, exitCode, "真实健康确认成功后应返回 0");
        Assert.True(Directory.Exists(updates), "空 updates 工作目录绝不可被清理删除（Remove-EmptyDirs 必须跳过 updates 目录本身）");
    }

    [Test]
    public void LocatePayloadRoot_SupportsRootAndSingleSubdir()
    {
        using Sandbox box = new();
        string root = Path.Combine(box.Root, "layout");
        Directory.CreateDirectory(Path.Combine(root, "a"));
        File.WriteAllText(Path.Combine(root, "a", "GasM.App.exe"), "x");
        Assert.Equal(Path.Combine(root, "a"), UpdateInstaller.LocatePayloadRoot(root));

        string root2 = Path.Combine(box.Root, "layout2");
        Directory.CreateDirectory(root2);
        File.WriteAllText(Path.Combine(root2, "GasM.App.exe"), "x");
        Assert.Equal(root2, UpdateInstaller.LocatePayloadRoot(root2));

        string root3 = Path.Combine(box.Root, "layout3");
        Directory.CreateDirectory(root3);
        Assert.Null(UpdateInstaller.LocatePayloadRoot(root3), "缺少主程序应返回 null");
    }

    // ---------- 辅助 ----------

    /// <summary>将 BuildApplyScript 生成的脚本写入沙盒（UTF-8 BOM，兼容 Windows PowerShell 5.1）。</summary>
    private static string WriteApplyScript(Sandbox box)
    {
        string scriptPath = Path.Combine(box.Root, "apply_update.ps1");
        File.WriteAllText(scriptPath, UpdateInstaller.BuildApplyScript(), new UTF8Encoding(true));
        return scriptPath;
    }

    private static readonly string PowerShellExe =
        Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");

    /// <summary>为真实辅助进程准备本次令牌/marker/pending；readyApp=true 时生成收到参数后写 ready 的新版本进程替身。</summary>
    private static (string Token, string MarkerPath, string PendingPath, string FakeNewApp) PrepareHealthContext(
        Sandbox box, bool readyApp)
    {
        string token = Guid.NewGuid().ToString("N");
        string markerPath = Path.Combine(box.Root, "health", token + ".json");
        string pendingPath = Path.Combine(box.Root, "pending-update.json");
        string fakeNewApp = Path.Combine(box.Root, "fake_new_app.ps1");
        if (readyApp)
        {
            string script = """
                $raw = @($args)
                $ready = $null
                for ($i = 0; $i -lt $raw.Count; $i++) {
                    if ($raw[$i] -eq '--update-health-ready' -and ($i + 1) -lt $raw.Count) { $ready = $raw[$i + 1]; $i++ }
                }
                if (-not $ready) { exit 91 }
                $proc = Get-Process -Id $PID
                $dir = Split-Path -Parent $ready
                if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
                $marker = [ordered]@{ status = 'ready'; token = '__TOKEN__'; pid = $PID; processStartTimeUtcTicks = $proc.StartTime.ToUniversalTime().Ticks }
                [IO.File]::WriteAllText($ready, ($marker | ConvertTo-Json -Compress), (New-Object Text.UTF8Encoding($false)))
                exit 0
                """;
            File.WriteAllText(fakeNewApp, script.Replace("__TOKEN__", token), new UTF8Encoding(true));
        }
        return (token, markerPath, pendingPath, fakeNewApp);
    }

    /// <summary>用 powershell.exe 实际运行辅助脚本并返回退出码（真实文件操作，非脚本文本断言）。</summary>
    private static int RunApplyScript(string scriptPath, string appDir, string stagingAppDir,
        string backupDir, int appPid, string appExe, string logFile,
        string? token = null, string? markerPath = null, string? pendingPath = null,
        int healthTimeoutSeconds = 4, string? appArguments = null, string? rollbackAppArguments = null)
    {
        token ??= Guid.NewGuid().ToString("N");
        markerPath ??= Path.Combine(Path.GetDirectoryName(logFile)!, "health", token + ".json");
        pendingPath ??= Path.Combine(Path.GetDirectoryName(logFile)!, "pending-update.json");
        string args = "-NoProfile -ExecutionPolicy Bypass -File " + Q(scriptPath) +
            " -AppDir " + Q(appDir) +
            " -StagingAppDir " + Q(stagingAppDir) +
            " -BackupDir " + Q(backupDir) +
            " -AppPid " + appPid.ToString(System.Globalization.CultureInfo.InvariantCulture) +
            " -AppExe " + Q(appExe) +
            " -LogFile " + Q(logFile) +
            " -SkipDirName updates" +
            " -UpdateToken " + Q(token) +
            " -HealthMarker " + Q(markerPath) +
            " -PendingState " + Q(pendingPath) +
            " -HealthTimeoutSeconds " + healthTimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (!string.IsNullOrEmpty(appArguments)) args += " -AppArguments " + Q(appArguments);
        if (!string.IsNullOrEmpty(rollbackAppArguments)) args += " -RollbackAppArguments " + Q(rollbackAppArguments);
        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using Process p = Process.Start(psi)!;
        Task<string> stdout = p.StandardOutput.ReadToEndAsync();
        Task<string> stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(20000))
        {
            try { p.Kill(); } catch { }
            throw new AssertionException("真实辅助进程 20 秒内未退出");
        }
        _ = stdout.Result;
        string err = stderr.Result;
        if (!string.IsNullOrWhiteSpace(err))
            throw new AssertionException("辅助进程输出错误: " + err);
        return p.ExitCode;
    }

    private static string Q(string value) => "\"" + value.Replace("\"", "\\\"") + "\"";

    /// <summary>取一个已退出进程的 PID：脚本等待循环会立即判定该进程不在运行（hostname.exe 运行即退出）。</summary>
    private static int GetDeadPid()
    {
        using Process p = Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "hostname.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        p.WaitForExit();
        return p.Id;
    }

    /// <summary>真实 PE 字节（hostname.exe）：用作"新版本主程序"载荷，确保交换后的主程序文件是真实存在的 PE。</summary>
    private static byte[] RealExeBytes() =>
        File.ReadAllBytes(Path.Combine(Environment.SystemDirectory, "hostname.exe"));

    private static byte[] BuildInstallZip()
    {
        using MemoryStream ms = new();
        using (ZipArchive archive = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            foreach ((string name, string content) in new[]
            {
                ("GasM.App.exe", "NEW-APP"),
                ("GasM.Core.dll", "NEW-CORE"),
                (@"data\config.txt", "NEW-CONFIG"),
            })
            {
                ZipArchiveEntry entry = archive.CreateEntry(name);
                using Stream s = entry.Open();
                byte[] bytes = Encoding.UTF8.GetBytes(content);
                s.Write(bytes, 0, bytes.Length);
            }
        }
        return ms.ToArray();
    }

    private static byte[] BuildZip(params (string Name, string Content)[] entries)
    {
        using MemoryStream ms = new();
        using (ZipArchive archive = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            foreach ((string name, string content) in entries)
            {
                ZipArchiveEntry entry = archive.CreateEntry(name);
                using Stream s = entry.Open();
                byte[] bytes = Encoding.UTF8.GetBytes(content);
                s.Write(bytes, 0, bytes.Length);
            }
        }
        return ms.ToArray();
    }

    /// <summary>沙盒：模拟已安装的应用目录（旧版本）与更新工作目录。每个测试独立创建/销毁。</summary>
    private sealed class Sandbox : IDisposable
    {
        public string Root { get; }
        public string AppDir { get; }
        public string UpdatesDir { get; }

        public Sandbox()
        {
            Root = Path.Combine(Path.GetTempPath(), "gasM-tests-" + Guid.NewGuid().ToString("N"));
            AppDir = Path.Combine(Root, "app");
            UpdatesDir = Path.Combine(Root, "updates");
            Directory.CreateDirectory(AppDir);
            Directory.CreateDirectory(Path.Combine(AppDir, "data"));
            Directory.CreateDirectory(Path.Combine(AppDir, "updates")); // 便携布局：updates 位于应用目录内
            File.WriteAllText(Path.Combine(AppDir, "GasM.App.exe"), "OLD-APP");
            File.WriteAllText(Path.Combine(AppDir, "GasM.Core.dll"), "OLD-CORE");
            File.WriteAllText(Path.Combine(AppDir, "data", "config.txt"), "OLD-CONFIG");
            File.WriteAllText(Path.Combine(AppDir, "updates", "marker.txt"), "SHOULD-NOT-BE-BACKED-UP");
        }

        public void Dispose()
        {
            try { Directory.Delete(Root, true); } catch { }
        }
    }
}
