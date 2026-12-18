using GasM.Core.App;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>单实例锁测试：命名 Mutex 互斥 + 命名事件跨实例激活信号。</summary>
public sealed class SingleInstanceLockTests
{
    [Test]
    public void Acquire_SecondInstance_IsNonPrimary_AndCanSignalActivation()
    {
        string name = "GasM.Tests.SingleInstance." + Guid.NewGuid().ToString("N");

        // 主实例由显式管理的专用线程持有（门闸保活），不依赖测试运行器的当前线程
        // （运行器在异步测试后可能续体到不同线程池线程，属环境噪声；真实场景主实例本就是独立持有者）。
        // 该托管模式经 MutexProbe v4 验证稳健（专用线程持有 × 200 次全部正确互斥）。
        using var primaryReady = new ManualResetEventSlim(false);
        using var primaryRelease = new ManualResetEventSlim(false);
        SingleInstanceLock? primaryLock = null;
        var primaryThread = new Thread(() =>
        {
            primaryLock = SingleInstanceLock.Acquire(name);
            primaryReady.Set();
            primaryRelease.Wait();
            primaryLock.Dispose(); // 在持有线程上释放（ReleaseMutex + Dispose）
        });
        primaryThread.IsBackground = false;
        primaryThread.Start();
        Assert.True(primaryReady.Wait(5000), "主实例获取超时");
        var primary = primaryLock!;
        Assert.True(primary.IsPrimary);

        // 注意：Mutex 所有权按线程且可重入，同线程二次 Acquire 会误判为"取得所有权"。
        // 真实场景是另一个进程（不同线程）尝试获取，故在独立线程上模拟第二实例。
        using var secondary = Task.Run(() => SingleInstanceLock.Acquire(name)).GetAwaiter().GetResult();
        Assert.False(secondary.IsPrimary, "同名锁第二次获取（异线程）应判定为非主实例");

        bool activated = false;
        using var signalReceived = new ManualResetEventSlim(false);
        primary.ActivationRequested += () =>
        {
            activated = true;
            signalReceived.Set();
        };

        secondary.RequestActivationOfPrimary();
        Assert.True(signalReceived.Wait(3000), "主实例应在 3 秒内收到激活请求");
        Assert.True(activated);

        // 主实例释放后，同名锁可再次作为主实例获取
        primaryRelease.Set();
        primaryThread.Join();
        using var third = SingleInstanceLock.Acquire(name);
        Assert.True(third.IsPrimary, "主实例释放后应能重新获取主实例锁");
    }

    [Test]
    public void Acquire_DifferentNames_BothPrimary()
    {
        string a = "GasM.Tests.A." + Guid.NewGuid().ToString("N");
        string b = "GasM.Tests.B." + Guid.NewGuid().ToString("N");
        using var lockA = SingleInstanceLock.Acquire(a);
        using var lockB = SingleInstanceLock.Acquire(b);
        Assert.True(lockA.IsPrimary);
        Assert.True(lockB.IsPrimary);
    }
}
