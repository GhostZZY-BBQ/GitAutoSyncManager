using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace GasM.Core.Net;

/// <summary>本机监听信息（只读诊断数据，不包含任何控制操作）。</summary>
/// <param name="Port">端口号。</param>
/// <param name="Protocol">协议名（"TCP" 或 "UDP"）。</param>
/// <param name="LocalAddress">本地监听地址。</param>
/// <param name="ProcessId">属主进程 ID；系统未提供时为 null。</param>
/// <param name="ProcessName">属主进程名；无法解析时为 null。</param>
public sealed record PortListenerInfo(
    int Port,
    string Protocol,
    string LocalAddress,
    int? ProcessId,
    string? ProcessName);

/// <summary>进程信息（只读）。</summary>
public sealed record ProcessInfo(int ProcessId, string ProcessName);

/// <summary>
/// 本机端口占用检测（独立、可复用、只读模块）：
/// <para>
/// 检测来源为两层合并、互为补充：
/// 1. 托管 IPGlobalProperties.GetActiveTcpListeners / GetActiveUdpListeners——始终可用，保证占用检测的完整性（不含进程 ID）；
/// 2. 原生 GetExtendedTcpTable / GetExtendedUdpTable 的 OWNER_PID 变体——提供属主进程 ID。
/// </para>
/// <para>
/// 注意：TCP_TABLE_CLASS 枚举值在新版 SDK 中重排过（旧版 4=OWNER_PID_LISTENER；
/// 新版 3=OWNER_PID_LISTENER、4=OWNER_PID_CONNECTIONS、5=OWNER_PID_ALL，见 iprtrmib.h 文档），
/// 不同 Windows 版本上语义不同。因此原生查询按候选类值依次尝试，并以三层防御保证只采纳可信数据：
/// ① 缓冲区边界检查（行距与预期不符即拒绝，含上下两个方向）；
/// ② 行级过滤（TCP 仅 MIB_TCP_STATE_LISTEN；PID 必须存活或为 0）；
/// ③ 附加时按 (本地地址, 端口) 键与托管视图匹配——键对不上的原生记录（无论来源如何）一律不生效。
/// 托管视图始终全量保留：原生数据只用于富化进程 ID，绝不减少检测到的监听。
/// UDP_TABLE_CLASS 枚举值在各代 Windows 上未变（OWNER_PID=1）。
/// </para>
/// <para>
/// <b>本模块只读取系统状态，绝不结束进程、释放端口或执行任何控制操作</b>——
/// 占用端口被如实报告，后续处置（换端口、提示用户等）由调用方决定。
/// 零第三方依赖：仅 BCL + 系统 iphlapi.dll。
/// </para>
/// </summary>
public sealed class PortScanner
{
    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const uint TcpStateListen = 2;          // MIB_TCP_STATE_LISTEN
    private const int UdpTableOwnerPid = 1;         // UDP_TABLE_OWNER_PID（枚举值跨 Windows 世代未变）
    private const int ErrorInsufficientBuffer = 122;
    private const int InitialTableSize = 64 * 1024;

    /// <summary>
    /// TCP 监听表候选类值（覆盖两代 TCP_TABLE_CLASS 枚举）：
    /// 新版：3=OWNER_PID_LISTENER、4=OWNER_PID_CONNECTIONS、5=OWNER_PID_ALL；
    /// 旧版：4=OWNER_PID_LISTENER、1=OWNER_PID。
    /// 依次尝试，解析结果经托管视图校验后采纳第一个可用者。
    /// </summary>
    private static readonly int[] TcpListenerCandidateClasses = { 3, 4, 1, 5 };

    private delegate int TableCall(IntPtr table, ref int bufLen);

