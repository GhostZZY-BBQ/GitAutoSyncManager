using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using GasM.Core.Update;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// 更新安装器测试：真实 ZIP/目录/文件操作，注入辅助进程启动器替身（绝不真启动 powershell）。
/// 核心验证：安装全程不触碰运行中的应用目录（进程内绝不覆盖）、备份完整、脚本含回滚分支、
/// 各类失败（结构不符/zip-slip/启动器失败）都不破坏当前版本。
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
        Assert.Contains("Get-Process -Id $AppPid", script);
        Assert.Contains("Copy-Tree $StagingAppDir $AppDir", script);
        Assert.Contains("Copy-Tree $BackupDir $AppDir", script, "脚本必须包含从备份回滚的分支");
        Assert.Contains("Start-Process -FilePath $AppExe", script);
        Assert.Contains("exit 1", script);
        Assert.Contains(box.AppDir, launched[0].Arguments);
        Assert.Contains(backup, launched[0].Arguments);

        // 6) 安装日志记录关键阶段
        Assert.True(File.Exists(installer.LogFilePath));
        string log = File.ReadAllText(installer.LogFilePath);
        Assert.Contains("install-start", log);
        Assert.Contains("helper-launched", log);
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
    public void BuildApplyScript_ContainsWaitSwapRollbackRelaunch()
    {
        string script = UpdateInstaller.BuildApplyScript();
        Assert.Contains("param(", script);
        Assert.Contains("$ErrorActionPreference = 'Stop'", script);
        Assert.Contains("while ((Get-Date) -lt $deadline)", script, "必须等待应用进程退出");
        Assert.Contains("still running after 120s", script);
        Assert.Contains("rolling back from backup", script);
        Assert.Contains("Start-Process -FilePath $AppExe", script);
        Assert.Contains("exit 0", script);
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