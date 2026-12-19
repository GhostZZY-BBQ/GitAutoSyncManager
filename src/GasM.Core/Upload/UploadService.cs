using System.Collections.Concurrent;
using System.Text.Json;
using GasM.Core.App;
using GasM.Core.Git;
using GasM.Core.Localization;
using GasM.Core.Models;
using GasM.Core.Security;
using GasM.Core.Sync;

namespace GasM.Core.Upload;

/// <summary>上传触发来源。</summary>
public enum UploadTrigger
{
    /// <summary>手动一键上传（工作台按钮/仓库行按钮）。</summary>
    Manual,
    /// <summary>定时上传（UploadScheduler 到点触发）。</summary>
    Scheduled,
}

/// <summary>单仓库上传结果分类。</summary>
public enum UploadRepoKind
{
    /// <summary>推送成功。</summary>
    Success,
    /// <summary>无待推提交，跳过（不写历史，防定时刷屏）。</summary>
    SkippedNoCommits,
    /// <summary>无推送目标（无远程且无上游），跳过。</summary>
    SkippedNoRemote,
    /// <summary>该仓库正在上传（或全局上传进行中），本次请求被拒绝（防并发）。</summary>
    Busy,
    /// <summary>远程有新提交（落后），阻止上传；本地提交保留。</summary>
    Conflict,
    /// <summary>候选文件检测到疑似密钥，提交与推送被阻止（fail-closed）。</summary>
    SecretBlocked,
    /// <summary>认证失败。</summary>
    AuthFailed,
    /// <summary>网络不可达/超时（含 fetch 失败与推送失败）。</summary>
    Network,
    /// <summary>未知失败。</summary>
    Unknown,
    /// <summary>仓库尚无提交（HEAD 未出生）。</summary>
    NoHead,
    /// <summary>仓库不存在或路径不是 git 仓库。</summary>
    NotFound,
}

/// <summary>单仓库上传结果。</summary>
public sealed record UploadRepoOutcome(long RepoId, string RepoName, UploadRepoKind Kind, string Message, string? Detail);

/// <summary>批量上传汇总（一键上传/定时上传）。</summary>
public sealed record UploadSummary(UploadTrigger Trigger, int Total, int Success, int Skipped, int Failed, IReadOnlyList<UploadRepoOutcome> Outcomes);

/// <summary>
/// 上传服务：上传的唯一入口（v3：一键上传与自动扫描上传共用同一流程）。
/// 统一流程：扫描变化 → 安全检查（密钥扫描 fail-closed）→ 自动生成提交摘要 → 隔离 Commit → Push → 更新状态和历史。
/// 绝不 pull、不 force、不 reset/clean；远程领先 → 阻止并报告 Conflict（本地提交保留）；
/// 单仓库失败不中断其他仓库；同仓库防并发（仓库级锁）、全局防并发（守卫，UploadAll 活动再来时返回 Busy）。
/// Push 失败保留本地提交，下次扫描/一键重试；重试不会重复创建相同内容的提交（仅当有新候选时才提交）。
/// 用户暂存区非空时自动提交让路（不触碰索引），但已有提交仍允许推送。
/// 成功/提交事件写历史（Commit/ManualUpload/ScheduledUpload）与 upload.last.* 设置，并刷新 last_sync_at。
/// 无变化扫描（"无需上传"）不记日志不写历史，防定时刷屏；同仓库同类失败/阻止事件 1 小时节流。
/// 上传仅在程序运行中（含托盘）执行；退出后不存在引擎与定时器。
/// </summary>
public sealed class UploadService : IDisposable
{
    private const int OutputTruncate = 500;
    private static readonly TimeSpan ThrottleWindow = TimeSpan.FromHours(1);

    private readonly EngineHost _host;
    private readonly JsonLineLogger? _logger;
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _repoLocks = new();
    /// <summary>失败/阻止类事件节流：repoId → (事件桶 → 上次记录时间)。持久条件（如远程领先）不重复刷屏。</summary>
    private readonly ConcurrentDictionary<long, ConcurrentDictionary<string, DateTime>> _throttle = new();
    private int _globalRunActive; // 0=空闲 1=运行中（Interlocked CAS）
    private volatile bool _disposed;

    public UploadService(EngineHost host, JsonLineLogger? logger = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _logger = logger;
    }

    /// <summary>写入历史时触发（UI 日志页镜像显示）。</summary>
    public event Action<HistoryEvent>? HistoryLogged;

