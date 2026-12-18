namespace GasM.Core.App;

// 命名 Mutex/Event 为 Windows 单实例机制；本应用仅运行于 Windows（GasM.App = net10.0-windows）。
#pragma warning disable CA1416

/// <summary>
/// 单实例锁：命名 Mutex（Local\ 会话级）互斥 + 命名 Event 供第二实例向主实例发送"激活窗口"信号。
/// 主实例释放后，后续 Acquire 可重新成为主实例（含原持有者异常退场的接管路径）。
/// </summary>
public sealed class SingleInstanceLock : IDisposable
{
    private readonly Mutex? _mutex; // 仅主实例持有
    private readonly EventWaitHandle _activateEvent;
    private readonly bool _isPrimary;
    private readonly Thread? _waitThread;
    private volatile bool _disposed;

    private SingleInstanceLock(Mutex? mutex, EventWaitHandle activateEvent, bool isPrimary)
    {
        _mutex = mutex;
        _activateEvent = activateEvent;
        _isPrimary = isPrimary;
        if (isPrimary)
        {
            _waitThread = new Thread(WaitLoop) { IsBackground = true, Name = "GasM.SingleInstance.Wait" };
            _waitThread.Start();
        }
    }

    /// <summary>获取单实例锁：返回主实例锁，或（已存在实例时）非主实例的信号角色锁。</summary>
    public static SingleInstanceLock Acquire(string name)
    {
        string mutexName = @"Local\" + name + ".mutex";
        string eventName = @"Local\" + name + ".activate";

        bool createdNew;
        Mutex mutex;
        try
        {
            mutex = new Mutex(true, mutexName, out createdNew);
        }
        catch (AbandonedMutexException)
        {
            // 前一实例异常退出未释放：本实例接管为主实例
            mutex = new Mutex(true, mutexName, out createdNew);
            createdNew = true;
        }

        if (!createdNew)
        {
            // 同名互斥体已存在：尝试取得所有权（原持有者可能已退出）；失败则作为非主实例
            if (TryTakeOwnership(mutex))
                return CreatePrimary(mutex, eventName);
            mutex.Dispose();
            return new SingleInstanceLock(null, OpenEvent(eventName), isPrimary: false);
        }

        return CreatePrimary(mutex, eventName);
    }

    private static SingleInstanceLock CreatePrimary(Mutex mutex, string eventName)
    {
        var ev = new EventWaitHandle(false, EventResetMode.AutoReset, eventName);
        return new SingleInstanceLock(mutex, ev, isPrimary: true);
    }

    private static bool TryTakeOwnership(Mutex mutex)
    {
        try { return mutex.WaitOne(0); }
        catch (AbandonedMutexException) { return true; }
        catch (ApplicationException) { return false; }
    }

    private static EventWaitHandle OpenEvent(string eventName)
    {
        try { return EventWaitHandle.OpenExisting(eventName); }
        catch (Exception)
        {
            // 主实例事件句柄竞态缺失时兜底创建，保证信号通道可用
            return new EventWaitHandle(false, EventResetMode.AutoReset, eventName);
        }
    }

    /// <summary>是否为主实例（唯一真正运行应用的实例）。</summary>
    public bool IsPrimary => _isPrimary;

    /// <summary>主实例：第二实例请求激活时触发（后台线程；UI 须自行封送到 UI 线程）。</summary>
    public event Action? ActivationRequested;

    /// <summary>非主实例：向主实例发送激活信号。</summary>
    public void RequestActivationOfPrimary()
    {
        if (_disposed) return;
        try { _activateEvent.Set(); }
        catch (ObjectDisposedException) { }
        catch (Exception) { /* 信号通道不可用：忽略 */ }
    }

    private void WaitLoop()
    {
        while (!_disposed)
        {
            bool signaled;
            try { signaled = _activateEvent.WaitOne(200); }
            catch (Exception) { return; } // 句柄释放（Dispose）或异常：退出等待
            if (signaled && !_disposed)
            {
                try { ActivationRequested?.Invoke(); }
                catch { /* 处理器异常不得影响锁本身 */ }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _activateEvent.Dispose(); } catch { }
        if (_isPrimary && _mutex != null)
        {
            try { _mutex.ReleaseMutex(); } catch (ApplicationException) { }
            _mutex.Dispose();
        }
        else
        {
            _mutex?.Dispose();
        }
    }
}
