using System.Text.Json;
using GasM.Core.Data;
using GasM.Core.Localization;
using GasM.Core.Sync;

namespace GasM.Core.Upload;

/// <summary>
/// 自动扫描上传调度器（v3：只保留固定间隔一种模式；独立模块；依赖程序运行中——含托盘最小化；退出后不执行，不做任何宣传）。
/// 每 N 分钟触发一次扫描上传：锚点为 max(上次运行时间, 本进程最近触发时间)；重启后锚点已过期 → 从 now+间隔 重新起算，不立即触发。
/// 每次触发执行 UploadService.UploadAllAsync(Scheduled)：扫描所有启用仓库，有变化 → 自动提交并推送；无变化 → 跳过（无需上传）。
/// 防重叠：上一次定时上传仍在运行 → 跳过本次触发并记录原因；延迟触发（睡眠唤醒）迟到执行一次后进入下一周期，绝不排队多个。
/// 计划（enabled/interval）与运行记录（last_run_at/last_result）全部持久化到 settings 表，重启后恢复计划。
/// 无变化扫描不记日志不写历史；同仓库同类失败 1 小时节流（见 UploadService.Record）。
/// </summary>
public sealed class UploadScheduler : IDisposable
{
    private readonly UploadService _service;
    private readonly IScheduler _scheduler;
    private readonly SettingsRepository _settings;
    private readonly Func<DateTime> _now;
    private readonly object _gate = new();
    private IDisposable? _token;
    private bool _stopped;
    private DateTime? _lastTriggerAt; // 本进程最近一次实际触发时刻（shadow 防护：间隔锚点与 last_run_at 取 max）
    // 进程内已排定的下一次触发时刻（与定时器一致）；NextRun 据此显示。与持久化 last_run_at（重启恢复锚点）职责分离：
    // last_run_at 在触发体完成时刷新为完成时刻，任务有耗时时不能用作进程内"下次触发"显示锚点（否则显示晚于真实触发一个运行时长）。
    private DateTime? _nextScheduledAt;