    /// <summary>进度文本（UI 上传控制区状态行）。</summary>
    public event Action<string>? ProgressChanged;

    /// <summary>全局上传守卫是否被持有（UploadAll 运行中；调度器防重叠检查用）。</summary>
    internal bool IsGlobalRunActive => Volatile.Read(ref _globalRunActive) == 1;

    /// <summary>尝试进入全局守卫。生产由 UploadAllAsync 内部使用；测试用它模拟"上一次上传仍在运行"。</summary>
    internal bool TryEnterGlobalGuard() => Interlocked.CompareExchange(ref _globalRunActive, 1, 0) == 0;

    internal void ExitGlobalGuard() => Volatile.Write(ref _globalRunActive, 0);

    /// <summary>尝试进入仓库级锁（同仓库防并发）。测试用它模拟占用。</summary>
    internal bool TryEnterRepoGuard(long repoId) => GetRepoLock(repoId).Wait(0);

    internal void ExitRepoGuard(long repoId)
    {
        if (_repoLocks.TryGetValue(repoId, out SemaphoreSlim? sem)) sem.Release();
    }

    private SemaphoreSlim GetRepoLock(long repoId) =>
        _repoLocks.GetOrAdd(repoId, static _ => new SemaphoreSlim(1, 1));

    // ---------- 批量上传 ----------

    /// <summary>
    /// 一键/定时上传：遍历全部启用仓库逐个上传（单仓库失败不中断其余）。
    /// 全局守卫被持有时立即返回 Busy 摘要（不排队）。
    /// </summary>
    public async Task<UploadSummary> UploadAllAsync(UploadTrigger trigger, CancellationToken ct = default)
    {
        if (_disposed)
            return BusySummary(trigger, L10n.T("Msg_Upload_ServiceDisposed"));

        if (!TryEnterGlobalGuard())
        {
            Log("WARN", "全局上传任务正在进行中，本次请求返回 Busy");
            return BusySummary(trigger, L10n.T("Msg_Upload_GlobalBusy"));
        }

        var outcomes = new List<UploadRepoOutcome>();
        try
        {
            IReadOnlyList<Models.RepoInfo> repos;
            try
            {
                repos = _host.GetRepos();
            }
            catch (InvalidOperationException ex) // 引擎宿主已停止
            {
                outcomes.Add(new UploadRepoOutcome(0, L10n.T("Msg_Upload_GlobalRepo"), UploadRepoKind.Unknown, L10n.T("Msg_Upload_HostStopped"), ex.Message));
                return BuildSummary(trigger, outcomes);
            }

            // 只上传已启用的仓库（停用 = 用户已停止对该仓库的管理）
            List<Models.RepoInfo> targets = repos.Where(r => r.Enabled).ToList();
            for (int i = 0; i < targets.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                ProgressChanged?.Invoke(L10n.F("Msg_Upload_ProgressItem", targets[i].Name, i + 1, targets.Count));
                // 单仓库失败不中断其他仓库：UploadRepoAsync 内部已捕获全部异常
                outcomes.Add(await UploadRepoAsync(targets[i].Id, trigger, ct));
            }
        }
        catch (OperationCanceledException)
        {
            Log("WARN", "全局上传被取消，已收集部分结果");
        }
        finally
        {
            ExitGlobalGuard();
        }

        UploadSummary summary = BuildSummary(trigger, outcomes);
        WriteLastInfo(trigger, summary);
        ProgressChanged?.Invoke(L10n.F("Msg_Upload_ProgressDone", summary.Success, summary.Skipped, summary.Failed));
        return summary;
    }

    // ---------- 单仓库上传 ----------

