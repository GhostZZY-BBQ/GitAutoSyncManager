namespace GasM.Core.App;

/// <summary>
/// 主窗口生命周期状态：普通窗口关闭与显式退出请求分离。
/// 未请求退出时，关闭主窗口只应隐藏；托盘退出、更新安装等真正退出流程先调用
/// <see cref="TryRequestExit"/>，此后关窗不再被拦截，托盘回调也不再恢复窗口。
/// </summary>
public sealed class WindowLifecycleState
{
    private int _exitRequested;

    /// <summary>是否已进入真正退出流程。</summary>
    public bool IsExitRequested => Volatile.Read(ref _exitRequested) != 0;

    /// <summary>主窗口 Closing 时是否应拦截并隐藏（仅未请求退出时为 true）。</summary>
    public bool ShouldHideOnClose => !IsExitRequested;

    /// <summary>托盘/第二实例激活时是否允许恢复并显示主窗口。</summary>
    public bool CanShowMainWindow => !IsExitRequested;

    /// <summary>主窗口是否允许隐藏到托盘：未进入退出流程，且托盘图标已确认注册成功。</summary>
    public bool CanHideToTray(bool trayRegistered) => !IsExitRequested && trayRegistered;

    /// <summary>标记进入真正退出流程；幂等，只有首次调用返回 true。</summary>
    public bool TryRequestExit() => Interlocked.Exchange(ref _exitRequested, 1) == 0;
}
