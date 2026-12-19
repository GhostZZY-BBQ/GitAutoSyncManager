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

        // git check-ignore 验证：至少一个规则样本生效
        Assert.NotEmpty(result.Verification);
        Assert.True(result.Verification.Values.Any(v => v), "至少一个规则样本应经 git check-ignore 验证生效");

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
}