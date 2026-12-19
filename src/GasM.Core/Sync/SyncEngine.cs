using System.Text.Json;
using GasM.Core.Data;
using GasM.Core.Git;
using GasM.Core.Models;
using GasM.Core.Security;

namespace GasM.Core.Sync;

/// <summary>
/// 单仓库同步引擎：FileSystemWatcher → 防抖 → 决策周期 → 隔离提交/推送。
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
/// 线程模型：FSW 事件线程只触发防抖；周期在调度器回调/调用方线程执行；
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
    private FileSystemWatcher? _watcher;
    private Debouncer? _debouncer;
    private CancellationTokenSource? _cts;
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

    /// <summary>校验仓库、加载排除规则、启动文件监控。非 git 仓库则进入 Error 并返回。</summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_started) return;

        if (!await _git.IsRepoAsync(ct))
        {
            SetState(RepoState.Error, "路径不是 git 仓库: " + _repo.Path);
            Log(HistoryKind.Error, "启动失败：路径不是 git 仓库", _repo.Path);
            return;
        }

        _started = true;
        _cts = new CancellationTokenSource();
        LoadRules();

        var debounce = TimeSpan.FromSeconds(Math.Clamp(_repo.DebounceSeconds, 1, 3600));
        _debouncer = new Debouncer(_scheduler, debounce, OnCycleDue);

        _watcher = new FileSystemWatcher(_repo.Path)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite
                         | NotifyFilters.Size | NotifyFilters.CreationTime,
            InternalBufferSize = 64 * 1024,
        };
        _watcher.Changed += OnFileSystemEvent;
        _watcher.Created += OnFileSystemEvent;
        _watcher.Deleted += OnFileSystemEvent;
        _watcher.Renamed += OnFileSystemEvent;
        // FSW 缓冲区溢出等错误：触发一次全量扫描兜底（status 才是事实来源）
        _watcher.Error += (_, _) => OnCycleDue();
        _watcher.EnableRaisingEvents = true;

        SetState(RepoState.Watching);
        Log(HistoryKind.Info, "开始监控仓库");
    }

    /// <summary>停止监控（保留配置）。运行中的周期会被取消。</summary>
    public void Stop()
    {
        if (!_started || _disposed) return;
        _started = false;
        try { _debouncer?.Cancel(); } catch { }
        DetachWatcher();
        try { _cts?.Cancel(); } catch { }
        SetState(RepoState.Idle);
    }

    private void DetachWatcher()
    {
        var w = _watcher;
        if (w == null) return;
        _watcher = null;
        try
        {
            w.EnableRaisingEvents = false;
            w.Changed -= OnFileSystemEvent;
            w.Created -= OnFileSystemEvent;
            w.Deleted -= OnFileSystemEvent;
            w.Renamed -= OnFileSystemEvent;
            w.Dispose(); // Error 事件为 lambda，随 Dispose 一并停止
        }
        catch { }
    }

    public void Pause()
    {
        if (_disposed || !_started) return;
        _pauseTerminal = true;
        SetState(RepoState.Paused, null);
        Log(HistoryKind.UserAction, "用户暂停自动同步");
    }

    public void Resume()
    {
        if (_disposed || !_started) return;
        _pauseTerminal = false;
        _stagedPaused = false;
        SetState(RepoState.Watching);
        Log(HistoryKind.UserAction, "用户恢复自动同步");
    }

    /// <summary>立即执行一个同步周期（UI「立即同步」按钮与测试使用）。</summary>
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
    internal const string FallbackCommitMessage = "自动同步：文件更新";

    /// <summary>
    /// 构建提交消息：前缀区分自动（文件系统事件驱动）与手动（「立即同步」）触发。
    /// 安全保证：任何情况下都返回非空字符串；生成失败时回退到 <see cref="FallbackCommitMessage"/>。
    /// </summary>
    internal static string BuildCommitMessage(int fileCount, bool manualTrigger)
    {
        try
        {
            string prefix = manualTrigger ? "手动同步" : "自动同步";
            string message = $"{prefix}：{fileCount} 个文件变更（{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC）";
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
        try { _debouncer?.Dispose(); } catch { }
        try { _cts?.Dispose(); } catch { }
    }

    // ---------- 事件入口 ----------

    private void OnFileSystemEvent(object sender, FileSystemEventArgs e)
    {
        if (_disposed || !_started) return;
        // 忽略 .git 内部变化（含引擎自身的索引同步写入、status 的索引刷新），
        // 避免"git 操作 → FSW 事件 → 周期 → git 操作"的反馈循环。
        // 工作区文件变化才是同步信号；.git 变化（如用户在其他终端 pull）通常会伴随工作区文件变化。
        if (IsInsideGitDir(e)) return;
        try { _debouncer?.Trigger(); } catch { /* 竞态下 FSW 可能已释放，忽略 */ }
    }

    private bool IsInsideGitDir(FileSystemEventArgs e)
    {
        string full = e.FullPath;
        if (full.Length <= _repo.Path.Length) return false;
        string rest = full[_repo.Path.Length..].TrimStart('\\', '/');
        return rest.Length == 4 && rest.Equals(".git", StringComparison.OrdinalIgnoreCase)
            || rest.StartsWith(".git" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>防抖到期/重试唤醒的统一入口：拿到周期槽位则执行，否则标记补跑。</summary>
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
        CancellationToken ct = _cts?.Token ?? CancellationToken.None;
        try
        {
            await RunCycleCoreAsync(ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log(HistoryKind.Error, "同步周期异常: " + ex.Message);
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
                    Log(HistoryKind.Info, "检测到用户暂存区内容，自动提交暂停（用户提交或取消暂存后自动恢复）");
                    _stagedPaused = true;
                }
                SetState(RepoState.Paused, "检测到用户暂存内容，自动提交已暂停");
                break;

            case SyncAction.PauseConflict:
                Log(HistoryKind.Conflict, "远程有新提交（fetch 后 behind>0），自动同步暂停，请人工合并/拉取");
                SetState(RepoState.Conflict, "远程领先本地，需要人工处理");
                break;

            case SyncAction.PauseAuth:
                _pauseTerminal = true;
                Log(HistoryKind.Error, "推送凭据失败，请检查 Git 凭据管理器（GCM）中的 GitHub 凭据");
                SetState(RepoState.Paused, "推送凭据失败");
                break;

            case SyncAction.BlockSecrets:
                _pauseTerminal = true;
                Log(HistoryKind.SecurityBlock,
                    "候选文件检测到疑似密钥，已阻断提交（fail-closed）",
                    FormatFindings(secretScan));
                SetState(RepoState.Paused, "候选文件检测到疑似密钥，提交已阻断");
                break;

            case SyncAction.GiveUp:
                Log(HistoryKind.Error,
                    $"推送重试耗尽（{_failedPushAttempts} 次），进入 Error；本地提交已保留，恢复后可手动同步");
                SetState(RepoState.Error, "推送重试耗尽，本地提交已保留");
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
            Log(HistoryKind.Excluded, $"{excluded} 个文件被排除规则或文件策略过滤");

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
        if (scan == null || scan.Findings.Count == 0) return "（扫描结果不可用）";
        var parts = scan.Findings
            .Take(5)
            .Select(f => $"{f.Kind}: {f.MaskedValue} (第 {f.LineNumber} 行)");
        string text = string.Join("；", parts);
        if (scan.Findings.Count > 5) text += $" 等共 {scan.Findings.Count} 处";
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
                Log(HistoryKind.Info, "候选内容无实际变化（可能已被其他操作提交），本次跳过");
                SetState(RepoState.Watching);
                break;

            case CommitOutcomeKind.CasConflict:
                Log(HistoryKind.Info, "分支被并发更新（CAS 冲突），本次提交跳过，等待下次周期重新评估");
                SetState(RepoState.Watching);
                break;

            case CommitOutcomeKind.NoHead:
                Log(HistoryKind.Info, "仓库无当前分支（detached HEAD），跳过自动提交");
                SetState(RepoState.Watching);
                break;

            case CommitOutcomeKind.Error:
                Log(HistoryKind.Error, "自动提交失败: " + outcome.Message);
                SetState(RepoState.Error, outcome.Message);
                break;
        }
    }

    private async Task ExecutePushAsync(string? pushRemote, string? pushBranch, CancellationToken ct)
    {
        if (pushRemote == null || pushBranch == null)
        {
            Log(HistoryKind.Info, "未配置上游且无 origin 远程，跳过推送");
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
                Log(HistoryKind.Push, $"推送成功 → {pushRemote}/{pushBranch}");
                TryUpdateLastSync();
                SetState(RepoState.Watching);
                break;

            case PushResultKind.NonFastForward:
                _lastPushFailure = PushResultKind.NonFastForward;
                Log(HistoryKind.Conflict,
                    "推送被拒（non-fast-forward）：远程有新提交，自动同步暂停，请人工处理。git 输出："
                    + Truncate(result.Result.Output, 500));
                SetState(RepoState.Conflict, "推送被拒（non-fast-forward）：远程有新提交");
                break;

            case PushResultKind.AuthFailed:
                _lastPushFailure = PushResultKind.AuthFailed;
                _pauseTerminal = true;
                Log(HistoryKind.Error,
                    "推送凭据失败，请检查 Git 凭据管理器（GCM）。git 输出：" + Truncate(result.Result.Output, 500));
                SetState(RepoState.Paused, "推送凭据失败");
                break;

            default: // Network / Timeout / Unknown → 可重试
                _failedPushAttempts++;
                _lastPushFailure = result.Kind;
                Log(HistoryKind.PushFailed,
                    $"推送失败（第 {_failedPushAttempts}/{_backoff.MaxAttempts} 次，分类 {result.Kind}）："
                    + Truncate(result.Result.Output, 500));

                if (_backoff.ShouldRetry(_failedPushAttempts))
                {
                    _nextRetryAtUtc = DateTime.UtcNow.Add(_backoff.GetDelay(_failedPushAttempts));
                    Log(HistoryKind.Retry,
                        $"将在 {_backoff.GetDelay(_failedPushAttempts).TotalSeconds:F0} 秒后重试推送");
                    ScheduleRetryWake();
                }
                else
                {
                    Log(HistoryKind.Error,
                        "推送重试耗尽，进入 Error 状态；本地提交已保留，网络恢复后可手动同步或重试");
                    SetState(RepoState.Error, "推送重试耗尽，本地提交已保留");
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
        catch { /* 调度失败不影响数据；下一次 FSW 事件会重新触发周期 */ }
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
                Log(HistoryKind.Info, "提交期间用户暂存了其他内容，为保护暂存区跳过主索引同步");
                return;
            }
            bool ok = await _git.SyncIndexToHeadAsync(commitOid, ct);
            if (!ok)
                Log(HistoryKind.Info, "主索引同步失败（不影响已提交内容；幻象状态将在下次用户操作后消除）");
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
