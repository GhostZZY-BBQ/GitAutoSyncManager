using System.Net;
using System.Net.Sockets;
using System.Text;

namespace GasM.UpdateE2E;

/// <summary>
/// E2E 本地 HTTP 服务器：模拟 GitHub Releases API（releases/latest 元数据 + 资产下载）。
///
/// 采用 TcpListener + 手写 HTTP/1.1 响应（而非 HttpListener），原因：
///   - 需要精确控制“下载中断”失败注入：写部分字节后以 SO_LINGER(0) 发送 RST，确保客户端读取抛异常；
///   - 避免 HttpListener 的 URL ACL 依赖与中断行为不确定性。
///
/// 仅监听 127.0.0.1 临时端口；记录全部请求（方法/路径/时间）作为证据；不触碰正式更新源。
/// </summary>
internal sealed class LocalReleaseServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<string> _log = new();
    private readonly object _logLock = new();
    private volatile Config _config = new();

    public string BaseUrl { get; }
    public int Port { get; }

    public IReadOnlyList<string> RequestLog
    {
        get { lock (_logLock) return _log.ToArray(); }
    }

    public sealed class Config
    {
        public string ReleaseJson = "";
        public byte[] Zip = Array.Empty<byte>();

        /// <summary>&gt;=0：声明完整 Content-Length 后只写入该字节数便 RST，模拟下载中途被中断。</summary>
        public int TruncateAfterBytes = -1;
    }

    public LocalReleaseServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        BaseUrl = $"http://127.0.0.1:{Port}";
        Task.Run(AcceptLoop);
    }

    public void Configure(string releaseJson, byte[] zip, int truncateAfterBytes = -1)
        => _config = new Config { ReleaseJson = releaseJson, Zip = zip, TruncateAfterBytes = truncateAfterBytes };

    private void AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = _listener.AcceptTcpClient(); }
            catch { break; }
            _ = Task.Run(() => HandleClient(client));
        }
    }

    private void HandleClient(TcpClient client)
    {
        try
        {
            client.NoDelay = true;
            NetworkStream stream = client.GetStream();

            string? request = ReadRequest(stream);
            if (request is null)
            {
                TryClose(client);
                return;
            }

            string requestLine = request.Split("\r\n")[0];
            string[] parts = requestLine.Split(' ', 3);
            string method = parts.Length > 0 ? parts[0] : "?";
            string path = parts.Length > 1 ? parts[1] : "?";
            Log($"{DateTime.UtcNow:O} {method} {path}");

            Config cfg = _config;
            if (path.Contains("/releases/latest", StringComparison.OrdinalIgnoreCase))
            {
                SendFull(stream, 200, "application/json", Encoding.UTF8.GetBytes(cfg.ReleaseJson));
                TryClose(client);
            }
            else if (path.StartsWith("/dl/", StringComparison.OrdinalIgnoreCase))
            {
                if (cfg.TruncateAfterBytes >= 0)
                {
                    // 失败注入：声明完整长度，仅写部分字节，随后 RST —— 客户端读取必抛异常（模拟下载中断）
                    SendHeaders(stream, 200, "application/zip", cfg.Zip.Length);
                    int n = Math.Min(cfg.TruncateAfterBytes, cfg.Zip.Length);
                    if (n > 0)
                    {
                        stream.Write(cfg.Zip, 0, n);
                        stream.Flush();
                    }
                    Thread.Sleep(60); // 给客户端时间开始读取响应体
                    TryReset(client);
                }
                else
                {
                    SendFull(stream, 200, "application/zip", cfg.Zip);
                    TryClose(client);
                }
            }
            else
            {
                SendFull(stream, 404, "text/plain", Encoding.UTF8.GetBytes("not found"));
                TryClose(client);
            }
        }
        catch (Exception ex)
        {
            Log($"  [server] 连接处理异常: {ex.Message}");
            TryClose(client);
        }
    }

    /// <summary>读取请求头直至 \r\n\r\n（GET 无请求体）。</summary>
    private static string? ReadRequest(NetworkStream stream)
    {
        var buf = new List<byte>();
        int b;
        while ((b = stream.ReadByte()) != -1)
        {
            buf.Add((byte)b);
            if (buf.Count >= 4 &&
                buf[^4] == 13 && buf[^3] == 10 && buf[^2] == 13 && buf[^1] == 10)
                break;
        }
        return buf.Count == 0 ? null : Encoding.ASCII.GetString(buf.ToArray());
    }

    private static void SendHeaders(NetworkStream stream, int status, string contentType, long contentLength)
    {
        string header =
            $"HTTP/1.1 {status} {StatusText(status)}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {contentLength}\r\n" +
            "Connection: close\r\n" +
            "\r\n";
        byte[] bytes = Encoding.ASCII.GetBytes(header);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush();
    }

    private static void SendFull(NetworkStream stream, int status, string contentType, byte[] body)
    {
        SendHeaders(stream, status, contentType, body.Length);
        if (body.Length > 0)
        {
            stream.Write(body, 0, body.Length);
            stream.Flush();
        }
    }

    private static string StatusText(int status) => status switch
    {
        200 => "OK",
        404 => "Not Found",
        _ => "OK",
    };

    private static void TryClose(TcpClient client)
    {
        try { client.Close(); } catch { /* 忽略 */ }
    }

    /// <summary>SO_LINGER(0) 后关闭套接字：丢弃未发送数据并发 RST，确保客户端读取抛 IOException。</summary>
    private static void TryReset(TcpClient client)
    {
        try
        {
            client.Client.LingerState = new LingerOption(true, 0);
            client.Client.Close();
        }
        catch
        {
            TryClose(client);
        }
    }

    private void Log(string entry)
    {
        lock (_logLock) _log.Add(entry);
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { /* 忽略 */ }
        try { _listener.Stop(); } catch { /* 忽略 */ }
    }
}