    /// <summary>本机全部 TCP/UDP 监听（TCP 在前，按端口升序）。</summary>
    public IReadOnlyList<PortListenerInfo> GetListeners()
    {
        var list = new List<PortListenerInfo>();
        list.AddRange(GetTcpListeners());
        list.AddRange(GetUdpListeners());

        // 补全进程名（按 pid 缓存，避免重复查询）
        var nameCache = new Dictionary<int, string?>();
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].ProcessId is not int pid) continue;
            if (!nameCache.TryGetValue(pid, out string? name))
            {
                name = ResolveProcess(pid)?.ProcessName;
                nameCache[pid] = name;
            }
            if (name != null) list[i] = list[i] with { ProcessName = name };
        }

        return list
            .OrderByDescending(x => x.Protocol == "TCP")
            .ThenBy(x => x.Port)
            .ToList();
    }

    /// <summary>指定端口上的全部监听（TCP+UDP）。</summary>
    public IReadOnlyList<PortListenerInfo> FindByPort(int port)
    {
        if (port < 1 || port > 65535) return Array.Empty<PortListenerInfo>();
        return GetListeners().Where(x => x.Port == port).ToList();
    }

    /// <summary>端口是否空闲（无 TCP 且无 UDP 监听）。</summary>
    public bool IsPortFree(int port) => FindByPort(port).Count == 0;

    /// <summary>扫描闭区间 [start, end] 内的监听；无效范围返回空集合，不抛异常。</summary>
    public IReadOnlyList<PortListenerInfo> ScanRange(int startPortInclusive, int endPortInclusive)
    {
        if (startPortInclusive < 1 || endPortInclusive > 65535 || endPortInclusive < startPortInclusive)
            return Array.Empty<PortListenerInfo>();
        return GetListeners().Where(x => x.Port >= startPortInclusive && x.Port <= endPortInclusive).ToList();
    }

    /// <summary>按 PID 解析进程信息（只读）；进程不存在或 PID 非法时返回 null，不抛异常。</summary>
    public static ProcessInfo? ResolveProcess(int processId)
    {
        if (processId <= 0) return null;
        try
        {
            using Process p = Process.GetProcessById(processId);
            return new ProcessInfo(processId, p.ProcessName);
        }
        catch (ArgumentException) { return null; } // 进程不存在或已退出
        catch (Exception) { return null; }         // 访问被拒等——诊断绝不抛出
    }

    // ---------- TCP：托管检测 + 原生 PID 富化 ----------

    private static List<PortListenerInfo> GetTcpListeners()
    {
        var managed = GetTcpListenersManaged();
        var native = CollectNativeTcpListeners();
        if (managed.Count == 0)
            return native.Count > 0 ? native : managed.ToList();
        return AttachPids(managed, native);
    }

    private static List<PortListenerInfo> CollectNativeTcpListeners()
    {
        var accepted = new List<PortListenerInfo>();
        foreach (int family in new[] { AfInet, AfInet6 })
        {
            foreach (int cls in TcpListenerCandidateClasses)
            {
                List<NativeRow>? rows = ReadNativeTcpTable(family, cls);
                if (rows == null) continue;
                var listeners = rows
                    .Where(r => r.State == TcpStateListen && (r.Pid == 0 || ResolveProcess((int)r.Pid) != null))
                    .ToList();
                if (listeners.Count == 0) continue;
                accepted.AddRange(listeners.Select(r => new PortListenerInfo(
                    r.Port, "TCP", r.Address, r.Pid == 0 ? null : (int)r.Pid, null)));
                break; // 该协议族已有可用数据源，无需再试其余候选
            }
        }
        return accepted;
    }

    // ---------- UDP：托管检测 + 原生 PID 富化 ----------

    private static List<PortListenerInfo> GetUdpListeners()
    {
        var managed = GetUdpListenersManaged();
        var native = CollectNativeUdpListeners();
        if (managed.Count == 0)
            return native.Count > 0 ? native : managed.ToList();
        return AttachPids(managed, native);
    }

    private static List<PortListenerInfo> CollectNativeUdpListeners()
    {
        var accepted = new List<PortListenerInfo>();
        foreach (int family in new[] { AfInet, AfInet6 })
        {
            List<NativeRow>? rows = ReadNativeUdpTable(family);
            if (rows == null) continue;
            var listeners = rows
                .Where(r => r.Pid == 0 || ResolveProcess((int)r.Pid) != null)
                .ToList();
            if (listeners.Count == 0) continue;
            accepted.AddRange(listeners.Select(r => new PortListenerInfo(
                r.Port, "UDP", r.Address, r.Pid == 0 ? null : (int)r.Pid, null)));
        }
        return accepted;
    }

    // ---------- 校验与合并 ----------

    /// <summary>把原生进程 ID 按 (本地地址, 端口) 附加到托管条目上；托管条目始终全量保留。</summary>
    private static List<PortListenerInfo> AttachPids(IReadOnlyList<PortListenerInfo> managed, IReadOnlyList<PortListenerInfo> native)
    {
        var pidByKey = new Dictionary<(string Address, int Port), int>();
        foreach (var n in native)
        {
            if (n.ProcessId is int pid)
                pidByKey.TryAdd((n.LocalAddress, n.Port), pid);
        }
        var result = new List<PortListenerInfo>(managed.Count);
        foreach (var m in managed)
        {
            result.Add(pidByKey.TryGetValue((m.LocalAddress, m.Port), out int pid)
                ? m with { ProcessId = pid }
                : m);
        }
        return result;
    }

    /// <summary>原生表行（地址已格式化，端口已转主机序）。</summary>
    private sealed record NativeRow(string Address, int Port, uint State, uint Pid);

    // ---------- 原生表查询 ----------

    private static List<NativeRow>? ReadNativeTcpTable(int family, int tableClass)
    {
        IntPtr buf = CallTable(
            (IntPtr p, ref int len) => GetExtendedTcpTable(p, ref len, false, family, tableClass, 0),
            InitialTableSize, out int bufLen);
        if (buf == IntPtr.Zero) return null;
        try
        {
            int count = Marshal.ReadInt32(buf);
            if (count < 0 || count > 100_000) return null; // 防御：表头异常
            int rowSize = family == AfInet
                ? Marshal.SizeOf<MIB_TCPROW_OWNER_PID>()
                : Marshal.SizeOf<MIB_TCP6ROW_OWNER_PID>();
            if ((long)4 + (long)count * rowSize > bufLen) return null; // 防御 1：缓冲区装不下「count × 预期行距」→ 实际行距更大或表头异常
            if ((long)4 + (long)count * rowSize + 64 < bufLen) return null; // 防御 2：缓冲区远超预期（实际行距明显大于预期，如个别 build 的 UDPv6 布局异常）→ 拒绝错配解析
            var rows = new List<NativeRow>(count);
            long offset = buf.ToInt64() + 4;
            for (int i = 0; i < count; i++)
            {
                if (family == AfInet)
                {
                    MIB_TCPROW_OWNER_PID row = Marshal.PtrToStructure<MIB_TCPROW_OWNER_PID>(new IntPtr(offset));
                    offset += rowSize;
                    rows.Add(new NativeRow(FormatIPv4(row.LocalAddr), HostPort(row.LocalPort), row.State, row.OwningPid));
                }
                else
                {
                    MIB_TCP6ROW_OWNER_PID row = Marshal.PtrToStructure<MIB_TCP6ROW_OWNER_PID>(new IntPtr(offset));
                    offset += rowSize;
                    rows.Add(new NativeRow(FormatIPv6(row.LocalAddr), HostPort(row.LocalPort), row.State, row.OwningPid));
                }
            }
            return rows;
        }
        catch { return null; } // 封送/解析异常：视为该候选不可用，交由调用方回退
        finally { Marshal.FreeHGlobal(buf); }
    }

    private static List<NativeRow>? ReadNativeUdpTable(int family)
    {
        IntPtr buf = CallTable(
            (IntPtr p, ref int len) => GetExtendedUdpTable(p, ref len, false, family, UdpTableOwnerPid, 0),
            InitialTableSize, out int bufLen);
        if (buf == IntPtr.Zero) return null;
        try
        {
            int count = Marshal.ReadInt32(buf);
            if (count < 0 || count > 100_000) return null;
            int rowSize = family == AfInet
                ? Marshal.SizeOf<MIB_UDPROW_OWNER_PID>()
                : Marshal.SizeOf<MIB_UDP6ROW_OWNER_PID>();
            if ((long)4 + (long)count * rowSize > bufLen) return null;
            if ((long)4 + (long)count * rowSize + 64 < bufLen) return null;
            var rows = new List<NativeRow>(count);
            long offset = buf.ToInt64() + 4;
            for (int i = 0; i < count; i++)
            {
                if (family == AfInet)
                {
                    MIB_UDPROW_OWNER_PID row = Marshal.PtrToStructure<MIB_UDPROW_OWNER_PID>(new IntPtr(offset));
                    offset += rowSize;
                    rows.Add(new NativeRow(FormatIPv4(row.LocalAddr), HostPort(row.LocalPort), 0, row.OwningPid));
                }
                else
                {
                    MIB_UDP6ROW_OWNER_PID row = Marshal.PtrToStructure<MIB_UDP6ROW_OWNER_PID>(new IntPtr(offset));
                    offset += rowSize;
                    rows.Add(new NativeRow(FormatIPv6(row.LocalAddr), HostPort(row.LocalPort), 0, row.OwningPid));
                }
            }
            return rows;
        }
        catch { return null; }
        finally { Marshal.FreeHGlobal(buf); }
    }

    /// <summary>带缓冲区自动扩容（ERROR_INSUFFICIENT_BUFFER）的原生表调用；失败返回 IntPtr.Zero，成功时调用方必须 FreeHGlobal。finalSize 输出实际缓冲区长度。</summary>
    private static IntPtr CallTable(TableCall call, int initialSize, out int finalSize)
    {
        int size = initialSize;
        IntPtr buf = Marshal.AllocHGlobal(size);
        int rv;
        try
        {
            rv = call(buf, ref size);
            if (rv == ErrorInsufficientBuffer)
            {
                Marshal.FreeHGlobal(buf);
                buf = Marshal.AllocHGlobal(size); // size 已被 API 回写为所需长度
                rv = call(buf, ref size);
            }
        }
        catch
        {
            // P/Invoke 层异常（封送失败等）：视为失败，交由调用方回退
            try { Marshal.FreeHGlobal(buf); } catch { }
            finalSize = 0;
            return IntPtr.Zero;
        }
        if (rv != 0)
        {
            try { Marshal.FreeHGlobal(buf); } catch { }
            finalSize = 0;
            return IntPtr.Zero;
        }
        finalSize = size;
        return buf;
    }

    // ---------- 托管回退（无进程 ID，永远可用） ----------

    private static List<PortListenerInfo> GetTcpListenersManaged()
    {
        try
        {
            return IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                .Select(ep => new PortListenerInfo(ep.Port, "TCP", ep.Address.ToString(), null, null))
                .ToList();
        }
        catch { return new List<PortListenerInfo>(); }
    }

    private static List<PortListenerInfo> GetUdpListenersManaged()
    {
        try
        {
            return IPGlobalProperties.GetIPGlobalProperties().GetActiveUdpListeners()
                .Select(ep => new PortListenerInfo(ep.Port, "UDP", ep.Address.ToString(), null, null))
                .ToList();
        }
        catch { return new List<PortListenerInfo>(); }
    }

    // ---------- 解析辅助 ----------

    /// <summary>端口由网络字节序转主机字节序。</summary>
    private static int HostPort(uint networkOrder) => (int)(((networkOrder & 0xFF) << 8) | ((networkOrder >> 8) & 0xFF));

    private static string FormatIPv4(uint networkOrder)
    {
        try { return new IPAddress(BitConverter.GetBytes(networkOrder)).ToString(); }
        catch { return "0.0.0.0"; }
    }

    private static string FormatIPv6(byte[] address)
    {
        try { return new IPAddress(address).ToString(); }
        catch { return "[::]"; }
    }

    // ---------- Win32 互操作 ----------
    // 行结构体布局均与 Microsoft 文档（tcpmib.h / udpmib.h）一致：
    // MIB_TCPROW_OWNER_PID = {State, LocalAddr, LocalPort, RemoteAddr, RemotePort, OwningPid}（24 字节）
    // MIB_TCP6ROW_OWNER_PID = {LocalAddr[16], LocalScopeId, LocalPort, RemoteAddr[16], RemoteScopeId, RemotePort, State, OwningPid}（56 字节）
    // MIB_UDPROW_OWNER_PID = {LocalAddr, LocalPort, OwningPid}（12 字节，无 State）
    // MIB_UDP6ROW_OWNER_PID = {LocalAddr[16], LocalScopeId, LocalPort, OwningPid}（28 字节）

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCPROW_OWNER_PID
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
        public uint OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCP6ROW_OWNER_PID
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] LocalAddr;
        public uint LocalScopeId;
        public uint LocalPort;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] RemoteAddr;
        public uint RemoteScopeId;
        public uint RemotePort;
        public uint State;
        public uint OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_UDPROW_OWNER_PID
    {
        public uint LocalAddr;
        public uint LocalPort;
        public uint OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_UDP6ROW_OWNER_PID
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] LocalAddr;
        public uint LocalScopeId;
        public uint LocalPort;
        public uint OwningPid;
    }

    [DllImport("iphlpapi.dll")]
    private static extern int GetExtendedTcpTable(
        IntPtr pTcpTable, ref int dwOutBufLen, bool bOrder, int af, int tableClass, uint reserved);

    [DllImport("iphlpapi.dll")]
    private static extern int GetExtendedUdpTable(
        IntPtr pUdpTable, ref int dwOutBufLen, bool bOrder, int af, int tableClass, uint reserved);
}
