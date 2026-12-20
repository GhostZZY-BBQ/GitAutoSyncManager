namespace GasM.Core.App;

/// <summary>
/// 主窗口生命周期状态（v1.0.0 最终发行行为）：
/// 关闭主窗口（X）与托盘“退出”、更新安装重启一样，都是显式退出请求——先调用
/// <see cref="TryRequestExit"/> 置退出态（幂等、终态不可逆），随后统一执行退出清理，
/// 不再存在“关窗拦截并隐藏到托盘”的旧语义。
/// 隐藏到托盘只由“最小化”动作触发，且必须托盘图标已确认注册成功
/// （<see cref="CanHideToTray"/>）；退出流程开始后不再恢复窗口、不再隐藏到托盘。
/// </summary>
public sealed class WindowLifecycleState
{
    private int _exitRequested;

    /// <summary>是否已进入真正退出流程。</summary>
    public bool IsExitRequested => Volatile.Read(ref _exitRequested) != 0;

    /// <summary>托盘/第二实例激活时是否允许恢复并显示主窗口。</summary>
    public bool CanShowMainWindow => !IsExitRequested;

    /// <summary>主窗口是否允许隐藏到托盘：未进入退出流程，且托盘图标已确认注册成功。</summary>
    public bool CanHideToTray(bool trayRegistered) => !IsExitRequested && trayRegistered;

    /// <summary>标记进入真正退出流程；幂等，只有首次调用返回 true。</summary>
    public bool TryRequestExit() => Interlocked.Exchange(ref _exitRequested, 1) == 0;
}
