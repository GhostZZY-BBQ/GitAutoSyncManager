namespace GasM.Core.Git;

/// <summary>提交身份（author/committer）。</summary>
public sealed record GitIdentity(string Name, string Email);

/// <summary>git status --porcelain 的一条记录。</summary>
/// <param name="X">暂存区状态字符。</param>
/// <param name="Y">工作区状态字符。</param>
/// <param name="Path">文件路径（相对仓库根，正斜杠）。</param>
/// <param name="OrigPath">重命名/复制时的原路径，其余为 null。</param>
public readonly record struct GitStatusEntry(char X, char Y, string Path, string? OrigPath);

/// <summary>仓库工作区状态。</summary>
public sealed class GitStatus
{
    public string? Branch { get; init; }
    public IReadOnlyList<GitStatusEntry> Entries { get; init; } = Array.Empty<GitStatusEntry>();

    /// <summary>是否存在已暂存的更改（用户自己的 index 非空）。同步引擎在此情形下默认暂停自动提交。</summary>
    public bool HasStaged => Entries.Any(e => e.X != ' ' && e.X != '?');

    /// <summary>是否存在未暂存或未跟踪的更改。</summary>
    public bool HasUnstaged => Entries.Any(e => e.Y != ' ' && e.Y != '?');
}

/// <summary>相对远程分支的落后/领先提交数（fetch 之后计算）。</summary>
/// <param name="Behind">远程有而本地没有的提交数。</param>
/// <param name="Ahead">本地有而远程没有的提交数。</param>
public readonly record struct AheadBehind(int Behind, int Ahead)
{
    public bool IsValid => Behind >= 0 && Ahead >= 0;
    public static AheadBehind Unknown => new(-1, -1);
}

/// <summary>推送结果分类。</summary>
public enum PushResultKind
{
    Success,
    NonFastForward,  // 远程领先/分叉 → 引擎进入 Conflict 暂停
    AuthFailed,      // 凭据问题（GCM 失效等）
    Network,         // DNS/连接/代理/SSL
    Timeout,
    Unknown,
}

/// <summary>推送结果（含分类与原始输出）。</summary>
public sealed record GitPushResult(PushResultKind Kind, GitResult Result);

/// <summary>隔离提交结果分类。</summary>
public enum CommitOutcomeKind
{
    Success,
    NoHead,            //  unborn HEAD，无分支可提交
    NothingToCommit,   // 候选内容树与 HEAD 树一致
    CasConflict,       // update-ref CAS 失败：分支被并发更新
    Error,
}

/// <summary>隔离提交结果。</summary>
public sealed record GitCommitOutcome(CommitOutcomeKind Kind, string? CommitOid, string Message);

/// <summary>git check-ignore 的结果。Ok 表示命令正常执行（退出码 0=有命中 / 1=无命中均属正常）；
/// Ignored 为命中忽略规则的路径集合；Error 为命令失败时的 stderr。</summary>
public sealed record GitCheckIgnoreResult(bool Ok, IReadOnlyList<string> Ignored, string Error);
