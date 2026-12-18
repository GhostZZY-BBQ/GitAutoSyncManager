using GasM.Core.Security;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// ExclusionRules 测试：真实 .gitignore 文件 + 真实路径判定（gitignore 语义子集）。
/// </summary>
public sealed class ExclusionRulesTests : IDisposable
{
    private readonly string _root;

    public ExclusionRulesTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "GasM.ExclTests." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private ExclusionRules WithGitignore(string content)
    {
        File.WriteAllText(Path.Combine(_root, ".gitignore"), content);
        return ExclusionRules.FromGitignore(_root);
    }

    [Test]
    public void FromGitignore_LoadsAndMatches()
    {
        var rules = WithGitignore("# 注释\n\nbuild/\n*.log\n!important.log\n");
        Assert.True(rules.IsExcluded("build/out.o"));
        Assert.True(rules.IsExcluded("a/b/c.log"));
        Assert.False(rules.IsExcluded("important.log"), "后置否定规则应重新包含");
        Assert.False(rules.IsExcluded("src/main.c"));
    }

    [Test]
    public void RootAnchored_LeadingSlash()
    {
        var rules = WithGitignore("/root.txt\n");
        Assert.True(rules.IsExcluded("root.txt"));
        Assert.False(rules.IsExcluded("sub/root.txt"));
    }

    [Test]
    public void MiddleSlash_AnchorsToRoot()
    {
        var rules = WithGitignore("a/b.txt\n");
        Assert.True(rules.IsExcluded("a/b.txt"));
        Assert.False(rules.IsExcluded("x/a/b.txt"));
        Assert.False(rules.IsExcluded("a/xb.txt"));
    }

    [Test]
    public void DoubleStar_MatchesZeroOrMoreDirs()
    {
        var rules = WithGitignore("dist/**/*.min.js\n");
        Assert.True(rules.IsExcluded("dist/a/b.min.js"));
        Assert.True(rules.IsExcluded("dist/a.min.js"), "** 可匹配零级目录");
        Assert.False(rules.IsExcluded("src/a/b.min.js"));
    }

    [Test]
    public void QuestionMark_SingleChar()
    {
        var rules = WithGitignore("file?.txt\n");
        Assert.True(rules.IsExcluded("file1.txt"));
        Assert.False(rules.IsExcluded("file12.txt"));
        Assert.False(rules.IsExcluded("file.txt"));
    }

    [Test]
    public void FromGitignore_MissingFile_NoExclusions()
    {
        string sub = Path.Combine(_root, "norepo");
        Directory.CreateDirectory(sub);
        var rules = ExclusionRules.FromGitignore(sub);
        Assert.False(rules.IsExcluded("anything.txt"));
        Assert.Empty(rules.Patterns);
    }

    [Test]
    public void CustomPatterns_LastMatchWins()
    {
        var rules = WithGitignore("*.log\n");
        rules.AddPattern("!keep.log");
        Assert.False(rules.IsExcluded("keep.log"), "自定义否定规则后加载，应生效");
        Assert.True(rules.IsExcluded("other.log"));
    }
}