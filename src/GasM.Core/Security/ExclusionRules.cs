using System.Text;
using System.Text.RegularExpressions;

namespace GasM.Core.Security;

/// <summary>
/// .gitignore 语义子集 + 自定义规则的排除判定器。
/// 支持：注释(#)、空行、否定(!)、目录模式(尾斜杠)、根锚定(前导斜杠或中间斜杠)、
/// 通配符 * (不跨/)、? (单字符)、** (零或多级目录)、字符组 [...]、转义 \。
/// 判定顺序：按加载顺序逐条匹配，最后一条命中的规则决定结果（与 git 一致）。
/// </summary>
public sealed class ExclusionRules
{
    private readonly List<CompiledPattern> _patterns = new();

    /// <summary>已加载规则的原始文本（诊断用）。</summary>
    public IReadOnlyList<string> Patterns => _patterns.ConvertAll(p => p.Raw);

    public static ExclusionRules Empty => new();

    /// <summary>从仓库根目录的 .gitignore 加载规则；文件不存在时返回空规则集。</summary>
    public static ExclusionRules FromGitignore(string repoPath)
    {
        var rules = new ExclusionRules();
        string gitignorePath = Path.Combine(repoPath, ".gitignore");
        if (!File.Exists(gitignorePath))
            return rules;
        foreach (var line in File.ReadAllLines(gitignorePath))
            rules.AddPattern(line);
        return rules;
    }

    /// <summary>追加一条规则（gitignore 语法）。空行与注释行被忽略。</summary>
    public void AddPattern(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return;

        string line = pattern.Trim();
        if (line.Length == 0 || line[0] == '#')
            return;

        bool negate = false;
        if (line[0] == '!')
        {
            negate = true;
            line = line[1..];
        }
        if (line.Length == 0)
            return;

        bool dirOnly = line.EndsWith('/');
        if (dirOnly)
            line = line.TrimEnd('/');

        // 锚定：前导斜杠或含中间斜杠 → 相对仓库根；否则任意层级匹配
        bool rooted = line.StartsWith('/') || line.Contains('/');
        if (rooted && line.StartsWith('/'))
            line = line[1..];
        if (line.Length == 0)
            return;

        string body = Translate(line);
        string prefix = rooted ? "" : "(?:[^/]*/)*";
        // DirRegex 匹配目录本身（供 IsIgnoredLikeGit 的父目录剪枝使用）；
        // FileRegex 保持 IsExcluded 的历史行为：dirOnly 规则匹配"该目录下的路径"，非 dirOnly 规则匹配路径本身。
        Regex dirRegex = new Regex("^" + prefix + body + "$", RegexOptions.Compiled);
        Regex fileRegex = dirOnly
            ? new Regex("^" + prefix + body + "/", RegexOptions.Compiled)
            : dirRegex;

        _patterns.Add(new CompiledPattern(line, negate, dirOnly, fileRegex, dirRegex));
    }

    /// <summary>判定相对路径（'/' 分隔）是否被排除。最后命中的规则生效。</summary>
    public bool IsExcluded(string relativePath)
    {
        if (string.IsNullOrEmpty(relativePath))
            return false;

        string path = relativePath.Replace('\\', '/');
        bool excluded = false;
        foreach (var p in _patterns)
        {
            if (p.FileRegex.IsMatch(path))
                excluded = !p.Negate;
        }
        return excluded;
    }

    /// <summary>
    /// 按 Git 完整语义判定相对路径（'/' 分隔）是否被忽略（含父目录剪枝）。
    /// 与 <see cref="IsExcluded"/> 的区别：Git 不会进入已被排除的父目录，且否定规则无法
    /// 重新包含被排除目录内的子文件（如 cache/ + !cache/keep.tmp 时 keep.tmp 实际被忽略）。
    /// 判定步骤：
    /// 1) 逐级检查路径的祖先目录（不含文件自身），最后命中生效，否定规则可重新包含目录本身
    ///    （如 cache/ + !cache/ 重新包含 cache 目录）；任一祖先目录被排除 → Git 不进入 → 必被忽略；
    /// 2) 文件级仅由非目录专用（无尾斜杠）规则参与判定（最后命中生效），
    ///    因为目录专用规则只匹配目录、不直接作用于文件。
    /// </summary>
    public bool IsIgnoredLikeGit(string relativePath)
    {
        if (string.IsNullOrEmpty(relativePath))
            return false;

        string path = relativePath.Replace('\\', '/');

        // 1) 父目录剪枝：自浅至深检查祖先目录，任一被排除 → Git 不进入该目录 → 必被忽略。
        string[] parts = path.Split('/');
        for (int i = 1; i < parts.Length; i++)
        {
            string dir = string.Join('/', parts, 0, i);
            bool dirExcluded = false;
            foreach (var p in _patterns)
                if (p.DirRegex.IsMatch(dir))
                    dirExcluded = !p.Negate;
            if (dirExcluded)
                return true;
        }

        // 2) 文件级判定：目录专用（尾斜杠）规则只匹配目录，不参与；最后命中生效。
        bool excluded = false;
        foreach (var p in _patterns)
        {
            if (!p.DirOnly && p.FileRegex.IsMatch(path))
                excluded = !p.Negate;
        }
        return excluded;
    }

    /// <summary>把 gitignore 通配符翻译为 .NET 正则主体。</summary>
    private static string Translate(string pattern)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];
            switch (c)
            {
                case '*':
                {
                    int start = i;
                    while (i < pattern.Length && pattern[i] == '*')
                        i++;
                    int starCount = i - start;
                    i--; // 抵消循环自增
                    if (starCount >= 2)
                    {
                        if (i + 1 < pattern.Length && pattern[i + 1] == '/')
                        {
                            i++; // 消耗 ** 后的斜杠：匹配零或多级目录
                            sb.Append("(?:[^/]*/)*");
                        }
                        else
                        {
                            // ** 位于模式末尾：匹配剩余路径（含任意子目录）
                            sb.Append(".*");
                        }
                    }
                    else
                    {
                        // 单个 *：不跨目录分隔符
                        sb.Append("[^/]*");
                    }
                    break;
                }
                case '?':
                    sb.Append("[^/]");
                    break;
                case '[':
                {
                    int close = pattern.IndexOf(']', i + 1);
                    if (close < 0)
                    {
                        sb.Append("\\[");
                    }
                    else
                    {
                        sb.Append(pattern, i, close - i + 1); // 字符组原样保留
                        i = close;
                    }
                    break;
                }
                case '\\':
                    if (i + 1 < pattern.Length)
                    {
                        sb.Append(Regex.Escape(pattern[i + 1].ToString()));
                        i++;
                    }
                    else
                    {
                        sb.Append("\\\\");
                    }
                    break;
                default:
                    sb.Append(Regex.Escape(c.ToString()));
                    break;
            }
        }
        return sb.ToString();
    }

    private sealed record CompiledPattern(string Raw, bool Negate, bool DirOnly, Regex FileRegex, Regex DirRegex);
}
