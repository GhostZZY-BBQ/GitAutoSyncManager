using GasM.Core.Sync;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>BackoffPolicy 指数退避纯逻辑测试。</summary>
public sealed class BackoffPolicyTests
{
    [Test]
    public void Delays_ExponentialByDefault()
    {
        var p = new BackoffPolicy(TimeSpan.FromSeconds(30), maxAttempts: 5);
        Assert.Equal(TimeSpan.FromSeconds(30), p.GetDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(60), p.GetDelay(2));
        Assert.Equal(TimeSpan.FromSeconds(120), p.GetDelay(3));
    }

    [Test]
    public void CustomMultiplier()
    {
        var p = new BackoffPolicy(TimeSpan.FromSeconds(10), maxAttempts: 3, multiplier: 3.0);
        Assert.Equal(TimeSpan.FromSeconds(10), p.GetDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(30), p.GetDelay(2));
        Assert.Equal(TimeSpan.FromSeconds(90), p.GetDelay(3));
    }

    [Test]
    public void Delay_CappedAtMax()
    {
        var p = new BackoffPolicy(TimeSpan.FromSeconds(30), maxAttempts: 10,
            maxDelay: TimeSpan.FromSeconds(100));
        Assert.Equal(TimeSpan.FromSeconds(100), p.GetDelay(5)); // 30*2^4=480s → 封顶 100s
        Assert.Equal(TimeSpan.FromSeconds(100), p.GetDelay(9));
    }

    [Test]
    public void ShouldRetry_Boundary()
    {
        var p = new BackoffPolicy(TimeSpan.FromSeconds(30), maxAttempts: 5);
        Assert.True(p.ShouldRetry(4));  // 已失败 4 次 < 5 → 允许重试
        Assert.False(p.ShouldRetry(5)); // 耗尽
        Assert.False(p.ShouldRetry(6));
    }

    [Test]
    public void GetDelay_ExtremeAttempt_StillPositive()
    {
        var p = new BackoffPolicy(TimeSpan.FromSeconds(5), maxAttempts: 2);
        Assert.True(p.GetDelay(10) > TimeSpan.Zero);
    }
}