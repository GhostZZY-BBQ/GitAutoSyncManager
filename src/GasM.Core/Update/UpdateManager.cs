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
    private volatile bool _disposed;
    private readonly object _checkGate = new();
    private readonly CancellationTokenSource _lifetimeCts = new();
    private InFlightUpdateCheck? _inFlightCheck;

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

    /// <summary>检查最新版本。并发调用复用在途请求（防止定时器/启动/设置变更同时触发重复请求）。
    /// 审查修正 P1.2：共享任务不继承任何调用者的取消令牌——每个等待者只取消自己的等待，单个取消不会终止
    /// 底层请求或其他等待者；自动调度状态只要存在自动等待者就记录一次（不再完全依赖创建者）；手动检查不影响自动调度。
    /// rev.6.2 入口竞态修正：锁内二次 disposed 检查，封堵「锁外检查通过 → Dispose 完成状态切换 → 仍创建共享请求」的入口竞态。</summary>
    public async Task<UpdateCheckResult> CheckAsync(bool isAuto, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        CheckEntryProbe?.Invoke(); // rev.6.3 观察点：锁外 disposed 检查通过后、进入 _checkGate 之前调用（生产恒为 null；见 CheckEntryProbe 注释）
        InFlightUpdateCheck flight;
        bool created = false;
        lock (_checkGate)
        {
            // rev.6.2 入口竞态修正：锁外 ThrowIf 与 Dispose 可能交错——检查通过后、取得本锁之前，
            // Dispose 可能完成状态切换。若无锁内二次检查，检查线程仍会在 Dispose 之后创建新的
            // 共享请求（违反 Dispose 约定）。Dispose 已切换状态时：按既定约定抛出（与锁外检查
            // 同一形式），绝不创建新请求。若 CheckAsync 先取得锁并开始检查，Dispose 随后切换
            // 状态由既有生命周期令牌逻辑取消在途检查（见 Dispose），此处无需额外处理。
            ObjectDisposedException.ThrowIf(_disposed, this);
            InFlightUpdateCheck? existing = _inFlightCheck;
            // 审查修正 P1.2：仅复用"仍在途"的共享请求。共享任务已完成（成功/失败/取消）时，
            // 新检查必须发起全新请求，不得把旧结果交给新调用者。
            if (existing is null || existing.Task.IsCompleted)
            {
                flight = new InFlightUpdateCheck();
                _inFlightCheck = flight;
                created = true;
            }
            else
            {
                flight = existing;
            }
            if (isAuto) flight.AnyAuto = true;
            if (created)
            {
                flight.Task = RunSharedCheckAsync(flight); // 在登记自动等待者之后启动，确保同步完成时也能记录状态
                // 审查修正 P1.2：完成驱动的槽位清理——共享任务到达终态后清理在途槽位，
                // 不再按等待者数量清槽。旧实现在全部等待者取消时（Waiters<=0）提前清槽，
                // 而共享任务仍在途，导致新调用者重复发起请求。
                _ = ClearSlotWhenCompletedAsync(flight);
            }
        }

        return await AwaitWithCallerCancellationAsync(flight.Task, ct);
    }

    /// <summary>共享的底层检查任务：使用生命周期令牌（而非任何调用者令牌），保证单个等待者取消不会终止它；
    /// 自动状态通过 RecordAutoStateOnce 只记录一次。</summary>
    private async Task<UpdateCheckResult> RunSharedCheckAsync(InFlightUpdateCheck flight)
    {
        CancellationToken ct = _lifetimeCts.Token;
        try
        {
            using var checker = new GitHubUpdateChecker(_owner, _repo, _handler, _timeout, _apiBase);
            UpdateCheckResult result = await checker.CheckLatestAsync(ct);
            RecordAutoStateOnce(flight, result);
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // Dispose/生命周期取消：原样传播，不记录状态
        }
        catch (Exception ex)
        {
            UpdateCheckResult failure = new UpdateCheckResult(UpdateCheckOutcome.NetworkError, null, L10n.F("Msg_Update_CheckException", ex.Message), DateTimeOffset.UtcNow);
            RecordAutoStateOnce(flight, failure);
            return failure;
        }
    }

    /// <summary>等待共享结果，但只让"当前调用者的取消"终止其自身等待（审查修正 P1.2）。
    /// 共享任务本身不绑定调用者令牌，故单个等待者取消不会殃及其他等待者或底层请求。</summary>
    private static async Task<UpdateCheckResult> AwaitWithCallerCancellationAsync(Task<UpdateCheckResult> task, CancellationToken ct)
    {
        if (!ct.CanBeCanceled)
            return await task;

        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task completed = await Task.WhenAny(task, Task.Delay(Timeout.Infinite, linked.Token));
        if (ReferenceEquals(completed, task))
            return await task;

        ct.ThrowIfCancellationRequested(); // 仅可能由调用者 ct 取消触发
        return await task;                 // 防御性兜底（理论不可达）
    }

    /// <summary>审查修正 P1.2：完成驱动的清理——共享任务到达终态（成功/失败/取消）后清理在途槽位
    /// （若其仍是当前槽位），使后续新检查能发起全新请求。本续体同时 await 共享任务以观察其终态
    /// 异常/取消，保证全部等待者都已取消时共享任务也不会产生未观察异常。</summary>
    private async Task ClearSlotWhenCompletedAsync(InFlightUpdateCheck flight)
    {
        try
        {
            await flight.Task;
        }
        catch
        {
            // 观察共享任务的取消/失败终态；不影响下方清理动作。
        }
        lock (_checkGate)
        {
            if (ReferenceEquals(_inFlightCheck, flight))
                _inFlightCheck = null;
        }
    }

    /// <summary>审查修正 P2.7 测试 seam（internal，经 InternalsVisibleTo 对 GasM.Tests 可见）：
    /// 在 _checkGate 临界区内、自动状态落盘之前调用。生产环境恒为 null（无任何行为差异）。
    /// 测试注入阻塞钩子，以确定性制造"状态写入在途但未提交"的窗口，
    /// 用于复现 Dispose 与状态写入之间的 TOCTOU 竞态（见 UpdateManagerTests.Dispose_DoesNotReturn_WhileStateWriteInFlight）。</summary>
    internal Action<UpdateCheckResult>? StateWriteHook { get; set; }

    /// <summary>rev.6.1 P2.7 测试 seam（internal，经 InternalsVisibleTo 对 GasM.Tests 可见）：锁协调观察点。
    /// 在两处关键位置调用——(1) Dispose 置位 _disposed 的临界区内；(2) RecordAutoStateOnce 的状态写入临界区内——
    /// 并传入协调锁对象（_checkGate）。生产环境恒为 null（无任何行为差异）。
    /// 测试借此以 Monitor.IsEntered 确定性验证两处临界区是否处于同一锁协调范围，
    /// 不依赖固定延时或调度运气（见 UpdateManagerTests.Dispose_StateFlip_And_StateWrite_ShareSameLockCoordination）。</summary>
    internal Action<string, object>? LockCoordinationProbe { get; set; }

    /// <summary>rev.6.3 入口竞态测试观察点（internal，经 InternalsVisibleTo 对 GasM.Tests 可见）：锁协调观察点。
    /// 在 CheckAsync 锁外 disposed 检查通过之后、进入 _checkGate 临界区之前调用。生产环境恒为 null（无任何行为差异）。
    /// 测试借此确定性构造「锁外检查通过 → Dispose 完成状态切换 → 检查线程进入锁体」的交错窗口
    /// （见 UpdateManagerTests.CheckAsync_RaceWithDispose_LockRecheck_RejectsWithoutCreatingRequest），
    /// 取代 rev.6.2 的线程状态轮询同步，不依赖固定延时或调度运气。</summary>
    internal Action? CheckEntryProbe { get; set; }

    /// <summary>自动调度状态只记录一次：存在自动等待者才记录（手动检查不影响自动调度）；释放后绝不写入。</summary>
    private void RecordAutoStateOnce(InFlightUpdateCheck flight, UpdateCheckResult result)
    {
        lock (_checkGate)
        {
            if (flight.StateRecorded || _disposed) return;
            flight.StateRecorded = true;
            if (!flight.AnyAuto) return;
            LockCoordinationProbe?.Invoke("RecordAutoStateOnce", _checkGate); // rev.6.1 P2.7 观察点：锁内、状态写入临界区（生产恒为 null）
            StateWriteHook?.Invoke(result); // P2.7 测试 seam：生产恒为 null；持锁、写入之前调用
            if (result.IsSuccess) RecordAutoCheckSuccess(result);
            else RecordAutoCheckFailure(result);
        }
    }

    /// <summary>在途更新检查的共享状态：多个等待者复用一个底层请求，自动状态只记录一次。</summary>
    private sealed class InFlightUpdateCheck
    {
        public Task<UpdateCheckResult> Task = null!; // 由 CheckAsync 在锁内、登记自动等待者之后立即赋值
        public bool AnyAuto;                         // 是否曾有自动等待者（决定是否记录自动状态）
        public bool StateRecorded;                   // 自动状态是否已记录（至多一次）
    }

    /// <summary>自动检查成功：记录调度时间并清除失败退避、复位连续失败计数。</summary>
    private void RecordAutoCheckSuccess(UpdateCheckResult result)
    {
        UpdateSettings.SaveLastCheckUtc(_settings, result.CheckedAtUtc.UtcDateTime);
        UpdateSettings.SaveBackoffState(_settings, null, 0);
    }

    /// <summary>自动检查失败：累加连续失败计数、记录失败时间，并依据诊断推算退避窗口（防止失败风暴）。</summary>
    private void RecordAutoCheckFailure(UpdateCheckResult result)
    {
        DateTime nowUtc = DateTime.UtcNow;
        int consecutive = ReadSettings().ConsecutiveFailures + 1;
        UpdateFailureKind kind = result.Diagnostics?.FailureKind ?? UpdateFailureKind.HttpOther;
        DateTime backoffUntil = UpdateSettings.ComputeBackoffUntil(kind, result.Diagnostics, consecutive, nowUtc);
        UpdateSettings.SaveBackoffState(_settings, backoffUntil, consecutive);
        UpdateSettings.SaveLastFailureUtc(_settings, nowUtc);
    }

    /// <summary>到期才执行自动检查：未启用或间隔未到返回 null（调用方无需刷新 UI）。</summary>
    public async Task<UpdateCheckResult?> RunAutoCheckIfDueAsync(CancellationToken ct = default)
    {
        UpdateSettings s = ReadSettings();
        if (!UpdateSettings.ShouldCheckNow(s.LastCheckUtc, s.IntervalHours, s.BackoffUntilUtc, DateTime.UtcNow, s.AutoCheckEnabled))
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

    public void Dispose()
    {
        // 审查修正 P2.7：_disposed 的置位必须与 RecordAutoStateOnce 的 _checkGate 临界区互斥。
        // 否则存在"RecordAutoStateOnce 读到 _disposed=false → Dispose 置位并返回 → RecordAutoStateOnce
        // 继续写入"的 TOCTOU，状态写入会落在 Dispose 返回之后。取消放在锁外执行，
        // Dispose 不会长时间占用锁；幂等性保留（锁内第二次调用发现 _disposed 已为 true 直接返回）。
        lock (_checkGate)
        {
            if (_disposed) return;
            LockCoordinationProbe?.Invoke("Dispose", _checkGate); // rev.6.1 P2.7 观察点：锁内、_disposed 置位处（生产恒为 null）
            _disposed = true;
        }
        // 取消在途检查的生命周期令牌，使其尽快中止；不在此处置 CTS（避免与并发检查的令牌使用竞争）。
        try { _lifetimeCts.Cancel(); } catch { /* 取消失败不影响释放语义 */ }
    }
}
