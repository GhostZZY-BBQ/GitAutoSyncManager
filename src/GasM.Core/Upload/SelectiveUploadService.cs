using System.Collections.Concurrent;
using System.Text.Json;
using GasM.Core.App;
using GasM.Core.Git;
using GasM.Core.Localization;
using GasM.Core.Models;
using GasM.Core.Security;
using GasM.Core.Sync;

namespace GasM.Core.Upload;

/// <summary>选择性上传结果分类（v1.1.0 新增；与 UploadRepoKind 相互独立）。</summary>
public enum SelectiveUploadKind
{
    /// <summary>提交与推送均成功。</summary>
    Success,
    /// <summary>本地提交已创建，但推送失败（网络/认证/未知）。提交保留在本地，可重试。</summary>
    CommittedPushFailed,
    /// <summary>本地提交已创建，但远程领先或非快进，推送被阻止。提交保留在本地。</summary>
    CommittedConflict,
    /// <summary>选中文件检测到疑似密钥（或扫描不可用），提交与推送被阻止（fail-closed）。工作区未改动。</summary>
    SecretBlocked,
    /// <summary>该仓库正在上传（选择性或一键/自动），或全局上传进行中，本次请求被拒绝（防并发）。</summary>
    Busy,
    /// <summary>选中文件当前均无变化（或已全部被策略排除），未产生提交。</summary>
    NoChanges,
    /// <summary>分支被并发更新（update-ref CAS 失败），未产生提交。</summary>
    CasConflict,
    /// <summary>仓库尚无提交或无当前分支。</summary>
    NoHead,
    /// <summary>仓库不存在或路径不是 git 仓库。</summary>
    NotFound,
    /// <summary>其他未知失败。</summary>
    Unknown,
}

/// <summary>单仓库选择性上传结果。</summary>
public sealed record SelectiveUploadOutcome(
    long RepoId,
    string RepoName,
    SelectiveUploadKind Kind,
    string Message,
    string? Detail,
    IReadOnlyList<string> CommittedFiles,
    IReadOnlyList<string> SkippedFiles,
    string? CommitOid);

/// <summary>文件变更在界面上的归类（由 git status 状态字符推导，纯函数便于测试）。</summary>
public enum FileChangeKind
{
    /// <summary>新增（未跟踪或已暂存新增）。</summary>
    Added,
    /// <summary>修改。</summary>
    Modified,
    /// <summary>删除。</summary>
    Deleted,
    /// <summary>重命名/复制（含原路径）。</summary>
    Renamed,
    /// <summary>其他（无法归类的状态字符）。</summary>
    Unknown,
}

/// <summary>
/// 选择性上传服务（v1.1.0 新增）：仅提交用户在「文件变更」页勾选的文件并推送。
/// 与一键上传/自动扫描相互独立：不修改、不调用 UploadAllAsync/UploadRepoAsync 的任何逻辑，
/// 仅通过 UploadService 的 internal 仓库级锁与全局守卫获得与现有上传完全一致的并发互斥语义。
///
/// 核心保证：
/// 1. 隔离提交：复用 GitRepo.CommitIsolatedAsync（临时 GIT_INDEX_FILE + read-tree HEAD +
///    add -A(仅选中 pathspec，NUL 分隔) + commit-tree + update-ref CAS），绝不触碰用户 .git/index，
///    绝不执行全量 git add -A / git add .；已暂存但未选中的文件不会混入提交。
/// 2. 提交前复核：重新读取 git status，仅保留当前仍有变化的选中文件；重命名/复制同时提交原路径与新路径。
/// 3. 安全过滤与一键上传同语义：ExclusionRules（.gitignore + .git/ 兜底）→ FilePolicy → SecretScanner（fail-closed）。
/// 4. 推送与一键上传同语义：fetch → 远程领先阻止（Conflict）→ 快进 push（绝不 force）；
///    推送失败时本地提交保留并明确报告。
/// 5. 绝不 pull、不 reset/clean/checkout/restore/force；分支被并发更新时 CAS 失败，不覆盖任何内容。
/// 6. 成功后仅当用户暂存区无「选中之外」内容时才同步主索引（防幻象暂存），否则保护用户暂存区。
/// 7. 结果写历史（Commit + SelectiveUpload）、upload.last.* 设置与 JSONL 日志（与现有上传一致的真实记录）。
/// </summary>
public sealed class SelectiveUploadService : IDisposable
{
    private const int OutputTruncate = 500;

