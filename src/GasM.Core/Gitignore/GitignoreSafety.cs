namespace GasM.Core.Gitignore;

/// <summary>
/// .gitignore 规则安全护栏（需求：不整体忽略受保护目录、不使用源码扩展名的全局忽略规则）。
/// 规则库本身已精选安全规则；本类在合并时二次把关，拒绝任何"危险"规则进入最终 .gitignore。
/// 仅做保守判定：宁可漏报（交给预览+用户确认），也不误伤合法的定向规则。
/// </summary>
public static class GitignoreSafety
{
    /// <summary>
    /// 受保护目录：这些目录通常包含源码/测试/工具/文档，禁止用规则整体忽略其内容。
    /// （对应需求中 tests/、tools/、packages/ 等；不含 lib/src 等存在合法定向忽略场景的名称。）
    /// </summary>
    private static readonly string[] ProtectedDirectories =
    {
        "tests", "test", "tools", "packages", "docs", "doc",
        "examples", "example", "samples", "sample", "benchmarks", "benchmark",
    };

    /// <summary>
    /// 源码扩展名：禁止以 "*.ext" 形式全局忽略（会隐藏源代码）。
    /// 仅含代码文件扩展名；数据/配置（json/yaml/txt 等）不在此列，避免过度限制。
    /// </summary>
    private static readonly string[] SourceExtensions =
    {
        "cs", "vb", "fs", "fsx", "fsi", "py", "pyi", "js", "mjs", "cjs", "jsx",
        "ts", "tsx", "java", "kt", "kts", "scala", "groovy", "rs", "go",
        "c", "h", "cpp", "cc", "cxx", "hpp", "hh", "hxx", "m", "mm", "swift",
        "rb", "php", "sql", "sh", "bash", "zsh", "ps1", "psm1", "proto",
    };

    /// <summary>
    /// 判定一条规则是否"危险"（应被优化器拒绝）。
    /// 危险情形：
    /// 1) 整体忽略受保护目录：规则恰为 "tests"、"tests/*"、"tests/**" 或 "**/tests" 等 blanket 形式；
    ///    定向规则（如 "tests/foo.o"）不视为危险。
    /// 2) 源码扩展名全局忽略：规则恰为 "*.cs"、"*.py" 等纯单扩展名 glob（"*.<源码扩展名>"）。
    /// 注释、空行、否定规则本身不构成危险（否定是重新包含）。
    /// </summary>
    public static bool IsDangerous(string? rule)
    {
        if (string.IsNullOrWhiteSpace(rule))
            return false;

        string r = rule.Trim();
        if (r.Length == 0 || r[0] == '#')
            return false;

        // 否定规则（!）是"重新包含"，不构成整体忽略；但仍检查其底层模式以防被滥用。
        bool negate = false;
        if (r[0] == '!')
        {
            negate = true;
            r = r[1..].Trim();
            if (r.Length == 0)
                return false;
        }

        bool dirOnly = r.EndsWith('/');
        if (dirOnly)
            r = r.TrimEnd('/');
        if (r.StartsWith('/'))
            r = r[1..];
        if (r.Length == 0)
            return false;

        // 否定规则用于重新包含具体文件，不在此拦截（其底层多为定向路径）。
        if (negate)
            return false;

        // 1) 受保护目录的 blanket 忽略
        foreach (var d in ProtectedDirectories)
        {
            if (string.Equals(r, d, StringComparison.OrdinalIgnoreCase))
                return true; // "tests" / "tests/"
            if (string.Equals(r, d + "/*", StringComparison.OrdinalIgnoreCase))
                return true; // "tests/*"
            if (string.Equals(r, d + "/**", StringComparison.OrdinalIgnoreCase))
                return true; // "tests/**"
            if (string.Equals(r, "**/" + d, StringComparison.OrdinalIgnoreCase))
                return true; // "**/tests"
        }

        // 2) 源码扩展名全局忽略 "*.ext"（纯单扩展名、无通配/字符组/路径分隔）
        if (r.StartsWith("*."))
        {
            string ext = r[2..];
            if (ext.Length > 0
                && !ext.Contains('*') && !ext.Contains('?')
                && !ext.Contains('[') && !ext.Contains('/') && !ext.Contains('\\'))
            {
                foreach (var s in SourceExtensions)
                {
                    if (string.Equals(ext, s, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
        }

        return false;
    }
}