    public UploadScheduler(
        UploadService service,
        IScheduler scheduler,
        SettingsRepository settings,
        GasM.Core.App.JsonLineLogger? logger = null,
        Func<DateTime>? nowProvider = null)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        Logger = logger;
        _now = nowProvider ?? (() => DateTime.Now); // 生产：本地时间（与界面显示的下次扫描时间一致）
    }

    private GasM.Core.App.JsonLineLogger? Logger { get; }

    /// <summary>定时上传是否启用（实时读设置）。</summary>
    public bool IsEnabled => ReadEnabled();

    /// <summary>
    /// 下次定时触发时间（禁用时 null；Kind 跟随 nowProvider，生产为本地时间）。
    /// 返回进程内已排定的实际触发时刻（_nextScheduledAt，与定时器一致），而非用 last_run_at 重算：
    /// last_run_at 在触发体完成时刷新为完成时刻，任务耗时 &gt; 0 时若以它重算，显示会晚于真实触发点一个
    /// 运行时长（独立复查发现）。重启恢复（进程内无触发记录）仍由 ComputeIntervalNext 以持久化 last_run_at
    /// 为锚点，二者职责分离。
    /// </summary>
    public DateTime? NextRun
    {
        get
        {
            if (!ReadEnabled()) return null;
            DateTime? next;
            lock (_gate) next = _nextScheduledAt; // 原子快照已排定的触发时刻（写入在 _gate 内）
            if (next == null) return null;        // 未排定（禁用/未启动/已停止重排）
            return next > _now() ? next : null;   // 防御性：已过期时刻不显示
        }
    }

    /// <summary>当前/最近一次触发体任务（从未触发为 null；测试与诊断等待完成用）。</summary>
    public Task? RunningTrigger { get; private set; }

    /// <summary>启动调度：读取持久化设置并排定下一次触发。</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_stopped) throw new InvalidOperationException("调度器已停止");
            RescheduleNextLocked();
        }
        Log("INFO", "自动扫描上传调度器已启动", new
        {
            enabled = ReadEnabled(),
            intervalMinutes = ReadIntervalMinutes(),
            nextRun = NextRun?.ToString("O"),
        });
    }

    /// <summary>设置变更后调用：立即重算并排定下一次触发。</summary>
    public void ApplySettings()
    {
        lock (_gate)
        {
            if (_stopped) return;
            RescheduleNextLocked();
        }
        Log("INFO", "上传计划已更新", new
        {
            enabled = ReadEnabled(),
            intervalMinutes = ReadIntervalMinutes(),
            nextRun = NextRun?.ToString("O"),
        });
    }

    /// <summary>停止调度（幂等）。之后不再触发。</summary>
    public void Stop()
    {
        lock (_gate)
        {
            if (_stopped) return;
            _stopped = true;
            _token?.Dispose();
            _token = null;
            _nextScheduledAt = null; // 停止后不再有下次触发：清除已排定时刻，NextRun 随之返回 null
        }
        Log("INFO", "自动扫描上传调度器已停止");
    }

    public void Dispose() => Stop();

    // ---------- 内部 ----------

    /// <summary>释放旧定时器并按当前设置排定下一次（调用方须持 _gate）。</summary>
    private void RescheduleNextLocked()
    {
        _token?.Dispose();
        _token = null;
        _nextScheduledAt = null; // 先清除旧排定；禁用或未排定时 NextRun 返回 null
        if (!ReadEnabled()) return;
        DateTime now = _now();
        DateTime next = ComputeNextRun(now);
        TimeSpan delay = next - now;
        if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
        _nextScheduledAt = next; // 记录实际排定的触发时刻（NextRun 显示与之一致；对应定时器 delay）
        _token = _scheduler.Schedule(OnTimer, delay);
    }

    /// <summary>定时器回调（不得抛出；触发体异步，记录任务供等待）。</summary>
    private void OnTimer()
    {
        try
        {
            RunningTrigger = RunAsync();
        }
        catch (Exception ex)
        {
            Log("ERROR", "定时上传触发异常", ex.Message);
        }
    }

    /// <summary>定时触发体：先重排下次 → 防重叠检查 → 执行上传 → 持久化运行记录。</summary>
    private async Task RunAsync()
    {
        try
        {
            // 1. 先记录本次触发时刻，再算下次时间并重排（含睡眠延迟触发：迟到执行一次后进入下一周期，绝不排队多个）
            lock (_gate)
            {
                _lastTriggerAt = _now();
                if (!_stopped) RescheduleNextLocked();
            }

            // 2. 防重叠：上一次扫描上传仍在运行 → 跳过本次触发
            if (_service.IsGlobalRunActive)
            {
                string reason = L10n.T("Msg_Sched_OverlapSkipped");
                Log("WARN", reason);
                SafeSet("upload.scheduled.last_result", reason);
                return;
            }

            // 3. 执行扫描上传（扫描所有启用仓库：有变化自动提交并推送；无变化跳过）
            UploadSummary summary = await _service.UploadAllAsync(UploadTrigger.Scheduled);

            // 4. 持久化运行记录（重启后可见上次扫描结果；设置不是日志，每次都更新）
            SafeSet("upload.scheduled.last_run_at", _now().ToString("O"));
            SafeSet("upload.scheduled.last_result", FormatResult(summary));

            // 5. 只记有意义事件：有成功或失败才记摘要；全部"无需上传"时不记日志（防定时刷屏）
            if (summary.Success + summary.Failed > 0)
            {
                Log("INFO", "扫描上传完成", new
                {
                    summary.Success,
                    summary.Skipped,
                    summary.Failed,
                    outcomes = summary.Outcomes.Where(o => o.Kind != UploadRepoKind.SkippedNoCommits)
                        .Select(o => new { o.RepoId, o.RepoName, Kind = o.Kind.ToString(), o.Message }),
                });
            }
        }
        catch (Exception ex)
        {
            Log("ERROR", "扫描上传触发异常", ex.Message);
            SafeSet("upload.scheduled.last_result", L10n.F("Msg_Sched_Error", ex.Message));
        }
    }

    /// <summary>
    /// 锚点 = max(上次运行时间, 本进程最近触发时间) + 间隔；无锚点或锚点已过期 → now + 间隔（不立即触发）。
    /// 以触发时刻为下界是防止 shadow 触发：旧版仅以完成时刻（last_run_at）为锚点，当上次运行耗时 &gt; 0 时
    /// 锚点+间隔 必落在本次触发时刻之后约一个运行时长处，导致每个周期多触发一次（真实运行实证，2026-12-19）。
    /// 重启后 _lastTriggerAt 为 null，锚点回退为持久化的 last_run_at，保留“从原周期恢复/过期重算”语义。
    /// </summary>
    private DateTime ComputeIntervalNext(DateTime now)
    {
        int minutes = ReadIntervalMinutes();
        DateTime? lastRun = Db.ParseDt(SafeGet("upload.scheduled.last_run_at"));
        DateTime? trigger = _lastTriggerAt;
        DateTime? anchor = lastRun == null ? trigger
            : trigger == null ? lastRun
            : lastRun.Value >= trigger.Value ? lastRun : trigger;
        if (anchor == null) return now.AddMinutes(minutes);
        DateTime next = anchor.Value.AddMinutes(minutes);
        return next <= now ? now.AddMinutes(minutes) : next;
    }

    private DateTime ComputeNextRun(DateTime now) => ComputeIntervalNext(now);

    private bool ReadEnabled() => SafeGet("upload.scheduled.enabled", "false") == "true";

    private int ReadIntervalMinutes()
    {
        string raw = SafeGet("upload.scheduled.interval_minutes", "60").Trim();
        return int.TryParse(raw, out int v) && v >= 1 && v <= 1440 ? v : 60;
    }

    private string SafeGet(string key, string defaultValue)
    {
        try { return _settings.Get(key, defaultValue); }
        catch (Exception ex) { Log("ERROR", "读取设置失败", new { key, error = ex.Message }); return defaultValue; }
    }

    private string? SafeGet(string key)
    {
        try { return _settings.Get(key); }
        catch (Exception ex) { Log("ERROR", "读取设置失败", new { key, error = ex.Message }); return null; }
    }

    private void SafeSet(string key, string value)
    {
        try { _settings.Set(key, value); }
        catch (Exception ex) { Log("ERROR", "写入设置失败", new { key, error = ex.Message }); }
    }

    private static string FormatResult(UploadSummary s)
    {
        if (s.Total == 0) return L10n.T("Msg_Sched_NoEnabledRepos");
        string word = s.Success == s.Total ? L10n.T("Msg_Result_Success")
            : s.Success == 0 ? (s.Failed == 0 ? L10n.T("Msg_Result_Skipped") : L10n.T("Msg_Result_Failed"))
            : L10n.T("Msg_Result_Partial");
        return L10n.F("Msg_Sched_Result", word, s.Success, s.Skipped, s.Failed);
    }

    private void Log(string level, string message, object? data = null)
    {
        try { Logger?.Log(level, message, data); } catch { /* 日志写入失败不影响主流程 */ }
    }
}
