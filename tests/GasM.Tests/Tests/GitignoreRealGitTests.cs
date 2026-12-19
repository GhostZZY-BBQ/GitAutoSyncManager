using GasM.Core.Git;
using GasM.Core.Gitignore;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// 真实 Git 验证测试：全部使用真实 git.exe 与真实临时仓库，无 Mock。
/// 验证 .gitignore 优化的端到端行为——应用前备份、写入后 git check-ignore 验证生效、
/// 已跟踪文件仅提示绝不自动取消跟踪、无新增时不写盘、不产生任何提交。
/// 测试资料根目录优先使用 F:\test\GitAutoSyncManager（任务指定）；
/// 若运行环境（如进程沙箱）禁止写入该路径，则回退到 %TEMP% 并打印提示。
/// </summary>
public sealed class GitignoreRealGitTests : IDisposable
{
    private readonly GitCli _cli;
    private readonly string _instanceRoot;

    /// <summary>测试资料根目录：优先 F:\test\GitAutoSyncManager，不可写时回退 %TEMP%。</summary>
    private static readonly string FixtureRoot = ResolveFixtureRoot();

    private static readonly GitIdentity TestIdentity = new("Tester", "tester@example.com");

    private static readonly IReadOnlyDictionary<string, string> IdentityEnv =
        new Dictionary<string, string>
        {
            ["GIT_AUTHOR_NAME"] = "Tester",
            ["GIT_AUTHOR_EMAIL"] = "tester@example.com",
            ["GIT_COMMITTER_NAME"] = "Tester",
            ["GIT_COMMITTER_EMAIL"] = "tester@example.com",
        };

