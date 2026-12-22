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
/// 完整备份当前版本到 updates\backup → 生成 PowerShell 辅助脚本 → 写待确认更新状态 → 启动辅助进程 →
/// 请求应用退出。辅助进程等待应用退出后交换文件并启动新版本，只有新版本完成初始化并写回绑定本次令牌的
/// 健康确认标记后才算成功；交换失败、启动即崩溃、初始化失败或超时未确认均自动停止异常新进程、从备份回滚并重启旧版本。
/// 健康确认成功前不清理旧版本备份/待确认状态；任何失败都保证当前版本未被改动（或可从备份恢复）。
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
    public string HealthRoot => Path.Combine(_updatesDirectory, "health");
    public string PendingStatePath => Path.Combine(_updatesDirectory, "pending-update.json");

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
            if (File.Exists(PendingStatePath))
                return Fail(L10n.F("Msg_Update_PendingRecoveryExists", PendingStatePath));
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

            // 4) 生成辅助脚本 + 待确认状态 + 5) 启动辅助进程（交换→启动新版本→等待健康确认→失败回滚）
            string scriptPath = Path.Combine(staging, "apply_update.ps1");
            File.WriteAllText(scriptPath, BuildApplyScript(), new UTF8Encoding(true)); // BOM：兼容 Windows PowerShell 5.1
            string appExe = Path.Combine(_appDirectory, MainExeName);
            string token = Guid.NewGuid().ToString("N");
            string markerPath = Path.Combine(HealthRoot, token + ".json");
            long oldStartTicks;
            try
            {
                using Process current = Process.GetCurrentProcess();
                oldStartTicks = current.StartTime.ToUniversalTime().Ticks;
            }
            catch { oldStartTicks = 0; }
            var pendingState = new UpdatePendingState
            {
                Token = token,
                Phase = "prepared",
                AppDir = _appDirectory,
                BackupDir = backup,
                StagingAppDir = payloadRoot,
                AppExe = appExe,
                HealthMarker = markerPath,
                PendingState = PendingStatePath,
                ScriptPath = scriptPath,
                CreatedAtUtc = DateTime.UtcNow.ToString("O"),
                UpdatedAtUtc = DateTime.UtcNow.ToString("O"),
            };
            try
            {
                UpdateHealthHandshake.WritePendingStateAtomic(PendingStatePath, pendingState);
            }
            catch (Exception ex)
            {
                TryDeleteDirectory(staging);
                TryDeleteDirectory(backup);
                return Fail(L10n.F("Msg_Update_InstallException", ex.Message));
            }
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -ExecutionPolicy Bypass -File " + Quote(scriptPath) +
                    " -AppDir " + Quote(_appDirectory) +
                    " -StagingAppDir " + Quote(payloadRoot) +
                    " -BackupDir " + Quote(backup) +
                    " -AppPid " + Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                    " -AppStartTimeUtcTicks " + oldStartTicks.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                    " -AppExe " + Quote(appExe) +
                    " -LogFile " + Quote(LogFilePath) +
                    " -SkipDirName " + Quote(Path.GetFileName(_updatesDirectory)) +
                    " -UpdateToken " + Quote(token) +
                    " -HealthMarker " + Quote(markerPath) +
                    " -PendingState " + Quote(PendingStatePath) +
                    " -HealthTimeoutSeconds " + UpdateHealthHandshake.DefaultHealthTimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            try
            {
                (_helperLauncher ?? DefaultLauncher)(psi);
            }
            catch (Exception ex)
            {
                TryDeleteFile(PendingStatePath);
                TryDeleteDirectory(staging);
                TryDeleteDirectory(backup);
                return Fail(L10n.F("Msg_Update_HelperLaunchFailed", ex.Message));
            }

            Log("helper-launched", $"script={scriptPath} backup={backup} pid={Environment.ProcessId} token={token}");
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
        // 待确认、回滚中或回滚失败时，备份/待确认状态/日志都是恢复依据，清理必须完全让路。
        if (File.Exists(PendingStatePath)) return 0;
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
            if (Directory.Exists(HealthRoot))
            {
                foreach (string marker in Directory.GetFiles(HealthRoot))
                {
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(marker) > TimeSpan.FromHours(24))
                        TryDeleteFile(marker);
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
    /// 生成 PowerShell 辅助脚本（UTF-8 BOM）。默认（Apply）流程：
    /// 命名互斥量拒绝同一令牌的重复辅助进程 → 按 PID+启动时间等待旧进程退出（最长 120 秒）→
    /// 从 staging 部署新版本并清理旧遗留文件（updates 工作目录除外）→ 启动带一次性令牌的新版本 →
    /// 轮询绑定令牌、新版本 PID 与启动时间的 ready/failed 健康标记（默认 30 秒；-- 标记来自旧版本/错误令牌/PID/启动时间/损坏均忽略）。
    /// ready → 仅清理本次标记与待确认状态，保留备份；failed/进程提前退出/超时 → 安全终止异常新进程 →
    /// 从备份恢复完整旧版本并清除新文件 → 重新启动旧版本并保留备份。回滚失败时保留备份、待确认状态、
    /// 失败标记与明确日志，绝不声称恢复成功。WatchOnly 供应用接续已异常退出的辅助进程；RecoverOnly 供应用
    /// 在辅助进程异常退出后执行回滚恢复。全程写 install.log；$SkipDirName（updates）工作目录永不删除。
    /// </summary>
    internal static string BuildApplyScript() =>
        """
        param(
            [string]$AppDir,
            [string]$StagingAppDir,
            [string]$BackupDir,
            [int]$AppPid,
            [long]$AppStartTimeUtcTicks = 0,
            [string]$AppExe,
            [string]$LogFile,
            [string]$SkipDirName = 'updates',
            [string]$UpdateToken = '',
            [string]$HealthMarker = '',
            [string]$PendingState = '',
            [int]$HealthTimeoutSeconds = 30,
            [string]$AppArguments = '',
            [string]$RollbackAppArguments = '',
            [switch]$WatchOnly,
            [switch]$RecoverOnly
        )
        $ErrorActionPreference = 'Stop'
        $script:newProcId = 0
        $script:newProcStartTicks = 0
        $script:helperStartTicks = 0
        $script:selfPath = $PSCommandPath  # 脚本自身路径：Write-State 保留它，恢复辅助进程据此重启脚本

        function Write-Log([string]$msg) {
            try {
                $line = '{0} [helper] {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $msg
                Add-Content -LiteralPath $LogFile -Value $line -Encoding UTF8
            } catch { }
        }
        function Write-State([string]$Phase, [string]$ErrorMessage = '') {
            if ([string]::IsNullOrWhiteSpace($PendingState)) { return }
            try {
                $state = [ordered]@{
                    token = $UpdateToken
                    phase = $Phase
                    appDir = $AppDir
                    backupDir = $BackupDir
                    stagingAppDir = $StagingAppDir
                    appExe = $AppExe
                    healthMarker = $HealthMarker
                    pendingState = $PendingState
                    scriptPath = $script:selfPath
                    helperPid = $PID
                    helperStartTimeUtcTicks = $script:helperStartTicks
                    newPid = $script:newProcId
                    newStartTimeUtcTicks = $script:newProcStartTicks
                    error = $ErrorMessage
                    updatedAtUtc = (Get-Date).ToUniversalTime().ToString('o')
                }
                $json = $state | ConvertTo-Json -Depth 4 -Compress
                $tmp = $PendingState + '.tmp-' + $PID
                [IO.File]::WriteAllText($tmp, $json, (New-Object Text.UTF8Encoding($false)))
                Move-Item -LiteralPath $tmp -Destination $PendingState -Force
            } catch {
                Write-Log ('WARN: pending state write failed: ' + $_.Exception.Message)
            }
        }
        function Quote-Arg([string]$value) {
            return '"' + $value.Replace('"', '\"') + '"'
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
        function Test-AppIdentity([int]$ProcessId, [long]$StartTicks) {
            if ($ProcessId -le 0) { return $false }
            try {
                $p = Get-Process -Id $ProcessId -ErrorAction Stop
                if ($p.HasExited) { return $false }
                if ($StartTicks -le 0) { return $true }
                return ($p.StartTime.ToUniversalTime().Ticks -eq $StartTicks)
            } catch { return $false }
        }
        function Get-NewAppCandidates {
            $result = @()
            $appExeFull = [IO.Path]::GetFullPath($AppExe)
            foreach ($p in @(Get-Process -ErrorAction SilentlyContinue)) {
                try {
                    if ($p.Id -eq $PID) { continue }
                    $path = $null
                    try { $path = $p.Path } catch { continue }
                    if ([string]::IsNullOrWhiteSpace($path)) { continue }
                    if (-not [string]::Equals([IO.Path]::GetFullPath($path), $appExeFull, [StringComparison]::OrdinalIgnoreCase)) { continue }
                    $result += $p
                } catch { }
            }
            return $result
        }
        function Stop-AbnormalNewApp {
            foreach ($p in @(Get-NewAppCandidates)) {
                try {
                    $ticks = 0
                    try { $ticks = $p.StartTime.ToUniversalTime().Ticks } catch { }
                    Write-Log ('terminating abnormal new app: pid=' + $p.Id + ' startTicks=' + $ticks)
                    $p.Kill()
                } catch {
                    Write-Log ('WARN: terminate abnormal new app failed: ' + $_.Exception.Message)
                }
            }
            $waitDeadline = (Get-Date).AddSeconds(5)
            while ((Get-Date) -lt $waitDeadline) {
                if (@(Get-NewAppCandidates).Count -eq 0) { break }
                Start-Sleep -Milliseconds 100
            }
            $remaining = @(Get-NewAppCandidates)
            if ($remaining.Count -gt 0) {
                foreach ($p in $remaining) {
                    try { Write-Log ('WARN: abnormal new app still alive, retrying kill: pid=' + $p.Id); $p.Kill() } catch { }
                }
                Start-Sleep -Milliseconds 500
            }
        }
        function Remove-HealthMarker {
            try { if (Test-Path -LiteralPath $HealthMarker) { Remove-Item -LiteralPath $HealthMarker -Force } } catch { }
        }
        function Remove-PendingIfOwned {
            if ([string]::IsNullOrWhiteSpace($PendingState)) { return }
            try {
                if (-not (Test-Path -LiteralPath $PendingState)) { return }
                $st = Get-Content -LiteralPath $PendingState -Raw -Encoding UTF8 | ConvertFrom-Json
                if ([string]::Equals([string]$st.token, $UpdateToken, [StringComparison]::OrdinalIgnoreCase)) {
                    Remove-Item -LiteralPath $PendingState -Force
                }
            } catch {
                Write-Log ('WARN: pending state cleanup skipped: ' + $_.Exception.Message)
            }
        }
        function Invoke-RollbackAndRelaunch {
            Write-State 'rolling_back'
            try {
                Rollback-FromBackup
            } catch {
                $msg = $_.Exception.Message
                Write-Log ('ERROR: rollback failed: ' + $msg + '; backup preserved at ' + $BackupDir)
                Write-State 'rollback_failed' $msg
                return $false
            }
            Write-Log ('rollback complete; backup retained at ' + $BackupDir)
            Remove-HealthMarker
            try {
                Write-Log ('relaunching old version: ' + $AppExe)
                if ([string]::IsNullOrWhiteSpace($RollbackAppArguments)) {
                    $oldProc = Start-Process -FilePath $AppExe -WorkingDirectory $AppDir -PassThru
                } else {
                    $oldProc = Start-Process -FilePath $AppExe -WorkingDirectory $AppDir -ArgumentList $RollbackAppArguments -PassThru
                }
                Write-Log ('old version relaunch issued: pid=' + $oldProc.Id + '; backup retained at ' + $BackupDir)
                Remove-PendingIfOwned
                Write-Log 'old version relaunch complete; rollback state cleared; backup retained'
                return $true
            } catch {
                $msg = $_.Exception.Message
                Write-Log ('ERROR: old version relaunch failed: ' + $msg + '; backup preserved at ' + $BackupDir)
                Write-State 'relaunch_old_failed' $msg
                return $false
            }
        }
        function Get-HealthMarkerState {
            if ([string]::IsNullOrWhiteSpace($HealthMarker) -or -not (Test-Path -LiteralPath $HealthMarker)) {
                return @{ kind = 'missing'; detail = 'ready marker missing' }
            }
            try {
                $m = Get-Content -LiteralPath $HealthMarker -Raw -Encoding UTF8 | ConvertFrom-Json
            } catch {
                return @{ kind = 'invalid'; detail = 'marker JSON invalid' }
            }
            if ($null -eq $m -or [string]::IsNullOrWhiteSpace([string]$m.token)) {
                return @{ kind = 'invalid'; detail = 'marker token missing' }
            }
            if (-not [string]::Equals([string]$m.token, $UpdateToken, [StringComparison]::OrdinalIgnoreCase)) {
                return @{ kind = 'invalid'; detail = 'marker token mismatch' }
            }
            $markerPid = 0
            $markerStartTicks = 0
            try {
                $markerPid = [int]$m.pid
                $markerStartTicks = [long]$m.processStartTimeUtcTicks
            } catch {
                return @{ kind = 'invalid'; detail = 'marker process identity invalid' }
            }
            if ($script:newProcId -le 0 -or $script:newProcStartTicks -le 0 -or
                $markerPid -ne $script:newProcId -or $markerStartTicks -ne $script:newProcStartTicks) {
                return @{ kind = 'invalid'; detail = ('marker process identity mismatch: expected pid=' + $script:newProcId + ' startTicks=' + $script:newProcStartTicks + ', got pid=' + $markerPid + ' startTicks=' + $markerStartTicks) }
            }
            $status = ([string]$m.status).ToLowerInvariant()
            if ($status -eq 'ready') {
                return @{ kind = 'ready'; detail = ([string]$m.pid + '@' + (Get-Date -Format 'HH:mm:ss')) }
            }
            if ($status -eq 'failed') {
                $err = [string]$m.error
                if ([string]::IsNullOrWhiteSpace($err)) { $err = 'no error detail' }
                return @{ kind = 'failed'; detail = $err }
            }
            return @{ kind = 'invalid'; detail = ('unknown marker status: ' + $status) }
        }

        if ([string]::IsNullOrWhiteSpace($UpdateToken) -or [string]::IsNullOrWhiteSpace($HealthMarker)) {
            Write-Log 'ERROR: missing update token or health marker argument; refusing legacy unconfirmed update path'
            exit 1
        }
        $script:helperMutex = [System.Threading.Mutex]::new($false, ('Local\GasM.Update.Helper.' + $UpdateToken))
        $mutexOwned = $false
        try { $mutexOwned = $script:helperMutex.WaitOne(0) }
        catch [System.Threading.AbandonedMutexException] { $mutexOwned = $true }
        if (-not $mutexOwned) {
            Write-Log ('duplicate helper rejected: token=' + $UpdateToken + ' pid=' + $PID)
            exit 2
        }
        try { $script:helperStartTicks = (Get-Process -Id $PID).StartTime.ToUniversalTime().Ticks } catch { }

        if ($RecoverOnly) {
            Write-State 'recovering'
            Write-Log ('recover-only started: token=' + $UpdateToken + ' app pid=' + $AppPid)
            $exitDeadline = (Get-Date).AddSeconds(15)
            while ((Get-Date) -lt $exitDeadline) {
                if (-not (Test-AppIdentity $AppPid $AppStartTimeUtcTicks)) { break }
                Start-Sleep -Milliseconds 200
            }
            if (Test-AppIdentity $AppPid $AppStartTimeUtcTicks) {
                Write-Log ('terminating unresponsive abnormal new app before recovery: pid=' + $AppPid)
                try {
                    $proc = Get-Process -Id $AppPid -ErrorAction Stop
                    if ($AppStartTimeUtcTicks -le 0 -or $proc.StartTime.ToUniversalTime().Ticks -eq $AppStartTimeUtcTicks) {
                        $proc.Kill()
                        [void]$proc.WaitForExit(5000)
                    }
                } catch { Write-Log ('WARN: terminate for recovery failed: ' + $_.Exception.Message) }
            }
            [void](Invoke-RollbackAndRelaunch)
            exit 1
        }

        if (-not $WatchOnly) {
            Write-State 'helper_started'
            Write-Log ('started: waiting for app pid=' + $AppPid)
            $deadline = (Get-Date).AddSeconds(120)
            while ((Get-Date) -lt $deadline) {
                if (-not (Test-AppIdentity $AppPid $AppStartTimeUtcTicks)) { break }
                Start-Sleep -Milliseconds 250
            }
            if (Test-AppIdentity $AppPid $AppStartTimeUtcTicks) {
                Write-Log 'ERROR: app process still running after 120s, aborting (no files changed)'
                Remove-PendingIfOwned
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
                [void](Invoke-RollbackAndRelaunch)
                exit 1
            }
            try {
                Remove-HealthMarker
                $healthDir = Split-Path -Parent $HealthMarker
                if (-not [string]::IsNullOrWhiteSpace($healthDir) -and -not (Test-Path -LiteralPath $healthDir)) {
                    New-Item -ItemType Directory -Path $healthDir -Force | Out-Null
                }
                Write-State 'launching'
                $healthArgs = '--update-health-ready ' + (Quote-Arg $HealthMarker) +
                    ' --update-health-token ' + (Quote-Arg $UpdateToken) +
                    ' --update-health-state ' + (Quote-Arg $PendingState)
                $launchArgs = $healthArgs
                if (-not [string]::IsNullOrWhiteSpace($AppArguments)) {
                    $launchArgs = $AppArguments + ' ' + $healthArgs
                }
                Write-Log ('launching new version: ' + $AppExe)
                $newProc = Start-Process -FilePath $AppExe -WorkingDirectory $AppDir -ArgumentList $launchArgs -PassThru
                $script:newProcId = $newProc.Id
                try { $script:newProcStartTicks = $newProc.StartTime.ToUniversalTime().Ticks } catch { $script:newProcStartTicks = 0 }
                Write-Log ('new version launched: pid=' + $script:newProcId + '; awaiting health marker')
            } catch {
                Write-Log ('ERROR: new version launch failed: ' + $_.Exception.Message + '; rolling back from backup')
                [void](Invoke-RollbackAndRelaunch)
                exit 1
            }
        } else {
            Write-State 'awaiting_health'
            Write-Log ('watch-only started: token=' + $UpdateToken + ' app pid=' + $AppPid)
            $script:newProcId = $AppPid
            $script:newProcStartTicks = $AppStartTimeUtcTicks
        }

        $healthDeadline = (Get-Date).AddSeconds([Math]::Max(1, $HealthTimeoutSeconds))
        $outcome = ''
        $reason = ''
        $lastInvalid = ''
        while ((Get-Date) -lt $healthDeadline) {
            $m = Get-HealthMarkerState
            if ($m.kind -eq 'ready') { $outcome = 'ready'; break }
            if ($m.kind -eq 'failed') {
                $outcome = 'failed'
                $reason = 'new version reported initialization failure: ' + $m.detail
                break
            }
            if ($m.kind -eq 'invalid' -and $m.detail -ne $lastInvalid) {
                Write-Log ('ignoring health marker: ' + $m.detail)
                $lastInvalid = $m.detail
            }
            if (($script:newProcId -gt 0) -and ($script:newProcStartTicks -gt 0) -and
                (-not (Test-AppIdentity $script:newProcId $script:newProcStartTicks))) {
                Start-Sleep -Milliseconds 80
                $lastMarker = Get-HealthMarkerState
                if ($lastMarker.kind -eq 'ready') { $outcome = 'ready'; break }
                if ($lastMarker.kind -eq 'failed') {
                    $outcome = 'failed'
                    $reason = 'new version reported initialization failure: ' + $lastMarker.detail
                    break
                }
                if (@(Get-NewAppCandidates).Count -eq 0) {
                    $outcome = 'exited'
                    $reason = 'new process exited before ready marker (pid=' + $script:newProcId + ')'
                    break
                }
            }
            Start-Sleep -Milliseconds 150
        }
        if ([string]::IsNullOrEmpty($outcome)) {
            $lastMarker = Get-HealthMarkerState
            if ($lastMarker.kind -eq 'ready') { $outcome = 'ready' }
            elseif ($lastMarker.kind -eq 'failed') {
                $outcome = 'failed'
                $reason = 'new version reported initialization failure: ' + $lastMarker.detail
            } else {
                $outcome = 'timeout'
                $reason = 'health timeout after ' + [Math]::Max(1, $HealthTimeoutSeconds) + 's: no valid ready marker'
            }
        }

        if ($outcome -ne 'ready') {
            Write-Log ('health check failed: ' + $reason + '; terminating abnormal new app and rolling back')
            [void](Stop-AbnormalNewApp)
            [void](Invoke-RollbackAndRelaunch)
            exit 1
        }

        Write-Log ('health confirmed: token=' + $UpdateToken + '; new app is ready')
        Remove-HealthMarker
        Remove-PendingIfOwned
        Write-Log 'pending state cleared; backup retained; update complete'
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

    private static bool TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                return true;
            }
        }
        catch { /* 忽略 */ }
        return false;
    }
}
