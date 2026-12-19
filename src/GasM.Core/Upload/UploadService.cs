using System.Collections.Concurrent;
using System.Text.Json;
using GasM.Core.App;
using GasM.Core.Git;
using GasM.Core.Models;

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
/// 上传服务：推送的唯一出口（v2：自动提交与自动上传分离）。
/// 只推送已有本地提交：不 pull、不 force、不 reset/clean；
/// 远程领先 → 阻止并报告 Conflict（本地提交保留）；单仓库失败不中断其他仓库；
/// 同仓库防并发（仓库级锁）、全局防并发（守卫，UploadAll 活动再来时返回 Busy）。
/// 成功结果写历史（ManualUpload/ScheduledUpload）与 upload.last.* 设置，并刷新 last_sync_at。
/// 跳过类结果（无待推提交/无目标/未出生）只记 JSONL 日志，不写历史，防定时刷屏。
/// 上传仅在程序运行中（含托盘）执行；退出后不存在引擎与定时器。
/// </summary>
public sealed class UploadService : IDisposable
{
    private const int OutputTruncate = 500;

    private readonly EngineHost _host;
    private readonly JsonLineLogger? _logger;
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _repoLocks = new();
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
            return BusySummary(trigger, "服务已释放");

        if (!TryEnterGlobalGuard())
        {
            Log("WARN", "全局上传任务正在进行中，本次请求返回 Busy");
            return BusySummary(trigger, "全局上传任务正在进行中，请稍后再试");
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
                outcomes.Add(new UploadRepoOutcome(0, "(全局)", UploadRepoKind.Unknown, "引擎宿主已停止，无法上传", ex.Message));
                return BuildSummary(trigger, outcomes);
            }

            // 只上传已启用的仓库（停用 = 用户已停止对该仓库的管理）
            List<Models.RepoInfo> targets = repos.Where(r => r.Enabled).ToList();
            for (int i = 0; i < targets.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                ProgressChanged?.Invoke($"正在上传：{targets[i].Name}（{i + 1}/{targets.Count}）");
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
        ProgressChanged?.Invoke($"上传完成：{summary.Success} 成功 / {summary.Skipped} 跳过 / {summary.Failed} 失败");
        return summary;
    }

    // ---------- 单仓库上传 ----------

    /// <summary>上传单个仓库（手动按钮或定时任务逐仓库调用）。任何异常都被捕获为 Unknown 结果，不抛出。</summary>
    public async Task<UploadRepoOutcome> UploadRepoAsync(long repoId, UploadTrigger trigger, CancellationToken ct = default)
    {
        if (_disposed)
            return new UploadRepoOutcome(repoId, "", UploadRepoKind.Busy, "服务已释放，无法上传", null);

        Models.RepoInfo? repo;
        try
        {
            repo = _host.GetRepo(repoId);
        }
        catch (InvalidOperationException ex) // 引擎宿主已停止
        {
            return new UploadRepoOutcome(repoId, "", UploadRepoKind.Unknown, "上传失败：引擎宿主已停止", ex.Message);
        }

        if (repo == null)
            return new UploadRepoOutcome(repoId, "", UploadRepoKind.NotFound, "上传失败：仓库不存在", null);

        string triggerName = trigger == UploadTrigger.Manual ? "手动上传" : "定时上传";

        // 同仓库防并发：该仓库正在上传时立即返回 Busy（不排队等待）
        SemaphoreSlim gate = GetRepoLock(repoId);
        if (!gate.Wait(0))
            return new UploadRepoOutcome(repoId, repo.Name, UploadRepoKind.Busy, "该仓库正在上传中，请稍后再试", null);

        UploadRepoOutcome outcome;
        try
        {
            outcome = await UploadCoreAsync(repo, trigger, triggerName, ct);
        }
        catch (OperationCanceledException)
        {
            outcome = Record(repo, trigger, UploadRepoKind.Unknown, "上传已取消", null, HistoryKind.PushFailed);
        }
        catch (Exception ex)
        {
            outcome = Record(repo, trigger, UploadRepoKind.Unknown, $"{triggerName}失败：{ex.Message}", null, HistoryKind.PushFailed);
        }
        finally
        {
            gate.Release();
        }

        WriteLastInfo(trigger, outcome);
        return outcome;
    }

