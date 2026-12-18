using GasM.Core.App;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>应用路径解析测试：%LOCALAPPDATA%\GasM 落盘约定。</summary>
public sealed class AppPathsTests
{
    [Test]
    public void GetBaseDirectory_OverrideRoot_PathsUnderRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "GasM.AppPaths." + Guid.NewGuid().ToString("N"));
        try
        {
            string baseDir = AppPaths.GetBaseDirectory(root);
            Assert.Equal(root, baseDir);
            Assert.Equal(Path.Combine(root, "gasM.db"), AppPaths.GetDatabasePath(root));
            Assert.Equal(Path.Combine(root, "logs"), AppPaths.GetLogDirectory(root));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Test]
    public void GetBaseDirectory_Default_UnderLocalAppDataGasM()
    {
        string expected = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GasM");
        Assert.Equal(expected, AppPaths.GetBaseDirectory());
    }
}