    private static string ResolveFixtureRoot()
    {
        const string preferred = @"F:\test\GitAutoSyncManager";
        try
        {
            Directory.CreateDirectory(preferred);
            string probe = Path.Combine(preferred, ".gasm-fixture-probe-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "x");
            File.Delete(probe);
            return preferred;
        }
        catch (Exception ex)
        {
            string fallback = Path.Combine(
                Path.GetTempPath(), "GasM.GitignoreRealGitTests." + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(fallback);
            Console.WriteLine(
                "[GitignoreRealGitTests] 提示：F:\\test\\GitAutoSyncManager 在当前环境不可写（" +
                ex.GetType().Name + "），测试资料回退到 " + fallback);
            return fallback;
        }
    }

    public GitignoreRealGitTests()
    {
        _cli = new GitCli();
        _instanceRoot = Path.Combine(FixtureRoot, "case-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_instanceRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_instanceRoot, true); } catch { }
    }

    private Task<GitResult> Git(string dir, IReadOnlyDictionary<string, string>? env, params string[] args)
        => _cli.RunAsync(dir, args, env);

    /// <summary>创建含一次初始提交（指定文件）的真实仓库。</summary>
    private async Task<string> InitRepoWithCommit(string name, params (string Name, string Content)[] files)
    {
        string repo = Path.Combine(_instanceRoot, name);
        Directory.CreateDirectory(repo);
        Assert.True((await Git(repo, null, "init", "-q", "-b", "main")).Success, "git init 失败");
        foreach (var (n, c) in files)
            await File.WriteAllTextAsync(Path.Combine(repo, n), c);
        Assert.True((await Git(repo, IdentityEnv, "add", "-A")).Success, "git add 失败");
        Assert.True((await Git(repo, IdentityEnv, "commit", "-q", "-m", "init")).Success, "git commit 失败");
        return repo;
    }

    [Test]
    public async Task ListTrackedFiles_ReturnsCommittedFiles()
    {
        string repo = await InitRepoWithCommit("tracked", ("a.txt", "a\n"), ("b.txt", "b\n"));
        var git = new GitRepo(repo);
        var tracked = await git.ListTrackedFilesAsync();
        Assert.Equal(2, tracked.Count);
        Assert.True(tracked.Contains("a.txt"));
        Assert.True(tracked.Contains("b.txt"));
    }

    [Test]
    public async Task CheckIgnore_MatchesGitignoreRules()
    {
        string repo = await InitRepoWithCommit("checkignore", ("a.txt", "a\n"));
        await File.WriteAllTextAsync(Path.Combine(repo, ".gitignore"), "*.tmp\n");
        var git = new GitRepo(repo);

        var hit = await git.CheckIgnoreAsync(new[] { "foo.tmp" });
        Assert.True(hit.Ok, "check-ignore 应正常返回: " + hit.Error);
        Assert.Contains("foo.tmp", string.Join(",", hit.Ignored));

        var miss = await git.CheckIgnoreAsync(new[] { "foo.txt" });
        Assert.True(miss.Ok, "check-ignore 应正常返回: " + miss.Error);
        Assert.Empty(miss.Ignored);
    }

    [Test]
    public async Task Apply_BackupOriginal_And_VerifyNewRulesEffective()
    {
        string repo = await InitRepoWithCommit("apply", ("a.txt", "a\n"));
        string original = "# user rules\nsecret.txt\n";
        await File.WriteAllTextAsync(Path.Combine(repo, ".gitignore"), original);

        string backupDir = Path.Combine(_instanceRoot, "backups");
        var plan = GitignoreOptimizer.Plan(repo);
        Assert.True(plan.HadOriginal);
        Assert.True(plan.NeedsWrite);
        Assert.NotEmpty(plan.Additions);

        var result = await GitignoreOptimizer.ApplyAsync(repo, plan, backupDirectory: backupDir);

        // 写入 + 备份
        Assert.True(result.Written);
        Assert.NotNull(result.BackupPath);
        Assert.True(File.Exists(result.BackupPath!));
        Assert.Equal(original, await File.ReadAllTextAsync(result.BackupPath!));

        // 写入的 .gitignore = 原内容（逐字）+ 合并新增
        string written = await File.ReadAllTextAsync(Path.Combine(repo, ".gitignore"));
        Assert.True(written.StartsWith(original), "原内容应逐字保留");
        foreach (var a in plan.Additions)
            Assert.Contains(a.Rule, written);

        // git check-ignore 验证：至少一个规则样本经真实 git 验证生效（Verified）
        Assert.NotEmpty(result.Verification);
        Assert.True(
            result.Verification.Any(v => v.Status == GitignoreRuleVerificationStatus.Verified),
            "至少一个规则样本应经 git check-ignore 验证生效");

        Assert.True(Directory.Exists(backupDir));
    }

    [Test]
    public async Task Apply_TrackedFileHitByNewRule_IsReportedButNotUntracked()
    {
        // dotnet 模板会新增 "*.user"；提交一个命中该规则的已跟踪文件。
        string repo = await InitRepoWithCommit("tracked-hit",
            ("proj.csproj", "<Project/>"),   // 标志文件 → 选中 dotnet 模板
            ("MyProject.user", "data\n"));    // 命中新规则 "*.user" 的已跟踪文件

        var plan = GitignoreOptimizer.Plan(repo);
        Assert.True(plan.Additions.Any(a => a.Rule == "*.user"), "dotnet 模板应新增 *.user");

        var gitBefore = new GitRepo(repo);
        var before = await gitBefore.ListTrackedFilesAsync();
        Assert.True(before.Contains("MyProject.user"));

        string backupDir = Path.Combine(_instanceRoot, "backups2");
        var result = await GitignoreOptimizer.ApplyAsync(repo, plan, backupDirectory: backupDir);

        // 已跟踪文件被"提示"（仅告知命中，绝不自动取消跟踪）
        string impacted = string.Join(",", result.TrackedImpacts.Select(t => t.Path));
        Assert.Contains("MyProject.user", impacted);

        // 但文件仍被跟踪：索引中仍在、工作区文件仍在
        var after = await new GitRepo(repo).ListTrackedFilesAsync();
        Assert.True(after.Contains("MyProject.user"), "已跟踪文件必须保持跟踪（绝不自动取消跟踪）");
        Assert.True(File.Exists(Path.Combine(repo, "MyProject.user")));

        // 优化器没有产生任何提交（仍只有初始提交）
        var count = await Git(repo, null, "rev-list", "--count", "HEAD");
        Assert.True(count.Success);
        Assert.Equal("1", count.StdOut.Trim());
    }

    [Test]
    public async Task Apply_NoOriginal_CreatesFile_NoBackup()
    {
        string repo = await InitRepoWithCommit("no-original", ("a.txt", "a\n"));
        var plan = GitignoreOptimizer.Plan(repo);
        Assert.False(plan.HadOriginal);
        Assert.True(plan.NeedsWrite);

        string backupDir = Path.Combine(_instanceRoot, "backups3");
        var result = await GitignoreOptimizer.ApplyAsync(repo, plan, backupDirectory: backupDir);

        Assert.True(result.Written);
        Assert.Null(result.BackupPath); // 原本无 .gitignore → 无备份
        Assert.True(File.Exists(Path.Combine(repo, ".gitignore")));
    }

    [Test]
    public async Task Apply_NothingToAdd_DoesNotWrite()
    {
        string repo = await InitRepoWithCommit("nothing", ("a.txt", "a\n"));
        // 预先把"将新增"的全部规则写入 .gitignore → 再规划应无新增
        var probe = GitignoreOptimizer.Plan(repo);
        var sb = new System.Text.StringBuilder();
        foreach (var a in probe.Additions) sb.AppendLine(a.Rule);
        await File.WriteAllTextAsync(Path.Combine(repo, ".gitignore"), sb.ToString());

        var plan = GitignoreOptimizer.Plan(repo);
        Assert.Equal(0, plan.Additions.Count);
        Assert.False(plan.NeedsWrite);

        var result = await GitignoreOptimizer.ApplyAsync(repo, plan);
        Assert.False(result.Written);
        Assert.Null(result.BackupPath);
    }

    // ==================== 问题1：已跟踪文件影响分析只报告"新增"影响 ====================

    [Test]
    public async Task TrackedImpact_OnlyReportsNewlyIgnored_FilesAlreadyIgnoredByOriginalNotReported()
    {
        // 先提交 app.log / MyProject.user / proj.csproj（无 .gitignore，均被跟踪），
        // 再写入原有规则 *.log → app.log 成为"原有规则下已被忽略"的文件。
        string repo = await InitRepoWithCommit("impact-newly",
            ("app.log", "log\n"), ("MyProject.user", "u\n"), ("proj.csproj", "<Project/>"));
        await File.WriteAllTextAsync(Path.Combine(repo, ".gitignore"), "*.log\n");

        var plan = GitignoreOptimizer.Plan(repo);
        Assert.True(plan.Additions.Any(a => a.Rule == "*.user"), "dotnet 模板应新增 *.user");

        var impacts = await GitignoreOptimizer.AnalyzeTrackedAsync(repo, plan);
        var paths = impacts.Select(i => i.Path).ToList();

        // MyProject.user：原有规则不忽略、新规则 *.user 新增忽略 → 应报告
        Assert.True(paths.Contains("MyProject.user"), "被新规则新增忽略的文件应被报告");
        // app.log：原有规则 *.log 下本就已被忽略 → 不得误报为新增影响
        Assert.False(paths.Contains("app.log"), "原本已被忽略的文件不得被误报为新增影响");
    }

    [Test]
    public async Task TrackedImpact_NegationRuleInOriginal_NoFalseReport()
    {
        // 原有规则：忽略 *.log 但用否定规则重新包含 important.log。
        string repo = await InitRepoWithCommit("impact-negation",
            ("debug.log", "d\n"), ("important.log", "i\n"), ("proj.csproj", "<Project/>"));
        await File.WriteAllTextAsync(Path.Combine(repo, ".gitignore"), "*.log\n!important.log\n");

        var plan = GitignoreOptimizer.Plan(repo);
        var impacts = await GitignoreOptimizer.AnalyzeTrackedAsync(repo, plan);
        var paths = impacts.Select(i => i.Path).ToList();

        // debug.log：原有规则下已被忽略 → 不应被报告
        Assert.False(paths.Contains("debug.log"), "debug.log 原本已被忽略，不应被报告为新增影响");
        // important.log：被否定规则重新包含（前后均不被忽略）→ 不应被报告
        Assert.False(paths.Contains("important.log"), "important.log 被否定规则重新包含（未被忽略），不应被报告");
    }

    // ==================== 问题2：应用前防覆盖外部修改 ====================

    [Test]
    public async Task Apply_ExternalChangeAfterPreview_AbortsAndDoesNotOverwrite()
    {
        string repo = await InitRepoWithCommit("external-mod", ("a.txt", "a\n"));
        string original = "# user rules\nsecret.txt\n";
        await File.WriteAllTextAsync(Path.Combine(repo, ".gitignore"), original);

        var plan = GitignoreOptimizer.Plan(repo);   // 生成预览时快照原内容
        Assert.Equal(original, plan.OriginalContent);

        // 预览生成后，外部修改了 .gitignore
        string external = original + "# added externally\n";
        await File.WriteAllTextAsync(Path.Combine(repo, ".gitignore"), external);

        string backupDir = Path.Combine(_instanceRoot, "backups-ext1");
        var result = await GitignoreOptimizer.ApplyAsync(repo, plan, backupDirectory: backupDir);

        // 中止：不写盘、不备份、不覆盖外部修改
        Assert.False(result.Written);
        Assert.True(result.AbortedByExternalChange);
        Assert.False(result.RolledBack);
        Assert.Null(result.BackupPath);
        Assert.Equal(external, await File.ReadAllTextAsync(Path.Combine(repo, ".gitignore")));
        Assert.Contains("中止", result.Summary);
    }

    [Test]
    public async Task Apply_OriginalDeletedExternally_Aborts()
    {
        string repo = await InitRepoWithCommit("external-del", ("a.txt", "a\n"));
        await File.WriteAllTextAsync(Path.Combine(repo, ".gitignore"), "rule\n");

        var plan = GitignoreOptimizer.Plan(repo);
        Assert.True(plan.HadOriginal);

        File.Delete(Path.Combine(repo, ".gitignore"));   // 外部删除

        var result = await GitignoreOptimizer.ApplyAsync(repo, plan,
            backupDirectory: Path.Combine(_instanceRoot, "backups-ext2"));

        Assert.False(result.Written);
        Assert.True(result.AbortedByExternalChange);
        Assert.False(File.Exists(Path.Combine(repo, ".gitignore")));
    }

    // ==================== 问题3：验证失败不得报成功 + 三态区分 ====================

    [Test]
    public async Task Apply_VerificationFailure_RestoresOriginalAndKeepsBackup()
    {
        string repo = await InitRepoWithCommit("vf-restore", ("a.txt", "a\n"));
        string original = "# user\nkeep.txt\n";
        await File.WriteAllTextAsync(Path.Combine(repo, ".gitignore"), original);

        // 手工构造计划：*.tmp 后紧跟否定规则 !__gasM_probe__.tmp（末条命中生效），
        // 使 *.tmp 的验证样本 __gasM_probe__.tmp 被重新包含 → git check-ignore 验证失败。
        var plan = new GitignoreOptimizationPlan
        {
            RepoPath = repo,
            HadOriginal = true,
            OriginalContent = original,
            OptimizedContent = original + "\n# T\n*.tmp\n!__gasM_probe__.tmp\n",
            SelectedTemplates = Array.Empty<GitignoreTemplate>(),
            RejectedDangerousRules = Array.Empty<string>(),
            Additions = new[]
            {
                new GitignoreRuleChange("T", "*.tmp"),
                new GitignoreRuleChange("T", "!__gasM_probe__.tmp"),
            },
            AlreadyPresentCount = 0,
        };

        string backupDir = Path.Combine(_instanceRoot, "backups-vf1");
        var result = await GitignoreOptimizer.ApplyAsync(repo, plan, backupDirectory: backupDir);

        // 验证失败 → 不得报告成功；回滚恢复原文件；备份保留
        Assert.False(result.Written);
        Assert.True(result.RolledBack);
        Assert.NotNull(result.BackupPath);
        Assert.True(File.Exists(result.BackupPath!));
        Assert.Equal(original, await File.ReadAllTextAsync(result.BackupPath!));
        Assert.Equal(original, await File.ReadAllTextAsync(Path.Combine(repo, ".gitignore")));
        // 三态：*.tmp 验证失败，否定规则未验证
        var tmpV = result.Verification.Single(v => v.Rule == "*.tmp");
        Assert.Equal(GitignoreRuleVerificationStatus.Failed, tmpV.Status);
        var negV = result.Verification.Single(v => v.Rule == "!__gasM_probe__.tmp");
        Assert.Equal(GitignoreRuleVerificationStatus.Unverified, negV.Status);
        Assert.Contains("回滚", result.Summary);
    }

    [Test]
    public async Task Apply_VerificationFailure_NoOriginal_DeletesCreatedFile()
    {
        string repo = await InitRepoWithCommit("vf-delete", ("a.txt", "a\n"));
        // 无原 .gitignore

        var plan = new GitignoreOptimizationPlan
        {
            RepoPath = repo,
            HadOriginal = false,
            OriginalContent = string.Empty,
            OptimizedContent = "# T\n*.tmp\n!__gasM_probe__.tmp\n",
            SelectedTemplates = Array.Empty<GitignoreTemplate>(),
            RejectedDangerousRules = Array.Empty<string>(),
            Additions = new[]
            {
                new GitignoreRuleChange("T", "*.tmp"),
                new GitignoreRuleChange("T", "!__gasM_probe__.tmp"),
            },
            AlreadyPresentCount = 0,
        };

        var result = await GitignoreOptimizer.ApplyAsync(repo, plan,
            backupDirectory: Path.Combine(_instanceRoot, "backups-vf2"));

        // 原文件不存在 → 验证失败后清理本次新建的文件；无备份
        Assert.False(result.Written);
        Assert.True(result.RolledBack);
        Assert.Null(result.BackupPath);
        Assert.False(File.Exists(Path.Combine(repo, ".gitignore")));
    }

    [Test]
    public async Task Apply_UnverifiableRule_MarkedUnverified_NotCountedAsVerified()
    {
        string repo = await InitRepoWithCommit("vf-unverified", ("a.txt", "a\n"));

        // bin/ 可生成样本、应验证通过；foo/*/bar 为复杂 glob 无法生成样本 → 未验证（不计入通过）。
        var plan = new GitignoreOptimizationPlan
        {
            RepoPath = repo,
            HadOriginal = false,
            OriginalContent = string.Empty,
            OptimizedContent = "# T\nbin/\nfoo/*/bar\n",
            SelectedTemplates = Array.Empty<GitignoreTemplate>(),
            RejectedDangerousRules = Array.Empty<string>(),
            Additions = new[]
            {
                new GitignoreRuleChange("T", "bin/"),
                new GitignoreRuleChange("T", "foo/*/bar"),
            },
            AlreadyPresentCount = 0,
        };

        var result = await GitignoreOptimizer.ApplyAsync(repo, plan,
            backupDirectory: Path.Combine(_instanceRoot, "backups-vf3"));

        // 无失败规则 → 不回滚、写入成功；但未验证规则不被计为"验证通过"
        Assert.True(result.Written);
        Assert.False(result.RolledBack);
        var binV = result.Verification.Single(v => v.Rule == "bin/");
        Assert.Equal(GitignoreRuleVerificationStatus.Verified, binV.Status);
        var globV = result.Verification.Single(v => v.Rule == "foo/*/bar");
        Assert.Equal(GitignoreRuleVerificationStatus.Unverified, globV.Status);
        Assert.Contains("未验证", result.Summary);
    }
}