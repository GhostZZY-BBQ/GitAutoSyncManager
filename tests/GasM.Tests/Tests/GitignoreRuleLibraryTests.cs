using GasM.Core.Gitignore;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// 内置规则库完整性与安全性测试：13 个模板齐全、每条规则均"安全"
/// （不整体忽略受保护目录、不用源码扩展名做全局忽略）、内容无前导空白
/// （防止 raw string literal 缩进事故污染规则）。
/// </summary>
public sealed class GitignoreRuleLibraryTests
{
    private static readonly string[] ExpectedIds =
    {
        "windows", "macos", "linux",                                // 操作系统
        "visualstudio", "jetbrains", "vscode",                      // IDE
        "dotnet", "cpp", "python", "nodejs", "java", "rust", "go",  // 语言/技术栈
    };

    [Test]
    public void Library_ContainsAllExpectedTemplates()
    {
        var lib = GitignoreRuleLibrary.Default;
        Assert.Equal(ExpectedIds.Length, lib.All.Count, "模板数量不符");
        foreach (var id in ExpectedIds)
            Assert.NotNull(lib.Get(id), $"缺少模板: {id}");
    }

    [Test]
    public void Library_OsTemplatesHaveNoMarkers_OthersDo()
    {
        var lib = GitignoreRuleLibrary.Default;
        Assert.Empty(lib.Get("windows")!.Markers);
        Assert.Empty(lib.Get("macos")!.Markers);
        Assert.Empty(lib.Get("linux")!.Markers);
        Assert.NotEmpty(lib.Get("dotnet")!.Markers);
        Assert.NotEmpty(lib.Get("python")!.Markers);
        Assert.NotEmpty(lib.Get("vscode")!.Markers);
    }

    [Test]
    public void Library_AllTemplateRules_AreNotDangerous()
    {
        var lib = GitignoreRuleLibrary.Default;
        foreach (var tpl in lib.All)
        {
            foreach (var line in tpl.Content.Replace("\r\n", "\n").Split('\n'))
            {
                string t = line.Trim();
                if (t.Length == 0 || t[0] == '#') continue;
                Assert.False(GitignoreSafety.IsDangerous(t),
                    $"模板 '{tpl.Id}' 含危险规则: {t}");
            }
        }
    }

    [Test]
    public void Library_TemplateContent_HasNoLeadingWhitespace()
    {
        var lib = GitignoreRuleLibrary.Default;
        foreach (var tpl in lib.All)
        {
            foreach (var raw in tpl.Content.Replace("\r\n", "\n").Split('\n'))
            {
                if (raw.Trim().Length == 0) continue;
                Assert.False(raw.StartsWith(' ') || raw.StartsWith('\t'),
                    $"模板 '{tpl.Id}' 存在前导空白行: [{raw}]");
            }
        }
    }

    [Test]
    public void Library_Get_UnknownId_ReturnsNull()
    {
        Assert.Null(GitignoreRuleLibrary.Default.Get("no-such-template"));
    }

    [Test]
    public void Library_SelectFor_AlwaysIncludesOsTemplates()
    {
        // 空目录（无任何语言/IDE 标志）时，OS 模板也应被选中（始终纳入）。
        string tmp = Path.Combine(Path.GetTempPath(), "GasM.SelFor." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var selected = GitignoreRuleLibrary.Default.SelectFor(tmp);
            string ids = string.Join(",", selected.Select(t => t.Id));
            Assert.Contains("windows", ids);
            Assert.Contains("macos", ids);
            Assert.Contains("linux", ids);
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }
}