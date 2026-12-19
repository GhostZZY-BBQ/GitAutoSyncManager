using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using GasM.Core.App;
using GasM.Core.Localization;

namespace GasM.Core.Update;

/// <summary>更新安装方式分类。</summary>
public enum UpdateInstallOutcome
{
    /// <summary>ZIP 包已校验并备份当前版本；辅助进程将在应用退出后完成文件交换并重启（失败自动回滚）。</summary>
    RestartScheduled,
    /// <summary>非 ZIP 安装资源（EXE/MSI 等）：已下载并通过完整性校验，需用户手动运行安装程序。</summary>
    HandoffRequired,
    /// <summary>安装失败（当前版本未被改动）。</summary>
    Failed,
}

/// <summary>安装结果。BackupPath 为当前版本备份目录（RestartScheduled 时非空，可用于回滚）。</summary>
public sealed record UpdateInstallResult(
    UpdateInstallOutcome Outcome,
    string? Message,
    string? BackupPath,
    string? LogFilePath);

/// <summary>
/// 更新安装器（便携包模型）：应用目录中的可执行文件在进程运行期间被系统锁定，
/// 因此绝不在进程内覆盖正在运行的程序文件。流程：
/// 解压到 updates\staging（含 zip-slip 防护）→ 校验包结构（必须含 GasM.App.exe）→
/// 完整备份当前版本到 updates\backup → 生成 PowerShell 辅助脚本 → 启动辅助进程 →
/// 请求应用退出。辅助进程等待应用退出后交换文件：失败自动从备份回滚，成功后重启新版本。
/// 任何失败都保证当前版本未被改动（或可从备份恢复）。
/// </summary>
public sealed class UpdateInstaller
{
    public const string MainExeName = "GasM.App.exe";

    private readonly string _appDirectory;
    private readonly string _updatesDirectory;
    private readonly Action<ProcessStartInfo>? _helperLauncher;

    /// <param name="appDirectory">当前运行的应用目录（含 GasM.App.exe）。</param>
    /// <param name="updatesDirectory">更新工作目录；默认 %LOCALAPPDATA%\GasM\updates。staging/downloads/backup 均在其下，绝不写入应用目录。</param>
    /// <param name="helperLauncher">辅助进程启动器（测试注入替身；null 使用 Process.Start）。</param>
    public UpdateInstaller(string appDirectory, string? updatesDirectory = null, Action<ProcessStartInfo>? helperLauncher = null)
    {
        if (string.IsNullOrWhiteSpace(appDirectory)) throw new ArgumentException(L10n.T("Msg_Update_NotEmptyAppDir"), nameof(appDirectory));
        _appDirectory = Path.GetFullPath(appDirectory);
        _updatesDirectory = Path.GetFullPath(updatesDirectory ?? AppPaths.GetUpdateDirectory());
        _helperLauncher = helperLauncher;
    }

    public string StagingRoot => Path.Combine(_updatesDirectory, "staging");
    public string BackupRoot => Path.Combine(_updatesDirectory, "backup");
    public string LogFilePath => Path.Combine(_updatesDirectory, "install.log");

    /// <summary>安装 ZIP 更新包（完整流程见类注释）。requestAppShutdown 在辅助进程启动成功后调用（应用退出，辅助进程接管）。</summary>
    public Task<UpdateInstallResult> InstallZipAsync(
        string zipPath,
        UpdateVersion newVersion,
        Action requestAppShutdown,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(zipPath);
        ArgumentNullException.ThrowIfNull(requestAppShutdown);
        return InstallZipCoreAsync(zipPath, newVersion, requestAppShutdown, ct);
    }

