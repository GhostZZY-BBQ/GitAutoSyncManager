using GasM.Core.Git;
using GasM.Core.Security;

namespace GasM.Core.Sync;

/// <summary>同步引擎一次决策周期的动作。</summary>
public enum SyncAction
{
    /// <summary>无事可做。</summary>
    None,
    /// <summary>暂时无法判定（如状态读取失败），等待下一次触发。</summary>
    Wait,
    /// <summary>用户有自己的暂存内容 → 暂停自动提交，不干扰用户工作流。</summary>
    PauseStaged,
    /// <summary>远程领先/分叉或推送被拒（non-fast-forward）→ Conflict 暂停，等待人工处理。</summary>
    PauseConflict,
    /// <summary>推送凭据失败（GCM 失效等）→ 暂停，重试无意义。</summary>
    PauseAuth,
    /// <summary>候选文件中检测到密钥 → 阻断本次提交（安全优先），需人工处理。</summary>
    BlockSecrets,
    /// <summary>隔离提交候选文件并推送。</summary>
    CommitAndPush,
    /// <summary>隔离提交候选文件（不推送）。</summary>
    CommitOnly,
    /// <summary>工作区干净但本地领先远程 → 仅推送积压提交。</summary>
    PushBacklog,
    /// <summary>上次推送因网络/超时/未知原因失败且未达上限 → 按退避延迟后重试推送。</summary>
    RetryPush,
    /// <summary>推送重试耗尽 → 进入 Error 状态（本地提交保留，绝不丢失）。</summary>
    GiveUp,
}

/// <summary>
/// 纯决策器：输入观测结果，输出动作。无 IO、无副作用、完全可测试。
/// 优先级（安全优先）：
///   未启用 → 状态读取失败 → 用户暂存 → 上次推送失败状态（分叉/凭据/网络退避）
///   → 远程落后 → 候选文件（密钥阻断 > 提交/推送）→ 干净工作区（推送积压）。
/// </summary>
public static class SyncPlanner
{
    /// <param name="repoEnabled">仓库是否启用监控。</param>
    /// <param name="autoCommit">是否允许自动提交。</param>
    /// <param name="autoPush">是否允许自动推送。</param>
    /// <param name="status">工作区状态；null 表示读取失败。</param>
    /// <param name="candidates">已通过排除规则与文件策略的候选文件（相对路径，正斜杠）。</param>
    /// <param name="secretScan">候选文件的密钥扫描结果；候选非空时为 null 表示未扫描/扫描失败（fail-closed 阻断）。</param>
    /// <param name="remoteSync">fetch 后的领先/落后；null 表示未获取（fetch 失败等）。Behind 仅在 fetch 成功时可信。</param>
    /// <param name="lastPushFailure">上一次推送失败分类；null 表示无失败记录。</param>
    /// <param name="failedPushAttempts">连续推送失败次数。</param>
    /// <param name="maxPushAttempts">推送最大尝试次数。</param>
    public static SyncAction Decide(
        bool repoEnabled,
        bool autoCommit,
        bool autoPush,
        GitStatus? status,
        IReadOnlyList<string> candidates,
        SecretScanResult? secretScan,
        AheadBehind? remoteSync,
        PushResultKind? lastPushFailure,
        int failedPushAttempts,
        int maxPushAttempts)
    {
        if (!repoEnabled)
            return SyncAction.None;

        if (status == null)
            return SyncAction.Wait;

        // 用户暂存区非空：用户正在操作 index，自动提交一律让路
        if (status.HasStaged)
            return SyncAction.PauseStaged;

        // 上一次推送的失败状态优先于一切新动作
        if (lastPushFailure != null)
        {
            switch (lastPushFailure.Value)
            {
                case PushResultKind.NonFastForward:
                    return SyncAction.PauseConflict;
                case PushResultKind.AuthFailed:
                    return SyncAction.PauseAuth;
                case PushResultKind.Network:
                case PushResultKind.Timeout:
                case PushResultKind.Unknown:
                    return failedPushAttempts < maxPushAttempts
                        ? SyncAction.RetryPush
                        : SyncAction.GiveUp;
                case PushResultKind.Success:
                    break; // 上次推送成功，继续常规决策
            }
        }

        // 远程领先（含分叉）：暂停等待人工处理；绝不自动 merge/rebase/reset
        if (remoteSync is { IsValid: true } rs && rs.Behind > 0)
            return SyncAction.PauseConflict;

        if (candidates.Count > 0)
        {
            // 密钥扫描缺失或命中 → fail-closed，阻断提交
            if (secretScan == null || secretScan.HasSecret)
                return SyncAction.BlockSecrets;

            if (!autoCommit)
            {
                // 不自动提交，但若存在推送积压（用户手动提交过）仍代为推送
                return autoPush && remoteSync is { IsValid: true } && remoteSync.Value.Ahead > 0
                    ? SyncAction.PushBacklog
                    : SyncAction.None;
            }

            return autoPush ? SyncAction.CommitAndPush : SyncAction.CommitOnly;
        }

        // 工作区干净：仅处理推送积压
        if (autoPush && remoteSync is { IsValid: true } && remoteSync.Value.Ahead > 0)
            return SyncAction.PushBacklog;

        return SyncAction.None;
    }
}