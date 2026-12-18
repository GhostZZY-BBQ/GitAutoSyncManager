using GasM.Core.Sync;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// Debouncer 防抖测试：用 ManualScheduler 虚拟时钟确定性验证，无真实等待、无 flaky。
/// </summary>
public sealed class DebouncerTests
{
    [Test]
    public void Trigger_FiresAfterDelay()
    {
        var sched = new ManualScheduler();
        int fired = 0;
        using var d = new Debouncer(sched, TimeSpan.FromMilliseconds(100), () => fired++);
        d.Trigger();
        sched.Advance(TimeSpan.FromMilliseconds(99));
        Assert.Equal(0, fired);
        sched.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, fired);
    }

    [Test]
    public void ReTrigger_ResetsWindow()
    {
        var sched = new ManualScheduler();
        int fired = 0;
        using var d = new Debouncer(sched, TimeSpan.FromMilliseconds(100), () => fired++);
        d.Trigger();
        sched.Advance(TimeSpan.FromMilliseconds(50));
        d.Trigger(); // 重置窗口
        sched.Advance(TimeSpan.FromMilliseconds(50));
        Assert.Equal(0, fired); // 距第二次触发仅 50ms
        sched.Advance(TimeSpan.FromMilliseconds(50));
        Assert.Equal(1, fired);
    }

    [Test]
    public void RapidTriggers_FireExactlyOnce()
    {
        var sched = new ManualScheduler();
        int fired = 0;
        using var d = new Debouncer(sched, TimeSpan.FromMilliseconds(60), () => fired++);
        for (int i = 0; i < 5; i++) d.Trigger();
        sched.Advance(TimeSpan.FromMilliseconds(60));
        Assert.Equal(1, fired);
    }

    [Test]
    public void Cancel_PreventsFire()
    {
        var sched = new ManualScheduler();
        int fired = 0;
        var d = new Debouncer(sched, TimeSpan.FromMilliseconds(100), () => fired++);
        d.Trigger();
        d.Cancel();
        sched.Advance(TimeSpan.FromMilliseconds(200));
        Assert.Equal(0, fired);
        d.Dispose();
    }

    [Test]
    public void TriggerAfterFire_SchedulesAgain()
    {
        var sched = new ManualScheduler();
        int fired = 0;
        using var d = new Debouncer(sched, TimeSpan.FromMilliseconds(100), () => fired++);
        d.Trigger();
        sched.Advance(TimeSpan.FromMilliseconds(100));
        Assert.Equal(1, fired);
        d.Trigger();
        sched.Advance(TimeSpan.FromMilliseconds(100));
        Assert.Equal(2, fired);
    }
}