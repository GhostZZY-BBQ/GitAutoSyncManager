using System.Diagnostics;
using GasM.Core.Data;
using GasM.Core.App;
using GasM.Core.Localization;

namespace GasM.Core.Update;

/// <summary>
/// 更新流程管理器：检查 → 下载 → 完整性校验 → 安装（ZIP 备份+辅助进程交换重启 / EXE·MSI 移交），
/// 全过程结构化日志（JSONL）。版本检查复用 GitHubUpdateChecker（不重写）；
/// 自动检查依据 UpdateSettings.ShouldCheckNow 判定，避免每次启动都重复请求更新源。
/// </summary>
public sealed class UpdateManager : IDisposable
{
    public const string DefaultApiBase = "https://api.github.com";

    private readonly SettingsRepository _settings;
    private readonly string _owner;
    private readonly string _repo;
    private readonly string _appDirectory;
    private readonly string _updatesDirectory;
    private readonly string _apiBase;
    private readonly HttpMessageHandler? _handler;
    private readonly TimeSpan? _timeout;
    private readonly Action? _requestShutdown;
    private readonly Action<ProcessStartInfo>? _helperLauncher;
    private bool _disposed;

    /// <param name="settings">设置仓储（自动检查开关/间隔/上次检查时间持久化于此）。</param>
    /// <param name="owner">更新仓库属主。</param>
    /// <param name="repo">更新仓库名。</param>
    /// <param name="appDirectory">当前应用目录（安装备份与重启的目标）。</param>
    /// <param name="updatesDirectory">更新工作目录；null 使用 %LOCALAPPDATA%\GasM\updates。</param>
    /// <param name="apiBase">更新 API 基地址；null 使用 https://api.github.com（本地源测试可注入）。</param>
    /// <param name="handler">传输层处理器（测试注入替身）。</param>
    /// <param name="timeout">网络超时；null 使用各组件默认值。</param>
    /// <param name="requestShutdown">安装成功后请求应用退出（UI 层封送到 UI 线程关闭）。</param>
    /// <param name="helperLauncher">辅助进程启动器（测试注入替身）。</param>
    public UpdateManager(
        SettingsRepository settings,
        string owner,
        string repo,
        string appDirectory,
        string? updatesDirectory = null,
        string? apiBase = null,
        HttpMessageHandler? handler = null,
        TimeSpan? timeout = null,
        Action? requestShutdown = null,
        Action<ProcessStartInfo>? helperLauncher = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (string.IsNullOrWhiteSpace(owner)) throw new ArgumentException(L10n.T("Msg_Update_NotEmptyOwner"), nameof(owner));
        if (string.IsNullOrWhiteSpace(repo)) throw new ArgumentException(L10n.T("Msg_Update_NotEmptyRepo"), nameof(repo));
        if (string.IsNullOrWhiteSpace(appDirectory)) throw new ArgumentException(L10n.T("Msg_Update_NotEmptyAppDir"), nameof(appDirectory));
        _settings = settings;
        _owner = owner.Trim();
        _repo = repo.Trim();
        _appDirectory = Path.GetFullPath(appDirectory);
        _updatesDirectory = Path.GetFullPath(updatesDirectory ?? AppPaths.GetUpdateDirectory());
        _apiBase = string.IsNullOrWhiteSpace(apiBase) ? DefaultApiBase : apiBase.Trim().TrimEnd('/');
        _handler = handler;
        _timeout = timeout;
        _requestShutdown = requestShutdown;
        _helperLauncher = helperLauncher;
    }

    public string UpdatesDirectory => _updatesDirectory;

    public UpdateSettings ReadSettings() => UpdateSettings.Load(_settings);

    /// <summary>检查最新版本。isAuto=true 且检查成功时记录检查时间（自动检查调度依据；手动检查不重置自动调度）。</summary>
    public async Task<UpdateCheckResult> CheckAsync(bool isAuto, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        try
        {
            using var checker = new GitHubUpdateChecker(_owner, _repo, _handler, _timeout, _apiBase);
            UpdateCheckResult result = await checker.CheckLatestAsync(ct);
            if (result.IsSuccess && isAuto)
                UpdateSettings.SaveLastCheckUtc(_settings, result.CheckedAtUtc.UtcDateTime);
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(UpdateCheckOutcome.NetworkError, null, L10n.F("Msg_Update_CheckException", ex.Message), DateTimeOffset.UtcNow);
        }
    }

