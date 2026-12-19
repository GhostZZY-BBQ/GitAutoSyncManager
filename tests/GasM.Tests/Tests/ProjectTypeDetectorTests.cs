using GasM.Core.Gitignore;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// 项目类型识别测试：在临时目录构造各模板的标志文件/目录，
/// 验证 <see cref="ProjectTypeDetector"/> 能离线命中对应模板标识；
/// 并验证 OS 模板不参与检测、空目录/不存在目录返回空集合、大小写不敏感。
/// </summary>
public sealed class ProjectTypeDetectorTests : IDisposable
{
    private readonly string _root;

    public ProjectTypeDetectorTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "GasM.DetectorTests." + Guid.NewGuid().ToString("N"));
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
    public void Detect_DotNet_Marker_Csproj()
    {
        string repo = NewRepo("dotnet");
        File.WriteAllText(Path.Combine(repo, "app.csproj"), "<Project/>");
        var ids = ProjectTypeDetector.Detect(repo);
        Assert.True(ids.Contains("dotnet"), "应识别出 dotnet");
        Assert.False(ids.Contains("python"), "不应误识别 python");
    }

    [Test]
    public void Detect_DotNet_Marker_Sln()
    {
        string repo = NewRepo("dotnet-sln");
        File.WriteAllText(Path.Combine(repo, "app.sln"), "");
        Assert.True(ProjectTypeDetector.Detect(repo).Contains("dotnet"));
    }

    [Test]
    public void Detect_Python_Marker_RequirementsTxt()
    {
        string repo = NewRepo("python");
        File.WriteAllText(Path.Combine(repo, "requirements.txt"), "");
        Assert.True(ProjectTypeDetector.Detect(repo).Contains("python"));
    }

    [Test]
    public void Detect_Python_Marker_PyFile()
    {
        string repo = NewRepo("python-py");
        File.WriteAllText(Path.Combine(repo, "main.py"), "");
        Assert.True(ProjectTypeDetector.Detect(repo).Contains("python"));
    }

    [Test]
    public void Detect_NodeJs_Marker_PackageJson()
    {
        string repo = NewRepo("nodejs");
        File.WriteAllText(Path.Combine(repo, "package.json"), "{}");
        Assert.True(ProjectTypeDetector.Detect(repo).Contains("nodejs"));
    }

    [Test]
    public void Detect_Java_Marker_PomXml()
    {
        string repo = NewRepo("java");
        File.WriteAllText(Path.Combine(repo, "pom.xml"), "");
        Assert.True(ProjectTypeDetector.Detect(repo).Contains("java"));
    }

    [Test]
    public void Detect_Rust_Marker_CargoToml()
    {
        string repo = NewRepo("rust");
        File.WriteAllText(Path.Combine(repo, "Cargo.toml"), "");
        Assert.True(ProjectTypeDetector.Detect(repo).Contains("rust"));
    }

    [Test]
    public void Detect_Go_Marker_GoMod()
    {
        string repo = NewRepo("go");
        File.WriteAllText(Path.Combine(repo, "go.mod"), "");
        Assert.True(ProjectTypeDetector.Detect(repo).Contains("go"));
    }

    [Test]
    public void Detect_Cpp_Marker_CMakeLists()
    {
        string repo = NewRepo("cpp");
        File.WriteAllText(Path.Combine(repo, "CMakeLists.txt"), "");
        Assert.True(ProjectTypeDetector.Detect(repo).Contains("cpp"));
    }

    [Test]
    public void Detect_VisualStudio_Marker_Sln()
    {
        string repo = NewRepo("vs");
        File.WriteAllText(Path.Combine(repo, "app.sln"), "");
        Assert.True(ProjectTypeDetector.Detect(repo).Contains("visualstudio"));
    }

    [Test]
    public void Detect_JetBrains_Marker_IdeaDir()
    {
        string repo = NewRepo("jb");
        Directory.CreateDirectory(Path.Combine(repo, ".idea"));
        Assert.True(ProjectTypeDetector.Detect(repo).Contains("jetbrains"));
    }

    [Test]
    public void Detect_VsCode_Marker_VscodeDir()
    {
        string repo = NewRepo("vsc");
        Directory.CreateDirectory(Path.Combine(repo, ".vscode"));
        Assert.True(ProjectTypeDetector.Detect(repo).Contains("vscode"));
    }

    [Test]
    public void Detect_DoesNotReturnOsTemplates()
    {
        string repo = NewRepo("os-check");
        File.WriteAllText(Path.Combine(repo, "app.csproj"), "");
        var ids = ProjectTypeDetector.Detect(repo);
        Assert.False(ids.Contains("windows"));
        Assert.False(ids.Contains("macos"));
        Assert.False(ids.Contains("linux"));
    }

    [Test]
    public void Detect_EmptyDir_ReturnsNoLanguageOrIde()
    {
        string repo = NewRepo("empty");
        Assert.Empty(ProjectTypeDetector.Detect(repo));
    }

    [Test]
    public void Detect_NonexistentDir_ReturnsEmpty()
    {
        Assert.Empty(ProjectTypeDetector.Detect(Path.Combine(_root, "no-such-dir")));
    }

    [Test]
    public void Detect_CaseInsensitive_Marker()
    {
        string repo = NewRepo("case");
        File.WriteAllText(Path.Combine(repo, "PACKAGE.JSON"), "{}"); // 全大写
        Assert.True(ProjectTypeDetector.Detect(repo).Contains("nodejs"));
    }
}