using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using GasM.Core.Data;
using GasM.Core.Update;

namespace GasM.UpdateE2E;

/// <summary>
/// GasM 更新管线端到端测试（本地模拟 GitHub Releases API）。
///
/// 设计要点（严格对应用户 §四 精确化要求）：
///   - 经 apiBase 注入本地 HTTP 服务器模拟 GitHub Releases API，绝不修改正式更新源配置；
///   - 驱动真实 UpdateManager → GitHubUpdateChecker → UpdateDownloader → UpdateIntegrity →
///     UpdateInstaller → PowerShell 辅助进程 → UpdateHealthHandshake 完整管线（真实 HTTP 下载、
///     真实 SHA-256/大小校验、真实文件交换、真实健康确认/回滚），而非 Mock 结果；
///   - 不启动 WPF UI、不触碰正式运行目录/用户配置/真实仓库；每场景独立临时目录（工作区内），
///     结束后核对清理；
///   - 失败路径（下载中断/大小不匹配/SHA 不匹配/交换失败/健康确认失败）逐一验证旧版保护与自动回滚。
///
/// 关键 E2E 适配（不改动任何产品代码）：
///   - 辅助进程启动器把 -AppPid/-AppStartTimeUtcTicks 改写为 0，使 Test-AppIdentity 立即返回 false，
///     “等待旧进程退出”即刻通过（E2E 中调用方是测试进程而非真实应用；生产中由 requestShutdown 关闭）；
///   - 交换失败注入：启动器把 -StagingAppDir 指向的 staging 目录重命名，辅助进程 Copy-Tree 抛异常 → 回滚；
///   - 载荷行为模式（ready/fail）经环境变量 GASM_E2E_PAYLOAD_MODE 传播，由真实 UpdateHealthHandshake 上报。
///
/// 退出码 = 失败场景数。
/// </summary>
internal static class Program
{
    private const string Owner = "e2e-owner";
    private const string Repo = "e2e-repo";
    private const string CurrentVersion = "1.0.0";
    private const string NewVersionTag = "v1.0.1";
    private const string AssetName = "gasM-1.0.1.zip";

    private static async Task<int> Main(string[] args)
    {
        string? payloadDirArg = GetArg(args, "--payload-dir");
        string repoRoot = FindRepoRoot();
        string artifactsDir = GetArg(args, "--artifacts") ?? Path.Combine(repoRoot, "artifacts", "e2e-report");
        string runRoot = Path.Combine(repoRoot, "artifacts", "e2e-run");

        if (string.IsNullOrWhiteSpace(payloadDirArg) || !File.Exists(Path.Combine(payloadDirArg!, "GasM.App.exe")))
        {
            Console.Error.WriteLine("[E2E] --payload-dir 必须指向 GasM.UpdateE2EPayload 构建输出目录（含 GasM.App.exe）。");
            return 2;
        }
        string payloadDir = Path.GetFullPath(payloadDirArg!);
        Directory.CreateDirectory(artifactsDir);
        Directory.CreateDirectory(runRoot);

        Console.WriteLine("[E2E] GasM 更新管线端到端测试（本地模拟 GitHub Releases API）");
        Console.WriteLine($"  载荷目录 : {payloadDir}");
        Console.WriteLine($"  证据目录 : {artifactsDir}");
        Console.WriteLine($"  运行临时 : {runRoot}");
        Console.WriteLine();

        // 预热：吸收本环境“冷启动”进程启动延迟（首个 .NET PE 启动可能因杀毒/信誉扫描阻塞数十秒~数分钟）。
        WarmupPayload(Path.Combine(payloadDir, "GasM.App.exe"));
        Console.WriteLine();

        List<ScenarioResult> results = new();
        results.Add(await RunScenario("01-success-path", payloadDir, runRoot, artifactsDir, BodySuccess));
        results.Add(await RunScenario("02-download-interrupted", payloadDir, runRoot, artifactsDir, BodyDownloadInterrupted));
        results.Add(await RunScenario("03-size-mismatch", payloadDir, runRoot, artifactsDir, BodySizeMismatch));
        results.Add(await RunScenario("04-sha256-mismatch", payloadDir, runRoot, artifactsDir, BodyShaMismatch));
        results.Add(await RunScenario("05-swap-failed-rollback", payloadDir, runRoot, artifactsDir, BodySwapFailed));
        results.Add(await RunScenario("06-health-failed-rollback", payloadDir, runRoot, artifactsDir, BodyHealthFailed));

        int failed = results.Count(r => !r.Passed);
        Console.WriteLine();
        Console.WriteLine("==================== E2E Summary ====================");
        foreach (ScenarioResult r in results)
            Console.WriteLine($"  [{(r.Passed ? "PASS" : "FAIL")}] {r.Name,-32} {r.Detail}");
        Console.WriteLine($"共 {results.Count} 个场景 | 通过 {results.Count - failed} | 失败 {failed}");

        WriteReport(artifactsDir, results, payloadDir);

        // 清理核对：场景临时目录应已全部删除
        int leftover = Directory.Exists(runRoot) ? Directory.GetDirectories(runRoot).Length : 0;
        Console.WriteLine($"[E2E] 清理核对：残留场景临时目录 = {leftover}");
        if (leftover > 0)
            Console.WriteLine($"[E2E] 警告：存在未清理的临时目录（{runRoot}）");

        Console.WriteLine("[E2E] 范围声明：本地模拟更新源 E2E 通过 ≠ 真实 GitHub 在线更新验收；真实 Release 下载 / 真实用户环境完整更新仍未验证。");
        return failed > 0 ? 1 : 0;
    }

