using GasM.Core.Sync;

namespace GasM.Tests.Framework;

/// <summary>
/// 测试用虚拟时钟调度器：手动 Advance 推进时间，确定性触发到期回调。
/// 线程安全：FSW 等真实事件线程可并发 Schedule/Cancel；回调在锁外执行，允许回调内再调度（重入）。
/// 仅存在于测试工程（测试专用代码不进生产类）。
/// </summary>
public sealed class ManualScheduler : IScheduler
{
    private readonly List<Scheduled> _pending = new();
    private readonly object _gate = new();
    private DateTime _now = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private int _seq;

    public DateTime Now { get { lock (_gate) return _now; } }

    /// <summary>推进虚拟时间并按到期顺序触发回调（回调中再调度的项也会被处理）。</summary>
    public void Advance(TimeSpan by)
    {
        lock (_gate) _now += by;
        while (true)
        {
            Scheduled? next = null;
            lock (_gate)
            {
                foreach (var s in _pending)
                {
                    if (s.Due <= _now &&
                        (next == null || s.Due < next.Due || (s.Due == next.Due && s.Seq < next.Seq)))
                        next = s;
                }
                if (next != null) _pending.Remove(next);
            }
            if (next == null) return;
            next.Callback(); // 锁外执行：回调可重入 Schedule/Advance
        }
    }

    public IDisposable Schedule(Action callback, TimeSpan delay)
    {
        Scheduled s;
        lock (_gate)
        {
            s = new Scheduled(_now + delay, callback, _seq++);
            _pending.Add(s);
        }
        return new CancelToken(s, this);
    }

    private sealed record Scheduled(DateTime Due, Action Callback, int Seq);

    private sealed class CancelToken(Scheduled item, ManualScheduler owner) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._gate) owner._pending.Remove(item);
        }
    }
}