using System.Runtime.CompilerServices;
using System.Text;
using GasM.Core.Update;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// 更新包下载器测试：注入 HttpMessageHandler 提供真实响应/异常，
/// 覆盖成功+进度、大小不符、流中断、磁盘失败、超时、调用方取消、HTTP 错误七条分支。
/// 验证失败分类准确、.part 临时文件不留残留、调用方取消原样传播。
/// </summary>
public sealed class UpdateDownloaderTests : IDisposable
{
    // 测试框架对每个类复用同一实例：各测试方法必须使用独立沙盒目录，
    // 否则上一个测试留下的文件/目录（如 DiskFailure 的 .part 目录）会污染后续测试。
    // 用 [CallerMemberName] 按调用方（测试方法名）自动隔离子目录，无需各测试手动建目录。
    private readonly string _root;
    private readonly Dictionary<string, string> _sandboxByCaller = new();

    public UpdateDownloaderTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "gasM-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    /// <summary>每个调用方（测试方法）用独立子目录，避免共享目录导致的文件/目录串扰。</summary>
    private string Target(string name, [CallerMemberName] string caller = "")
    {
        if (!_sandboxByCaller.TryGetValue(caller, out string? dir))
        {
            dir = Path.Combine(_root, caller);
            Directory.CreateDirectory(dir);
            _sandboxByCaller[caller] = dir;
        }
        return Path.Combine(dir, name);
    }

    [Test]
    public async Task Download_Success_ReportsProgress_AndLeavesNoPartFile()
    {
        byte[] payload = Encoding.UTF8.GetBytes("hello world"); // 11 字节
        var progress = new ListProgress();
        using var downloader = new UpdateDownloader(new StubHandler(_ =>
            Response(new StreamContent(new MemoryStream(payload)))));

        UpdateDownloadResult result = await downloader.DownloadAsync(
            "http://local.test/a.bin", Target("a.bin"), expectedSizeBytes: payload.Length, progress);

        Assert.Equal(UpdateDownloadOutcome.Success, result.Outcome, result.ErrorDetail);
        Assert.NotNull(result.FilePath);
        Assert.Equal((long)payload.Length, result.BytesReceived);
        Assert.True(File.Exists(result.FilePath!), "目标文件应已落盘");
        Assert.True(payload.SequenceEqual(File.ReadAllBytes(result.FilePath!)), "下载内容应与原始 payload 一致");
        Assert.False(File.Exists(result.FilePath + ".part"), ".part 临时文件应已被原子改名清理");
        Assert.True(progress.Items.Count >= 1, "应至少报告一次进度");
        UpdateDownloadProgress last = progress.Items[^1];
        Assert.Equal((long)payload.Length, last.ReceivedBytes);
        Assert.Equal((long?)payload.Length, last.TotalBytes);
        Assert.NotNull(last.Eta, "完成时剩余时间应为 0");
        Assert.Equal(TimeSpan.Zero, last.Eta!.Value);
    }

    [Test]
    public async Task Download_SizeMismatch_FailsAndCleansPart()
    {
        byte[] payload = Encoding.UTF8.GetBytes("0123456789");
        using var downloader = new UpdateDownloader(new StubHandler(_ =>
            Response(new StreamContent(new MemoryStream(payload)))));

        UpdateDownloadResult result = await downloader.DownloadAsync(
            "http://local.test/a.bin", Target("a.bin"), expectedSizeBytes: payload.Length + 5);

        Assert.Equal(UpdateDownloadOutcome.SizeMismatch, result.Outcome);
        Assert.NotNull(result.ErrorDetail);
        Assert.Contains("大小与声明不符", result.ErrorDetail ?? "");
        Assert.Null(result.FilePath);
        Assert.False(File.Exists(Target("a.bin")), "大小不符时不得留下目标文件");
        Assert.False(File.Exists(Target("a.bin") + ".part"), "大小不符时 .part 必须清理");
    }

    [Test]
    public async Task Download_StreamInterrupted_ClassifiedAsNetworkError()
    {
        byte[] payload = Encoding.UTF8.GetBytes("partial-data");
        using var downloader = new UpdateDownloader(new StubHandler(_ =>
            Response(new StreamContent(new InterruptAfterFirstReadStream(payload)))));

        UpdateDownloadResult result = await downloader.DownloadAsync(
            "http://local.test/a.bin", Target("a.bin"), expectedSizeBytes: null);

        Assert.Equal(UpdateDownloadOutcome.NetworkError, result.Outcome, "传输中断必须归类为网络错误而非成功");
        Assert.Contains("下载中断", result.ErrorDetail ?? "");
        Assert.True(result.BytesReceived > 0, "应记录中断前已接收字节");
        Assert.False(File.Exists(Target("a.bin")));
        Assert.False(File.Exists(Target("a.bin") + ".part"));
    }

