using GasM.Core.App;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>添加仓库表单预处理：空路径、无效路径、名称默认值与输入清理。</summary>
public sealed class AddRepoInputTests : IDisposable
{
    private readonly string _root;

    public AddRepoInputTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "GasM.AddRepoInputTests." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private string NewDirectory(string name)
    {
        string dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Test]
    public void Resolve_BlankOrQuoteOnlyPath_ReturnsPathRequired()
    {
        foreach (string? raw in new string?[] { null, "", "   ", "\"\"", "  \"  \"  " })
        {
            AddRepoInputResult result = AddRepoInput.Resolve(raw, "ignored");
            Assert.Equal(AddRepoInputStatus.PathRequired, result.Status, $"输入 [{raw}] 应判定为空路径");
            Assert.Null(result.Repo);
        }
    }

    [Test]
    public void Resolve_NonExistingPath_ReturnsPathNotExist_WithTrimmedDisplayPath()
    {
        string missing = Path.Combine(_root, "missing-repo-" + Guid.NewGuid().ToString("N"));
        AddRepoInputResult result = AddRepoInput.Resolve($"  \"{missing}\"  ", "用户输入名称");
        Assert.Equal(AddRepoInputStatus.PathNotExist, result.Status);
        Assert.Equal(missing, result.DisplayPath, "提示中应展示去除外层引号/空白后的用户路径");
        Assert.Null(result.Repo);
    }

    [Test]
    public void Resolve_ExistingFolder_BlankName_UsesFolderName_AndBuildsEnabledRepo()
    {
        string folderName = "GasM Test Repo " + Guid.NewGuid().ToString("N")[..6];
        string dir = NewDirectory(folderName);
        AddRepoInputResult result = AddRepoInput.Resolve($"  \"{dir}\"  ", "   ");
        Assert.Equal(AddRepoInputStatus.Valid, result.Status);
        Assert.NotNull(result.Repo);
        Assert.Equal(Path.GetFullPath(dir), result.Repo!.Path);
        Assert.Equal(Path.GetFullPath(dir), result.DisplayPath);
        Assert.Equal(folderName, result.Repo.Name, "名称留空时必须使用文件夹名");
        Assert.True(result.Repo.Enabled);
        Assert.Equal(0L, result.Repo.Id);
    }

    [Test]
    public void Resolve_ExistingFolder_ExplicitName_IsTrimmed_AndTrailingSeparatorIgnoredForDefaultName()
    {
        string folderName = "repo-" + Guid.NewGuid().ToString("N")[..8];
        string dir = NewDirectory(folderName);

        AddRepoInputResult named = AddRepoInput.Resolve(dir, "  我的仓库  ");
        Assert.Equal(AddRepoInputStatus.Valid, named.Status);
        Assert.Equal("我的仓库", named.Repo!.Name);

        AddRepoInputResult defaulted = AddRepoInput.Resolve(dir + Path.DirectorySeparatorChar, "");
        Assert.Equal(AddRepoInputStatus.Valid, defaulted.Status);
        Assert.Equal(folderName, defaulted.Repo!.Name, "路径末尾分隔符不应导致默认名称为空");
    }
}
