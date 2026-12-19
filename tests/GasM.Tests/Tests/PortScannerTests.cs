using System.Net;
using System.Net.Sockets;
using GasM.Core.Net;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// PortScanner 测试：真实端口占用（TcpListener/UdpClient 绑定真实套接字），验证只读检测与属主进程识别。
/// 该模块的任何 API 都不得结束进程——本测试文件不包含也不会调用任何进程终止手段。
/// </summary>
public sealed class PortScannerTests : IDisposable
{
    private readonly List<IDisposable> _disposables = new();

    public void Dispose()
    {
        foreach (var d in _disposables) { try { d.Dispose(); } catch { } }
    }

    /// <summary>向系统申请一个临时端口并立即释放（用于断言"从未被监听"的端口）。</summary>
    private static int RentAndReleasePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    [Test]
    public async Task FindByPort_FindsBoundTcpPort_WithOwningProcess()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(); // 同步绑定，返回时套接字已进入 LISTEN
        _disposables.Add(listener);
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var scanner = new PortScanner();
        // 系统表为实时快照；容忍极短的可见性延迟
        IReadOnlyList<PortListenerInfo> found = Array.Empty<PortListenerInfo>();
        for (int i = 0; i < 50 && found.Count == 0; i++)
        {
            found = scanner.FindByPort(port);
            if (found.Count == 0) await Task.Delay(20);
        }

        Assert.NotEmpty(found);
        Assert.Equal(port, found[0].Port);
        Assert.Equal("TCP", found[0].Protocol);
        Assert.Equal(Environment.ProcessId, found[0].ProcessId);
        Assert.NotEmpty(found[0].ProcessName ?? "");
    }

    [Test]
    public async Task FindByPort_FindsBoundUdpPort()
    {
        var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        _disposables.Add(udp);
        int port = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;

        var scanner = new PortScanner();
        IReadOnlyList<PortListenerInfo> found = Array.Empty<PortListenerInfo>();
        for (int i = 0; i < 50 && found.Count == 0; i++)
        {
            found = scanner.FindByPort(port);
            if (found.Count == 0) await Task.Delay(20);
        }

        Assert.NotEmpty(found);
        Assert.Equal("UDP", found[0].Protocol);
        Assert.Equal(Environment.ProcessId, found[0].ProcessId);
    }

    [Test]
    public void IsPortFree_FalseForBoundPort_TrueForNeverBoundPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _disposables.Add(listener);
        int boundPort = ((IPEndPoint)listener.LocalEndpoint).Port;

        var scanner = new PortScanner();
        Assert.False(scanner.IsPortFree(boundPort), "已绑定端口应报告为占用");

        // 从未监听过的端口应报告为空闲（先确认它确实不在监听表中，排除环境噪声）
        int freePort = -1;
        for (int attempt = 0; attempt < 10; attempt++)
        {
            freePort = RentAndReleasePort();
            if (scanner.FindByPort(freePort).Count == 0) break;
        }
        Assert.True(scanner.IsPortFree(freePort), "未监听端口应报告为空闲");
    }

    [Test]
    public void ScanRange_CoversBoundPort_AndRejectsInvertedRangeWithoutThrowing()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _disposables.Add(listener);
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var scanner = new PortScanner();
        IReadOnlyList<PortListenerInfo> inRange = scanner.ScanRange(Math.Max(1, port - 16), port + 16);
        Assert.True(inRange.Any(x => x.Port == port), "扫描范围应覆盖已绑定端口");

        // 倒置范围：返回空集合，不抛异常
        Assert.Empty(scanner.ScanRange(port + 16, Math.Max(1, port - 16)));
    }

    [Test]
    public void DegeneratePorts_NeverThrow()
    {
        var scanner = new PortScanner();
        Assert.True(scanner.IsPortFree(0), "端口 0 不是有效监听端口，应报告空闲");
        Assert.True(scanner.IsPortFree(-1), "负端口应报告空闲且不抛异常");
        Assert.True(scanner.IsPortFree(70000), "超出范围端口应报告空闲且不抛异常");
        Assert.Empty(scanner.FindByPort(0));
        Assert.Empty(scanner.FindByPort(-5));
    }

    [Test]
    public void ResolveProcess_KnowsCurrentProcess_ReturnsNullForImpossiblePid()
    {
        ProcessInfo? self = PortScanner.ResolveProcess(Environment.ProcessId);
        Assert.NotNull(self);
        Assert.Equal(Environment.ProcessId, self!.ProcessId);
        Assert.NotEmpty(self.ProcessName);

        Assert.Null(PortScanner.ResolveProcess(0));
        Assert.Null(PortScanner.ResolveProcess(-1));
    }
}