    private readonly EngineHost _host;
    private readonly JsonLineLogger? _logger;
    /// <summary>与 UploadService 共享仓库级锁/全局守卫的入口；null 时使用自有锁（测试或无上传服务场景）。</summary>
    private readonly UploadService? _uploadService;
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _ownRepoLocks = new();
    private volatile bool _disposed;

    public SelectiveUploadService(EngineHost host, UploadService? uploadService = null, JsonLineLogger? logger = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _uploadService = uploadService;
        _logger = logger;
    }

    /// <summary>写入历史时触发（UI 镜像显示，与 UploadService.HistoryLogged 同语义）。</summary>
    public event Action<HistoryEvent>? HistoryLogged;

    // ---------- 并发守卫（与现有上传互斥） ----------

    private SemaphoreSlim GetRepoLock(long repoId) => _ownRepoLocks.GetOrAdd(repoId, static _ => new SemaphoreSlim(1, 1));

    // ---------- 状态读取 ----------

    /// <summary>
    /// 读取仓库文件变更列表（git status --porcelain -z，过滤 .git/ 内部路径）。
    /// 「文件变更」页与待处理计数共用；引擎宿主已停止或读取失败时抛出，由调用方呈现。
    /// </summary>
    public async Task<IReadOnlyList<GitStatusEntry>> GetChangeEntriesAsync(Models.RepoInfo repo, CancellationToken ct = default)
    {
        GitRepo git = new(repo.Path);
        GitStatus status = await git.StatusAsync(ct);
        var entries = new List<GitStatusEntry>();
        foreach (var e in status.Entries)
        {
            if (e.Path.StartsWith(".git/", StringComparison.OrdinalIgnoreCase)) continue; // .git/ 内部永不展示
            entries.Add(e);
        }
        return entries;
    }

    /// <summary>由 git status 状态字符推导文件变更归类（纯函数）。</summary>
    public static FileChangeKind Classify(GitStatusEntry e)
    {
        if (e.OrigPath != null || e.X == 'R' || e.X == 'C' || e.Y == 'R' || e.Y == 'C')
            return FileChangeKind.Renamed;
        if (e.X == '?' || e.Y == '?')
            return FileChangeKind.Added;
        if (e.X == 'A')
            return FileChangeKind.Added;
        if (e.X == 'D' || e.Y == 'D')
            return FileChangeKind.Deleted;
        if (e.X == 'M' || e.Y == 'M')
            return FileChangeKind.Modified;
        return FileChangeKind.Unknown;
    }

