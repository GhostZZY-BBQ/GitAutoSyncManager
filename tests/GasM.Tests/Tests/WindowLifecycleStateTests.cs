using GasM.Core.App;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// 主窗口生命周期策略（v1.0.0 最终发行行为）：
/// 关闭主窗口（X）即显式退出，不再“隐藏到托盘”；隐藏到托盘仅由最小化动作触发，
/// 且必须托盘已确认注册成功；退出请求幂等且终态不可逆。
/// </summary>
public sealed class WindowLifecycleStateTests
{
    [Test]
    public void InitialState_AllowsTrayHide_AndRestore()
    {
        var state = new WindowLifecycleState();
        Assert.False(state.IsExitRequested);
        Assert.True(state.CanShowMainWindow, "未请求退出时允许恢复并显示主窗口");
        Assert.False(state.CanHideToTray(trayRegistered: false),
            "托盘未确认注册成功时不得隐藏主窗口");
        Assert.True(state.CanHideToTray(trayRegistered: true),
            "托盘已确认注册成功且未退出时允许隐藏到托盘");
    }

    [Test]
    public void RepeatedTrayHideAndRestoreCycles_NeverRequestExit()
    {
        var state = new WindowLifecycleState();
        for (int i = 0; i < 5; i++)
        {
            Assert.True(state.CanHideToTray(trayRegistered: true), $"第 {i + 1} 次最小化隐藏到托盘应允许");
            Assert.True(state.CanShowMainWindow, $"第 {i + 1} 次托盘恢复应允许");
            Assert.False(state.IsExitRequested, "正常最小化/恢复不得进入退出态");
        }
    }

    [Test]
    public void ExitRequest_IsOneShot_AndBlocksShowAndHide()
    {
        var state = new WindowLifecycleState();
        Assert.True(state.TryRequestExit(), "首次显式退出请求应成功");
        Assert.True(state.IsExitRequested);
        Assert.False(state.CanShowMainWindow, "退出流程中不得再恢复窗口");
        Assert.False(state.CanHideToTray(trayRegistered: true), "退出流程中不得再隐藏到托盘");
        Assert.False(state.TryRequestExit(), "重复退出请求应幂等忽略");
        Assert.True(state.IsExitRequested);
    }

    [Test]
    public void Legacy_ShouldHideOnClose_IsRemoved()
    {
        // 行为变更：关闭主窗口（X）即显式退出。旧的“关闭拦截并隐藏到托盘”语义
        // （ShouldHideOnClose）必须被移除，防止任何调用方重新沿用旧行为。
        Assert.True(typeof(WindowLifecycleState).GetProperty("ShouldHideOnClose") is null,
            "旧关闭即隐藏语义 ShouldHideOnClose 必须移除");
    }
}