    [Test]
    public async Task Download_DiskFailure_ClassifiedAsDiskError()
    {
        // .part 路径被同名目录占据 → FileStream 创建必然失败（确定性磁盘/路径故障）
        Directory.CreateDirectory(Target("a.bin.part"));
        using var downloader = new UpdateDownloader(new StubHandler(_ =>
            Response(new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes("data"))))));

        UpdateDownloadResult result = await downloader.DownloadAsync(
            "http://local.test/a.bin", Target("a.bin"), expectedSizeBytes: null);

        Assert.Equal(UpdateDownloadOutcome.DiskError, result.Outcome);
        Assert.NotNull(result.ErrorDetail);
    }

    [Test]
    public async Task Download_Timeout_ClassifiedAsNetworkError_NeverThrows()
    {
        // 服务器迟迟不响应：SendAsync 一直等待，直到 HttpClient 超时取消请求令牌。
        // 这是真实的超时路径（依赖 HttpClient.Timeout 生效），验证分类为网络错误且绝不抛异常。
        using var downloader = new UpdateDownloader(new TimeoutHandler(), timeout: TimeSpan.FromMilliseconds(400));

        UpdateDownloadResult result = await downloader.DownloadAsync(
            "http://local.test/a.bin", Target("a.bin"), expectedSizeBytes: null);

        Assert.Equal(UpdateDownloadOutcome.NetworkError, result.Outcome);
        Assert.Contains("超时", result.ErrorDetail ?? "");
        Assert.Null(result.FilePath);
    }

    [Test]
    public async Task Download_CallerCancellation_PropagatesAsOperationCanceled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using var downloader = new UpdateDownloader(new StubHandler(_ =>
            Response(new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes("x"))))));

        try
        {
            await downloader.DownloadAsync("http://local.test/a.bin", Target("a.bin"), null, null, cts.Token);
            throw new AssertionException("调用方取消必须原样抛出 OperationCanceledException");
        }
        catch (OperationCanceledException)
        {
            // 期望行为：与 GitHubUpdateChecker 约定一致，调用方取消向上传播
        }
        Assert.False(File.Exists(Target("a.bin")));
    }

    [Test]
    public async Task Download_HttpError_ClassifiedAsNetworkError()
    {
        using var downloader = new UpdateDownloader(new StubHandler(_ =>
            new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError)));

        UpdateDownloadResult result = await downloader.DownloadAsync(
            "http://local.test/a.bin", Target("a.bin"), expectedSizeBytes: null);

        Assert.Equal(UpdateDownloadOutcome.NetworkError, result.Outcome);
        Assert.Contains("500", result.ErrorDetail ?? "");
    }

    [Test]
    public async Task Download_EmptyUrl_FailsFast()
    {
        using var downloader = new UpdateDownloader(new StubHandler(_ => throw new InvalidOperationException("不应发起请求")));
        UpdateDownloadResult result = await downloader.DownloadAsync("", Target("a.bin"), null);
        Assert.Equal(UpdateDownloadOutcome.NetworkError, result.Outcome);
    }

    // ---------- 测试替身 ----------

    private static HttpResponseMessage Response(HttpContent content) =>
        new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _reply;
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> reply) => _reply = reply;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_reply(request));
    }

    /// <summary>模拟服务器无响应：SendAsync 一直等待，直到 HttpClient 超时取消 cancellationToken。</summary>
    private sealed class TimeoutHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        }
    }

    /// <summary>第一次读取返回全部数据，第二次读取抛 IOException（模拟传输中断）。</summary>
    private sealed class InterruptAfterFirstReadStream : Stream
    {
        private readonly byte[] _data;
        private int _pos;
        public InterruptAfterFirstReadStream(byte[] data) => _data = data;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _data.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (_pos >= _data.Length)
                throw new IOException("The connection was reset (simulated interruption)");
            int n = Math.Min(count, _data.Length - _pos);
            Array.Copy(_data, _pos, buffer, offset, n);
            _pos += n;
            return Task.FromResult(n);
        }
    }

    private sealed class ListProgress : IProgress<UpdateDownloadProgress>
    {
        public List<UpdateDownloadProgress> Items { get; } = new();
        public void Report(UpdateDownloadProgress value) => Items.Add(value);
    }
}