    private async Task<UpdateInstallResult> InstallZipCoreAsync(
        string zipPath, UpdateVersion newVersion, Action requestAppShutdown, CancellationToken ct)
    {
        try
        {
            if (!File.Exists(zipPath))
                return Fail(L10n.F("Msg_Update_PackageNotExist", zipPath));

            Directory.CreateDirectory(_updatesDirectory);
            Log("install-start", $"package={Path.GetFileName(zipPath)} version=v{newVersion}");

            // 1) 解压到独立 staging 目录（zip-slip 防护；解压失败不触碰应用目录）
            string staging = Path.Combine(StagingRoot, $"v{newVersion}_{DateTime.UtcNow:yyyyMMddHHmmssfff}");
            string extractRoot = Path.Combine(staging, "app");
            Directory.CreateDirectory(extractRoot);
            try
            {
                ExtractZipSafely(zipPath, extractRoot);
            }
            catch (Exception ex)
            {
                TryDeleteDirectory(staging);
                return Fail(L10n.F("Msg_Update_ExtractFailed", ex.Message));
            }

            // 2) 校验包结构：必须能定位 GasM.App.exe（zip 根或唯一顶层子目录）
            string? payloadRoot = LocatePayloadRoot(extractRoot);
            if (payloadRoot is null)
            {
                TryDeleteDirectory(staging);
                return Fail(L10n.F("Msg_Update_MainExeMissing", MainExeName));
            }

            // 3) 备份当前版本（运行中的程序文件可读取复制；备份失败则中止，当前版本不变）
            string backup = Path.Combine(BackupRoot, $"v{newVersion}_prev_{DateTime.UtcNow:yyyyMMddHHmmssfff}");
            try
            {
                CopyDirectoryTree(_appDirectory, backup, skipDirectoryNames: new[] { Path.GetFileName(_updatesDirectory) });
            }
            catch (Exception ex)
            {
                TryDeleteDirectory(staging);
                return Fail(L10n.F("Msg_Update_BackupFailed", ex.Message));
            }

            // 4) 生成辅助脚本 + 5) 启动辅助进程（应用退出后交换文件；失败回滚；成功后重启）
            string scriptPath = Path.Combine(staging, "apply_update.ps1");
            File.WriteAllText(scriptPath, BuildApplyScript(), new UTF8Encoding(true)); // BOM：兼容 Windows PowerShell 5.1
            string appExe = Path.Combine(_appDirectory, MainExeName);
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -ExecutionPolicy Bypass -File " + Quote(scriptPath) +
                    " -AppDir " + Quote(_appDirectory) +
                    " -StagingAppDir " + Quote(payloadRoot) +
                    " -BackupDir " + Quote(backup) +
                    " -AppPid " + Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                    " -AppExe " + Quote(appExe) +
                    " -LogFile " + Quote(LogFilePath) +
                    " -SkipDirName " + Quote(Path.GetFileName(_updatesDirectory)),
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            try
            {
                (_helperLauncher ?? DefaultLauncher)(psi);
            }
            catch (Exception ex)
            {
                TryDeleteDirectory(staging);
                TryDeleteDirectory(backup);
                return Fail(L10n.F("Msg_Update_HelperLaunchFailed", ex.Message));
            }

            Log("helper-launched", $"script={scriptPath} backup={backup} pid={Environment.ProcessId}");
            requestAppShutdown();
            return new UpdateInstallResult(
                UpdateInstallOutcome.RestartScheduled,
                L10n.T("Msg_Update_InstallScheduled"),
                backup,
                LogFilePath);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Fail(L10n.F("Msg_Update_InstallException", ex.Message));
        }
    }

    /// <summary>非 ZIP 资源（EXE/MSI 等）：完整性已在校验阶段确认，交由用户运行安装程序；应用不自动接管来源未知的安装器。</summary>
    public UpdateInstallResult Handoff(string assetName, string downloadedPath)
    {
        Log("handoff", $"asset={assetName} file={downloadedPath}");
        return new UpdateInstallResult(
            UpdateInstallOutcome.HandoffRequired,
            L10n.F("Msg_Update_Handoff", assetName),
            null,
            null);
    }

