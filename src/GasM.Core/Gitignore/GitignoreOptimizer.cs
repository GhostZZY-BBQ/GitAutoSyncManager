using System.Text;
using GasM.Core.Git;
using GasM.Core.Security;

namespace GasM.Core.Gitignore;

/// <summary>
/// .gitignore 智能优化器：
/// 1) <see cref="Plan"/> 纯计算——扫描项目类型、合并缺失规则、去重、保留用户原有规则与注释、安全把关，不触碰 git 与磁盘；
/// 2) <see cref="AnalyzeTrackedAsync"/> 分析哪些"已跟踪"文件会命中新规则（仅提示，绝不自动取消跟踪）；
/// 3) <see cref="ApplyAsync"/> 应用——先备份原文件再写入，并用 git check-ignore 验证规则生效。
/// 全程不会执行任何取消跟踪/删除/提交/推送操作。
/// </summary>
public static class GitignoreOptimizer
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    // ============================ Plan（纯计算） ============================

    /// <summary>
    /// 生成优化计划（不写盘、不碰 git）。用户原有内容与注释逐字保留在顶部；
    /// 每个适用模板中"原文件没有且不危险"的规则按分节追加在末尾。
    /// </summary>
    public static GitignoreOptimizationPlan Plan(string repoPath, GitignoreRuleLibrary? library = null)
    {
        library ??= GitignoreRuleLibrary.Default;
        string gitignorePath = Path.Combine(repoPath, ".gitignore");
        bool hadOriginal = File.Exists(gitignorePath);
        string original = hadOriginal ? File.ReadAllText(gitignorePath) : string.Empty;

        // 已存在规则键（去重用）：非注释、非空、去首尾空白
        var existingKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in SplitLines(original))
        {
            string t = line.Trim();
            if (t.Length == 0 || t[0] == '#') continue;
            existingKeys.Add(t);
        }

        var selected = library.SelectFor(repoPath);
        var additions = new List<GitignoreRuleChange>();
        var rejected = new List<string>();
        var addedKeys = new HashSet<string>(StringComparer.Ordinal);
        int alreadyPresent = 0;

        foreach (var tpl in selected)
        {
            string currentSection = string.Empty;
            foreach (var rawLine in SplitLines(tpl.Content))
            {
                string t = rawLine.Trim();
                if (t.Length == 0) continue;
                if (t[0] == '#')
                {
                    currentSection = t.TrimStart('#', ' ', '\t').Trim();
                    continue;
                }

                string section = currentSection.Length > 0 ? currentSection : tpl.DisplayName;

                if (GitignoreSafety.IsDangerous(t))
                {
                    rejected.Add($"{tpl.Id}: {t}");
                    continue;
                }
                if (existingKeys.Contains(t))
                {
                    alreadyPresent++;
                    continue;
                }
                if (!addedKeys.Add(t))
                    continue; // 前面模板已加入（库内去重）

                additions.Add(new GitignoreRuleChange(section, t));
            }
        }

        string optimized = BuildOptimized(original, additions);
        return new GitignoreOptimizationPlan
        {
            RepoPath = repoPath,
            HadOriginal = hadOriginal,
            OriginalContent = original,
            OptimizedContent = optimized,
            SelectedTemplates = selected,
            RejectedDangerousRules = rejected,
            Additions = additions,
            AlreadyPresentCount = alreadyPresent,
        };
    }

    private static string BuildOptimized(string original, IReadOnlyList<GitignoreRuleChange> additions)
    {
        var sb = new StringBuilder();
        sb.Append(original);
        if (original.Length > 0 && !original.EndsWith("\n"))
            sb.Append('\n');

        if (additions.Count == 0)
            return sb.ToString();

        sb.Append('\n');
        sb.Append("# ============================================================\n");
        sb.Append("# 以下规则由 GasM .gitignore 优化器自动合并添加。\n");
        sb.Append("# 你原有的全部规则与注释已逐字保留在上方，未被修改。\n");
        sb.Append("# ============================================================\n");

        foreach (var group in additions.GroupBy(a => a.Section))
        {
            sb.Append('\n').Append("# --- ").Append(group.Key).Append(" ---\n");
            foreach (var a in group)
                sb.Append(a.Rule).Append('\n');
        }
        return sb.ToString();
    }

    // ============================ 已跟踪文件影响 ============================

    /// <summary>
    /// 列出"已被 git 跟踪、但会命中新规则"的文件（仅提示）。
    /// 用应用内 <see cref="ExclusionRules"/>（与 git 末条命中生效语义一致）+ git ls-files 计算，
    /// 不写盘、不取消跟踪。
    /// </summary>
    public static async Task<IReadOnlyList<GitignoreTrackedImpact>> AnalyzeTrackedAsync(
        string repoPath, GitignoreOptimizationPlan plan, GitRepo? git = null, CancellationToken ct = default)
    {
        git ??= new GitRepo(repoPath);
        var tracked = await git.ListTrackedFilesAsync(ct);
        if (tracked.Count == 0)
            return Array.Empty<GitignoreTrackedImpact>();

        // 组合规则集：原有 + 新增（判定"是否会被忽略"，末条命中生效）
        var combined = new ExclusionRules();
        foreach (var line in SplitLines(plan.OriginalContent))
            combined.AddPattern(line);
        foreach (var a in plan.Additions)
            combined.AddPattern(a.Rule);

        // 单规则匹配器（定位"命中了哪条新规则"）：仅正向规则
        var singleMatchers = plan.Additions
            .Where(a => !a.Rule.StartsWith('!'))
            .Select(a =>
            {
                var er = new ExclusionRules();
                er.AddPattern(a.Rule);
                return (Rule: a.Rule, Er: er);
            })
            .ToList();

        var impacts = new List<GitignoreTrackedImpact>();
        foreach (var file in tracked)
        {
            if (!combined.IsExcluded(file))
                continue;
            string matched = "(组合规则)";
            foreach (var (rule, er) in singleMatchers)
            {
                if (er.IsExcluded(file)) { matched = rule; break; }
            }
            impacts.Add(new GitignoreTrackedImpact(file, matched));
        }
        return impacts;
    }

    // ============================ 应用 + 验证 ============================

    /// <summary>
    /// 应用优化计划：先备份原 .gitignore（若存在），再写入合并结果，最后用 git check-ignore 验证规则生效。
    /// <paramref name="backupDirectory"/> 为 null 时使用 %LOCALAPPDATA%\GasM\gitignore-backups。
    /// 绝不取消跟踪、删除、提交或推送。
    /// </summary>
    public static async Task<GitignoreApplyResult> ApplyAsync(
        string repoPath, GitignoreOptimizationPlan plan,
        GitRepo? git = null, string? backupDirectory = null, CancellationToken ct = default)
    {
        git ??= new GitRepo(repoPath);
        string gitignorePath = Path.Combine(repoPath, ".gitignore");

        if (!plan.NeedsWrite)
        {
            var impacts = await AnalyzeTrackedAsync(repoPath, plan, git, ct);
            return new GitignoreApplyResult
            {
                Written = false,
                BackupPath = null,
                Verification = new Dictionary<string, bool>(),
                TrackedImpacts = impacts,
                Summary = "没有可新增的规则：.gitignore 已覆盖全部建议规则。",
            };
        }

        // 1) 备份原文件（若存在）——写入之前
        string? backupPath = null;
        if (plan.HadOriginal && File.Exists(gitignorePath))
        {
            backupDirectory ??= DefaultBackupDirectory();
            Directory.CreateDirectory(backupDirectory);
            backupPath = UniqueBackupPath(backupDirectory, repoPath);
            File.Copy(gitignorePath, backupPath, overwrite: false);
        }

        // 2) 写入合并结果（UTF-8 无 BOM）
        await File.WriteAllTextAsync(gitignorePath, plan.OptimizedContent, Utf8NoBom, ct);

        // 3) git check-ignore 验证：对每条新增规则生成样本路径，确认其生效
        var verification = new Dictionary<string, bool>();
        foreach (var a in plan.Additions)
        {
            string? sample = SamplePathForRule(a.Rule);
            if (sample == null) continue;
            var res = await git.CheckIgnoreAsync(new[] { sample }, noIndex: false, ct);
            verification[sample] = res.Ok && res.Ignored.Contains(sample);
        }

        // 4) 已跟踪文件影响（仅提示）
        var trackedImpacts = await AnalyzeTrackedAsync(repoPath, plan, git, ct);

        string summary = BuildSummary(plan, backupPath, verification, trackedImpacts);
        return new GitignoreApplyResult
        {
            Written = true,
            BackupPath = backupPath,
            Verification = verification,
            TrackedImpacts = trackedImpacts,
            Summary = summary,
        };
    }

    private static string DefaultBackupDirectory()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(local, "GasM", "gitignore-backups");
    }

    private static string UniqueBackupPath(string dir, string repoPath)
    {
        string repoName = SanitizeFileName(
            Path.GetFileName(repoPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
        if (string.IsNullOrEmpty(repoName)) repoName = "repo";
        string ts = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string baseName = $"{repoName}.gitignore.{ts}";
        string path = Path.Combine(dir, baseName + ".bak");
        int n = 1;
        while (File.Exists(path))
        {
            path = Path.Combine(dir, $"{baseName}-{n}.bak");
            n++;
        }
        return path;
    }

    private static string SanitizeFileName(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return name;
    }

    /// <summary>
    /// 为一条规则生成用于 check-ignore 验证的样本路径；无法可靠生成时返回 null（跳过验证）。
    /// 否定规则（重新包含）不验证。
    /// </summary>
    private static string? SamplePathForRule(string rule)
    {
        if (string.IsNullOrWhiteSpace(rule) || rule[0] == '!') return null;
        string r = rule.Trim();
        if (r.Length == 0) return null;

        if (r.EndsWith('/'))
            return r.TrimEnd('/') + "/__gasM_probe__.txt"; // 目录规则

        if (r.StartsWith("*."))
            return "__gasM_probe__" + r[1..];              // 纯扩展名 *.ext

        if (r.Contains('*') || r.Contains('?') || r.Contains('['))
            return null;                                   // 复杂 glob：跳过（验证为信息性）

        return r;                                          // 普通名/路径：直接作样本
    }

    private static string BuildSummary(
        GitignoreOptimizationPlan plan, string? backupPath,
        IReadOnlyDictionary<string, bool> verification,
        IReadOnlyList<GitignoreTrackedImpact> trackedImpacts)
    {
        var sb = new StringBuilder();
        sb.Append($"新增 {plan.Additions.Count} 条规则");
        if (plan.AlreadyPresentCount > 0)
            sb.Append($"，跳过重复 {plan.AlreadyPresentCount} 条");
        if (verification.Count > 0)
        {
            int ok = verification.Values.Count(v => v);
            sb.Append($"；git check-ignore 验证 {ok}/{verification.Count} 个规则样本生效");
        }
        if (backupPath != null)
            sb.Append($"；原文件已备份到 {backupPath}");
        if (trackedImpacts.Count > 0)
            sb.Append($"；注意：{trackedImpacts.Count} 个已跟踪文件命中新规则（未自动取消跟踪，请自行决定）");
        return sb.ToString();
    }

    // ============================ 文本工具 ============================

    /// <summary>按 \r\n、\n、\r 切分行（保留各行内容，不含换行符）。</summary>
    private static IEnumerable<string> SplitLines(string text)
    {
        if (string.IsNullOrEmpty(text)) yield break;
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r' || text[i] == '\n')
            {
                yield return text.Substring(start, i - start);
                if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                start = i + 1;
            }
        }
        if (start < text.Length)
            yield return text.Substring(start);
    }
}