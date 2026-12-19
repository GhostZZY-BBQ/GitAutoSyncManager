using GasM.Core.Gitignore;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// 优化器纯计算（Plan）测试：保留用户原有规则与注释、去重、补全缺失规则、安全把关；
/// 以及 <see cref="GitignoreSafety"/> 危险规则判定的单元测试。全部不触碰 git、不写仓库盘。
/// </summary>
public sealed class GitignoreOptimizerTests : IDisposable
{
    private readonly string _root;

    public GitignoreOptimizerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "GasM.OptimizerTests." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private string NewRepo(string name)
    {
        string dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Test]
    public void Plan_NoOriginal_NeedsWrite_And_ContainsOsRules()
    {
        string repo = NewRepo("no-original");
        var plan = GitignoreOptimizer.Plan(repo);
        Assert.False(plan.HadOriginal);
        Assert.True(plan.NeedsWrite);
        Assert.NotEmpty(plan.Additions);
        // OS 模板始终被选中 → 其规则应出现在优化结果中
        Assert.Contains("Thumbs.db", plan.OptimizedContent);
        Assert.Contains(".DS_Store", plan.OptimizedContent);
    }

    [Test]
    public void Plan_PreservesOriginalRulesAndComments_Verbatim()
    {
        string repo = NewRepo("preserve");
        string original = "# my custom comment\nsecret.txt\n*.local\n";
        File.WriteAllText(Path.Combine(repo, ".gitignore"), original);

        var plan = GitignoreOptimizer.Plan(repo);
        Assert.True(plan.HadOriginal);
        Assert.Equal(original, plan.OriginalContent);
        // 原有内容必须逐字保留在优化结果顶部
        Assert.True(plan.OptimizedContent.StartsWith(original), "原有内容应逐字保留在顶部");
        Assert.Contains("secret.txt", plan.OptimizedContent);
        Assert.Contains("*.local", plan.OptimizedContent);
        Assert.Contains("# my custom comment", plan.OptimizedContent);
    }

    [Test]
    public void Plan_Deduplicates_RulesAlreadyInOriginal()
    {
        string repo = NewRepo("dedup");
        // 原文件已含模板会新增的规则：Thumbs.db（windows）、.DS_Store（macos）
        File.WriteAllText(Path.Combine(repo, ".gitignore"), "Thumbs.db\n.DS_Store\n");

        var plan = GitignoreOptimizer.Plan(repo);
        Assert.True(plan.AlreadyPresentCount >= 2,
            $"期望至少 2 条去重命中，实际 {plan.AlreadyPresentCount}");
        foreach (var a in plan.Additions)
        {
            Assert.False(a.Rule == "Thumbs.db", "Thumbs.db 应被去重，不应重复添加");
            Assert.False(a.Rule == ".DS_Store", ".DS_Store 应被去重，不应重复添加");
        }
    }

    [Test]
    public void Plan_MergesMissingRules_FromSelectedTemplates()
    {
        string repo = NewRepo("merge");
        File.WriteAllText(Path.Combine(repo, ".gitignore"), "# only a comment\n");

        var plan = GitignoreOptimizer.Plan(repo);
        // windows 模板的 ehthumbs.db 原文件没有 → 应被补全
        Assert.True(plan.Additions.Any(a => a.Rule == "ehthumbs.db"), "应补全缺失规则 ehthumbs.db");
    }

    [Test]
    public void Plan_CuratedLibrary_ProducesNoRejectedRules()
    {
        // 精选规则库本身不含危险规则 → 安全护栏拒绝列表应为空
        string repo = NewRepo("safety-empty-reject");
        var plan = GitignoreOptimizer.Plan(repo);
        Assert.Empty(plan.RejectedDangerousRules);
    }

    [Test]
    public void Plan_NeedsWrite_False_WhenEverythingAlreadyPresent()
    {
        string repo = NewRepo("all-present");
        // 先探一次得到"将新增"的全部规则，写入 .gitignore 后再规划 → 应无新增、无需写盘
        var probe = GitignoreOptimizer.Plan(repo);
        var sb = new System.Text.StringBuilder();
        foreach (var a in probe.Additions) sb.AppendLine(a.Rule);
        File.WriteAllText(Path.Combine(repo, ".gitignore"), sb.ToString());

        var plan2 = GitignoreOptimizer.Plan(repo);
        Assert.Equal(0, plan2.Additions.Count);
        Assert.False(plan2.NeedsWrite);
    }

    // ---------- GitignoreSafety.IsDangerous 单元测试 ----------

    [Test]
    public void Safety_SourceExtensionGlob_IsDangerous()
    {
        Assert.True(GitignoreSafety.IsDangerous("*.cs"));
        Assert.True(GitignoreSafety.IsDangerous("*.py"));
        Assert.True(GitignoreSafety.IsDangerous("*.java"));
    }

    [Test]
    public void Safety_ProtectedDirectoryBlanket_IsDangerous()
    {
        Assert.True(GitignoreSafety.IsDangerous("tests/"));
        Assert.True(GitignoreSafety.IsDangerous("tests"));
        Assert.True(GitignoreSafety.IsDangerous("tests/*"));
        Assert.True(GitignoreSafety.IsDangerous("tests/**"));
        Assert.True(GitignoreSafety.IsDangerous("**/tests"));
        Assert.True(GitignoreSafety.IsDangerous("tools/"));
        Assert.True(GitignoreSafety.IsDangerous("packages/"));
    }

    [Test]
    public void Safety_TargetedAndDataRules_AreSafe()
    {
        Assert.False(GitignoreSafety.IsDangerous("tests/foo.o"));    // 定向规则，非 blanket
        Assert.False(GitignoreSafety.IsDangerous("bin/"));           // 构建目录，不在受保护清单
        Assert.False(GitignoreSafety.IsDangerous("*.obj"));          // obj 非源码扩展名
        Assert.False(GitignoreSafety.IsDangerous("*.log"));
        Assert.False(GitignoreSafety.IsDangerous("!important.dll")); // 否定规则是重新包含
        Assert.False(GitignoreSafety.IsDangerous("# comment"));
        Assert.False(GitignoreSafety.IsDangerous(""));
        Assert.False(GitignoreSafety.IsDangerous("   "));
    }

    [Test]
    public void Safety_LibraryRulesAllSafe_Confirmed()
    {
        // 交叉验证：任何模板中的任何规则都不危险（与规则库测试一致）
        foreach (var tpl in GitignoreRuleLibrary.Default.All)
            foreach (var line in tpl.Content.Replace("\r\n", "\n").Split('\n'))
            {
                string t = line.Trim();
                if (t.Length == 0 || t[0] == '#') continue;
                Assert.False(GitignoreSafety.IsDangerous(t), $"{tpl.Id}: {t}");
            }
    }
}