    /// <summary>上传单个仓库（手动按钮或定时任务逐仓库调用）。任何异常都被捕获为 Unknown 结果，不抛出。</summary>
    public async Task<UploadRepoOutcome> UploadRepoAsync(long repoId, UploadTrigger trigger, CancellationToken ct = default)
    {
        if (_disposed)
            return new UploadRepoOutcome(repoId, "", UploadRepoKind.Busy, L10n.T("Msg_Upload_ServiceDisposedCannotUpload"), null);

        Models.RepoInfo? repo;
        try
        {
            repo = _host.GetRepo(repoId);
        }
        catch (InvalidOperationException ex) // 引擎宿主已停止
        {
            return new UploadRepoOutcome(repoId, "", UploadRepoKind.Unknown, L10n.T("Msg_Upload_HostStopped2"), ex.Message);
        }

        if (repo == null)
            return new UploadRepoOutcome(repoId, "", UploadRepoKind.NotFound, L10n.T("Msg_Upload_RepoNotFound"), null);

        string triggerName = trigger == UploadTrigger.Manual
            ? L10n.T("Msg_Upload_TriggerManual") : L10n.T("Msg_Upload_TriggerScheduled");

        // 同仓库防并发：该仓库正在上传时立即返回 Busy（不排队等待）
        SemaphoreSlim gate = GetRepoLock(repoId);
        if (!gate.Wait(0))
            return new UploadRepoOutcome(repoId, repo.Name, UploadRepoKind.Busy, L10n.T("Msg_Upload_RepoBusy"), null);

        UploadRepoOutcome outcome;
        try
        {
            outcome = await UploadCoreAsync(repo, trigger, triggerName, ct);
        }
        catch (OperationCanceledException)
        {
            outcome = Record(repo, trigger, UploadRepoKind.Unknown, L10n.T("Msg_Upload_Canceled"), null, HistoryKind.PushFailed, throttle: true);
        }
        catch (Exception ex)
        {
            outcome = Record(repo, trigger, UploadRepoKind.Unknown, L10n.F("Msg_Upload_FailedWithError", triggerName, ex.Message), null, HistoryKind.PushFailed, throttle: true);
        }
        finally
        {
            gate.Release();
        }

        WriteLastInfo(trigger, outcome);
        return outcome;
    }

