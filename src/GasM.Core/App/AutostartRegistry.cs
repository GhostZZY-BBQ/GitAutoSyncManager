using System.Runtime.InteropServices;
using System.Text;
using GasM.Core.Localization;

namespace GasM.Core.App;

/// <summary>
/// 开机启动注册：HKCU\Software\Microsoft\Windows\CurrentVersion\Run 值。
/// 纯 advapi32 P/Invoke，零外部依赖；所有方法可指定 keyPath/valueName 以便测试。
/// </summary>
public static class AutostartRegistry
{
    public const string DefaultKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string DefaultAppKey = "GasAutoSyncManager";

    private const int KEY_READ = 0x20019;
    private const int KEY_WRITE = 0x20006;
    private const int REG_SZ = 1;
    private const int REG_EXPAND_SZ = 2;
    private const int ERROR_FILE_NOT_FOUND = 2;
    private const int ERROR_SUCCESS = 0;

    private static readonly IntPtr HKCU = new(unchecked((int)0x80000001));

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyEx(IntPtr hKey, string subKey, int options, int samDesired, out IntPtr phkResult);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int RegCreateKeyEx(IntPtr hKey, string subKey, int reserved, IntPtr class_,
        int options, int samDesired, IntPtr securityAttrs, out IntPtr phkResult, out int disposition);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int RegQueryValueEx(IntPtr hKey, string lpValueName, IntPtr lpReserved,
        out int lpType, byte[]? lpData, ref int lpcbData);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int RegSetValueEx(IntPtr hKey, string lpValueName, int reserved,
        int dwType, byte[] lpData, int cbData);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int RegDeleteValue(IntPtr hKey, string lpValueName);

    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(IntPtr hKey);

    /// <summary>Run 键下是否存在该值（不比较内容）。键不存在返回 false。</summary>
    public static bool IsEnabled(string keyPath = DefaultKeyPath, string valueName = DefaultAppKey)
    {
        int rc = RegOpenKeyEx(HKCU, keyPath, 0, KEY_READ, out IntPtr key);
        if (rc != ERROR_SUCCESS) return false;
        try
        {
            return QueryStringValue(key, valueName, out _, out _) == ERROR_SUCCESS;
        }
        finally { RegCloseKey(key); }
    }

    /// <summary>Run 键下该值是否精确等于指定可执行文件路径。</summary>
    public static bool IsEnabledFor(string exePath, string keyPath = DefaultKeyPath, string valueName = DefaultAppKey)
    {
        int rc = RegOpenKeyEx(HKCU, keyPath, 0, KEY_READ, out IntPtr key);
        if (rc != ERROR_SUCCESS) return false;
        try
        {
            if (QueryStringValue(key, valueName, out string? value, out _) != ERROR_SUCCESS) return false;
            return string.Equals(value, exePath, StringComparison.OrdinalIgnoreCase);
        }
        finally { RegCloseKey(key); }
    }

    /// <summary>启用开机启动（键不存在则创建；已存在则覆盖）。</summary>
    public static void Enable(string exePath, string keyPath = DefaultKeyPath, string valueName = DefaultAppKey)
    {
        if (string.IsNullOrWhiteSpace(exePath))
            throw new ArgumentException(L10n.T("Msg_Autostart_EmptyExe"), nameof(exePath));

        int rc = RegCreateKeyEx(HKCU, keyPath, 0, IntPtr.Zero, 0, KEY_WRITE, IntPtr.Zero,
            out IntPtr key, out _);
        if (rc != ERROR_SUCCESS)
            throw new InvalidOperationException(L10n.F("Msg_Autostart_OpenKeyFailed", keyPath, rc));
        try
        {
            byte[] data = Encoding.Unicode.GetBytes(exePath + "\0");
            rc = RegSetValueEx(key, valueName, 0, REG_SZ, data, data.Length);
            if (rc != ERROR_SUCCESS)
                throw new InvalidOperationException(L10n.F("Msg_Autostart_WriteValueFailed", valueName, rc));
        }
        finally { RegCloseKey(key); }
    }

    /// <summary>禁用开机启动（值不存在时静默，幂等）。</summary>
    public static void Disable(string keyPath = DefaultKeyPath, string valueName = DefaultAppKey)
    {
        int rc = RegOpenKeyEx(HKCU, keyPath, 0, KEY_WRITE, out IntPtr key);
        if (rc != ERROR_SUCCESS) return; // 键不存在：视为已禁用
        try
        {
            rc = RegDeleteValue(key, valueName);
            if (rc != ERROR_SUCCESS && rc != ERROR_FILE_NOT_FOUND)
                throw new InvalidOperationException(L10n.F("Msg_Autostart_DeleteValueFailed", valueName, rc));
        }
        finally { RegCloseKey(key); }
    }

    private static int QueryStringValue(IntPtr key, string valueName, out string? value, out int type)
    {
        value = null;
        type = 0;

        // 第一次调用获取数据长度
        int cbData = 0;
        int rc = RegQueryValueEx(key, valueName, IntPtr.Zero, out _, null, ref cbData);
        if (rc != ERROR_SUCCESS) return rc;
        if (cbData == 0)
        {
            value = "";
            return ERROR_SUCCESS;
        }

        byte[] buffer = new byte[cbData];
        rc = RegQueryValueEx(key, valueName, IntPtr.Zero, out type, buffer, ref cbData);
        if (rc != ERROR_SUCCESS) return rc;

        if (type == REG_SZ || type == REG_EXPAND_SZ)
        {
            // 只解码注册表 API 实际返回的有效字节数 cbData（含结尾 NUL），
            // 不按单字节搜索 NUL——UTF-16LE 中 ASCII 字符的高字节即 0x00，会被误判为终止符。
            int validBytes = cbData;
            if (validBytes > buffer.Length) validBytes = buffer.Length; // 有效字节数不得超过缓冲区长度
            if (validBytes % 2 != 0) validBytes -= 1;                   // 保证 UTF-16LE 字节数完整（偶数）
            value = validBytes > 0
                ? Encoding.Unicode.GetString(buffer, 0, validBytes).TrimEnd('\0')
                : "";
        }
        return ERROR_SUCCESS;
    }
}
