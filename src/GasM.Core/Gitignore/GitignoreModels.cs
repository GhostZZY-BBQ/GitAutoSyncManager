namespace GasM.Core.Gitignore;

/// <summary>内置规则库中一个模板的类别。</summary>
public enum GitignoreTemplateCategory
{
    /// <summary>操作系统生成的杂项文件（Windows/macOS/Linux）。安全通用，始终可建议。</summary>
    Os,
    /// <summary>集成开发环境产生的元数据/临时文件。</summary>
    Ide,
    /// <summary>某种语言/技术栈的构建产物与依赖目录。</summary>
    Language,
}

/// <summary>
/// 一个本地内置 .gitignore 规则模板（参考 GitHub github/gitignore 精选安全子集）。
/// <see cref="Content"/> 为完整 gitignore 文本（含 # 注释分节与规则行），由优化器解析合并。
/// </summary>
public sealed record GitignoreTemplate
{
    /// <summary>稳定标识（检测器据此匹配），如 "dotnet"、"python"、"windows"。</summary>
    public required string Id { get; init; }

    /// <summary>面向用户的显示名。</summary>
    public required string DisplayName { get; init; }

    public required GitignoreTemplateCategory Category { get; init; }

    /// <summary>匹配到该模板的项目标志文件/目录（相对仓库根，供检测器参考与测试）。</summary>
    public IReadOnlyList<string> Markers { get; init; } = Array.Empty<string>();

    /// <summary>模板内容（gitignore 文本，含注释分节）。仅含精选安全规则。</summary>
    public required string Content { get; init; }
}

/// <summary>优化器拟新增的一条规则（含其分节标题）。</summary>
/// <param name="Section">分节标题（不含 #），如 "Python"。</param>
/// <param name="Rule">规则原文（已去注释/去空行）。</param>
public sealed record GitignoreRuleChange(string Section, string Rule);

/// <summary>
/// .gitignore 智能优化的纯计算结果（不触碰 git、不写盘）。
/// 用户原有内容与注释逐字保留；新增规则按分节追加在末尾。
/// </summary>
public sealed class GitignoreOptimizationPlan
{
    /// <summary>仓库根目录。</summary>
    public required string RepoPath { get; init; }

    /// <summary>原 .gitignore 是否存在。</summary>
    public required bool HadOriginal { get; init; }

    /// <summary>原 .gitignore 完整内容（逐字，用于备份与对比）。</summary>
    public required string OriginalContent { get; init; }

    /// <summary>优化后的完整内容（= 原内容 + 追加的新增分节）。</summary>
    public required string OptimizedContent { get; init; }

    /// <summary>检测命中、本次拟纳入的模板。</summary>
    public required IReadOnlyList<GitignoreTemplate> SelectedTemplates { get; init; }

    /// <summary>因安全护栏被拒绝、未纳入的危险规则（诊断用，正常应为空）。</summary>
    public required IReadOnlyList<string> RejectedDangerousRules { get; init; }

    /// <summary>拟新增的规则（已对原内容去重；保持分节顺序）。</summary>
    public required IReadOnlyList<GitignoreRuleChange> Additions { get; init; }

    /// <summary>原内容中已存在、因而跳过的规则数（去重命中）。</summary>
    public required int AlreadyPresentCount { get; init; }

    /// <summary>应用计划是否需要写盘（有新增或原文件不存在）。</summary>
    public bool NeedsWrite => !HadOriginal || Additions.Count > 0;
}

/// <summary>已跟踪文件影响：新规则会匹配到、但当前仍被 git 跟踪的文件。</summary>
/// <param name="Path">相对仓库根的文件路径（正斜杠）。</param>
/// <param name="MatchedRule">匹配到的规则原文。</param>
public sealed record GitignoreTrackedImpact(string Path, string MatchedRule);

/// <summary>单条新增规则的 git check-ignore 验证状态（三态）。</summary>
public enum GitignoreRuleVerificationStatus
{
    /// <summary>验证成功：git check-ignore 确认该规则的样本路径已被忽略。</summary>
    Verified,
    /// <summary>验证失败：样本路径未被忽略或 check-ignore 执行失败。应用时将触发回滚，不报告成功。</summary>
    Failed,
    /// <summary>未验证：无法可靠生成样本路径（复杂 glob / 否定规则）。不计入"验证通过"。</summary>
    Unverified,
}

/// <summary>单条新增规则的验证结果。</summary>
/// <param name="Rule">规则原文。</param>
/// <param name="SamplePath">用于验证的样本路径（未验证时为 null）。</param>
/// <param name="Status">验证状态。</param>
/// <param name="Detail">失败/未验证时的说明（诊断用，成功时为空字符串）。</param>
public sealed record GitignoreRuleVerification(
    string Rule, string? SamplePath, GitignoreRuleVerificationStatus Status, string Detail);

/// <summary>应用 + 验证结果。</summary>
public sealed class GitignoreApplyResult
{
    /// <summary>是否实际写入了新 .gitignore 并保留（无新增、外部修改中止或验证失败回滚时为 false）。</summary>
    public required bool Written { get; init; }

    /// <summary>是否发生了写入但因验证失败而回滚（恢复原文件或清理本次新建文件；备份保留）。</summary>
    public bool RolledBack { get; init; }

    /// <summary>是否因预览生成后 .gitignore 被外部修改/删除/新建而中止（未写盘、未备份）。</summary>
    public bool AbortedByExternalChange { get; init; }

    /// <summary>应用前的备份文件完整路径（仅在写盘时非 null；回滚后仍保留）。</summary>
    public string? BackupPath { get; init; }

    /// <summary>逐条规则的 git check-ignore 验证结果（验证成功/失败/未验证三态）。</summary>
    public required IReadOnlyList<GitignoreRuleVerification> Verification { get; init; }

    /// <summary>会被新规则匹配、但仍被跟踪的文件（仅提示，绝不自动取消跟踪）。</summary>
    public required IReadOnlyList<GitignoreTrackedImpact> TrackedImpacts { get; init; }

    /// <summary>人类可读摘要（用于 UI 与日志）。</summary>
    public required string Summary { get; init; }
}