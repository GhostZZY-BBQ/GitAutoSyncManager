using System.Text.Json;
using GasM.Core.Data;
using GasM.Core.Git;
using GasM.Core.Localization;
using GasM.Core.Models;
using GasM.Core.Security;

namespace GasM.Core.Sync;

/// <summary>
/// 单仓库同步引擎（v3）：显式触发的决策周期 → 隔离提交/推送。
///
/// v3 起不再使用 FileSystemWatcher 自动提交/推送：
/// 生产环境的上传统一由 UploadService 按「自动扫描上传（固定间隔）」或「一键上传」触发
/// （扫描 → 密钥扫描 → 隔离提交 → 推送，见 UploadService.UploadCoreAsync）。
/// 引擎保留完整周期能力（候选计算/密钥扫描/退避重试/暂存让路/冲突阻断），仅供显式调用：
/// EngineHost.SyncNowAsync 与测试驱动；RepoInfo.AutoCommit/AutoPush 旧开关已取消（v3 迁移置 0）。
///
/// 设计要点（稳定性优先）：
/// - 所有 git 写操作走 GitRepo 白名单 API（隔离索引提交 + CAS 引用更新），绝不 reset/clean/checkout；
/// - 候选文件先过排除规则与文件策略，再过密钥扫描；扫描失败一律阻断（fail-closed）；
/// - 用户暂存区非空时自动提交让路（PauseStaged）；
/// - 推送失败按指数退避重试，耗尽后进入 Error，本地提交始终保留；
/// - 远程领先（non-fast-forward / fetch 后 behind&gt;0）进入 Conflict，等待人工处理；
/// - 周期互斥（Interlocked），周期中到达的触发合并为一次重跑（_rerunRequested）；
/// - 任何未捕获异常只记录历史，绝不让进程崩溃。
///
/// 线程模型：周期在调度器回调/调用方线程执行；
/// 数据库经 SqliteConnection 内部锁串行化。UI 层通过事件订阅状态变化，不得跨线程直接操作控件。
/// </summary>
public sealed class SyncEngine : IDisposable
{
    private readonly Database _db;
    private readonly RepoInfo _repo;
    private readonly GitRepo _git;
    private readonly IScheduler _scheduler;
    private readonly BackoffPolicy _backoff;
    private readonly SecretScanner _scanner;
    private readonly FilePolicy _filePolicy;
    private readonly IReadOnlyList<string> _extraExcludes;

    private ExclusionRules _rules = ExclusionRules.Empty;
    private bool _started;
    private bool _disposed;

    private RepoState _state = RepoState.Idle;
    private PushResultKind? _lastPushFailure;
    private int _failedPushAttempts;
    private DateTime _nextRetryAtUtc = DateTime.MinValue;

    /// <summary>终态暂停：用户手动暂停、凭据失败、密钥阻断——周期不再自动评估，必须用户 Resume。</summary>
    private bool _pauseTerminal;

    /// <summary>软暂停（用户暂存让路）：周期继续评估，暂存清空后自动恢复提交；仅用于去重日志。</summary>
    private bool _stagedPaused;

    private int _cycleRunning;    // 0/1：周期互斥
    private int _rerunRequested;  // 0/1：周期运行中收到的触发，结束后补跑一次

    /// <summary>状态变化事件（在引擎线程触发；UI 须自行封送）。</summary>
    public event Action<RepoState>? StateChanged;

    /// <summary>历史记录落库事件（在引擎线程触发；UI 须自行封送）。</summary>
    public event Action<HistoryEvent>? HistoryLogged;

    public RepoInfo Repo => _repo;

    public RepoState State => _state;

