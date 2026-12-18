namespace GasM.Core.Sync;

/// <summary>
/// 防抖器：连续触发只在静默期结束后回调一次。
/// 每次 Trigger 取消上一轮待执行回调并重新计时（经典 trailing-edge 防抖）。
/// 回调在调度器线程上执行，必须自捕获异常。
/// </summary>
public sealed class Debouncer : IDisposable
{
    private readonly IScheduler _scheduler;
    private readonly Action _onElapsed;
    private readonly TimeSpan _delay;
    private IDisposable? _pending;
    private readonly object _gate = new();

    public Debouncer(IScheduler scheduler, TimeSpan delay, Action onElapsed)
    {
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
        _onElapsed = onElapsed ?? throw new ArgumentNullException(nameof(onElapsed));
        _delay = delay;
    }

    /// <summary>是否处于防抖等待中。</summary>
    public bool IsPending
    {
        get { lock (_gate) return _pending != null; }
    }

    /// <summary>触发（或重置）防抖窗口。</summary>
    public void Trigger()
    {
        lock (_gate)
        {
            _pending?.Dispose();
            _pending = _scheduler.Schedule(() =>
            {
                lock (_gate) _pending = null;
                _onElapsed();
            }, _delay);
        }
    }

    /// <summary>取消待执行的回调。</summary>
    public void Cancel()
    {
        lock (_gate)
        {
            _pending?.Dispose();
            _pending = null;
        }
    }

    public void Dispose() => Cancel();
}