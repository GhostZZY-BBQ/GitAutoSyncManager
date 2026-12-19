using System.Globalization;
using System.Text.Json;
using GasM.Core.Data;
using GasM.Core.Sync;

namespace GasM.Core.Upload;

/// <summary>
/// 定时上传调度器（独立模块；依赖程序运行中——含托盘最小化；退出后不执行，不做任何宣传）。
/// 模式 A（daily）：每天固定 HH:mm 触发；错过时间（关机/睡眠）→ 顺延到下一个未来时刻，不补执行。
/// 模式 B（interval）：每 N 分钟触发，锚点为 max(上次运行时间, 本进程最近触发时间)；重启后锚点已过期 → 从 now+间隔 重新起算，不立即触发。
/// 防重叠：上一次定时上传仍在运行 → 跳过本次触发并记录原因；延迟触发（睡眠唤醒）迟到执行一次后进入下一周期，绝不排队多个。
/// 计划（enabled/mode/time/interval）与运行记录（last_run_at/last_result）全部持久化到 settings 表，重启后恢复计划。
/// 定时上传只推送已有本地提交，不自动提交未提交文件；无待推提交时跳过（只记 JSONL，不写历史）。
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
        _now = nowProvider ?? (() => DateTime.Now); // 生产：本地时间（与用户设定的 HH:mm 一致）
    }

    private GasM.Core.App.JsonLineLogger? Logger { get; }

    /// <summary>定时上传是否启用（实时读设置）。</summary>
    public bool IsEnabled => ReadEnabled();

    /// <summary>下次定时触发时间（禁用时 null；Kind 跟随 nowProvider，生产为本地时间）。</summary>
    public DateTime? NextRun
    {
        get
        {
            if (!ReadEnabled()) return null;
            DateTime now = _now();
            DateTime next = ComputeNextRun(now);
            return next > now ? next : null; // 计算结果必为未来时刻；防御性过滤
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
        Log("INFO", "定时上传调度器已启动", new
        {
            enabled = ReadEnabled(),
            mode = ReadMode(),
            time = ReadTimeRaw(),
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
            mode = ReadMode(),
            time = ReadTimeRaw(),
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
        }
        Log("INFO", "定时上传调度器已停止");
    }

    public void Dispose() => Stop();

    // ---------- 内部 ----------

    /// <summary>释放旧定时器并按当前设置排定下一次（调用方须持 _gate）。</summary>
    private void RescheduleNextLocked()
    {
        _token?.Dispose();
        _token = null;
        if (!ReadEnabled()) return;
        DateTime now = _now();
        DateTime next = ComputeNextRun(now);
        TimeSpan delay = next - now;
        if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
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

            // 2. 防重叠：上一次定时上传仍在运行 → 跳过本次触发
            if (_service.IsGlobalRunActive)
            {
                const string reason = "跳过：上一次定时上传仍在运行";
                Log("WARN", reason);
                SafeSet("upload.scheduled.last_result", reason);
                return;
            }

            // 3. 执行定时上传（只推已有提交；不自动提交未提交文件）
            UploadSummary summary = await _service.UploadAllAsync(UploadTrigger.Scheduled);

            // 4. 持久化运行记录（重启后可见上次定时上传结果）
            SafeSet("upload.scheduled.last_run_at", _now().ToString("O"));
            SafeSet("upload.scheduled.last_result", FormatResult(summary));
            Log("INFO", "定时上传完成", new
            {
                summary.Success,
                summary.Skipped,
                summary.Failed,
                outcomes = summary.Outcomes.Select(o => new { o.RepoId, o.RepoName, Kind = o.Kind.ToString(), o.Message }),
            });
        }
        catch (Exception ex)
        {
            Log("ERROR", "定时上传触发异常", ex.Message);
            SafeSet("upload.scheduled.last_result", "异常：" + ex.Message);
        }
    }

    private DateTime ComputeNextRun(DateTime now) =>
        ReadMode() == "interval" ? ComputeIntervalNext(now) : ComputeDailyNext(now);

    /// <summary>模式 A：今天 HH:mm，已过（含正好等于）则顺延明天；错过不补执行。</summary>
    private DateTime ComputeDailyNext(DateTime now)
    {
        TimeSpan tod = ReadTime();
        DateTime target = now.Date + tod;
        if (target <= now) target = target.AddDays(1);
        return target;
    }

    /// <summary>
    /// 模式 B：锚点 = max(上次运行时间, 本进程最近触发时间) + 间隔；无锚点或锚点已过期 → now + 间隔（不立即触发）。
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

    private bool ReadEnabled() => SafeGet("upload.scheduled.enabled", "false") == "true";

    private string ReadMode() => SafeGet("upload.scheduled.mode", "daily") == "interval" ? "interval" : "daily";

    private string ReadTimeRaw() => SafeGet("upload.scheduled.time", "08:00");

    private TimeSpan ReadTime()
    {
        // 手动解析 "H:mm"/"HH:mm"：.NET 的 TimeSpan 自定义格式对冒号/转义的处理不可靠，
        // 这里按 ":" 分割 + 范围校验，确定性且与区域设置无关。
        string raw = ReadTimeRaw().Trim();
        int idx = raw.IndexOf(':');
        if (idx > 0
            && int.TryParse(raw.AsSpan(0, idx), NumberStyles.None, CultureInfo.InvariantCulture, out int h)
            && int.TryParse(raw.AsSpan(idx + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int m)
            && h is >= 0 and <= 23 && m is >= 0 and <= 59)
            return new TimeSpan(h, m, 0);
        return TimeSpan.FromHours(8); // 解析失败回退默认 08:00
    }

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
        if (s.Total == 0) return "无启用仓库";
        string word = s.Success == s.Total ? "成功"
            : s.Success == 0 ? (s.Failed == 0 ? "跳过" : "失败")
            : "部分成功";
        return $"{word}：{s.Success} 成功 / {s.Skipped} 跳过 / {s.Failed} 失败";
    }

    private void Log(string level, string message, object? data = null)
    {
        try { Logger?.Log(level, message, data); } catch { /* 日志写入失败不影响主流程 */ }
    }
}