    /// <summary>从备份目录恢复当前版本（回滚）。备份缺失或损坏时返回 false；恢复过程不删除备份。</summary>
    public static bool RestoreFromBackup(string backupDirectory, string appDirectory)
    {
        try
        {
            if (!Directory.Exists(backupDirectory)) return false;
            CopyDirectoryTree(backupDirectory, appDirectory, skipDirectoryNames: null);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>清理历史更新产物：保留最近 N 个备份（回滚依据），删除更早备份与超过 24 小时的 staging 目录。返回删除的目录数。</summary>
    public int CleanupOldArtifacts(int retainBackups = 1)
    {
        int removed = 0;
        try
        {
            if (Directory.Exists(BackupRoot))
            {
                List<string> backups = Directory.GetDirectories(BackupRoot)
                    .OrderByDescending(Directory.GetCreationTimeUtc)
                    .ToList();
                foreach (string old in backups.Skip(Math.Max(0, retainBackups)))
                {
                    if (TryDeleteDirectory(old)) removed++;
                }
            }
            if (Directory.Exists(StagingRoot))
            {
                foreach (string dir in Directory.GetDirectories(StagingRoot))
                {
                    if (DateTime.UtcNow - Directory.GetCreationTimeUtc(dir) > TimeSpan.FromHours(24))
                    {
                        if (TryDeleteDirectory(dir)) removed++;
                    }
                }
            }
        }
        catch { /* 清理失败不影响主流程 */ }
        return removed;
    }

    /// <summary>
    /// 解压 ZIP 到 destinationRoot，含 zip-slip 防护：拒绝 rooted 路径与含 .. 段的条目；
    /// 解压后再次以全路径复核确实落在 destinationRoot 内。损坏/非法包抛异常，由调用方归类。
    /// </summary>
    internal static void ExtractZipSafely(string zipPath, string destinationRoot)
    {
        string rootFull = Path.GetFullPath(destinationRoot);
        using ZipArchive archive = ZipFile.OpenRead(zipPath);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            string? name = entry.FullName.Replace('\\', '/');
            if (string.IsNullOrWhiteSpace(name) || name.EndsWith('/')) continue; // 目录条目

            string[] segments = name.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0) continue;
            if (Path.IsPathRooted(name) || segments.Any(s => s == ".."))
                throw new InvalidDataException("更新包内含非法路径: " + entry.FullName);

            string target = Path.GetFullPath(Path.Combine(destinationRoot, Path.Combine(segments)));
            if (!target.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("更新包内含越界路径: " + entry.FullName);

            string? dir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            entry.ExtractToFile(target, overwrite: true);
        }
    }

    /// <summary>定位安装载荷根目录：GasM.App.exe 在解压根目录，或唯一顶层子目录中。找不到返回 null。</summary>
    internal static string? LocatePayloadRoot(string extractRoot)
    {
        if (File.Exists(Path.Combine(extractRoot, MainExeName))) return extractRoot;
        string[] dirs = Directory.GetDirectories(extractRoot);
        if (dirs.Length == 1 && File.Exists(Path.Combine(dirs[0], MainExeName))) return dirs[0];
        return null;
    }

    /// <summary>递归复制目录树（跳过指定名称的顶层同名目录，避免把 updates 自身备份进去）。</summary>
    internal static void CopyDirectoryTree(string source, string destination, IReadOnlyCollection<string>? skipDirectoryNames = null)
    {
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        foreach (string dir in Directory.GetDirectories(source))
        {
            string name = Path.GetFileName(dir);
            if (skipDirectoryNames != null && skipDirectoryNames.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
            CopyDirectoryTree(dir, Path.Combine(destination, name), skipDirectoryNames);
        }
    }

    /// <summary>
    /// 生成 PowerShell 辅助脚本（UTF-8 BOM）。逻辑：等待应用进程退出（最长 120 秒）→
    /// 从 staging 复制新版本文件到应用目录并清理旧版本遗留文件（避免新旧混杂）→ 失败则从备份回滚
    /// （恢复旧版本并清除新版本新增文件）→ 重启新版本；重启失败同样必须回滚（不能只记录日志退出）。
    /// 全程写 install.log。$SkipDirName 指定清理时必须跳过的工作目录名（updates，避免误删更新工作目录）。
    /// 脚本不引用应用目录之外的可变状态，应用退出后独立运行。
    /// </summary>
    internal static string BuildApplyScript() =>
        """
        param(
            [string]$AppDir,
            [string]$StagingAppDir,
            [string]$BackupDir,
            [int]$AppPid,
            [string]$AppExe,
            [string]$LogFile,
            [string]$SkipDirName = 'updates'
        )
        $ErrorActionPreference = 'Stop'
        function Write-Log([string]$msg) {
            $line = '{0} [helper] {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $msg
            Add-Content -LiteralPath $LogFile -Value $line -Encoding UTF8
        }
        function Copy-Tree([string]$src, [string]$dst) {
            Get-ChildItem -LiteralPath $src -Recurse -File | ForEach-Object {
                $rel = $_.FullName.Substring($src.Length).TrimStart('\')
                $target = Join-Path $dst $rel
                $targetDir = Split-Path -Parent $target
                if (-not (Test-Path -LiteralPath $targetDir)) {
                    New-Item -ItemType Directory -Path $targetDir -Force | Out-Null
                }
                Copy-Item -LiteralPath $_.FullName -Destination $target -Force
            }
        }
        function Remove-StaleFiles([string]$dir, [string]$keepRoot) {
            # 删除 $dir 下相对路径不存在于 $keepRoot 的文件；跳过 $SkipDirName 工作目录
            $keep = @{}
            Get-ChildItem -LiteralPath $keepRoot -Recurse -File | ForEach-Object {
                $keep[$_.FullName.Substring($keepRoot.Length).TrimStart('\')] = $true
            }
            Get-ChildItem -LiteralPath $dir -Recurse -File | ForEach-Object {
                $rel = $_.FullName.Substring($dir.Length).TrimStart('\')
                if ($rel.StartsWith($SkipDirName + '\')) { return }
                if (-not $keep.ContainsKey($rel)) {
                    Remove-Item -LiteralPath $_.FullName -Force
                    Write-Log ('removed file outside target set: ' + $rel)
                }
            }
        }
        function Remove-EmptyDirs([string]$dir) {
            Get-ChildItem -LiteralPath $dir -Recurse -Directory |
                Sort-Object { $_.FullName.Length } -Descending |
                ForEach-Object {
                    $rel = $_.FullName.Substring($dir.Length).TrimStart('\')
                    # 必须同时跳过 updates 目录本身（rel 等于 SkipDirName）与其子目录（rel 以 SkipDirName\ 开头），否则空 updates 会被误删
                    if ($rel -eq $SkipDirName -or $rel.StartsWith($SkipDirName + '\')) { return }
                    if (-not (Get-ChildItem -LiteralPath $_.FullName -Force)) {
                        Remove-Item -LiteralPath $_.FullName -Force -ErrorAction SilentlyContinue
                    }
                }
        }
        function Rollback-FromBackup {
            Write-Log 'rolling back from backup...'
            Copy-Tree $BackupDir $AppDir
            Remove-StaleFiles $AppDir $BackupDir
            Remove-EmptyDirs $AppDir
            Write-Log 'rollback ok: previous version restored, partial new files removed'
        }
        Write-Log ('started: waiting for app pid=' + $AppPid)
        $deadline = (Get-Date).AddSeconds(120)
        while ((Get-Date) -lt $deadline) {
            $proc = Get-Process -Id $AppPid -ErrorAction SilentlyContinue
            if (-not $proc) { break }
            Start-Sleep -Milliseconds 500
        }
        $proc = Get-Process -Id $AppPid -ErrorAction SilentlyContinue
        if ($proc) {
            Write-Log 'ERROR: app process still running after 120s, aborting (no files changed)'
            exit 1
        }
        try {
            Write-Log 'swapping files...'
            Copy-Tree $StagingAppDir $AppDir
            Remove-StaleFiles $AppDir $StagingAppDir
            Remove-EmptyDirs $AppDir
            Write-Log 'swap ok'
        } catch {
            Write-Log ('ERROR: swap failed: ' + $_.Exception.Message + '; rolling back from backup')
            try {
                Rollback-FromBackup
            } catch {
                Write-Log ('ERROR: rollback failed: ' + $_.Exception.Message)
            }
            exit 1
        }
        try {
            Write-Log ('launching: ' + $AppExe)
            Start-Process -FilePath $AppExe -WorkingDirectory $AppDir
            Write-Log 'relaunch issued; install complete'
        } catch {
            Write-Log ('ERROR: relaunch failed: ' + $_.Exception.Message + '; rolling back from backup')
            try {
                Rollback-FromBackup
            } catch {
                Write-Log ('ERROR: rollback failed: ' + $_.Exception.Message)
            }
            exit 1
        }
        exit 0
        """;

    private static string Quote(string value) => '"' + value.Replace("\"", "\\\"") + '"';

    private static void DefaultLauncher(ProcessStartInfo psi)
    {
        Process.Start(psi);
    }

    private UpdateInstallResult Fail(string message)
    {
        Log("failed", message);
        return new UpdateInstallResult(UpdateInstallOutcome.Failed, message, null, null);
    }

    private void Log(string stage, string detail)
    {
        try
        {
            Directory.CreateDirectory(_updatesDirectory);
            File.AppendAllText(LogFilePath,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [installer] {stage}: {detail}{Environment.NewLine}",
                new UTF8Encoding(false));
        }
        catch { /* 日志失败不影响主流程 */ }
    }

    private static bool TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
                return true;
            }
        }
        catch { /* 删除失败（如被占用）忽略 */ }
        return false;
    }
}