    /// <summary>
    /// 上传核心流程（一键上传与自动扫描上传共用）：
    /// 1. 扫描工作区变化 → 候选文件（排除规则 + 文件策略）；
    /// 2. 有候选且用户暂存区为空 → 密钥扫描（fail-closed）→ 自动生成提交摘要 → 隔离 Commit → 同步主索引；
    ///    用户暂存区非空 → 自动提交让路（不触碰索引），但已有提交仍允许推送；
    /// 3. fetch → 远程领先阻止（Conflict）；无变化且无待推提交 → "无需上传"；
    /// 4. Push（绝不 force）→ 分类记录。
    /// </summary>
    private async Task<UploadRepoOutcome> UploadCoreAsync(Models.RepoInfo repo, UploadTrigger trigger, string triggerName, CancellationToken ct)
    {
        GitRepo git = new(repo.Path);
        if (!await git.IsRepoAsync(ct))
            return Record(repo, trigger, UploadRepoKind.NotFound, L10n.F("Msg_Upload_NotRepo", triggerName), null, HistoryKind.PushFailed, throttle: true);

        string? head = await git.HeadOidAsync(ct);
        if (head == null)
            return Record(repo, trigger, UploadRepoKind.NoHead, L10n.F("Msg_Upload_NoHead", triggerName), null, null);

        // ---------- 扫描阶段：工作区变化 → 候选 → 安全检查 → 自动提交 ----------
        GitStatus status = await git.StatusAsync(ct);
        List<string> candidates = ComputeCandidates(repo, status, ct);
        bool commitMade = false;

        if (candidates.Count > 0)
        {
            if (status.HasStaged)
            {
                // 用户暂存区非空：自动提交让路（绝不触碰索引）；已有提交仍允许推送（push 不触碰索引）
                Log("DEBUG", $"[{repo.Name}] 用户暂存区非空，本次扫描跳过自动提交（已有提交不受影响）");
            }
            else
            {
                SecretScanResult? scan = AggregateSecretScan(repo, candidates, ct);
                if (scan == null || scan.HasSecret)
                {
                    // fail-closed：扫描不可用或发现密钥 → 阻止提交与推送
                    return Record(repo, trigger, UploadRepoKind.SecretBlocked,
                        L10n.F("Msg_Upload_SecretBlocked", triggerName),
                        FormatFindings(scan), HistoryKind.SecurityBlock, throttle: true);
                }

                // 自动生成提交摘要（前缀区分手动/自动触发；任何情况下非空，失败回退 FallbackCommitMessage）
                string message = SyncEngine.BuildCommitMessage(candidates.Count, manualTrigger: trigger == UploadTrigger.Manual);
                GitCommitOutcome commit = await git.CommitIsolatedAsync(candidates, message, ct);
                switch (commit.Kind)
                {
                    case CommitOutcomeKind.Success:
                        commitMade = true;
                        WriteCommitHistory(repo, message, commit, candidates);
                        // 隔离提交不触碰主索引 → 主索引落后于新 HEAD；read-tree 同步，防止幻象"已暂存"
                        await SyncIndexAfterCommitAsync(git, commit.CommitOid, candidates, ct);
                        break;

                    case CommitOutcomeKind.NothingToCommit:
                        Log("DEBUG", $"[{repo.Name}] 候选内容无实际变化（可能已被其他操作提交），继续推送阶段");
                        break;

                    case CommitOutcomeKind.CasConflict:
                        return Record(repo, trigger, UploadRepoKind.Unknown,
                            L10n.F("Msg_Upload_CasConflict", triggerName),
                            null, HistoryKind.PushFailed, throttle: true);

                    case CommitOutcomeKind.NoHead:
                        return Record(repo, trigger, UploadRepoKind.NoHead, L10n.F("Msg_Upload_NoBranch", triggerName), null, null);

                    default: // Error
                        // 本地文件不变，不破坏任何内容；下次扫描/一键会重试
                        return Record(repo, trigger, UploadRepoKind.Unknown,
                            L10n.F("Msg_Upload_CommitError", triggerName, FirstLine(commit.Message)),
                            Truncate(commit.Message, OutputTruncate), HistoryKind.PushFailed, throttle: true);
                }
            }
        }

        // ---------- 推送阶段 ----------
        // 推送目标解析：优先上游；否则 origin + 当前分支
        (string? remote, string? branch) = await git.UpstreamAsync(ct);
        if (remote == null)
        {
            if (!await git.RemoteExistsAsync("origin", ct))
                return Record(repo, trigger, UploadRepoKind.SkippedNoRemote, L10n.F("Msg_Upload_NoRemote", triggerName), null, null);
            remote = "origin";
            branch = await git.CurrentBranchAsync(ct);
        }
        if (branch == null)
            return Record(repo, trigger, UploadRepoKind.NoHead, L10n.F("Msg_Upload_NoBranchDetermined", triggerName), null, null);

        // 先 fetch 确认远程状态（fetch 失败 = 网络问题，中止本次推送，不猜测；本地提交保留）
        GitResult fetch = await git.FetchAsync(remote, ct);
        if (!fetch.Success)
            return Record(repo, trigger, UploadRepoKind.Network,
                L10n.F("Msg_Upload_FetchFailed", triggerName, remote) + (commitMade ? L10n.T("Msg_Upload_CommitKeptSuffix") : ""),
                Truncate(fetch.Output, OutputTruncate), HistoryKind.PushFailed, throttle: true);

        AheadBehind ab = await git.AheadBehindAsync(remote, branch, ct);

        // 远程领先 → 阻止，不推送（本地提交保留）
        if (ab.IsValid && ab.Behind > 0)
            return Record(repo, trigger, UploadRepoKind.Conflict,
                L10n.F("Msg_Upload_RemoteBehind", triggerName, ab.Behind),
                null, HistoryKind.Conflict, throttle: true);

        // 无变化且无待推提交 → "无需上传"（不记日志不写历史，防定时刷屏）
        if (!commitMade && ab.IsValid && ab.Ahead == 0)
            return Record(repo, trigger, UploadRepoKind.SkippedNoCommits, L10n.F("Msg_Upload_NothingToUpload", triggerName), null, null);

        // 有新提交、或有待推提交、或 ahead/behind 未知（如远程分支尚不存在）：交给 git 自身快进，绝不 force
        GitPushResult push = await git.PushAsync(remote, branch, ct: ct);
        string pushOutput = Truncate(push.Result.Output, OutputTruncate);

        switch (push.Kind)
        {
            case PushResultKind.Success:
                return await OnPushSuccessAsync(repo, git, trigger, triggerName, remote, branch, ab, pushOutput, ct);
            case PushResultKind.NonFastForward:
                return Record(repo, trigger, UploadRepoKind.Conflict,
                    L10n.F("Msg_Upload_NonFastForward", triggerName),
                    pushOutput, HistoryKind.Conflict, throttle: true);
            case PushResultKind.AuthFailed:
                return Record(repo, trigger, UploadRepoKind.AuthFailed,
                    L10n.F("Msg_Upload_AuthFailed", triggerName), pushOutput, HistoryKind.Error, throttle: true);
            case PushResultKind.Network:
            case PushResultKind.Timeout:
                return Record(repo, trigger, UploadRepoKind.Network,
                    push.Kind == PushResultKind.Timeout
                        ? L10n.F("Msg_Upload_NetworkTimeout", triggerName)
                        : L10n.F("Msg_Upload_NetworkUnreachable", triggerName),
                    pushOutput, HistoryKind.PushFailed, throttle: true);
            default:
                return Record(repo, trigger, UploadRepoKind.Unknown,
                    L10n.F("Msg_Upload_FailedWithError", triggerName, FirstLine(push.Result.Output)), pushOutput, HistoryKind.PushFailed, throttle: true);
        }
    }

