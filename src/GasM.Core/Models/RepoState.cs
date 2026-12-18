namespace GasM.Core.Models;

/// <summary>
/// 每个仓库独立状态机的状态集合（与需求规格一致）。
/// </summary>
public enum RepoState
{
    /// <summary>空闲（未启用监控或等待启动）。</summary>
    Idle,
    /// <summary>正在监控文件变化。</summary>
    Watching,
    /// <summary>防抖等待中（有文件变化事件，等待静默期结束）。</summary>
    Debouncing,
    /// <summary>正在检查变化（状态扫描、安全扫描、排除规则）。</summary>
    Checking,
    /// <summary>正在通过独立 Index 提交。</summary>
    Committing,
    /// <summary>正在推送。</summary>
    Pushing,
    /// <summary>已暂停（用户/全局暂停，或检测到用户手动暂存）。</summary>
    Paused,
    /// <summary>冲突（远程领先/分叉/推送被拒），需要人工处理。</summary>
    Conflict,
    /// <summary>错误（网络重试耗尽、仓库异常等）。</summary>
    Error,
}
