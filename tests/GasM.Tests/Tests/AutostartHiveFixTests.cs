using GasM.Core.App;
using GasM.Tests.Framework;
using Microsoft.Win32;

namespace GasM.Tests.Tests;

/// <summary>
/// V8 缺陷修复专属测试（针对真实 HKCU / HKLM Run 键；每个用例独立值名，finally 双 hive 清理防残留）。
///
/// Bug 1：AutostartRegistry 的 HKCU 常量误用 HKEY_LOCAL_MACHINE(0x80000002)，
///        导致启动项被写入全用户 HKLM Run（需管理员），而非每用户 HKCU Run。
///        → 需求 1/2 编码了"非管理员可启用"这一属性：值必须落在 HKCU（每用户 hive，按 Windows 设计
///          无需提权即可写），且 HKLM 不得出现本程序新增条目。
/// Bug 2：QueryStringValue 按单字节查找 NUL，而 UTF-16LE 中 ASCII 字符高字节即 0x00，
///        导致值在第一个字符处被截断 → IsEnabledFor 永远返回 False。
///        → 需求 4/8 验证 UTF-16LE 完整路径（含中文）读取正确。
/// </summary>
public sealed class AutostartHiveFixTests
{
    /// <summary>测试宿主进程的真实可执行路径。仓库位于 E:\DSH日常工作区\...，路径含中文字符，可演练 UTF-16LE 混合读取。</summary>
    private static string RealExe => Environment.ProcessPath
        ?? Path.Combine(AppContext.BaseDirectory, "GasM.Tests.exe");

    /// <summary>每个用例使用唯一值名，避免相互干扰（测试运行器对同一测试类只实例化一次）。</summary>
    private static string UniqueValue() => "GasM.Tests.Fix." + Guid.NewGuid().ToString("N");

    /// <summary>双 hive 清理测试值（幂等、忽略错误），防止在用户注册表留下残留。</summary>
    private static void Cleanup(string valueName)
    {
        foreach (RegistryKey root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using RegistryKey? run = root.OpenSubKey(AutostartRegistry.DefaultKeyPath, writable: true);
                run?.DeleteValue(valueName, throwOnMissingValue: false);
            }
            catch
            {
                // 清理尽力而为，不掩盖测试本身的断言结果
            }
        }
    }

    private static object? ReadHkcu(string valueName)
    {
        using RegistryKey? run = Registry.CurrentUser.OpenSubKey(AutostartRegistry.DefaultKeyPath, writable: false);
        return run?.GetValue(valueName);
    }

    private static object? ReadHklm(string valueName)
    {
        using RegistryKey? run = Registry.LocalMachine.OpenSubKey(AutostartRegistry.DefaultKeyPath, writable: false);
        return run?.GetValue(valueName);
    }

    // 需求 1：Enable 后，值写入当前用户的 HKCU Run。
    [Test]
    public void Enable_Writes_Value_To_HKCU_Run()
    {
        string value = UniqueValue();
        try
        {
            AutostartRegistry.Enable(RealExe, AutostartRegistry.DefaultKeyPath, value);
            object? v = ReadHkcu(value);
            Assert.NotNull(v, "Enable 后值应出现在当前用户 HKCU Run 键");
            Assert.Equal(RealExe, (string)v!, "HKCU Run 值应等于 exePath");
        }
        finally { Cleanup(value); }
    }

    // 需求 2：HKLM Run 不出现本程序新增的启动项（Bug 1 回归防护）。
    [Test]
    public void Enable_Does_Not_Write_To_HKLM_Run()
    {
        string value = UniqueValue();
        try
        {
            AutostartRegistry.Enable(RealExe, AutostartRegistry.DefaultKeyPath, value);
            object? v = ReadHklm(value);
            Assert.Null(v, "启动项不应被写入全用户 HKLM Run 键（Bug 1）");
        }
        finally { Cleanup(value); }
    }

    // 需求 3：Enable 后 IsEnabled 返回 True。
    [Test]
    public void IsEnabled_Returns_True_After_Enable()
    {
        string value = UniqueValue();
        try
        {
            AutostartRegistry.Enable(RealExe, AutostartRegistry.DefaultKeyPath, value);
            Assert.True(AutostartRegistry.IsEnabled(AutostartRegistry.DefaultKeyPath, value),
                "Enable 后 IsEnabled 应返回 True");
        }
        finally { Cleanup(value); }
    }

    // 需求 4 + 8：IsEnabledFor 对正确 exePath 返回 True（UTF-16LE 完整路径读取，Bug 2 回归防护）。
    [Test]
    public void IsEnabledFor_Correct_ExePath_Returns_True()
    {
        string value = UniqueValue();
        string exe = RealExe; // 含中文字符，演练 UTF-16LE 混合读取
        try
        {
            AutostartRegistry.Enable(exe, AutostartRegistry.DefaultKeyPath, value);
            Assert.True(AutostartRegistry.IsEnabledFor(exe, AutostartRegistry.DefaultKeyPath, value),
                "IsEnabledFor 对 Enable 写入的 exe 路径应返回 True（UTF-16LE 读取正确性，Bug 2）");
        }
        finally { Cleanup(value); }
    }

    // 需求 5：IsEnabledFor 对不同路径返回 False。
    [Test]
    public void IsEnabledFor_Different_Path_Returns_False()
    {
        string value = UniqueValue();
        try
        {
            AutostartRegistry.Enable(RealExe, AutostartRegistry.DefaultKeyPath, value);
            Assert.False(AutostartRegistry.IsEnabledFor(@"C:\Program Files\GasM\Other.exe",
                AutostartRegistry.DefaultKeyPath, value),
                "IsEnabledFor 对不同路径应返回 False");
        }
        finally { Cleanup(value); }
    }

    // 需求 6：Disable 后 HKCU Run 对应值消失（且 HKLM 无残留）。
    [Test]
    public void Disable_Removes_Value_From_Both_Hives()
    {
        string value = UniqueValue();
        try
        {
            AutostartRegistry.Enable(RealExe, AutostartRegistry.DefaultKeyPath, value);
            AutostartRegistry.Disable(AutostartRegistry.DefaultKeyPath, value);
            Assert.Null(ReadHkcu(value), "Disable 后 HKCU Run 对应值应消失");
            Assert.Null(ReadHklm(value), "Disable 后 HKLM Run 亦不应有残留");
        }
        finally { Cleanup(value); }
    }

    // 需求 8（显式）：UTF-16LE 读取正确处理含中文的完整路径——注册表存储值与写入路径精确一致，且 IsEnabledFor 精确匹配。
    [Test]
    public void QueryStringValue_Decodes_Full_Unicode_Path()
    {
        string value = UniqueValue();
        string exe = RealExe; // 含中文（日常工作区）
        try
        {
            AutostartRegistry.Enable(exe, AutostartRegistry.DefaultKeyPath, value);

            // 直接读回：托管 API 确认存储值与写入路径精确一致（UTF-16LE 完整往返）。
            object? raw = ReadHkcu(value);
            Assert.NotNull(raw, "含中文路径的值应已写入 HKCU Run");
            Assert.Equal(exe, (string)raw!, "注册表存储值应与写入路径精确一致（UTF-16LE）");

            // 间接验证被测代码的 UTF-16LE 提取：IsEnabledFor 精确比较应成功（Bug 2 修复前此处必失败）。
            Assert.True(AutostartRegistry.IsEnabledFor(exe, AutostartRegistry.DefaultKeyPath, value),
                "含中文的完整路径应被正确读取并精确匹配（Bug 2）");
        }
        finally { Cleanup(value); }
    }
}