    private async Task<UploadRepoOutcome> OnPushSuccessAsync(
        Models.RepoInfo repo, GitRepo git, UploadTrigger trigger, string triggerName,
        string remote, string branch, AheadBehind ab, string pushOutput, CancellationToken ct)
    {
        // 成功后重算领先数（正常应为 0；尽力而为，失败不影响上传结果）
        AheadBehind after = await SafeAheadBehindAsync(git, remote, branch, ct);
        string detailJson = JsonSerializer.Serialize(new
        {
            trigger = trigger == UploadTrigger.Manual ? "manual" : "scheduled",
            remote,
            branch,
            aheadBefore = ab.IsValid ? (int?)ab.Ahead : null,
            aheadAfter = after.IsValid ? (int?)after.Ahead : null,
            output = pushOutput,
        });
        string successMessage = ab.IsValid && ab.Ahead > 0
            ? L10n.F("Msg_Upload_SuccessWithAhead", triggerName, remote, branch, ab.Ahead)
            : L10n.F("Msg_Upload_Success", triggerName, remote, branch);

        // 刷新 last_sync_at（不改状态、不清错误）
        try { _host.Repos.TouchLastSync(repo.Id); }
        catch (Exception ex) { Log("ERROR", "更新 last_sync_at 失败", ex.Message); }

        return Record(repo, trigger, UploadRepoKind.Success,
            successMessage,
            detailJson,
            trigger == UploadTrigger.Manual ? HistoryKind.ManualUpload : HistoryKind.ScheduledUpload);
    }

    private static async Task<AheadBehind> SafeAheadBehindAsync(GitRepo git, string remote, string branch, CancellationToken ct)
    {
        try { return await git.AheadBehindAsync(remote, branch, ct); }
        catch { return AheadBehind.Unknown; }
    }

    // ---------- 扫描/安全检查（与 SyncEngine 同语义，供显式触发流程复用） ----------

    /// <summary>
    /// 候选计算：遍历 git status 条目，过滤排除规则（.gitignore + .git/ 兜底）与文件策略；
    /// 删除条目无内容可查大小；重命名把原路径一并加入（add -A 按 pathspec 处理）。
    /// </summary>
    private static List<string> ComputeCandidates(Models.RepoInfo repo, GitStatus status, CancellationToken ct)
    {
        var candidates = new List<string>();
        ExclusionRules rules = ExclusionRules.FromGitignore(repo.Path);
        rules.AddPattern(".git/"); // 兜底：git 内部目录永不入库
        var filePolicy = new FilePolicy();

        foreach (var e in status.Entries)
        {
            ct.ThrowIfCancellationRequested();
            string path = e.Path; // git -z 输出已是正斜杠相对路径
            if (rules.IsExcluded(path)) continue;

            long sizeBytes;
            if (e.Y == 'D')
            {
                sizeBytes = 0; // 删除：无内容，跳过大小检查
            }
            else
            {
                string full = ToFullPath(repo, path);
                try
                {
                    if (!File.Exists(full)) continue; // 竞态：文件刚被删除
                    sizeBytes = new FileInfo(full).Length;
                }
                catch (IOException) { continue; }   // 不可读文件：跳过单个，不阻塞整体
                catch (UnauthorizedAccessException) { continue; }
            }

            var decision = filePolicy.Evaluate(path, sizeBytes);
            if (decision.Reason != FilePolicyReason.Ok) continue;

            candidates.Add(path);

            // 重命名/复制：把原路径也加入候选，使删除侧一并入库
            if (e.OrigPath != null && e.OrigPath != path && !rules.IsExcluded(e.OrigPath))
                candidates.Add(e.OrigPath);
        }

        return candidates;
    }

