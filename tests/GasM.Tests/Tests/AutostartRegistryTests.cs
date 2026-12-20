using System.Runtime.InteropServices;
using GasM.Core.App;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>开机启动注册表测试：HKCU Run 键的启用/覆盖/禁用/幂等（使用独立测试键，结束后清理）。</summary>
public sealed class AutostartRegistryTests
{
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int RegDeleteTree(IntPtr hKey, string subKey);

    private static readonly IntPtr HKCU = new(unchecked((int)0x80000001));

    [Test]
    public void Enable_Overwrite_Disable_RoundTrip()
    {
        string key = @"Software\GasM.Tests.Autostart." + Guid.NewGuid().ToString("N");
        try
        {
            Assert.False(AutostartRegistry.IsEnabled(key), "键不存在时应为未启用");

            AutostartRegistry.Enable(@"C:\Program Files\GasM\GasM.exe", key);
            Assert.True(AutostartRegistry.IsEnabled(key));
            Assert.True(AutostartRegistry.IsEnabledFor(@"C:\Program Files\GasM\GasM.exe", key));
            Assert.False(AutostartRegistry.IsEnabledFor(@"D:\Other\GasM.exe", key));

            // 覆盖旧值
            AutostartRegistry.Enable(@"D:\Other\GasM.exe", key);
            Assert.True(AutostartRegistry.IsEnabledFor(@"D:\Other\GasM.exe", key));
            Assert.False(AutostartRegistry.IsEnabledFor(@"C:\Program Files\GasM\GasM.exe", key),
                "旧路径应被新值覆盖");

            AutostartRegistry.Disable(key);
            Assert.False(AutostartRegistry.IsEnabled(key));

            // 幂等：重复禁用不抛出
            AutostartRegistry.Disable(key);
        }
        finally
        {
            RegDeleteTree(HKCU, key);
        }
    }

    [Test]
    public void IsEnabled_NonexistentValueName_ReturnsFalse()
    {
        string key = @"Software\Microsoft\Windows\CurrentVersion\Run";
        Assert.False(AutostartRegistry.IsEnabled(key, "GasM.__NonexistentValue_" + Guid.NewGuid().ToString("N")));
    }
}