    // ============================ 载荷预热 ============================

    /// <summary>
    /// 预热载荷进程启动：以无健康参数、无 GASM_E2E_STARTED_MARKER 启动 GasM.App.exe（载荷随即退出 0，不写任何标记）。
    /// 目的：吸收本受限沙箱环境中“首个 .NET PE 进程启动”的冷启动延迟（实测可达数十秒~数分钟，疑为杀毒/信誉扫描 +
    /// OS 缓存未命中）。预热后各场景的进程启动显著加快且稳定。预热结果不影响任何场景断言。
    /// </summary>
    private static void WarmupPayload(string payloadExe)
    {
        try
        {
            Stopwatch sw = Stopwatch.StartNew();
            ProcessStartInfo psi = new()
            {
                FileName = payloadExe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using Process p = Process.Start(psi)!;
            bool exited = p.WaitForExit(240_000);
            sw.Stop();
            Console.WriteLine($"[E2E] 预热载荷启动：{sw.Elapsed.TotalSeconds:F1}s（{(exited ? "exit=" + p.ExitCode : "超时未退出，继续")}）");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[E2E] 预热失败（忽略，不影响场景）：{ex.Message}");
        }
    }

    // ============================ 场景执行包装 ============================

    private static async Task<ScenarioResult> RunScenario(
        string name, string payloadDir, string runRoot, string artifactsRoot, Func<Ctx, Task<string>> body)
    {
        Console.WriteLine($"---- {name} ----");
        Stopwatch sw = Stopwatch.StartNew();
        Ctx ctx = Setup(name, runRoot, artifactsRoot, payloadDir);
        bool passed = true;
        string detail;
        try
        {
            detail = await body(ctx);
            Console.WriteLine($"  [PASS] {sw.Elapsed.TotalSeconds:F1}s  {detail}");
        }
        catch (Exception ex)
        {
            passed = false;
            detail = ex.Message;
            Console.WriteLine($"  [FAIL] {sw.Elapsed.TotalSeconds:F1}s  {detail}");
            ctx.Extra["exception"] = ex.ToString();
        }
        sw.Stop();
        WriteEvidence(ctx, detail);
        Teardown(ctx);
        return new ScenarioResult { Name = name, Passed = passed, Detail = detail };
    }

    // ============================ 场景 1：成功路径 ============================

    private static async Task<string> BodySuccess(Ctx ctx)
    {
        (string ZipPath, byte[] ZipBytes, string Sha, long Length) pkg = BuildZip(ctx.Root, ctx.PayloadDir, "v1.0.1");
        ctx.Server.Configure(BuildReleaseJson(ctx.Server.BaseUrl, NewVersionTag, pkg.Sha, pkg.Length), pkg.ZipBytes, truncateAfterBytes: -1);

        UpdateManager manager = NewManager(ctx, MakeLauncher(ctx, "ready", injectSwapFailure: false));

        // 1) 检查更新 + 版本识别
        UpdateCheckResult check = await manager.CheckAsync(isAuto: false);
        Require(check.IsSuccess, $"检查应成功（Outcome={check.Outcome}，Detail={check.ErrorDetail}）");
        Require(check.Release is not null, "Release 应非空");
        UpdateReleaseInfo release = check.Release!;
        Require(release.TagName == NewVersionTag, $"TagName 应为 {NewVersionTag}（实得 {release.TagName}）");
        Require(release.Version.ToString() == "1.0.1", $"Version 应为 1.0.1（实得 {release.Version}）");
        Require(check.IsUpdateAvailable(UpdateVersion.Parse(CurrentVersion)), "1.0.1 应判定为可更新（当前 1.0.0）");

        // 2) 真实 HTTP 下载 + 大小 + SHA-256 校验
        UpdateDownloadResult download = await manager.DownloadAndVerifyAsync(release);
        Require(download.Outcome == UpdateDownloadOutcome.Success, $"下载应成功（Outcome={download.Outcome}，Detail={download.ErrorDetail}）");
        Require(download.FilePath is not null && File.Exists(download.FilePath), "下载文件应存在");
        Require(download.BytesReceived == pkg.Length, $"下载字节数应为 {pkg.Length}（实得 {download.BytesReceived}）");
        Require(HashFile(download.FilePath!) == pkg.Sha, "下载文件 SHA-256 应与本地 ZIP 一致");

        // 3) 安装（备份 + 启动辅助进程）
        UpdateInstallResult install = await manager.InstallAsync(release, download);
        Require(install.Outcome == UpdateInstallOutcome.RestartScheduled, $"安装应为 RestartScheduled（实得 {install.Outcome}，{install.Message}）");
        Require(install.BackupPath is not null && Directory.Exists(install.BackupPath), "备份目录应存在");
        Require(install.LogFilePath is not null && File.Exists(install.LogFilePath), "install.log 应存在");

        // 4) 等待辅助进程完成（交换 + 启动新版 + 健康确认）
        (bool Exited, int ExitCode) helper = WaitHelper(ctx, 420_000);
        Require(helper.Exited, "辅助进程应在 420s 内退出");
        Require(helper.ExitCode == 0, $"辅助进程退出码应为 0（实得 {helper.ExitCode}）");

        // 5) 验证成功结果
        Require(ReadVersionTxt(ctx) == "v1.0.1", "交换成功：应用目录 version.txt 应为 v1.0.1");
        Require(!File.Exists(PendingStatePath(ctx)), "pending-update.json 应已清理");
        Require(Directory.Exists(install.BackupPath!), "备份应保留");
        Require(File.ReadAllText(Path.Combine(install.BackupPath!, "version.txt")) == "v1.0.0", "备份应含旧版本（v1.0.0）");

        ctx.Extra["zipSha256"] = pkg.Sha;
        ctx.Extra["zipLength"] = pkg.Length.ToString();
        ctx.Extra["downloadedFileSha256"] = HashFile(download.FilePath!);
        ctx.Extra["installOutcome"] = install.Outcome.ToString();
        ctx.Extra["helperExitCode"] = helper.ExitCode.ToString();
        ctx.Extra["backupPath"] = install.BackupPath ?? "";
        ctx.Extra["finalVersionTxt"] = ReadVersionTxt(ctx);
        return "检查→下载→大小/SHA256 校验→安装→交换→健康确认(ready) 全部通过";
    }

    // ============================ 场景 2：下载中断 ============================

    private static async Task<string> BodyDownloadInterrupted(Ctx ctx)
    {
        (string ZipPath, byte[] ZipBytes, string Sha, long Length) pkg = BuildZip(ctx.Root, ctx.PayloadDir, "v1.0.1");
        // 失败注入：声明完整 Content-Length，仅写约 1/5 字节后 RST（模拟下载中途被切断）
        int truncate = (int)Math.Max(1, pkg.Length / 5);
        ctx.Server.Configure(BuildReleaseJson(ctx.Server.BaseUrl, NewVersionTag, pkg.Sha, pkg.Length), pkg.ZipBytes, truncateAfterBytes: truncate);

        UpdateManager manager = NewManager(ctx, helperLauncher: null);
        UpdateCheckResult check = await manager.CheckAsync(isAuto: false);
        Require(check.IsSuccess, "检查应成功");
        UpdateReleaseInfo release = check.Release!;
        UpdateDownloadResult download = await manager.DownloadAndVerifyAsync(release);
        Require(download.Outcome == UpdateDownloadOutcome.NetworkError, $"应为 NetworkError（实得 {download.Outcome}，{download.ErrorDetail}）");
        Require(download.FilePath is null, "失败时不应返回下载路径");

        Require(!HasDownloadedFiles(ctx), "中断后不应残留下载文件/.part");
        Require(ReadVersionTxt(ctx) == "v1.0.0", "应用目录应保持不变（仍为旧版本）");

        ctx.Extra["truncateAfterBytes"] = truncate.ToString();
        ctx.Extra["downloadOutcome"] = download.Outcome.ToString();
        ctx.Extra["errorDetail"] = download.ErrorDetail ?? "";
        return "下载中断 → NetworkError，.part 已清理，应用目录未改动";
    }

    // ============================ 场景 3：大小不匹配 ============================

    private static async Task<string> BodySizeMismatch(Ctx ctx)
    {
        (string ZipPath, byte[] ZipBytes, string Sha, long Length) pkg = BuildZip(ctx.Root, ctx.PayloadDir, "v1.0.1");
        // 声明错误大小：asset.size = 实际 + 9999（服务器仍发送完整正确的 ZIP）
        ctx.Server.Configure(BuildReleaseJson(ctx.Server.BaseUrl, NewVersionTag, pkg.Sha, pkg.Length + 9999), pkg.ZipBytes, truncateAfterBytes: -1);

        UpdateManager manager = NewManager(ctx, helperLauncher: null);
        UpdateCheckResult check = await manager.CheckAsync(isAuto: false);
        Require(check.IsSuccess, "检查应成功");
        UpdateReleaseInfo release = check.Release!;
        UpdateDownloadResult download = await manager.DownloadAndVerifyAsync(release);
        Require(download.Outcome == UpdateDownloadOutcome.SizeMismatch, $"应为 SizeMismatch（实得 {download.Outcome}，{download.ErrorDetail}）");
        Require(download.FilePath is null, "失败时不应返回下载路径");

        Require(!HasDownloadedFiles(ctx), "大小不匹配后下载文件应被删除");
        Require(ReadVersionTxt(ctx) == "v1.0.0", "应用目录应保持不变");

        ctx.Extra["declaredSize"] = (pkg.Length + 9999).ToString();
        ctx.Extra["actualSize"] = pkg.Length.ToString();
        return "声明大小不匹配 → SizeMismatch，下载文件已删除，应用目录未改动";
    }

    // ============================ 场景 4：SHA-256 不匹配 ============================

    private static async Task<string> BodyShaMismatch(Ctx ctx)
    {
        (string ZipPath, byte[] ZipBytes, string Sha, long Length) pkg = BuildZip(ctx.Root, ctx.PayloadDir, "v1.0.1");
        // 声明错误 SHA-256（大小正确）：body 中 SHA256=<64 个 0>
        string wrongSha = new string('0', 64);
        ctx.Server.Configure(BuildReleaseJson(ctx.Server.BaseUrl, NewVersionTag, wrongSha, pkg.Length), pkg.ZipBytes, truncateAfterBytes: -1);

        UpdateManager manager = NewManager(ctx, helperLauncher: null);
        UpdateCheckResult check = await manager.CheckAsync(isAuto: false);
        Require(check.IsSuccess, "检查应成功");
        UpdateReleaseInfo release = check.Release!;
        UpdateDownloadResult download = await manager.DownloadAndVerifyAsync(release);
        Require(download.Outcome == UpdateDownloadOutcome.VerificationFailed, $"应为 VerificationFailed（实得 {download.Outcome}，{download.ErrorDetail}）");
        Require(download.FilePath is null, "校验失败不应返回下载路径");

        Require(!HasDownloadedFiles(ctx), "校验失败后下载文件应被删除");
        Require(ReadVersionTxt(ctx) == "v1.0.0", "应用目录应保持不变");

        ctx.Extra["declaredSha256"] = wrongSha;
        ctx.Extra["actualSha256"] = pkg.Sha;
        return "声明 SHA-256 不匹配 → VerificationFailed，下载文件已删除，应用目录未改动";
    }

    // ============================ 场景 5：交换失败 → 回滚 ============================

    private static async Task<string> BodySwapFailed(Ctx ctx)
    {
        (string ZipPath, byte[] ZipBytes, string Sha, long Length) pkg = BuildZip(ctx.Root, ctx.PayloadDir, "v1.0.1");
        ctx.Server.Configure(BuildReleaseJson(ctx.Server.BaseUrl, NewVersionTag, pkg.Sha, pkg.Length), pkg.ZipBytes, truncateAfterBytes: -1);

        // 注入交换失败：启动器重命名 -StagingAppDir 指向的目录 → 辅助进程 Copy-Tree 抛异常 → 回滚
        UpdateManager manager = NewManager(ctx, MakeLauncher(ctx, "ready", injectSwapFailure: true));

        UpdateCheckResult check = await manager.CheckAsync(isAuto: false);
        Require(check.IsSuccess, "检查应成功");
        UpdateReleaseInfo release = check.Release!;
        UpdateDownloadResult download = await manager.DownloadAndVerifyAsync(release);
        Require(download.Outcome == UpdateDownloadOutcome.Success, "下载应成功");
        UpdateInstallResult install = await manager.InstallAsync(release, download);
        Require(install.Outcome == UpdateInstallOutcome.RestartScheduled, $"安装应为 RestartScheduled（实得 {install.Outcome}）");

        (bool Exited, int ExitCode) helper = WaitHelper(ctx, 420_000);
        Require(helper.Exited, "辅助进程应在 420s 内退出");
        Require(helper.ExitCode == 1, $"交换失败→回滚后辅助进程退出码应为 1（实得 {helper.ExitCode}）");

        // 回滚验证：应用目录恢复旧版本 + 旧版本可启动 + 文件完整性
        Require(ReadVersionTxt(ctx) == "v1.0.0", "回滚：version.txt 应为 v1.0.0");
        Require(WaitForFile(ctx.StartedMarker, TimeSpan.FromSeconds(120)), "旧版本应被重启（started 标记已写入）");
        Require(HashesEqual(HashDir(ctx.AppDir), ctx.OldHashes), "回滚完整性：应用目录文件哈希应与更新前一致");

        ctx.Extra["helperExitCode"] = helper.ExitCode.ToString();
        ctx.Extra["startedMarker"] = File.Exists(ctx.StartedMarker) ? File.ReadAllText(ctx.StartedMarker) : "(missing)";
        ctx.Extra["finalVersionTxt"] = ReadVersionTxt(ctx);
        return "交换失败 → 自动回滚 → 旧版本恢复、可启动、完整性校验通过";
    }

    // ============================ 场景 6：健康确认失败 → 回滚 ============================

    private static async Task<string> BodyHealthFailed(Ctx ctx)
    {
        (string ZipPath, byte[] ZipBytes, string Sha, long Length) pkg = BuildZip(ctx.Root, ctx.PayloadDir, "v1.0.1");
        ctx.Server.Configure(BuildReleaseJson(ctx.Server.BaseUrl, NewVersionTag, pkg.Sha, pkg.Length), pkg.ZipBytes, truncateAfterBytes: -1);

        // mode=fail：新版本写 failed 标记 → 辅助进程健康确认失败 → 回滚
        UpdateManager manager = NewManager(ctx, MakeLauncher(ctx, "fail", injectSwapFailure: false));

        UpdateCheckResult check = await manager.CheckAsync(isAuto: false);
        Require(check.IsSuccess, "检查应成功");
        UpdateReleaseInfo release = check.Release!;
        UpdateDownloadResult download = await manager.DownloadAndVerifyAsync(release);
        Require(download.Outcome == UpdateDownloadOutcome.Success, "下载应成功");
        UpdateInstallResult install = await manager.InstallAsync(release, download);
        Require(install.Outcome == UpdateInstallOutcome.RestartScheduled, $"安装应为 RestartScheduled（实得 {install.Outcome}）");

        (bool Exited, int ExitCode) helper = WaitHelper(ctx, 420_000);
        Require(helper.Exited, "辅助进程应在 420s 内退出");
        Require(helper.ExitCode == 1, $"健康确认失败→回滚后辅助进程退出码应为 1（实得 {helper.ExitCode}）");

        Require(ReadVersionTxt(ctx) == "v1.0.0", "回滚：version.txt 应为 v1.0.0");
        Require(WaitForFile(ctx.StartedMarker, TimeSpan.FromSeconds(120)), "旧版本应被重启（started 标记已写入）");
        Require(HashesEqual(HashDir(ctx.AppDir), ctx.OldHashes), "回滚完整性：应用目录文件哈希应与更新前一致");

        ctx.Extra["helperExitCode"] = helper.ExitCode.ToString();
        ctx.Extra["startedMarker"] = File.Exists(ctx.StartedMarker) ? File.ReadAllText(ctx.StartedMarker) : "(missing)";
        ctx.Extra["finalVersionTxt"] = ReadVersionTxt(ctx);
        return "健康确认失败（failed 标记）→ 自动回滚 → 旧版本恢复、可启动、完整性校验通过";
    }

    // ============================ 脚手架 ============================

    private static UpdateManager NewManager(Ctx ctx, Action<ProcessStartInfo>? helperLauncher) =>
        new(
            ctx.Db.Settings, // SettingsRepository 为 GasM.Core 内部类型：此处不经变量命名，直接以公开 Database.Settings 传入
            Owner,
            Repo,
            ctx.AppDir,
            updatesDirectory: ctx.UpdatesDir,
            apiBase: ctx.Server.BaseUrl,
            handler: null, // 真实 HttpClient（真实 HTTP 下载）
            timeout: TimeSpan.FromSeconds(30),
            requestShutdown: () => { }, // E2E：无真实应用需关闭
            helperLauncher: helperLauncher);

    private static Ctx Setup(string scenario, string runRoot, string artifactsRoot, string payloadDir)
    {
        string root = Path.Combine(runRoot, $"{scenario}-{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid().ToString("N")[..8]}");
        string appDir = Path.Combine(root, "app");
        string updatesDir = Path.Combine(root, "updates");
        Directory.CreateDirectory(appDir);
        Directory.CreateDirectory(updatesDir);

        CopyPayloadFiles(payloadDir, appDir);
        File.WriteAllText(Path.Combine(appDir, "version.txt"), "v1.0.0");

        string dbPath = Path.Combine(root, "gasM-e2e.db");
        Database db = Database.Open(dbPath);
        LocalReleaseServer server = new();
        string startedMarker = Path.Combine(root, "started-marker.txt");
        string artifacts = Path.Combine(artifactsRoot, scenario);
        Directory.CreateDirectory(artifacts);

        Ctx ctx = new()
        {
            Scenario = scenario,
            Root = root,
            AppDir = appDir,
            UpdatesDir = updatesDir,
            DbPath = dbPath,
            Db = db,
            Server = server,
            StartedMarker = startedMarker,
            Artifacts = artifacts,
            PayloadDir = payloadDir,
        };
        ctx.OldHashes = HashDir(appDir); // 记录更新前应用目录文件哈希（回滚完整性比对基准）
        return ctx;
    }

    private static void Teardown(Ctx ctx)
    {
        try { ctx.Server.Dispose(); } catch { /* 忽略 */ }
        try { ctx.Db.Dispose(); } catch { /* 忽略 */ }
        for (int i = 0; i < 10; i++)
        {
            try { Directory.Delete(ctx.Root, recursive: true); return; }
            catch { Thread.Sleep(500); } // 等待文件句柄释放后重试
        }
        // 删除失败：由 Main 的清理核对报告残留
    }

    /// <summary>
    /// 构造辅助进程启动器（注入 UpdateManager）：
    ///   1) 把 -AppPid/-AppStartTimeUtcTicks 改写为 0，使 Test-AppIdentity 立即返回 false（“等待旧进程退出”即刻通过）；
    ///   2) 注入 GASM_E2E_PAYLOAD_MODE / GASM_E2E_STARTED_MARKER（经 powershell Start-Process 传播到新版本/回滚旧版本）；
    ///   3) 可选交换失败注入：重命名 -StagingAppDir 指向的 staging 目录；
    ///   4) 启动 powershell 辅助进程并捕获其输出/进程句柄供等待与证据收集。
    /// </summary>
    private static Action<ProcessStartInfo> MakeLauncher(Ctx ctx, string mode, bool injectSwapFailure)
    {
        return psi =>
        {
            psi.Arguments = Regex.Replace(psi.Arguments, @"(-AppPid\s+)\d+", "${1}0");
            psi.Arguments = Regex.Replace(psi.Arguments, @"(-AppStartTimeUtcTicks\s+)\d+", "${1}0");

            psi.EnvironmentVariables["GASM_E2E_PAYLOAD_MODE"] = mode;
            psi.EnvironmentVariables["GASM_E2E_STARTED_MARKER"] = ctx.StartedMarker;

            if (injectSwapFailure)
            {
                Match m = Regex.Match(psi.Arguments, @"-StagingAppDir\s+""([^""]+)""");
                if (!m.Success) m = Regex.Match(psi.Arguments, @"-StagingAppDir\s+(\S+)");
                if (m.Success)
                {
                    string staging = m.Groups[1].Value;
                    try
                    {
                        if (Directory.Exists(staging))
                            Directory.Move(staging, staging + "_e2e_removed");
                    }
                    catch { /* 重命名失败不阻断主流程 */ }
                }
            }

            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            Process p = Process.Start(psi) ?? throw new InvalidOperationException("辅助进程启动失败");
            p.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (ctx.HelperOutput) ctx.HelperOutput.AppendLine(e.Data); };
            p.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (ctx.HelperOutput) ctx.HelperOutput.AppendLine("[stderr] " + e.Data); };
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            ctx.HelperProc = p;
        };
    }

    private static (bool Exited, int ExitCode) WaitHelper(Ctx ctx, int timeoutMs)
    {
        Process? p = ctx.HelperProc;
        if (p is null) return (false, -1);
        bool exited = p.WaitForExit(timeoutMs);
        if (exited) p.WaitForExit(); // 等待异步输出读取完成
        int code = -1;
        try { code = p.ExitCode; } catch { /* 忽略 */ }
        return (exited, code);
    }

    // ============================ 打包 / 发布元数据 ============================

    private static (string ZipPath, byte[] ZipBytes, string Sha, long Length) BuildZip(string root, string payloadDir, string versionContent)
    {
        string packageDir = Path.Combine(root, "package");
        Directory.CreateDirectory(packageDir);
        CopyPayloadFiles(payloadDir, packageDir);
        File.WriteAllText(Path.Combine(packageDir, "version.txt"), versionContent);

        string zipPath = Path.Combine(root, "update-package.zip");
        if (File.Exists(zipPath)) File.Delete(zipPath);
        ZipFile.CreateFromDirectory(packageDir, zipPath); // 文件位于 ZIP 根（LocatePayloadRoot 在根找到 GasM.App.exe）

        byte[] zipBytes = File.ReadAllBytes(zipPath);
        string sha = Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant();
        return (zipPath, zipBytes, sha, zipBytes.Length);
    }

    /// <summary>构建 releases/latest 响应 JSON（沿用已验证的 UpdateManagerTests.BuildReleaseJson 字段结构；全 ASCII 避免编码歧义）。</summary>
    private static string BuildReleaseJson(string baseUrl, string tag, string bodySha, long assetSize)
    {
        string body = $"Release notes for {tag}. Checksum SHA256={bodySha}";
        var sb = new StringBuilder();
        sb.Append('{');
        sb.Append("\"tag_name\":\"").Append(tag).Append("\",\"name\":\"").Append(tag).Append("\",");
        sb.Append("\"body\":\"").Append(EscapeJson(body)).Append("\",");
        sb.Append("\"published_at\":\"2026-01-01T00:00:00Z\",\"prerelease\":false,");
        sb.Append("\"html_url\":\"https://github.com/").Append(Owner).Append('/').Append(Repo).Append("/releases/tag/").Append(tag).Append("\",");
        sb.Append("\"assets\":[{\"name\":\"").Append(AssetName).Append("\",\"size\":").Append(assetSize).Append(',');
        sb.Append("\"browser_download_url\":\"").Append(baseUrl).Append("/dl/").Append(AssetName).Append("\"}]}");
        return sb.ToString();
    }

    private static string EscapeJson(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

    /// <summary>复制载荷顶层文件（GasM.App.exe/.dll/.deps.json/.runtimeconfig.json/GasM.Core.dll 等）；排除 .pdb 调试符号。</summary>
    private static void CopyPayloadFiles(string payloadDir, string dst)
    {
        foreach (string file in Directory.GetFiles(payloadDir)) // 仅顶层文件（不含 ref\ 等子目录）
        {
            string name = Path.GetFileName(file);
            if (name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)) continue;
            File.Copy(file, Path.Combine(dst, name), overwrite: true);
        }
    }

    // ============================ 校验 / 哈希 / 工具 ============================

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception("断言失败：" + message);
    }

    private static string ReadVersionTxt(Ctx ctx)
    {
        string path = Path.Combine(ctx.AppDir, "version.txt");
        return File.Exists(path) ? File.ReadAllText(path) : "(missing)";
    }

    private static string PendingStatePath(Ctx ctx) => Path.Combine(ctx.UpdatesDir, "pending-update.json");

    private static bool HasDownloadedFiles(Ctx ctx)
    {
        string downloadsDir = Path.Combine(ctx.UpdatesDir, "downloads");
        return Directory.Exists(downloadsDir) &&
               Directory.GetFiles(downloadsDir, "*", SearchOption.AllDirectories).Length > 0;
    }

    private static bool WaitForFile(string path, TimeSpan timeout)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (File.Exists(path)) return true;
            Thread.Sleep(200);
        }
        return File.Exists(path);
    }

    private static string HashFile(string path)
    {
        using var sha = SHA256.Create();
        using FileStream fs = File.OpenRead(path);
        return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
    }

    private static Dictionary<string, string> HashDir(string dir)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(dir)) return result;
        foreach (string file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
            result[Path.GetRelativePath(dir, file)] = HashFile(file);
        return result;
    }

    private static bool HashesEqual(Dictionary<string, string> a, Dictionary<string, string> b)
    {
        if (a.Count != b.Count) return false;
        foreach (KeyValuePair<string, string> kv in a)
            if (!b.TryGetValue(kv.Key, out string? v) || v != kv.Value) return false;
        return true;
    }

    // ============================ 证据 / 报告 ============================

    private static void WriteEvidence(Ctx ctx, string summary)
    {
        try
        {
            Directory.CreateDirectory(ctx.Artifacts);
            File.WriteAllLines(Path.Combine(ctx.Artifacts, "http-requests.txt"), ctx.Server.RequestLog);

            string installLog = Path.Combine(ctx.UpdatesDir, "install.log");
            if (File.Exists(installLog))
                File.Copy(installLog, Path.Combine(ctx.Artifacts, "install.log"), overwrite: true);

            string pending = PendingStatePath(ctx);
            if (File.Exists(pending))
                File.Copy(pending, Path.Combine(ctx.Artifacts, "pending-update.json"), overwrite: true);

            lock (ctx.HelperOutput)
                if (ctx.HelperOutput.Length > 0)
                    File.WriteAllText(Path.Combine(ctx.Artifacts, "helper-output.txt"), ctx.HelperOutput.ToString());

            var hashLines = new List<string>();
            foreach (KeyValuePair<string, string> kv in HashDir(ctx.AppDir).OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                hashLines.Add($"{kv.Value}  {kv.Key}");
            File.WriteAllLines(Path.Combine(ctx.Artifacts, "appdir-hashes.txt"), hashLines);

            var sb = new StringBuilder();
            sb.AppendLine("场景: " + ctx.Scenario);
            sb.AppendLine("时间(UTC): " + DateTime.UtcNow.ToString("O"));
            sb.AppendLine("应用目录: " + ctx.AppDir);
            sb.AppendLine("更新目录: " + ctx.UpdatesDir);
            sb.AppendLine("结果: " + summary);
            sb.AppendLine("最终 version.txt: " + ReadVersionTxt(ctx));
            if (ctx.Extra.Count > 0)
            {
                sb.AppendLine("---- 附加信息 ----");
                foreach (KeyValuePair<string, string> kv in ctx.Extra)
                    sb.AppendLine($"{kv.Key}: {kv.Value}");
            }
            File.WriteAllText(Path.Combine(ctx.Artifacts, "evidence.txt"), sb.ToString());
        }
        catch { /* 证据写入失败不影响测试结果判定 */ }
    }

    private static void WriteReport(string artifactsDir, List<ScenarioResult> results, string payloadDir)
    {
        var sb = new StringBuilder();
        sb.AppendLine("GasM 更新管线 E2E 测试报告（本地模拟 GitHub Releases API）");
        sb.AppendLine("生成时间(UTC): " + DateTime.UtcNow.ToString("O"));
        sb.AppendLine("载荷目录: " + payloadDir);
        sb.AppendLine();
        int failed = 0;
        foreach (ScenarioResult r in results)
        {
            sb.AppendLine($"[{(r.Passed ? "PASS" : "FAIL")}] {r.Name}: {r.Detail}");
            if (!r.Passed) failed++;
        }
        sb.AppendLine();
        sb.AppendLine($"共 {results.Count} 个场景，通过 {results.Count - failed}，失败 {failed}");
        sb.AppendLine();
        sb.AppendLine("范围声明：本报告仅覆盖本地模拟 GitHub Releases API 环境下的更新管线");
        sb.AppendLine("（真实 UpdateManager / GitHubUpdateChecker / UpdateDownloader / UpdateIntegrity /");
        sb.AppendLine(" UpdateInstaller / PowerShell 辅助进程 / UpdateHealthHandshake，真实 HTTP 下载与文件交换）。");
        sb.AppendLine("本地 E2E 通过 ≠ 真实 GitHub 在线更新验收；真实 Release 下载与真实用户环境完整更新仍未验证。");
        File.WriteAllText(Path.Combine(artifactsDir, "report.txt"), sb.ToString());
    }

    // ============================ 入口工具 ============================

    private static string? GetArg(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == name) return args[i + 1];
        return null;
    }

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "GitAutoSyncManager.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return AppContext.BaseDirectory;
    }

    // ============================ 类型 ============================

    private sealed class Ctx
    {
        public string Scenario = "";
        public string Root = "";
        public string AppDir = "";
        public string UpdatesDir = "";
        public string DbPath = "";
        public Database Db = null!;
        public LocalReleaseServer Server = null!;
        public string StartedMarker = "";
        public string Artifacts = "";
        public string PayloadDir = "";
        public Process? HelperProc;
        public readonly StringBuilder HelperOutput = new();
        public readonly Dictionary<string, string> Extra = new();
        public Dictionary<string, string> OldHashes = new();
    }

    private sealed class ScenarioResult
    {
        public string Name = "";
        public bool Passed;
        public string Detail = "";
    }
}