using GasM.Core.App;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>打开目录按钮的前置校验：空路径、非法路径、目录缺失与有效目录规范化。</summary>
public sealed class DirectoryOpenValidatorTests : IDisposable
{
    private readonly string _root;

    public DirectoryOpenValidatorTests()
    {
        string baseDir = @"F:\test\GitAutoSyncManager\second-round-tests";
        _root = Path.Combine(baseDir, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    [Test]
    public void Validate_BlankPath_ReturnsPathRequired()
    {
        foreach (string? raw in new string?[] { null, "", "   " })
        {
            DirectoryOpenValidation result = DirectoryOpenValidator.Validate(raw);
            Assert.Equal(DirectoryOpenStatus.PathRequired, result.Status, $"输入 [{raw}] 应判定为空路径");
            Assert.Equal("", result.FullPath);
        }
    }

    [Test]
    public void Validate_InvalidPath_ReturnsInvalidPathWithDetail()
    {
        DirectoryOpenValidation result = DirectoryOpenValidator.Validate("\0");
        Assert.Equal(DirectoryOpenStatus.InvalidPath, result.Status);
        Assert.NotEmpty(result.ErrorDetail);
    }

    [Test]
    public void Validate_MissingDirectory_ReturnsNotFoundOrUnavailable()
    {
        string missing = Path.Combine(_root, "missing-" + Guid.NewGuid().ToString("N"));
        DirectoryOpenValidation result = DirectoryOpenValidator.Validate("  " + missing + "  ");
        Assert.Equal(DirectoryOpenStatus.NotFoundOrUnavailable, result.Status);
        Assert.Equal(Path.GetFullPath(missing), result.FullPath);
    }

    [Test]
    public void Validate_ExistingAccessibleDirectory_ReturnsNormalizedFullPath()
    {
        string dir = Path.Combine(_root, "repo with spaces");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "file.txt"), "ok");

        DirectoryOpenValidation result = DirectoryOpenValidator.Validate("  " + dir + "  ");
        Assert.Equal(DirectoryOpenStatus.Valid, result.Status);
        Assert.Equal(Path.GetFullPath(dir), result.FullPath);
        Assert.Equal("", result.ErrorDetail);
    }
}
