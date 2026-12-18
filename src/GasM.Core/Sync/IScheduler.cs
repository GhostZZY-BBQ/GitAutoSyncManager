namespace GasM.Core.Sync;

/// <summary>
/// 定时器抽象：生产环境用 SystemScheduler（系统线程池定时器），
/// 测试注入 ManualScheduler（虚拟时钟）实现确定性验证。
/// 实现约定：回调不得抛出异常（SyncEngine 保证回调内部自捕获）。
/// </summary>
public interface IScheduler
{
    /// <summary>在 delay 之后于线程池回调一次；返回的 IDisposable 用于取消。</summary>
    IDisposable Schedule(Action callback, TimeSpan delay);
}