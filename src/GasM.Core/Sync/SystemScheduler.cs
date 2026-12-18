namespace GasM.Core.Sync;

/// <summary>生产调度器：System.Threading.Timer 单次触发（Timeout.Infinite Period）。</summary>
public sealed class SystemScheduler : IScheduler
{
    public IDisposable Schedule(Action callback, TimeSpan delay)
        => new System.Threading.Timer(_ => callback(), null, delay, System.Threading.Timeout.InfiniteTimeSpan);
}