    /// <summary>
    /// 选择性上传：仅提交 <paramref name="selectedPaths"/> 中当前仍有变化的文件并推送。
    /// 流程：仓库级锁 → 状态复核 → 排除规则/文件策略 → 密钥扫描（fail-closed）→ 隔离提交 →
    /// fetch/领先检查 → 快进推送（绝不 force）→ 历史与设置记录。
    /// 任何失败都不破坏工作区与用户暂存区；推送失败时本地提交保留。
    /// </summary>
    public async Task<SelectiveUploadOutcome> UploadSelectedAsync(
        long repoId, IReadOnlyList<string> selectedPaths, CancellationToken ct = default)
    {
        if (_disposed)
            return new SelectiveUploadOutcome(repoId, "", SelectiveUploadKind.Busy,
                L10n.T("Msg_Upload_ServiceDisposedCannotUpload"), null, Array.Empty<string>(), Array.Empty<string>(), null);

        Models.RepoInfo? repo;
        try
        {
            repo = _host.GetRepo(repoId);
        }
        catch (InvalidOperationException ex) // 引擎宿主已停止
        {
            return new SelectiveUploadOutcome(repoId, "", SelectiveUploadKind.Unknown,
                L10n.F("Msg_Upload_FailedWithError", L10n.T("Msg_Upload_TriggerManual"), ex.Message), null,
                Array.Empty<string>(), Array.Empty<string>(), null);
        }

        if (repo == null)
            return new SelectiveUploadOutcome(repoId, "", SelectiveUploadKind.NotFound,
                L10n.T("Msg_Upload_RepoNotFound"), null, Array.Empty<string>(), Array.Empty<string>(), null);

        string triggerName = L10n.T("Msg_Upload_TriggerManual");

        // ---------- 并发守卫：与一键上传/自动扫描共用仓库级锁（同仓库互斥） ----------
        bool sharedLock = _uploadService != null;
        if (sharedLock)
        {
            if (!_uploadService!.TryEnterRepoGuard(repoId))
                return BusyOutcome(repo);
        }
        else
        {
            SemaphoreSlim gate = GetRepoLock(repoId);
            if (!gate.Wait(0))
                return BusyOutcome(repo);
        }

        SelectiveUploadOutcome outcome;
        try
        {
            outcome = await UploadCoreAsync(repo, selectedPaths, triggerName, ct);
        }
        catch (OperationCanceledException)
        {
            outcome = Record(repo, SelectiveUploadKind.Unknown, L10n.T("Msg_Upload_Canceled"), null,
                Array.Empty<string>(), Array.Empty<string>(), HistoryKind.PushFailed);
        }
        catch (Exception ex)
        {
            outcome = Record(repo, SelectiveUploadKind.Unknown,
                L10n.F("Msg_Upload_FailedWithError", triggerName, ex.Message), null,
                Array.Empty<string>(), Array.Empty<string>(), HistoryKind.PushFailed);
        }
        finally
        {
            if (sharedLock) _uploadService!.ExitRepoGuard(repoId);
            else GetRepoLock(repoId).Release();
        }

        WriteLastInfo(outcome);
        return outcome;
    }

    private SelectiveUploadOutcome BusyOutcome(Models.RepoInfo repo) =>
        new(repo.Id, repo.Name, SelectiveUploadKind.Busy, L10n.T("Msg_Upload_RepoBusy"), null,
            Array.Empty<string>(), Array.Empty<string>(), null);

    // ---------- 核心流程 ----------

