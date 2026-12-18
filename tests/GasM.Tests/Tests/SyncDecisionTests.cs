using GasM.Core.Git;
using GasM.Core.Security;
using GasM.Core.Sync;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// SyncPlanner 纯决策测试：给定观测结果（状态/候选/远程同步情况/上次推送失败），
/// 决策动作必须确定且安全优先（用户暂存 > 推送失败状态 > 远程分叉 > 密钥阻断 > 提交/推送）。
/// </summary>
public sealed class SyncDecisionTests
{
    private const int MaxAttempts = 5;

    private static GitStatus Status(params GitStatusEntry[] entries) =>
        new() { Branch = "main", Entries = entries };

    private static GitStatusEntry E(char x, char y, string p) => new(x, y, p, null);

    private static SecretScanResult Clean => new(false, Array.Empty<SecretFinding>());
    private static SecretScanResult Dirty =>
        new(true, new[] { new SecretFinding(SecretKind.GitHubToken, "ghp_****aa", 1) });

    private static SyncAction Decide(
        GitStatus? status,
        IReadOnlyList<string>? candidates = null,
        SecretScanResult? secretScan = null,
        AheadBehind? remoteSync = null,
        PushResultKind? lastPushFailure = null,
        int failedPushAttempts = 0,
        bool enabled = true,
        bool autoCommit = true,
        bool autoPush = true) =>
        SyncPlanner.Decide(enabled, autoCommit, autoPush, status,
            candidates ?? Array.Empty<string>(), secretScan, remoteSync,
            lastPushFailure, failedPushAttempts, MaxAttempts);

    [Test]
    public void Disabled_ReturnsNone()
        => Assert.Equal(SyncAction.None, Decide(Status(), enabled: false));

    [Test]
    public void NullStatus_ReturnsWait()
        => Assert.Equal(SyncAction.Wait, Decide(null));

    [Test]
    public void StagedChanges_ReturnPauseStaged()
        => Assert.Equal(SyncAction.PauseStaged,
            Decide(Status(E('M', ' ', "a.txt"), E(' ', 'M', "b.txt"))));

    [Test]
    public void Staged_TakesPriorityOverPushFailure()
        => Assert.Equal(SyncAction.PauseStaged,
            Decide(Status(E('A', ' ', "a.txt")), lastPushFailure: PushResultKind.NonFastForward));

    [Test]
    public void LastPushNonFastForward_ReturnPauseConflict()
        => Assert.Equal(SyncAction.PauseConflict,
            Decide(Status(), lastPushFailure: PushResultKind.NonFastForward));

    [Test]
    public void LastPushAuthFailed_ReturnPauseAuth()
        => Assert.Equal(SyncAction.PauseAuth,
            Decide(Status(), lastPushFailure: PushResultKind.AuthFailed));

    [Test]
    public void LastPushNetwork_AttemptsRemain_ReturnRetryPush()
        => Assert.Equal(SyncAction.RetryPush,
            Decide(Status(), lastPushFailure: PushResultKind.Network, failedPushAttempts: 2));

    [Test]
    public void LastPushNetwork_AttemptsExhausted_ReturnGiveUp()
        => Assert.Equal(SyncAction.GiveUp,
            Decide(Status(), lastPushFailure: PushResultKind.Network, failedPushAttempts: MaxAttempts));

    [Test]
    public void LastPushTimeout_AlsoRetryable()
        => Assert.Equal(SyncAction.RetryPush,
            Decide(Status(), lastPushFailure: PushResultKind.Timeout, failedPushAttempts: 1));

    [Test]
    public void RemoteBehind_ReturnPauseConflict()
        => Assert.Equal(SyncAction.PauseConflict,
            Decide(Status(E(' ', 'M', "a.txt")), remoteSync: new AheadBehind(2, 1)));

    [Test]
    public void Candidates_SecretFound_ReturnBlockSecrets()
        => Assert.Equal(SyncAction.BlockSecrets,
            Decide(Status(E(' ', 'M', "a.txt")), new[] { "a.txt" }, Dirty));

    [Test]
    public void Candidates_SecretScanNull_ReturnBlockSecrets()
        => Assert.Equal(SyncAction.BlockSecrets,
            Decide(Status(E(' ', 'M', "a.txt")), new[] { "a.txt" }, null));

    [Test]
    public void Candidates_AutoCommitPush_ReturnCommitAndPush()
        => Assert.Equal(SyncAction.CommitAndPush,
            Decide(Status(E(' ', 'M', "a.txt")), new[] { "a.txt" }, Clean));

    [Test]
    public void Candidates_AutoCommitNoPush_ReturnCommitOnly()
        => Assert.Equal(SyncAction.CommitOnly,
            Decide(Status(E(' ', 'M', "a.txt")), new[] { "a.txt" }, Clean, autoPush: false));

    [Test]
    public void Candidates_NoAutoCommit_AheadLocal_ReturnPushBacklog()
        => Assert.Equal(SyncAction.PushBacklog,
            Decide(Status(E(' ', 'M', "a.txt")), new[] { "a.txt" }, Clean,
                new AheadBehind(0, 2), autoCommit: false));

    [Test]
    public void Candidates_NoAutoCommit_NoAhead_ReturnNone()
        => Assert.Equal(SyncAction.None,
            Decide(Status(E(' ', 'M', "a.txt")), new[] { "a.txt" }, Clean,
                new AheadBehind(0, 0), autoCommit: false));

    [Test]
    public void Clean_AheadAutoPush_ReturnPushBacklog()
        => Assert.Equal(SyncAction.PushBacklog,
            Decide(Status(), candidates: null, remoteSync: new AheadBehind(0, 3)));

    [Test]
    public void Clean_AheadAutoPushOff_ReturnNone()
        => Assert.Equal(SyncAction.None,
            Decide(Status(), remoteSync: new AheadBehind(0, 3), autoPush: false));

    [Test]
    public void Clean_NoRemoteInfo_ReturnNone()
        => Assert.Equal(SyncAction.None, Decide(Status()));

    [Test]
    public void RemoteUnknown_StillCommitsCandidates()
        => Assert.Equal(SyncAction.CommitAndPush,
            Decide(Status(E(' ', 'M', "a.txt")), new[] { "a.txt" }, Clean, remoteSync: null));
}