    /// <summary>密钥扫描（fail-closed）：任一候选扫描异常返回 null，调用方必须阻断。</summary>
    private static SecretScanResult? AggregateSecretScan(Models.RepoInfo repo, List<string> candidates, CancellationToken ct)
    {
        var scanner = new SecretScanner();
        var all = new List<SecretFinding>();
        foreach (var path in candidates)
        {
            ct.ThrowIfCancellationRequested();
            string full = ToFullPath(repo, path);
            if (!File.Exists(full)) continue; // 删除竞态：无内容可扫
            try
            {
                var r = scanner.ScanFile(full);
                all.AddRange(r.Findings);
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                return null; // 扫描失败 → fail-closed，由调用方阻断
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

    /// <summary>
    /// 隔离提交不触碰用户主索引，成功后主索引落后于新 HEAD，git status 会对已提交文件
    /// 报告幻象"已暂存"（会被误判为用户暂存而让路）。这里用 read-tree 将主索引同步到新 HEAD
    /// （仅重写索引，不触碰工作区/HEAD）。若用户暂存了候选之外的内容，跳过同步以保护用户暂存区。
    /// </summary>
    private static async Task SyncIndexAfterCommitAsync(GitRepo git, string? commitOid, List<string> candidates, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(commitOid)) return;
        try
        {
            GitStatus st = await git.StatusAsync(ct);
            var candidateSet = new HashSet<string>(candidates, StringComparer.Ordinal);
            foreach (var e in st.Entries)
            {
                if (e.X == ' ' || e.X == '?') continue; // 非暂存差异
                if (candidateSet.Contains(e.Path)) continue; // 幻象：本次已提交的候选路径
                if (e.OrigPath != null && candidateSet.Contains(e.OrigPath)) continue;
                return; // 用户暂存了其他内容：保护暂存区，跳过同步（幻象状态由下次扫描按让路处理）
            }
            await git.SyncIndexToHeadAsync(commitOid, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch { /* 索引同步失败不影响提交内容；幻象状态由后续扫描处理 */ }
    }

    /// <summary>提交事件写历史（Commit 是内部技术步骤，但属于"有意义事件"，历史可见）。</summary>
    private void WriteCommitHistory(Models.RepoInfo repo, string message, GitCommitOutcome outcome, List<string> candidates)
    {
        try
        {
            HistoryEvent ev = new()
            {
                RepoId = repo.Id,
                Kind = HistoryKind.Commit,
                Message = message,
                Detail = outcome.Message,
                FilesJson = JsonSerializer.Serialize(candidates),
            };
            ev.Id = _host.History.Add(ev);
            HistoryLogged?.Invoke(ev);
        }
        catch (Exception ex)
        {
            Log("ERROR", "写入提交历史失败", ex.Message);
        }
    }

    // ---------- 结果记录 ----------

    /// <summary>
    /// 记录结果：JSONL 日志 + 可选历史（historyKind 非 null 时）。
    /// throttle=true：同仓库同类事件在 <see cref="ThrottleWindow"/> 内只记录第一次（重复静默），防持久条件刷屏。
    /// 跳过类结果（无需上传/无目标/未出生）不记日志也不写历史。
    /// </summary>
    private UploadRepoOutcome Record(
        Models.RepoInfo repo, UploadTrigger trigger, UploadRepoKind kind,
        string message, string? detail, HistoryKind? historyKind, bool throttle = false)
    {
        bool skipLog = kind is UploadRepoKind.SkippedNoCommits or UploadRepoKind.SkippedNoRemote or UploadRepoKind.NoHead;
        bool emit = !throttle || ShouldEmit(repo.Id, historyKind?.ToString() ?? kind.ToString());

        if (!skipLog && emit)
        {
            string level = kind switch
            {
                UploadRepoKind.Success => "INFO",
                UploadRepoKind.Conflict or UploadRepoKind.SecretBlocked => "WARN",
                _ => "ERROR",
            };
            Log(level, $"[{repo.Name}] {message}", detail);
        }

        if (historyKind != null && emit && !skipLog)
        {
            try
            {
                HistoryEvent ev = new()
                {
                    RepoId = repo.Id,
                    Kind = historyKind.Value,
                    Message = message,
                    Detail = detail,
                };
                ev.Id = _host.History.Add(ev);
                HistoryLogged?.Invoke(ev);
            }
            catch (Exception ex)
            {
                Log("ERROR", "写入历史失败", ex.Message);
            }
        }

        return new UploadRepoOutcome(repo.Id, repo.Name, kind, message, detail);
    }

    /// <summary>节流判定：同仓库同类事件窗口内首次返回 true，重复返回 false（重复既不记日志也不写历史）。</summary>
    private bool ShouldEmit(long repoId, string bucket)
    {
        var map = _throttle.GetOrAdd(repoId, static _ => new ConcurrentDictionary<string, DateTime>());
        DateTime now = DateTime.UtcNow;
        if (map.TryAdd(bucket, now))
            return true; // 窗口内首次：立即放行并锚定时间（AddOrUpdate 对不存在的键不会调用 updateFactory）
        bool emit = false;
        map.AddOrUpdate(bucket, now, (_, last) =>
        {
            if (now - last >= ThrottleWindow) { emit = true; return now; }
            return last;
        });
        return emit;
    }

    private static UploadSummary BuildSummary(UploadTrigger trigger, List<UploadRepoOutcome> outcomes)
    {
        int success = outcomes.Count(o => o.Kind == UploadRepoKind.Success);
        int skipped = outcomes.Count(o => o.Kind is UploadRepoKind.SkippedNoCommits or UploadRepoKind.SkippedNoRemote or UploadRepoKind.NoHead);
        int failed = outcomes.Count - success - skipped;
        return new UploadSummary(trigger, outcomes.Count, success, skipped, failed, outcomes);
    }

    private static UploadSummary BusySummary(UploadTrigger trigger, string message) =>
        new(trigger, 0, 0, 0, 0, new[] { new UploadRepoOutcome(0, L10n.T("Msg_Upload_GlobalRepo"), UploadRepoKind.Busy, message, null) });

    // ---------- upload.last.* 持久化 ----------

    /// <summary>批量上传完成后写全局 upload.last.*。</summary>
    private void WriteLastInfo(UploadTrigger trigger, UploadSummary summary)
    {
        string result = summary.Total > 0 && summary.Success == summary.Total ? "成功"
            : summary.Success == 0 ? (summary.Skipped == summary.Total ? "跳过" : "失败")
            : "部分成功";
        WriteSettings(trigger, result, L10n.F("Msg_Upload_SummaryCounts", summary.Success, summary.Skipped, summary.Failed));
    }

    /// <summary>单仓库上传完成后写 upload.last.*（设置页"上次上传"行）。</summary>
    private void WriteLastInfo(UploadTrigger trigger, UploadRepoOutcome outcome)
    {
        string result = outcome.Kind == UploadRepoKind.Success ? "成功"
            : outcome.Kind is UploadRepoKind.SkippedNoCommits or UploadRepoKind.SkippedNoRemote or UploadRepoKind.NoHead ? "跳过"
            : outcome.Kind == UploadRepoKind.SecretBlocked ? "已阻止"
            : outcome.Kind == UploadRepoKind.Busy ? "忙"
            : "失败";
        WriteSettings(trigger, result, Truncate(outcome.Message, 200));
    }

    private void WriteSettings(UploadTrigger trigger, string result, string summary)
    {
        try
        {
            var settings = _host.Settings;
            settings.Set("upload.last.at", DateTime.UtcNow.ToString("O"));
            settings.Set("upload.last.trigger", trigger == UploadTrigger.Manual ? "manual" : "scheduled");
            settings.Set("upload.last.result", result);
            settings.Set("upload.last.summary", summary);
        }
        catch (Exception ex)
        {
            Log("ERROR", "写入 upload.last.* 失败", ex.Message);
        }
    }

    // ---------- 工具 ----------

    private void Log(string level, string message, object? data = null)
    {
        try { _logger?.Log(level, message, data); } catch { /* 日志写入失败不影响主流程 */ }
    }

    private static string Truncate(string? s, int max) =>
        string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s.Substring(0, max) + "…");

    private static string FirstLine(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return L10n.T("Msg_Upload_UnknownError");
        foreach (var line in s.Split('\n'))
        {
            string t = line.Trim();
            if (t.Length > 0) return Truncate(t, 160);
        }
        return L10n.T("Msg_Upload_UnknownError");
    }

    private static string ToFullPath(Models.RepoInfo repo, string relativePath) =>
        Path.Combine(repo.Path, relativePath.Replace('/', Path.DirectorySeparatorChar));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (SemaphoreSlim sem in _repoLocks.Values)
        {
            try { sem.Dispose(); } catch { /* 尽力而为 */ }
        }
        _repoLocks.Clear();
    }
}