    /// <summary>上传核心流程。只推已有提交；远程领先阻止；失败分类记录。</summary>
    private async Task<UploadRepoOutcome> UploadCoreAsync(Models.RepoInfo repo, UploadTrigger trigger, string triggerName, CancellationToken ct)
    {
        GitRepo git = new(repo.Path);
        if (!await git.IsRepoAsync(ct))
            return Record(repo, trigger, UploadRepoKind.NotFound, $"{triggerName}失败：路径不存在或不是 git 仓库", null, HistoryKind.PushFailed);

        string? head = await git.HeadOidAsync(ct);
        if (head == null)
            return Record(repo, trigger, UploadRepoKind.NoHead, $"{triggerName}跳过：仓库尚无提交", null, null);

        // 推送目标解析：优先上游；否则 origin + 当前分支
        (string? remote, string? branch) = await git.UpstreamAsync(ct);
        if (remote == null)
        {
            if (!await git.RemoteExistsAsync("origin", ct))
                return Record(repo, trigger, UploadRepoKind.SkippedNoRemote, $"{triggerName}跳过：无推送目标（未配置远程）", null, null);
            remote = "origin";
            branch = await git.CurrentBranchAsync(ct);
        }
        if (branch == null)
            return Record(repo, trigger, UploadRepoKind.NoHead, $"{triggerName}跳过：无法确定当前分支", null, null);

        // 先 fetch 确认远程状态（fetch 失败 = 网络问题，中止本次推送，不猜测）
        GitResult fetch = await git.FetchAsync(remote, ct);
        if (!fetch.Success)
            return Record(repo, trigger, UploadRepoKind.Network,
                $"{triggerName}失败：无法连接远程（{remote}），已中止本次推送",
                Truncate(fetch.Output, OutputTruncate), HistoryKind.PushFailed);

        AheadBehind ab = await git.AheadBehindAsync(remote, branch, ct);

        // 远程领先 → 阻止，不推送（本地提交保留）
        if (ab.IsValid && ab.Behind > 0)
            return Record(repo, trigger, UploadRepoKind.Conflict,
                $"{triggerName}被阻止：远程有新提交（落后 {ab.Behind} 个），请先处理远程；本地提交已保留",
                null, HistoryKind.Conflict);

        // 无待推提交 → 跳过（只记 JSONL，不写历史，防定时刷屏）
        if (ab.IsValid && ab.Ahead == 0)
            return Record(repo, trigger, UploadRepoKind.SkippedNoCommits, $"{triggerName}跳过：无待推提交", null, null);

        // ahead>0 或 ahead/behind 未知（如远程分支尚不存在）：交给 git 自身强制快进，绝不 force
        GitPushResult push = await git.PushAsync(remote, branch, ct: ct);
        string pushOutput = Truncate(push.Result.Output, OutputTruncate);

        switch (push.Kind)
        {
            case PushResultKind.Success:
                return await OnPushSuccessAsync(repo, git, trigger, triggerName, remote, branch, ab, pushOutput, ct);
            case PushResultKind.NonFastForward:
                return Record(repo, trigger, UploadRepoKind.Conflict,
                    $"{triggerName}被阻止：远程有新提交（非快进），请先处理远程；本地提交已保留",
                    pushOutput, HistoryKind.Conflict);
            case PushResultKind.AuthFailed:
                return Record(repo, trigger, UploadRepoKind.AuthFailed,
                    $"{triggerName}失败：认证失败，请检查凭据", pushOutput, HistoryKind.Error);
            case PushResultKind.Network:
            case PushResultKind.Timeout:
                return Record(repo, trigger, UploadRepoKind.Network,
                    push.Kind == PushResultKind.Timeout
                        ? $"{triggerName}失败：网络超时"
                        : $"{triggerName}失败：网络不可达",
                    pushOutput, HistoryKind.PushFailed);
            default:
                return Record(repo, trigger, UploadRepoKind.Unknown,
                    $"{triggerName}失败：{FirstLine(push.Result.Output)}", pushOutput, HistoryKind.PushFailed);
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
        string aheadText = ab.IsValid && ab.Ahead > 0 ? $"（{ab.Ahead} 个提交）" : "";

        // 刷新 last_sync_at（不改状态、不清错误）
        try { _host.Repos.TouchLastSync(repo.Id); }
        catch (Exception ex) { Log("ERROR", "更新 last_sync_at 失败", ex.Message); }

        return Record(repo, trigger, UploadRepoKind.Success,
            $"{triggerName}成功：已推送本地提交到 {remote}/{branch}{aheadText}",
            detailJson,
            trigger == UploadTrigger.Manual ? HistoryKind.ManualUpload : HistoryKind.ScheduledUpload);
    }

    private static async Task<AheadBehind> SafeAheadBehindAsync(GitRepo git, string remote, string branch, CancellationToken ct)
    {
        try { return await git.AheadBehindAsync(remote, branch, ct); }
        catch { return AheadBehind.Unknown; }
    }

    // ---------- 结果记录 ----------

    /// <summary>记录结果：JSONL 日志（全部结果）+ 可选历史（historyKind 非 null 时）。</summary>
    private UploadRepoOutcome Record(
        Models.RepoInfo repo, UploadTrigger trigger, UploadRepoKind kind,
        string message, string? detail, HistoryKind? historyKind)
    {
        string level = kind switch
        {
            UploadRepoKind.Success or UploadRepoKind.SkippedNoCommits or UploadRepoKind.SkippedNoRemote or UploadRepoKind.NoHead => "INFO",
            UploadRepoKind.Conflict => "WARN",
            _ => "ERROR",
        };
        Log(level, $"[{repo.Name}] {message}", detail);

        if (historyKind != null)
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

    private static UploadSummary BuildSummary(UploadTrigger trigger, List<UploadRepoOutcome> outcomes)
    {
        int success = outcomes.Count(o => o.Kind == UploadRepoKind.Success);
        int skipped = outcomes.Count(o => o.Kind is UploadRepoKind.SkippedNoCommits or UploadRepoKind.SkippedNoRemote or UploadRepoKind.NoHead);
        int failed = outcomes.Count - success - skipped;
        return new UploadSummary(trigger, outcomes.Count, success, skipped, failed, outcomes);
    }

    private static UploadSummary BusySummary(UploadTrigger trigger, string message) =>
        new(trigger, 0, 0, 0, 0, new[] { new UploadRepoOutcome(0, "(全局)", UploadRepoKind.Busy, message, null) });

    // ---------- upload.last.* 持久化 ----------

    /// <summary>批量上传完成后写全局 upload.last.*。</summary>
    private void WriteLastInfo(UploadTrigger trigger, UploadSummary summary)
    {
        string result = summary.Total > 0 && summary.Success == summary.Total ? "成功"
            : summary.Success == 0 ? (summary.Skipped == summary.Total ? "跳过" : "失败")
            : "部分成功";
        WriteSettings(trigger, result, $"{summary.Success} 成功 / {summary.Skipped} 跳过 / {summary.Failed} 失败");
    }

    /// <summary>单仓库上传完成后写 upload.last.*（设置页"上次上传"行）。</summary>
    private void WriteLastInfo(UploadTrigger trigger, UploadRepoOutcome outcome)
    {
        string result = outcome.Kind == UploadRepoKind.Success ? "成功"
            : outcome.Kind is UploadRepoKind.SkippedNoCommits or UploadRepoKind.SkippedNoRemote or UploadRepoKind.NoHead ? "跳过"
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
        if (string.IsNullOrWhiteSpace(s)) return "未知错误";
        foreach (var line in s.Split('\n'))
        {
            string t = line.Trim();
            if (t.Length > 0) return Truncate(t, 160);
        }
        return "未知错误";
    }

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