    public SyncEngine(
        Database db,
        RepoInfo repo,
        GitRepo? git = null,
        IScheduler? scheduler = null,
        SecretScanner? scanner = null,
        FilePolicy? filePolicy = null,
        BackoffPolicy? backoff = null,
        IReadOnlyList<string>? extraExcludes = null)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _repo = repo ?? throw new ArgumentNullException(nameof(repo));
        _git = git ?? new GitRepo(repo.Path);
        _scheduler = scheduler ?? new SystemScheduler();
        _scanner = scanner ?? new SecretScanner();
        _filePolicy = filePolicy ?? new FilePolicy();
        _backoff = backoff ?? new BackoffPolicy(TimeSpan.FromSeconds(30), maxAttempts: 5);
        _extraExcludes = extraExcludes ?? Array.Empty<string>();
    }

    // ---------- 生命周期 ----------

    /// <summary>
    /// 校验仓库、加载排除规则、标记就绪（Watching）。非 git 仓库则进入 Error 并返回。
    /// v3 起不再创建 FileSystemWatcher：文件变化不会触发任何自动提交/推送，
    /// 上传只由 UploadService（一键/定时扫描）或显式 SyncNowAsync 执行。
    /// </summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_started) return;

        if (!await _git.IsRepoAsync(ct))
        {
            SetState(RepoState.Error, L10n.F("Msg_Sync_NotRepo", _repo.Path));
            Log(HistoryKind.Error, L10n.T("Msg_Sync_StartFailedNotRepo"), _repo.Path);
            return;
        }

        _started = true;
        LoadRules();

        SetState(RepoState.Watching);
    }

    /// <summary>停止（保留配置）。运行中的周期不再被取消（已无 FSW/取消源）。</summary>
    public void Stop()
    {
        if (!_started || _disposed) return;
        _started = false;
        SetState(RepoState.Idle);
    }

    public void Pause()
    {
        if (_disposed || !_started) return;
        _pauseTerminal = true;
        SetState(RepoState.Paused, null);
        Log(HistoryKind.UserAction, L10n.T("Msg_Sync_UserPause"));
    }

    public void Resume()
    {
        if (_disposed || !_started) return;
        _pauseTerminal = false;
        _stagedPaused = false;
        SetState(RepoState.Watching);
        Log(HistoryKind.UserAction, L10n.T("Msg_Sync_UserResume"));
    }

    /// <summary>立即执行一个同步周期（显式调用入口：测试与宿主 SyncNowAsync；生产上传走 UploadService）。</summary>
    public async Task SyncNowAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (Interlocked.CompareExchange(ref _cycleRunning, 1, 0) == 0)
            {
                try
                {
                    await RunCycleCoreAsync(ct, manualTrigger: true);
                }
                finally
                {
                    ReleaseCycle();
                }
                return;
            }
            Interlocked.Exchange(ref _rerunRequested, 1);
            await Task.Delay(25, ct);
        }
    }

    /// <summary>
    /// 本地计算的推送积压（领先提交数；不联网，基于本地远程跟踪引用）。
    /// 无推送目标（无上游且无 origin）或计算失败时返回 null。
    /// </summary>
    public async Task<int?> GetLocalAheadCountAsync(CancellationToken ct = default)
    {
        try
        {
            (string? Remote, string? Branch) target = await ResolvePushTargetAsync(ct);
            if (target.Remote == null || target.Branch == null) return null;
            AheadBehind ab = await _git.AheadBehindAsync(target.Remote, target.Branch, ct);
            return ab.IsValid ? ab.Ahead : null;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    /// <summary>提交消息的安全回退摘要：消息生成失败时使用，保证提交消息永不为空。</summary>
    internal static string FallbackCommitMessage => L10n.T("Msg_Commit_Fallback");

    /// <summary>
    /// 构建提交消息：前缀区分自动（自动扫描上传）与手动（一键上传）触发。
    /// 安全保证：任何情况下都返回非空字符串；生成失败时回退到 <see cref="FallbackCommitMessage"/>。
    /// </summary>
    internal static string BuildCommitMessage(int fileCount, bool manualTrigger)
    {
        try
        {
            string prefix = manualTrigger ? L10n.T("Msg_Commit_PrefixManual") : L10n.T("Msg_Commit_PrefixScheduled");
            string message = L10n.F("Msg_Commit_Message", prefix, fileCount, DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
            return string.IsNullOrWhiteSpace(message) ? FallbackCommitMessage : message.Trim();
        }
        catch
        {
            return FallbackCommitMessage;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    // ---------- 周期入口 ----------

    /// <summary>重试唤醒的统一入口：拿到周期槽位则执行，否则标记补跑。</summary>
    private void OnCycleDue()
    {
        if (_disposed || !_started) return;
        if (Interlocked.CompareExchange(ref _cycleRunning, 1, 0) == 0)
            _ = RunCycleGuardedAsync();
        else
            Interlocked.Exchange(ref _rerunRequested, 1);
    }

    private async Task RunCycleGuardedAsync()
    {
        CancellationToken ct = CancellationToken.None;
        try
        {
            await RunCycleCoreAsync(ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log(HistoryKind.Error, L10n.F("Msg_Sync_CycleException", ex.Message));
        }
        finally
        {
            ReleaseCycle();
        }
    }

    private void ReleaseCycle()
    {
        Volatile.Write(ref _cycleRunning, 0);
        if (Interlocked.Exchange(ref _rerunRequested, 0) == 1 && !_disposed && _started)
            OnCycleDue();
    }

    // ---------- 决策周期 ----------

    private async Task RunCycleCoreAsync(CancellationToken ct, bool manualTrigger = false)
    {
        // 不跑周期的情形：Idle/Conflict/Error 为硬终态；_pauseTerminal（用户暂停/凭据失败/密钥阻断）
        // 需用户 Resume。软暂停（暂存让路）不在此列——周期必须继续，以便暂存清空后自动恢复。
        RepoState s = State;
        if (s == RepoState.Idle || s == RepoState.Conflict || s == RepoState.Error || _pauseTerminal)
            return;

        SetState(RepoState.Checking);

        GitStatus status = await _git.StatusAsync(ct);
        if (!status.HasStaged) _stagedPaused = false;
        var (candidates, excludedCount) = ComputeCandidates(status, ct);
        SecretScanResult? secretScan = candidates.Count > 0
            ? AggregateSecretScan(candidates, ct)
            : null;

        // 推送目标：上游优先；否则 origin（若存在）；否则无远程可推
        (string? Remote, string? Branch) target = await ResolvePushTargetAsync(ct);

        AheadBehind? remoteSync = null;
        if (candidates.Count > 0 && target.Remote != null && target.Branch != null)
        {
            // 有候选：先 fetch 取回真实领先/落后（fetch 失败则按 Unknown 继续，提交不被阻塞）
            var fetch = await _git.FetchAsync(target.Remote, ct);
            if (fetch.Success)
                remoteSync = await _git.AheadBehindAsync(target.Remote, target.Branch, ct);
        }
        else if (target.Remote != null && target.Branch != null)
        {
            // 无候选：仅本地计算领先数（不联网），用于推送积压
            remoteSync = await _git.AheadBehindAsync(target.Remote, target.Branch, ct);
        }

        SyncAction action = SyncPlanner.Decide(
            _repo.Enabled, _repo.AutoCommit, _repo.AutoPush,
            status, candidates, secretScan, remoteSync,
            _lastPushFailure, _failedPushAttempts, _backoff.MaxAttempts);

        switch (action)
        {
            case SyncAction.CommitAndPush:
            case SyncAction.CommitOnly:
                await ExecuteCommitAsync(candidates, action == SyncAction.CommitAndPush,
                    target.Remote, target.Branch, ct, manualTrigger);
                break;

            case SyncAction.PushBacklog:
            case SyncAction.RetryPush:
                await ExecutePushAsync(target.Remote, target.Branch, ct);
                break;

            case SyncAction.PauseStaged:
                if (!_stagedPaused)
                {
                    Log(HistoryKind.Info, L10n.T("Msg_Sync_StagedPauseLog"));
                    _stagedPaused = true;
                }
                SetState(RepoState.Paused, L10n.T("Msg_Sync_StagedPausedState"));
                break;

            case SyncAction.PauseConflict:
                Log(HistoryKind.Conflict, L10n.T("Msg_Sync_ConflictLog"));
                SetState(RepoState.Conflict, L10n.T("Msg_Sync_ConflictState"));
                break;

            case SyncAction.PauseAuth:
                _pauseTerminal = true;
                Log(HistoryKind.Error, L10n.T("Msg_Sync_AuthLog"));
                SetState(RepoState.Paused, L10n.T("Msg_Sync_AuthState"));
                break;

            case SyncAction.BlockSecrets:
                _pauseTerminal = true;
                Log(HistoryKind.SecurityBlock,
                    L10n.T("Msg_Sync_SecretsLog"),
                    FormatFindings(secretScan));
                SetState(RepoState.Paused, L10n.T("Msg_Sync_SecretsState"));
                break;

            case SyncAction.GiveUp:
                Log(HistoryKind.Error,
                    L10n.F("Msg_Sync_GiveUpLog", _failedPushAttempts));
                SetState(RepoState.Error, L10n.T("Msg_Sync_ErrorState"));
                break;

            case SyncAction.None:
            case SyncAction.Wait:
                SetState(RepoState.Watching);
                break;
        }
    }

    // ---------- 候选计算与密钥扫描 ----------

    private (List<string> Candidates, int Excluded) ComputeCandidates(GitStatus status, CancellationToken ct)
    {
        var candidates = new List<string>();
        int excluded = 0;

        foreach (var e in status.Entries)
        {
            ct.ThrowIfCancellationRequested();
            string path = e.Path; // git -z 输出已是正斜杠相对路径

            if (_rules.IsExcluded(path)) { excluded++; continue; }

            long sizeBytes;
            if (e.Y == 'D')
            {
                sizeBytes = 0; // 删除：无内容，跳过大小检查
            }
            else
            {
                string full = ToFullPath(path);
                try
                {
                    if (!File.Exists(full)) continue; // 竞态：文件刚被删除
                    sizeBytes = new FileInfo(full).Length;
                }
                catch (IOException) { continue; }   // 不可读文件：跳过单个，不阻塞整体
                catch (UnauthorizedAccessException) { continue; }
            }

            var decision = _filePolicy.Evaluate(path, sizeBytes);
            if (decision.Reason != FilePolicyReason.Ok) { excluded++; continue; }

            candidates.Add(path);

            // 重命名/复制：把原路径也加入候选，使删除侧一并入库（add -A 按 pathspec 处理）
            if (e.OrigPath != null && e.OrigPath != path && !_rules.IsExcluded(e.OrigPath))
                candidates.Add(e.OrigPath);
        }

        if (excluded > 0 && candidates.Count > 0)
            Log(HistoryKind.Excluded, L10n.F("Msg_Sync_ExcludedFiles", excluded));

        return (candidates, excluded);
    }

    private SecretScanResult? AggregateSecretScan(List<string> candidates, CancellationToken ct)
    {
        var all = new List<SecretFinding>();
        foreach (var path in candidates)
        {
            ct.ThrowIfCancellationRequested();
            string full = ToFullPath(path);
            if (!File.Exists(full)) continue; // 删除竞态：无内容可扫
            try
            {
                var r = _scanner.ScanFile(full);
                all.AddRange(r.Findings);
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                return null; // 扫描失败 → fail-closed，由 Planner 阻断
            }
        }
        return new SecretScanResult(all.Count > 0, all);
    }

    private static string FormatFindings(SecretScanResult? scan)
    {
        if (scan == null || scan.Findings.Count == 0) return L10n.T("Msg_ScanUnavailable");
        var parts = scan.Findings
            .Take(5)
            .Select(f => L10n.F("Msg_SecretFindingLine", f.Kind, f.MaskedValue, f.LineNumber));
        string text = string.Join(L10n.T("Msg_ListSeparator"), parts);
        if (scan.Findings.Count > 5) text += L10n.F("Msg_SecretFindingsMore", scan.Findings.Count);
        return text;
    }

    // ---------- 动作执行 ----------

    private async Task ExecuteCommitAsync(
        List<string> candidates, bool doPush, string? pushRemote, string? pushBranch, CancellationToken ct,
        bool manualTrigger = false)
    {
        SetState(RepoState.Committing);
        string message = BuildCommitMessage(candidates.Count, manualTrigger);

        GitCommitOutcome outcome = await _git.CommitIsolatedAsync(candidates, message, ct);
        switch (outcome.Kind)
        {
            case CommitOutcomeKind.Success:
                // 历史 Message = 提交消息本身（前缀区分自动/手动触发），outcome 原始消息转入 Detail
                Log(HistoryKind.Commit, message,
                    detail: outcome.Message,
                    filesJson: JsonSerializer.Serialize(candidates));
                await SyncIndexAfterCommitAsync(outcome.CommitOid, candidates, ct);
                if (doPush)
                    await ExecutePushAsync(pushRemote, pushBranch, ct);
                else
                    SetState(RepoState.Watching);
                break;

            case CommitOutcomeKind.NothingToCommit:
                Log(HistoryKind.Info, L10n.T("Msg_Sync_NothingToCommit"));
                SetState(RepoState.Watching);
                break;

            case CommitOutcomeKind.CasConflict:
                Log(HistoryKind.Info, L10n.T("Msg_Sync_CasConflict"));
                SetState(RepoState.Watching);
                break;

            case CommitOutcomeKind.NoHead:
                Log(HistoryKind.Info, L10n.T("Msg_Sync_NoBranch"));
                SetState(RepoState.Watching);
                break;

            case CommitOutcomeKind.Error:
                Log(HistoryKind.Error, L10n.F("Msg_Sync_CommitFailed", outcome.Message));
                SetState(RepoState.Error, outcome.Message);
                break;
        }
    }

    private async Task ExecutePushAsync(string? pushRemote, string? pushBranch, CancellationToken ct)
    {
        if (pushRemote == null || pushBranch == null)
        {
            Log(HistoryKind.Info, L10n.T("Msg_Sync_NoRemote"));
            SetState(RepoState.Watching);
            return;
        }

        // 退避窗口未到：只登记唤醒，不重复推送
        if (_lastPushFailure is PushResultKind.Network or PushResultKind.Timeout or PushResultKind.Unknown
            && _failedPushAttempts > 0
            && DateTime.UtcNow < _nextRetryAtUtc)
        {
            ScheduleRetryWake();
            return;
        }

        SetState(RepoState.Pushing);
        GitPushResult result = await _git.PushAsync(pushRemote, pushBranch, ct: ct);

        switch (result.Kind)
        {
            case PushResultKind.Success:
                _lastPushFailure = null;
                _failedPushAttempts = 0;
                Log(HistoryKind.Push, L10n.F("Msg_Sync_PushSuccess", pushRemote, pushBranch));
                TryUpdateLastSync();
                SetState(RepoState.Watching);
                break;

            case PushResultKind.NonFastForward:
                _lastPushFailure = PushResultKind.NonFastForward;
                Log(HistoryKind.Conflict,
                    L10n.F("Msg_Sync_NonFastForwardLog", Truncate(result.Result.Output, 500)));
                SetState(RepoState.Conflict, L10n.T("Msg_Sync_NonFastForwardState"));
                break;

            case PushResultKind.AuthFailed:
                _lastPushFailure = PushResultKind.AuthFailed;
                _pauseTerminal = true;
                Log(HistoryKind.Error,
                    L10n.F("Msg_Sync_AuthFailedLog", Truncate(result.Result.Output, 500)));
                SetState(RepoState.Paused, L10n.T("Msg_Sync_AuthState"));
                break;

            default: // Network / Timeout / Unknown → 可重试
                _failedPushAttempts++;
                _lastPushFailure = result.Kind;
                Log(HistoryKind.PushFailed,
                    L10n.F("Msg_Sync_PushRetryLog", _failedPushAttempts, _backoff.MaxAttempts, result.Kind.ToString(), Truncate(result.Result.Output, 500)));

                if (_backoff.ShouldRetry(_failedPushAttempts))
                {
                    _nextRetryAtUtc = DateTime.UtcNow.Add(_backoff.GetDelay(_failedPushAttempts));
                    Log(HistoryKind.Retry,
                        L10n.F("Msg_Sync_RetryLog", _backoff.GetDelay(_failedPushAttempts).TotalSeconds.ToString("F0", System.Globalization.CultureInfo.InvariantCulture)));
                    ScheduleRetryWake();
                }
                else
                {
                    Log(HistoryKind.Error,
                        L10n.T("Msg_Sync_GiveUpLog2"));
                    SetState(RepoState.Error, L10n.T("Msg_Sync_ErrorState"));
                }
                break;
        }
    }

    private void ScheduleRetryWake()
    {
        if (_disposed || !_started) return;
        TimeSpan delay = _nextRetryAtUtc > DateTime.UtcNow
            ? _nextRetryAtUtc - DateTime.UtcNow
            : TimeSpan.Zero;
        try { _scheduler.Schedule(() => OnCycleDue(), delay); }
        catch { /* 调度失败不影响数据；下一次显式触发会重新评估 */ }
    }

    /// <summary>
    /// 隔离提交不触碰用户主索引，成功后主索引落后于新 HEAD，git status 会对已提交文件
    /// 报告幻象"已暂存"（引擎会误判为用户暂存而自我暂停）。这里用 read-tree 将主索引同步到
    /// 新 HEAD（仅重写索引，不触碰工作区/HEAD）。
    /// 安全检查：若提交期间用户暂存了候选之外的内容，跳过同步以保护用户暂存区；
    /// 该情形下的幻象状态由下一周期按正常的 PauseStaged 处理。
    /// </summary>
    private async Task SyncIndexAfterCommitAsync(
        string? commitOid, IReadOnlyList<string> candidates, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(commitOid)) return;
        try
        {
            var st = await _git.StatusAsync(ct);
            var candidateSet = new HashSet<string>(candidates, StringComparer.Ordinal);
            foreach (var e in st.Entries)
            {
                if (e.X == ' ' || e.X == '?') continue; // 非暂存差异
                if (candidateSet.Contains(e.Path)) continue; // 幻象：本次已提交的候选路径
                if (e.OrigPath != null && candidateSet.Contains(e.OrigPath)) continue;
                Log(HistoryKind.Info, L10n.T("Msg_Sync_IndexSyncSkipped"));
                return;
            }
            bool ok = await _git.SyncIndexToHeadAsync(commitOid, ct);
            if (!ok)
                Log(HistoryKind.Info, L10n.T("Msg_Sync_IndexSyncFailed"));
        }
        catch (OperationCanceledException) { throw; }
        catch { /* 索引同步失败不影响提交内容，最坏为幻象暂停 */ }
    }

    // ---------- 辅助 ----------

    private async Task<(string? Remote, string? Branch)> ResolvePushTargetAsync(CancellationToken ct)
    {
        var (upRemote, upBranch) = await _git.UpstreamAsync(ct);
        if (upRemote != null && upBranch != null)
            return (upRemote, upBranch);

        string? branch = await _git.CurrentBranchAsync(ct);
        if (branch == null) return (null, null);
        if (await _git.RemoteExistsAsync("origin", ct))
            return ("origin", branch);
        return (null, null);
    }

    private void LoadRules()
    {
        var rules = ExclusionRules.FromGitignore(_repo.Path);
        rules.AddPattern(".git/"); // 兜底：git 内部目录永不入库
        foreach (var extra in _extraExcludes)
            rules.AddPattern(extra);
        _rules = rules;
    }

    private string ToFullPath(string relativePath) =>
        Path.Combine(_repo.Path, relativePath.Replace('/', Path.DirectorySeparatorChar));

    private void SetState(RepoState state, string? error = null)
    {
        if (_state == state && error == null) return;
        _state = state; // 枚举单字段写入本身具备原子性；可见性由后续数据库/事件通道保证
        try { _db.Repos.UpdateState(_repo.Id, state, error); } catch { /* DB 故障不拖垮同步 */ }
        try { StateChanged?.Invoke(state); } catch { }
    }

    private void TryUpdateLastSync()
    {
        try { _db.Repos.UpdateLastSync(_repo.Id, RepoState.Watching); } catch { }
    }

    private void Log(HistoryKind kind, string message, string? detail = null, string? filesJson = null)
    {
        try
        {
            var e = new HistoryEvent
            {
                RepoId = _repo.Id,
                Kind = kind,
                Message = message,
                Detail = detail,
                FilesJson = filesJson,
            };
            long id = _db.History.Add(e);
            e.Id = id;
            try { HistoryLogged?.Invoke(e); } catch { }
        }
        catch { /* 历史落库失败不影响同步主流程 */ }
    }

    private static string Truncate(string text, int max) =>
        string.IsNullOrEmpty(text) ? "" : (text.Length <= max ? text : text[..max] + "…");
}