    /// <summary>到期才执行自动检查：未启用或间隔未到返回 null（调用方无需刷新 UI）。</summary>
    public async Task<UpdateCheckResult?> RunAutoCheckIfDueAsync(CancellationToken ct = default)
    {
        UpdateSettings s = ReadSettings();
        if (!UpdateSettings.ShouldCheckNow(s.LastCheckUtc, s.IntervalHours, DateTime.UtcNow, s.AutoCheckEnabled))
            return null;
        return await CheckAsync(isAuto: true, ct);
    }

    /// <summary>
    /// 下载并完整性校验更新资源：大小（发布元数据）→ SHA256（发布说明按约定声明时）→ ZIP 结构（CRC）。
    /// 校验失败即删除已下载文件并返回 VerificationFailed——绝不放行损坏包。
    /// </summary>
    public async Task<UpdateDownloadResult> DownloadAndVerifyAsync(
        UpdateReleaseInfo release,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(release);

        if (string.IsNullOrWhiteSpace(release.DownloadAssetUrl))
            return new UpdateDownloadResult(UpdateDownloadOutcome.NetworkError, null, 0, L10n.T("Msg_Update_NoDownloadAsset"));

        string assetName = DeriveAssetName(release);
        string safeTag = SanitizeFileName(release.TagName);
        string target = Path.Combine(_updatesDirectory, "downloads", safeTag, SanitizeFileName(assetName));

        var downloader = new UpdateDownloader(_handler, _timeout);
        try
        {
            UpdateDownloadResult result = await downloader.DownloadAsync(
                release.DownloadAssetUrl, target, release.DownloadAssetSizeBytes, progress, ct);
            if (result.Outcome != UpdateDownloadOutcome.Success || result.FilePath is null)
                return result;

            bool isZip = assetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
            string? declaredSha = UpdateIntegrity.TryGetDeclaredSha256(release.Body, out string sha) ? sha : null;
            UpdateVerificationResult verify = UpdateIntegrity.Verify(
                result.FilePath, release.DownloadAssetSizeBytes, declaredSha, isZip);
            if (!verify.Passed)
            {
                TryDeleteFile(result.FilePath);
                return new UpdateDownloadResult(
                    UpdateDownloadOutcome.VerificationFailed, null, result.BytesReceived,
                    L10n.F("Msg_Update_IntegrityFailed", verify.Error ?? ""));
            }
            return result;
        }
        finally
        {
            downloader.Dispose();
        }
    }

    /// <summary>安装已下载并通过校验的更新包：ZIP → 备份+辅助进程交换+重启；EXE/MSI 等 → 移交用户运行安装程序。</summary>
    public Task<UpdateInstallResult> InstallAsync(UpdateReleaseInfo release, UpdateDownloadResult download, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(release);
        ArgumentNullException.ThrowIfNull(download);

        var installer = new UpdateInstaller(_appDirectory, _updatesDirectory, _helperLauncher);
        string assetName = DeriveAssetName(release);
        if (assetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            if (download.FilePath is null)
                return Task.FromResult(new UpdateInstallResult(
                    UpdateInstallOutcome.Failed, L10n.T("Msg_Update_DownloadPathMissing"), null, null));
            return installer.InstallZipAsync(download.FilePath, release.Version, _requestShutdown ?? (() => { }), ct);
        }
        if (download.FilePath is null)
            return Task.FromResult(new UpdateInstallResult(
                UpdateInstallOutcome.Failed, L10n.T("Msg_Update_DownloadPathMissing"), null, null));
        return Task.FromResult(installer.Handoff(assetName, download.FilePath));
    }

    private static string DeriveAssetName(UpdateReleaseInfo release)
    {
        if (!string.IsNullOrWhiteSpace(release.DownloadAssetName)) return release.DownloadAssetName.Trim();
        try
        {
            string name = Path.GetFileName(new Uri(release.DownloadAssetUrl!).AbsolutePath);
            if (!string.IsNullOrWhiteSpace(name)) return name;
        }
        catch { /* 非法 URL 等：走默认名 */ }
        return release.DownloadAssetUrl!.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            ? "update-package.zip"
            : "update-package.bin";
    }

    private static string SanitizeFileName(string name)
    {
        string sanitized = string.Join("_", name.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));
        return string.IsNullOrWhiteSpace(sanitized) ? "unnamed" : sanitized;
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public void Dispose() => _disposed = true;
}
