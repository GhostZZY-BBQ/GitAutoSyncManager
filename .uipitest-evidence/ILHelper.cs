// 测试工件：读取任意进程令牌完整性级别（UIPI 对照实验用）。非 GasM 源码。
using System;
using System.Runtime.InteropServices;

public class ILHelper
{
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool GetTokenInformation(IntPtr TokenHandle, int TokenInformationClass, IntPtr TokenInformation, int TokenInformationLength, out int ReturnLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool ConvertSidToStringSid(IntPtr pSid, out string strSid);

    [DllImport("kernel32.dll")]
    public static extern bool CloseHandle(IntPtr hObject);

    // TokenIntegrityLevel = 25; TOKEN_QUERY = 0x0008; PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
    public static string GetIntegrityLevel(int pid)
    {
        IntPtr hProc = OpenProcess(0x1000, false, pid);
        if (hProc == IntPtr.Zero) return "OpenProcess-FAIL err=" + Marshal.GetLastWin32Error();
        IntPtr hToken;
        if (!OpenProcessToken(hProc, 0x0008, out hToken))
        {
            string e = "OpenProcessToken-FAIL err=" + Marshal.GetLastWin32Error();
            CloseHandle(hProc);
            return e;
        }
        int len = 0;
        GetTokenInformation(hToken, 25, IntPtr.Zero, 0, out len);
        IntPtr buf = Marshal.AllocHGlobal(len);
        string result;
        if (GetTokenInformation(hToken, 25, buf, len, out len))
        {
            // TOKEN_MANDATORY_LABEL { SID_AND_ATTRIBUTES Label; } —— offset 0 是指向 SID 的指针
            IntPtr psid = Marshal.ReadIntPtr(buf);
            string sidStr;
            if (ConvertSidToStringSid(psid, out sidStr))
            {
                string name;
                if (sidStr.StartsWith("S-1-16-"))
                {
                    int rid = int.Parse(sidStr.Substring(sidStr.LastIndexOf('-') + 1));
                    name = rid == 0 ? "Untrusted"
                         : rid == 4096 ? "Low"
                         : rid == 8192 ? "Medium"
                         : rid == 8448 ? "MediumPlus"
                         : rid == 12288 ? "High"
                         : rid == 16384 ? "System"
                         : "Other";
                }
                else name = "non-IL-sid";
                result = sidStr + " = " + name;
            }
            else result = "ConvertSid-FAIL";
        }
        else result = "GetTokenInformation-FAIL err=" + Marshal.GetLastWin32Error();
        Marshal.FreeHGlobal(buf);
        CloseHandle(hToken);
        CloseHandle(hProc);
        return result;
    }
}