    private async Task<SelectiveUploadOutcome> UploadCoreAsync(
        Models.RepoInfo repo, IReadOnlyList<string> selectedPaths, string triggerName, CancellationToken ct)
    {
        GitRepo git = new(repo.Path);
        if (!await git.IsRepoAsync(ct))
            return Record(repo, SelectiveUploadKind.NotFound,
                L10n.T("Msg_Upload_NotRepo"), null, Array.Empty<string>(), Array.Empty<string>(), HistoryKind.PushFailed);

        // ---------- 1. 状态复核：重新读取 status，仅保留当前仍有变化的选中文件 ----------
        GitStatus status = await git.StatusAsync(ct);
        var entryByPath = new Dictionary<string, GitStatusEntry>(StringComparer.Ordinal);
        foreach (var e in status.Entries)
        {
            if (!entryByPath.ContainsKey(e.Path)) entryByPath[e.Path] = e;
            if (e.OrigPath != null && !entryByPath.ContainsKey(e.OrigPath)) entryByPath[e.OrigPath] = e;
        }

        ExclusionRules rules = ExclusionRules.FromGitignore(repo.Path);
        rules.AddPattern(".git/"); // 兜底：git 内部目录永不入库
        var filePolicy = new FilePolicy();

        var committed = new List<string>();   // 进入隔离提交的相对路径（含重命名原路径）
        var skipped = new List<string>();     // 被跳过的选中文件
        var skipReasons = new List<string>();

        foreach (string requested in selectedPaths.Distinct(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();

            if (!entryByPath.TryGetValue(requested, out GitStatusEntry entry))
            {
                skipped.Add(requested);
                skipReasons.Add(L10n.T("Files_SkipNoLongerChanged"));
                continue;
            }

            if (rules.IsExcluded(requested) || (entry.OrigPath != null && rules.IsExcluded(entry.OrigPath)))
            {
                skipped.Add(requested);
                skipReasons.Add(L10n.T("Files_SkipExcluded"));
                continue;
            }

            // 文件策略与存在性检查（删除条目无内容可查）
            if (entry.Y != 'D')
            {
                string full = ToFullPath(repo, requested);
                if (!File.Exists(full))
                {
                    skipped.Add(requested);
                    skipReasons.Add(L10n.T("Files_SkipNoLongerChanged"));
                    continue;
                }

                long sizeBytes;
                try { sizeBytes = new FileInfo(full).Length; }
                catch (IOException)
                {
                    skipped.Add(requested);
                    skipReasons.Add(L10n.T("Files_SkipPolicy"));
                    continue;
                }
                catch (UnauthorizedAccessException)
                {
                    skipped.Add(requested);
                    skipReasons.Add(L10n.T("Files_SkipPolicy"));
                    continue;
                }

                FilePolicyDecision decision = filePolicy.Evaluate(requested, sizeBytes, rules);
                if (decision.Reason != FilePolicyReason.Ok)
                {
                    skipped.Add(requested);
                    skipReasons.Add(L10n.T("Files_SkipPolicy"));
                    continue;
                }
            }

            // 通过全部检查：加入提交集合（重命名/复制同时提交原路径，保证删除侧入库）
            if (!committed.Contains(requested, StringComparer.Ordinal))
                committed.Add(requested);
            if (entry.OrigPath != null && entry.OrigPath != requested &&
                !rules.IsExcluded(entry.OrigPath) &&
                !committed.Contains(entry.OrigPath, StringComparer.Ordinal))
                committed.Add(entry.OrigPath);
        }

        if (committed.Count == 0)
        {
            string noChangeMessage = skipped.Count > 0
                ? L10n.F("Files_NoChangesAfterFilter", skipped.Count)
                : L10n.T("Files_NoChangesSelected");
            return Record(repo, SelectiveUploadKind.NoChanges, noChangeMessage,
                skipped.Count > 0 ? string.Join(L10n.T("Msg_ListSeparator"), skipped) : null,
                Array.Empty<string>(), skipped, null);
        }

        // ---------- 2. 密钥扫描（fail-closed，与一键上传同语义） ----------
        SecretScanResult? scan = AggregateSecretScan(repo, committed, ct);
        if (scan == null || scan.HasSecret)
        {
            return Record(repo, SelectiveUploadKind.SecretBlocked,
                L10n.F("Msg_Upload_SecretBlocked", triggerName),
                FormatFindings(scan), committed, skipped, HistoryKind.SecurityBlock);
        }

        // ---------- 3. 隔离提交（仅选中 pathspec；绝不触碰用户索引） ----------
        string message = BuildSelectiveCommitMessage(committed.Count);
        GitCommitOutcome commit = await git.CommitIsolatedAsync(committed, message, ct);
        switch (commit.Kind)
        {
            case CommitOutcomeKind.Success:
                WriteCommitHistory(repo, message, commit, committed);
                await SyncIndexAfterSelectiveCommitAsync(git, commit.CommitOid, committed, ct);
                break;

            case CommitOutcomeKind.NothingToCommit:
                return Record(repo, SelectiveUploadKind.NoChanges,
                    L10n.F("Files_NoChangesAfterFilter", committed.Count), null,
                    Array.Empty<string>(), committed, null);

            case CommitOutcomeKind.CasConflict:
                return Record(repo, SelectiveUploadKind.CasConflict,
                    L10n.F("Msg_Upload_CasConflict", triggerName),
                    null, Array.Empty<string>(), committed, HistoryKind.PushFailed);

            case CommitOutcomeKind.NoHead:
                return Record(repo, SelectiveUploadKind.NoHead, L10n.T("Msg_Upload_NoBranch"), null,
                    Array.Empty<string>(), committed, null);

            default: // Error：本地文件不受影响
                return Record(repo, SelectiveUploadKind.Unknown,
                    L10n.F("Msg_Upload_CommitError", triggerName, FirstLine(commit.Message)),
                    Truncate(commit.Message, OutputTruncate), Array.Empty<string>(), committed, HistoryKind.PushFailed);
        }

        // ---------- 4. 推送阶段（与一键上传同语义：fetch → 领先检查 → 快进 push，绝不 force） ----------
        (string? remote, string? branch) = await git.UpstreamAsync(ct);
        if (remote == null)
        {
            if (!await git.RemoteExistsAsync("origin", ct))
                return Record(repo, SelectiveUploadKind.CommittedPushFailed,
                    L10n.T("Msg_Selective_NoRemoteCommitKept"), null, committed, skipped, HistoryKind.PushFailed);
            remote = "origin";
            branch = await git.CurrentBranchAsync(ct);
        }
        if (branch == null)
            return Record(repo, SelectiveUploadKind.NoHead, L10n.T("Msg_Upload_NoBranchDetermined"), null,
                committed, skipped, null);

        GitResult fetch = await git.FetchAsync(remote, ct);
        if (!fetch.Success)
            return Record(repo, SelectiveUploadKind.CommittedPushFailed,
                L10n.F("Msg_Upload_FetchFailed", triggerName, remote) + L10n.T("Msg_Upload_CommitKeptSuffix"),
                Truncate(fetch.Output, OutputTruncate), committed, skipped, HistoryKind.PushFailed);

        AheadBehind ab = await git.AheadBehindAsync(remote, branch, ct);

        if (ab.IsValid && ab.Behind > 0)
            return Record(repo, SelectiveUploadKind.CommittedConflict,
                L10n.F("Msg_Selective_RemoteBehind", ab.Behind) + L10n.T("Msg_Upload_CommitKeptSuffix"),
                null, committed, skipped, HistoryKind.Conflict);

        GitPushResult push = await git.PushAsync(remote, branch, ct: ct);
        string pushOutput = Truncate(push.Result.Output, OutputTruncate);

        switch (push.Kind)
        {
            case PushResultKind.Success:
            {
                // 刷新 last_sync_at（与一键上传一致；失败不影响结果）
                try { _host.Repos.TouchLastSync(repo.Id); }
                catch (Exception ex) { Log("ERROR", "更新 last_sync_at 失败", ex.Message); }

                string successMessage = ab.IsValid && ab.Ahead > 0
                    ? L10n.F("Msg_Selective_SuccessWithAhead", committed.Count, remote, branch, ab.Ahead)
                    : L10n.F("Msg_Selective_Success", committed.Count, remote, branch);
                string detailJson = JsonSerializer.Serialize(new
                {
                    trigger = "selective",
                    remote,
                    branch,
                    committed,
                    skipped,
                    aheadBefore = ab.IsValid ? (int?)ab.Ahead : null,
                    output = pushOutput,
                });
                return Record(repo, SelectiveUploadKind.Success, successMessage, detailJson,
                    committed, skipped, HistoryKind.SelectiveUpload);
            }
            case PushResultKind.NonFastForward:
                return Record(repo, SelectiveUploadKind.CommittedConflict,
                    L10n.T("Msg_Upload_NonFastForward") + L10n.T("Msg_Upload_CommitKeptSuffix"),
                    pushOutput, committed, skipped, HistoryKind.Conflict);
            case PushResultKind.AuthFailed:
                return Record(repo, SelectiveUploadKind.CommittedPushFailed,
                    L10n.F("Msg_Upload_AuthFailed", triggerName) + L10n.T("Msg_Upload_CommitKeptSuffix"),
                    pushOutput, committed, skipped, HistoryKind.PushFailed);
            case PushResultKind.Network:
            case PushResultKind.Timeout:
                return Record(repo, SelectiveUploadKind.CommittedPushFailed,
                    (push.Kind == PushResultKind.Timeout
                        ? L10n.F("Msg_Upload_NetworkTimeout", triggerName)
                        : L10n.F("Msg_Upload_NetworkUnreachable", triggerName)) + L10n.T("Msg_Upload_CommitKeptSuffix"),
                    pushOutput, committed, skipped, HistoryKind.PushFailed);
            default:
                return Record(repo, SelectiveUploadKind.CommittedPushFailed,
                    L10n.F("Msg_Upload_FailedWithError", triggerName, FirstLine(push.Result.Output)) + L10n.T("Msg_Upload_CommitKeptSuffix"),
                    pushOutput, committed, skipped, HistoryKind.PushFailed);
        }
    }

    // ---------- 提交消息 ----------

    /// <summary>构建选择性提交消息：任何情况下非空；生成失败回退 <see cref="SyncEngine.FallbackCommitMessage"/>。</summary>
    internal static string BuildSelectiveCommitMessage(int fileCount)
    {
        try
        {
            string message = L10n.F("Msg_Commit_Selective", fileCount,
                DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
            return string.IsNullOrWhiteSpace(message) ? SyncEngine.FallbackCommitMessage : message.Trim();
        }
        catch
        {
            return SyncEngine.FallbackCommitMessage;
        }
    }

    // ---------- 安全检查（与 UploadService 同语义） ----------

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

    // ---------- 索引同步（防幻象暂存；保护用户暂存区） ----------

    /// <summary>
    /// 隔离提交不触碰用户主索引，成功后主索引落后于新 HEAD，git status 会对已提交文件报告幻象"已暂存"。
    /// 修复（v1.1.0）：不再因用户存在其他暂存内容而跳过同步——改为仅把「本次提交的路径」的索引条目同步到新提交
    /// （路径级 reset），既消除幻象暂存，又完整保留用户其余暂存区（不再使用会清空其他暂存的全量 read-tree）。
    /// </summary>
    private static async Task SyncIndexAfterSelectiveCommitAsync(GitRepo git, string? commitOid, List<string> committed, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(commitOid)) return;
        try
        {
            await git.SyncIndexPathsToCommitAsync(commitOid, committed, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch { /* 索引同步失败不影响提交内容；幻象状态由后续刷新处理 */ }
    }

    // ---------- 历史与设置记录 ----------

    private void WriteCommitHistory(Models.RepoInfo repo, string message, GitCommitOutcome outcome, List<string> committed)
    {
        try
        {
            HistoryEvent ev = new()
            {
                RepoId = repo.Id,
                Kind = HistoryKind.Commit,
                Message = message,
                Detail = outcome.Message,
                FilesJson = JsonSerializer.Serialize(committed),
            };
            ev.Id = _host.History.Add(ev);
            HistoryLogged?.Invoke(ev);
        }
        catch (Exception ex)
        {
            Log("ERROR", "写入提交历史失败", ex.Message);
        }
    }

    /// <summary>记录最终结果：JSONL 日志 + 历史（historyKind 非 null 时）。跳过类结果不记日志不写历史。</summary>
    private SelectiveUploadOutcome Record(
        Models.RepoInfo repo, SelectiveUploadKind kind, string message, string? detail,
        IReadOnlyList<string> committed, IReadOnlyList<string> skipped, HistoryKind? historyKind)
    {
        bool skipLog = kind is SelectiveUploadKind.NoChanges or SelectiveUploadKind.Busy
            or SelectiveUploadKind.NotFound or SelectiveUploadKind.NoHead;

        if (!skipLog)
        {
            string level = kind switch
            {
                SelectiveUploadKind.Success => "INFO",
                SelectiveUploadKind.SecretBlocked or SelectiveUploadKind.CommittedConflict => "WARN",
                _ => "ERROR",
            };
            Log(level, $"[{repo.Name}] 选择性上传：{message}", detail);
        }

        if (historyKind != null && !skipLog)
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

        return new SelectiveUploadOutcome(repo.Id, repo.Name, kind, message, detail, committed, skipped, null);
    }

    /// <summary>写 upload.last.*（与 UploadService 相同的设置键；设置页"上次上传"行如实反映最近一次上传）。</summary>
    private void WriteLastInfo(SelectiveUploadOutcome outcome)
    {
        try
        {
            var settings = _host.Settings;
            settings.Set("upload.last.at", DateTime.UtcNow.ToString("O"));
            settings.Set("upload.last.trigger", "manual");
            settings.Set("upload.last.result", outcome.Kind switch
            {
                SelectiveUploadKind.Success => "成功",
                SelectiveUploadKind.NoChanges or SelectiveUploadKind.Busy or SelectiveUploadKind.NotFound
                    or SelectiveUploadKind.NoHead => "跳过",
                SelectiveUploadKind.SecretBlocked => "已阻止",
                _ => "失败",
            });
            settings.Set("upload.last.summary", Truncate(outcome.Message, 200));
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
            var t = line.Trim();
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
        foreach (SemaphoreSlim sem in _ownRepoLocks.Values)
        {
            try { sem.Dispose(); } catch { /* 尽力而为 */ }
        }
        _ownRepoLocks.Clear();
    }
}