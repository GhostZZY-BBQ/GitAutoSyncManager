using System.Text.RegularExpressions;

namespace GasM.Core.Gitignore;

/// <summary>
/// 依据仓库根目录的标志文件/目录识别项目类型（语言与 IDE），完全离线、不联网。
/// 仅扫描仓库根一层（文件与直接子目录），覆盖绝大多数真实项目的标志文件位置；
/// 操作系统类模板不在此检测（由规则库始终纳入，因其为安全通用的垃圾文件规则）。
/// </summary>
public static class ProjectTypeDetector
{
    /// <summary>
    /// 返回命中的语言/IDE 模板标识集合。仓库不可读时返回空集合。
    /// </summary>
    public static IReadOnlySet<string> Detect(string repoPath, GitignoreRuleLibrary? library = null)
    {
        library ??= GitignoreRuleLibrary.Default;
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return ids;

        string[] rootFiles;
        string[] rootDirs;
        try
        {
            rootFiles = Directory.GetFiles(repoPath);
            rootDirs = Directory.GetDirectories(repoPath);
        }
        catch
        {
            return ids; // 访问被拒绝/仓库已删除等：视为无法识别
        }

        var fileNames = rootFiles.Select(Path.GetFileName).Where(n => n != null).Select(n => n!).ToList();
        var dirNames = rootDirs.Select(Path.GetFileName).Where(n => n != null).Select(n => n!).ToList();

        foreach (var tpl in library.All)
        {
            if (tpl.Category == GitignoreTemplateCategory.Os)
                continue; // OS 模板始终纳入，不参与检测
            if (tpl.Markers.Count == 0)
                continue;
            if (tpl.Markers.Any(m => MarkerMatches(m, fileNames, dirNames)))
                ids.Add(tpl.Id);
        }
        return ids;
    }

    /// <summary>
    /// 标志匹配：
    /// <list type="bullet">
    /// <item>以 '/' 结尾 → 目录标志，检查根直接子目录名（如 ".vs/"、".idea/"）。</item>
    /// <item>含 '*' → 通配模式，对根文件名做大小写不敏感的 glob 匹配（如 "*.csproj"）。</item>
    /// <item>其余 → 精确文件名，大小写不敏感比较（如 "package.json"、"go.mod"）。</item>
    /// </list>
    /// </summary>
    private static bool MarkerMatches(string marker, IReadOnlyList<string> fileNames, IReadOnlyList<string> dirNames)
    {
        if (marker.EndsWith('/'))
        {
            string dir = marker.TrimEnd('/');
            return dirNames.Any(d => string.Equals(d, dir, StringComparison.OrdinalIgnoreCase));
        }

        if (marker.Contains('*') || marker.Contains('?'))
        {
            string rx = "^" + Regex.Escape(marker).Replace("\\*", ".*").Replace("\\?", ".") + "$";
            return fileNames.Any(f => Regex.IsMatch(f, rx, RegexOptions.IgnoreCase));
        }

        return fileNames.Any(f => string.Equals(f, marker, StringComparison.OrdinalIgnoreCase));
    }
}