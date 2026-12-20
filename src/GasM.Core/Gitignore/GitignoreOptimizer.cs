using System.Text;
using GasM.Core.Git;
using GasM.Core.Localization;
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
        sb.Append(L10n.T("Msg_Gitignore_FileHeader1")).Append('\n');
        sb.Append(L10n.T("Msg_Gitignore_FileHeader2")).Append('\n');
        sb.Append("# ============================================================\n");

        foreach (var group in additions.GroupBy(a => a.Section))
        {
            sb.Append('\n').Append("# --- ").Append(L10n.Runtime(group.Key)).Append(" ---\n");
            foreach (var a in group)
                sb.Append(a.Rule).Append('\n');
        }
        return sb.ToString();
    }

    // ============================ 已跟踪文件影响 ============================

    /// <summary>
    /// 列出"已被 git 跟踪、且因本次新增规则而从'不忽略'变为'忽略'"的文件（仅提示）。
    /// 用应用内 <see cref="ExclusionRules.IsIgnoredLikeGit"/>（与 git 完整语义一致：末条命中生效、! 否定、
    /// 父目录剪枝——被排除的父目录不会被进入，其否定规则无法重新包含内部子文件）
    /// + git ls-files 计算，不写盘、不取消跟踪。
    /// 关键：只报告"本次新增规则导致新被忽略"的文件——原有规则下本就已被忽略的文件不会被误报。
    /// </summary>
    public static async Task<IReadOnlyList<GitignoreTrackedImpact>> AnalyzeTrackedAsync(
        string repoPath, GitignoreOptimizationPlan plan, GitRepo? git = null, CancellationToken ct = default)
    {
        git ??= new GitRepo(repoPath);
        var tracked = await git.ListTrackedFilesAsync(ct);
        if (tracked.Count == 0)
            return Array.Empty<GitignoreTrackedImpact>();

        // 原有规则集：判定"本次优化之前是否已被忽略"（含原有规则与 ! 否定、末条命中生效、父目录剪枝）
        var oldRules = new ExclusionRules();
        foreach (var line in SplitLines(plan.OriginalContent))
            oldRules.AddPattern(line);

        // 组合规则集：原有 + 新增（判定"应用之后是否被忽略"）
        var combined = new ExclusionRules();
        foreach (var line in SplitLines(plan.OriginalContent))
            combined.AddPattern(line);
        foreach (var a in plan.Additions)
            combined.AddPattern(a.Rule);

        // 单规则匹配器（定位"命中了哪条新规则"）：仅正向规则。
        // 用 IsIgnoredLikeGit 判定：父目录规则（如 cache）也能归因到其导致被忽略的子文件，
        // 与上方 ignoredBefore/ignoredAfter 的判定语义保持一致。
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
            bool ignoredBefore = oldRules.IsIgnoredLikeGit(file);
            bool ignoredAfter = combined.IsIgnoredLikeGit(file);
            // 只报告"从'不忽略'变为'忽略'"的文件：
            //  - 原本就已被忽略（ignoredBefore=true，含 ! 否定使其重新包含后又被忽略、
            //    以及父目录已被排除导致否定规则无法重新包含等情形）→ 不误报；
            //  - 应用后仍不被忽略（ignoredAfter=false）→ 无影响。
            if (!ignoredAfter || ignoredBefore)
                continue;
            string matched = L10n.T("Msg_Gitignore_CombinedRule");
            foreach (var (rule, er) in singleMatchers)
            {
                if (er.IsIgnoredLikeGit(file)) { matched = rule; break; }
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
                Verification = Array.Empty<GitignoreRuleVerification>(),
                TrackedImpacts = impacts,
                Summary = L10n.T("Msg_Gitignore_NothingToAdd"),
            };
        }

        // 0) 防覆盖外部修改：写盘前重读当前文件，与预览快照（原内容 + 存在性）比对。
        //    若 .gitignore 在生成预览之后被外部修改/删除/新建，立即中止写入，绝不覆盖用户新内容。
        bool currentExists = File.Exists(gitignorePath);
        string currentContent = currentExists ? File.ReadAllText(gitignorePath) : string.Empty;
        if (currentExists != plan.HadOriginal || currentContent != plan.OriginalContent)
        {
            return new GitignoreApplyResult
            {
                Written = false,
                AbortedByExternalChange = true,
                BackupPath = null,
                Verification = Array.Empty<GitignoreRuleVerification>(),
                TrackedImpacts = Array.Empty<GitignoreTrackedImpact>(),
                Summary = L10n.T("Msg_Gitignore_ExternalModified"),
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

        // 3) git check-ignore 验证：对每条新增规则生成样本路径，确认其生效。三态：
        //    Verified（样本被忽略）/ Failed（样本未被忽略或命令失败）/ Unverified（无法生成样本）。
        var verification = new List<GitignoreRuleVerification>();
        foreach (var a in plan.Additions)
        {
            string? sample = SamplePathForRule(a.Rule);
            if (sample == null)
            {
                verification.Add(new GitignoreRuleVerification(a.Rule, null,
                    GitignoreRuleVerificationStatus.Unverified,
                    L10n.T("Msg_Gitignore_UnverifiedReason")));
                continue;
            }
            var res = await git.CheckIgnoreAsync(new[] { sample }, noIndex: false, ct);
            if (res.Ok && res.Ignored.Contains(sample))
            {
                verification.Add(new GitignoreRuleVerification(a.Rule, sample,
                    GitignoreRuleVerificationStatus.Verified, string.Empty));
            }
            else
            {
                string detail = !res.Ok
                    ? L10n.F("Msg_Gitignore_CheckIgnoreFailed", res.Error)
                    : L10n.T("Msg_Gitignore_SampleNotIgnored");
                verification.Add(new GitignoreRuleVerification(a.Rule, sample,
                    GitignoreRuleVerificationStatus.Failed, detail));
            }
        }

        // 4) 任一规则验证失败：不得报告成功。尽可能回滚——
        //    有原文件则从备份恢复；原文件不存在则清理本次新建的文件；备份始终保留。
        //    RolledBack 如实反映结果：仅当恢复/清理实际成功才为 true；失败时摘要如实说明并提示手动处理。
        if (verification.Any(v => v.Status == GitignoreRuleVerificationStatus.Failed))
        {
            var (rolledBack, rollbackError) = RollbackWrittenGitignore(gitignorePath, backupPath);

            string failedRules = string.Join(L10n.T("Msg_ListSeparatorComma"),
                verification.Where(v => v.Status == GitignoreRuleVerificationStatus.Failed).Select(v => v.Rule));
            string summary = rolledBack
                ? L10n.F("Msg_Gitignore_VerifyFailedRolledBack", failedRules) +
                  (backupPath != null
                      ? L10n.F("Msg_Gitignore_RestoredBackup", backupPath)
                      : L10n.T("Msg_Gitignore_CleanedNew")) +
                  L10n.T("Msg_Gitignore_CheckAndRetry")
                : L10n.F("Msg_Gitignore_VerifyFailedRollbackFailed", failedRules, rollbackError ?? L10n.T("Msg_Upload_UnknownError")) +
                  L10n.T("Msg_Gitignore_CurrentWritten") +
                  (backupPath != null ? L10n.F("Msg_Gitignore_BackupKept", backupPath) : string.Empty) +
                  L10n.T("Msg_Gitignore_ManualFix");
            return new GitignoreApplyResult
            {
                Written = false,
                RolledBack = rolledBack,   // 仅当恢复/清理实际成功才为 true
                BackupPath = backupPath,
                Verification = verification,
                TrackedImpacts = Array.Empty<GitignoreTrackedImpact>(),
                Summary = summary,
            };
        }

        // 5) 已跟踪文件影响（仅提示）
        var trackedImpacts = await AnalyzeTrackedAsync(repoPath, plan, git, ct);

        string okSummary = BuildSummary(plan, backupPath, verification, trackedImpacts);
        return new GitignoreApplyResult
        {
            Written = true,
            BackupPath = backupPath,
            Verification = verification,
            TrackedImpacts = trackedImpacts,
            Summary = okSummary,
        };
    }

    private static string DefaultBackupDirectory()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(local, "GasM", "gitignore-backups");
    }

    /// <summary>
    /// 回滚一次已落盘的写入：有备份则从备份恢复原文件；无备份（原文件本来不存在）则清理本次新建的文件。
    /// internal 仅为可测试性。返回恢复/清理是否实际成功与失败原因——
    /// 调用方只有在成功时才可报告 RolledBack=true，失败必须如实反映。
    /// </summary>
    internal static (bool Ok, string? Error) RollbackWrittenGitignore(string gitignorePath, string? backupPath)
    {
        try
        {
            if (backupPath != null)
                File.Copy(backupPath, gitignorePath, overwrite: true); // 恢复原文件
            else
                File.Delete(gitignorePath);                            // 原文件不存在 → 清理本次新建
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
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
    /// 为一条规则生成用于 check-ignore 验证的样本路径；无法可靠生成时返回 null（标记为"未验证"）。
    /// 否定规则（重新包含）不验证。
    /// </summary>
    private static string? SamplePathForRule(string rule)
    {
        if (string.IsNullOrWhiteSpace(rule) || rule[0] == '!') return null;
        string r = rule.Trim();
        if (r.Length == 0) return null;

        // 复杂 glob（含 ?、[ 或开头之外的 *）：无法可靠生成匹配样本，标记为"未验证"（而非误报"验证失败"）。
        // 必须先于纯扩展名分支判定：如 *.py[cod] —— 若纯扩展名分支在前，会生成样本
        // "__gasM_probe__.py[cod]"，其中 "[cod]" 被当作字面字符，而规则中 [cod] 是字符类
        // （匹配 .pyc/.pyo/.pyd），样本永不被规则忽略，会误判"验证失败"并触发整体回滚。
        if (r.Contains('?') || r.Contains('[') || r.IndexOf('*', 1) >= 0)
            return null;

        // 纯扩展名规则 *.ext：唯一通配符是开头的 *，样本可可靠生成。
        if (r.StartsWith("*."))
            return "__gasM_probe__" + r[1..];

        // 以 * 开头但非 *.ext 的规则（如 *$py.class）：同样无法可靠生成样本。
        if (r.Contains('*'))
            return null;

        if (r.EndsWith('/'))
            return r.TrimEnd('/') + "/__gasM_probe__.txt"; // 目录规则

        return r;                                          // 普通名/路径：直接作样本
    }

    private static string BuildSummary(
        GitignoreOptimizationPlan plan, string? backupPath,
        IReadOnlyList<GitignoreRuleVerification> verification,
        IReadOnlyList<GitignoreTrackedImpact> trackedImpacts)
    {
        var sb = new StringBuilder();
        sb.Append(L10n.F("Msg_Gitignore_AddedRules", plan.Additions.Count));
        if (plan.AlreadyPresentCount > 0)
            sb.Append(L10n.F("Msg_Gitignore_SkippedDuplicates", plan.AlreadyPresentCount));
        if (verification.Count > 0)
        {
            int ok = verification.Count(v => v.Status == GitignoreRuleVerificationStatus.Verified);
            int unverified = verification.Count(v => v.Status == GitignoreRuleVerificationStatus.Unverified);
            sb.Append(L10n.F("Msg_Gitignore_VerifiedCount", ok));
            if (unverified > 0)
                sb.Append(L10n.F("Msg_Gitignore_UnverifiedCount", unverified));
        }
        if (backupPath != null)
            sb.Append(L10n.F("Msg_Gitignore_BackupAt", backupPath));
        if (trackedImpacts.Count > 0)
            sb.Append(L10n.F("Msg_Gitignore_TrackedHitSummary", trackedImpacts.Count));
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
