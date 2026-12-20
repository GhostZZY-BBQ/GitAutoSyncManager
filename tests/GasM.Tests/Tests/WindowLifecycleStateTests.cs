using GasM.Core.App;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>主窗口生命周期策略：普通关闭/恢复与显式退出分离。</summary>
public sealed class WindowLifecycleStateTests
{
    [Test]
    public void InitialState_CloseHides_AndActivationCanRestore()
    {
        var state = new WindowLifecycleState();
        Assert.False(state.IsExitRequested);
        Assert.True(state.ShouldHideOnClose);
        Assert.True(state.CanShowMainWindow);
        Assert.True(state.TryRequestExit());
    }

    [Test]
    public void RepeatedCloseHideAndRestore_NeverRequestExit()
    {
        var state = new WindowLifecycleState();
        for (int i = 0; i < 5; i++)
        {
            Assert.True(state.ShouldHideOnClose, $"第 {i + 1} 次关闭应隐藏");
            Assert.True(state.CanShowMainWindow, $"第 {i + 1} 次托盘恢复应允许");
            Assert.False(state.IsExitRequested, "普通隐藏/恢复不得进入退出态");
        }
    }

    [Test]
    public void TryRequestExit_IsOneShot_AndDisablesHideAndRestore()
    {
        var state = new WindowLifecycleState();
        Assert.True(state.TryRequestExit(), "首次显式退出请求应成功");
        Assert.True(state.IsExitRequested);
        Assert.False(state.ShouldHideOnClose, "真正退出流程不得再被 Closing 拦截");
        Assert.False(state.CanShowMainWindow, "退出流程中不得再恢复窗口");
        Assert.False(state.CanHideToTray(trayRegistered: true), "退出流程中不得再隐藏到托盘");
        Assert.False(state.TryRequestExit(), "重复退出请求应幂等忽略");
        Assert.True(state.IsExitRequested);
    }

    [Test]
    public void CanHideToTray_RequiresConfirmedRegistration_BeforeExit()
    {
        var state = new WindowLifecycleState();
        Assert.False(state.CanHideToTray(trayRegistered: false),
            "托盘未确认注册成功时不得隐藏主窗口");
        Assert.True(state.CanHideToTray(trayRegistered: true),
            "托盘已确认注册成功且未退出时允许隐藏主窗口");
    }
}
