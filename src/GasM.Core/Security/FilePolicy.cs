namespace GasM.Core.Security;

/// <summary>文件是否允许进入自动提交。</summary>
public enum FilePolicyReason
{
    Ok,
    ExcludedByRules,
    TooLarge,
    DeniedExtension,
}

/// <summary>判定结果与原因说明。</summary>
public sealed record FilePolicyDecision(FilePolicyReason Reason, string Detail);

/// <summary>
/// 文件策略：排除规则 → 扩展名拒绝 → 大小上限。
/// 任一条件不满足即拒绝该文件进入自动提交候选集。
/// </summary>
public sealed class FilePolicy
{
    /// <summary>单文件大小上限（字节）。默认 50MB（GitHub 硬限 100MB 的一半，留余量）。</summary>
    public long MaxFileBytes { get; init; } = 50L * 1024 * 1024;

    /// <summary>拒绝的扩展名（大小写不敏感，含点）。可按项目替换。</summary>
    public IReadOnlySet<string> DeniedExtensions { get; init; } = DefaultDeniedExtensions;

    public static readonly IReadOnlySet<string> DefaultDeniedExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".exe", ".dll", ".so", ".dylib", ".pdb", ".obj", ".lib", ".exp", ".ilk",
            ".bin", ".iso", ".msi", ".apk", ".nupkg",
            ".7z", ".rar", ".zip", ".gz", ".tar",
        };

    /// <summary>
    /// 评估相对路径。rules 为 null 时跳过排除规则检查。
    /// 顺序：排除规则（最优先）→ 扩展名 → 大小。
    /// </summary>
    public FilePolicyDecision Evaluate(string relativePath, long sizeBytes, ExclusionRules? rules = null)
    {
        if (rules != null && rules.IsExcluded(relativePath))
            return new FilePolicyDecision(FilePolicyReason.ExcludedByRules, "matched exclusion rules");

        string extension = Path.GetExtension(relativePath);
        if (extension.Length > 0 && DeniedExtensions.Contains(extension))
            return new FilePolicyDecision(FilePolicyReason.DeniedExtension, $"extension '{extension}' is denied");

        if (sizeBytes > MaxFileBytes)
            return new FilePolicyDecision(FilePolicyReason.TooLarge, $"{sizeBytes} bytes exceeds limit {MaxFileBytes}");

        return new FilePolicyDecision(FilePolicyReason.Ok, "");
    }
}