using System.Globalization;
using System.Text;
using GasM.Core.Update;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// 更新检测模块测试：版本解析/比较为纯逻辑；网络路径用注入的 HttpMessageHandler 提供真实响应，
/// 覆盖成功/404/断网/坏 JSON/5xx 五条分支——验证"任何失败都以结果返回，绝不抛异常"。
/// </summary>
public sealed class UpdateCheckerTests
{
    private static UpdateVersion V(string text)
    {
        Assert.True(UpdateVersion.TryParse(text, out UpdateVersion v), $"版本解析失败: {text}");
        return v;
    }

    // ---------- UpdateVersion ----------

    [Test]
    public void UpdateVersion_TryParse_AcceptsCommonFormats()
    {
        UpdateVersion v1 = V("1.2.3");
        Assert.Equal(1, v1.Major);
        Assert.Equal(2, v1.Minor);
        Assert.Equal(3, v1.Patch);
        Assert.Null(v1.Prerelease);

        UpdateVersion v2 = V("v1.2.3"); // GitHub tag 常带 v 前缀
        Assert.Equal(v1, v2);

        UpdateVersion v3 = V("1.2"); // 省略 patch
        Assert.Equal(0, v3.Patch);

        UpdateVersion v4 = V("1.0.0-beta.1");
        Assert.Equal("beta.1", v4.Prerelease);
    }

    [Test]
    public void UpdateVersion_TryParse_RejectsInvalid()
    {
        Assert.False(UpdateVersion.TryParse(null, out _));
        Assert.False(UpdateVersion.TryParse("", out _));
        Assert.False(UpdateVersion.TryParse("abc", out _));
        Assert.False(UpdateVersion.TryParse("1.2.3.4", out _));
        Assert.False(UpdateVersion.TryParse("-1.0.0", out _));
        Assert.False(UpdateVersion.TryParse("1.2.x", out _));
    }

    [Test]
    public void UpdateVersion_Compare_FollowsSemVerOrdering()
    {
        Assert.True(V("1.0.0").CompareTo(V("1.0.1")) < 0);
        Assert.True(V("1.0.9").CompareTo(V("1.1.0")) < 0);
        Assert.True(V("1.9.9").CompareTo(V("2.0.0")) < 0);
        Assert.Equal(0, V("1.2.3").CompareTo(V("v1.2.3")));
        Assert.True(V("1.0.0-alpha").CompareTo(V("1.0.0")) < 0, "预发布版本应低于正式版");
        Assert.True(V("1.0.0-alpha").CompareTo(V("1.0.0-beta")) < 0);
        Assert.True(V("2.0.0").CompareTo(V("1.9.9")) > 0);
    }

    // ---------- Release JSON 解析（真实解析逻辑，不走网络） ----------

    [Test]
    public void Parser_ExtractsReleaseFields()
    {
        const string json = """
        {
          "tag_name": "v2.1.0",
          "name": "GitAutoSyncManager 2.1.0",
          "body": "Release notes",
          "published_at": "2026-01-02T03:04:05Z",
          "prerelease": false,
          "html_url": "https://github.com/o/r/releases/tag/v2.1.0",
          "assets": [
            { "name": "notes.txt", "size": 12, "browser_download_url": "https://example.com/notes.txt" },
            { "name": "app.exe", "size": 45678, "browser_download_url": "https://example.com/app.exe" }
          ]
        }
        """;
        bool ok = UpdateReleaseParser.TryParse(json, out UpdateReleaseInfo? info, out string? error);
        Assert.True(ok, error ?? "");
        Assert.NotNull(info);
        Assert.Equal(2, info!.Version.Major);
        Assert.Equal(1, info.Version.Minor);
        Assert.Equal("v2.1.0", info.TagName);
        Assert.Equal("GitAutoSyncManager 2.1.0", info.ReleaseName);
        Assert.Equal("Release notes", info.Body);
        Assert.False(info.Prerelease);
        Assert.Equal("https://github.com/o/r/releases/tag/v2.1.0", info.HtmlUrl);
        Assert.Equal("https://example.com/app.exe", info.DownloadAssetUrl, "应优先选择可执行安装资源");
        Assert.Equal("app.exe", info.DownloadAssetName, "应记录所选资源的文件名");
        Assert.Equal(45678L, info.DownloadAssetSizeBytes, "应记录所选资源的声明大小");
        Assert.NotNull(info.PublishedAt);
    }

    [Test]
    public void Parser_RejectsMalformedOrIncompleteJson()
    {
        Assert.False(UpdateReleaseParser.TryParse("{not json", out _, out _));
        Assert.False(UpdateReleaseParser.TryParse("{}", out _, out _), "缺少 tag_name 应视为无效");
        Assert.False(UpdateReleaseParser.TryParse("""{"tag_name":"abc"}""", out _, out _), "tag 不含版本号应视为无效");
    }

    // ---------- GitHubUpdateChecker 端到端（注入 handler，无真实网络） ----------

    [Test]
    public async Task CheckLatest_ReturnsSuccess_WhenFeedReturnsRelease()
    {
        const string json = """
        {"tag_name":"v9.9.9","name":"x","body":"notes","published_at":"2026-01-01T00:00:00Z",
         "prerelease":false,"html_url":"https://github.com/o/r/releases/tag/v9.9.9","assets":[]}
        """;
        var checker = new GitHubUpdateChecker("GhostZZY-BBQ", "GitAutoSyncManager", handler: new StubHandler(req =>
        {
            string uri = req.RequestUri!.ToString();
            Assert.Contains("api.github.com/repos/GhostZZY-BBQ/GitAutoSyncManager/releases/latest", uri);
            Assert.True(req.Headers.UserAgent.ToString().Length > 0, "GitHub API 要求 User-Agent 请求头");
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        }));

        UpdateCheckResult result = await checker.CheckLatestAsync();
        Assert.Equal(UpdateCheckOutcome.Success, result.Outcome);
        Assert.NotNull(result.Release);
        Assert.True(result.IsUpdateAvailable(V("1.0.0")));
        Assert.False(result.IsUpdateAvailable(V("9.9.9")), "已是最新时不应报告有更新");
        Assert.False(result.IsUpdateAvailable(V("10.0.0")));
    }

    [Test]
    public async Task CheckLatest_ReturnsNotFound_WhenFeedReturns404()
    {
        var checker = new GitHubUpdateChecker("o", "r", handler: new StubHandler(_ =>
            new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)));

        UpdateCheckResult result = await checker.CheckLatestAsync();
        Assert.Equal(UpdateCheckOutcome.NotFound, result.Outcome, "GitHub 无发布时返回 404，应归类为 NotFound 而非错误");
        Assert.Null(result.Release);
        Assert.False(result.IsUpdateAvailable(V("0.0.1")));
    }

    [Test]
    public async Task CheckLatest_ReturnsNetworkError_WhenRequestFails_NeverThrows()
    {
        var checker = new GitHubUpdateChecker("o", "r", handler: new StubHandler(_ =>
            throw new HttpRequestException("simulated network down")));

        UpdateCheckResult result = await checker.CheckLatestAsync();
        Assert.Equal(UpdateCheckOutcome.NetworkError, result.Outcome);
        Assert.NotNull(result.ErrorDetail);
        Assert.Null(result.Release);
    }

    [Test]
    public async Task CheckLatest_ReturnsParseError_WhenBodyIsNotValidReleaseJson()
    {
        var checker = new GitHubUpdateChecker("o", "r", handler: new StubHandler(_ =>
            new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("<html>gateway junk</html>", Encoding.UTF8, "text/html"),
            }));

        UpdateCheckResult result = await checker.CheckLatestAsync();
        Assert.Equal(UpdateCheckOutcome.ParseError, result.Outcome);
        Assert.Null(result.Release);
    }

    [Test]
    public async Task CheckLatest_ReturnsHttpError_ForServerFailure()
    {
        var checker = new GitHubUpdateChecker("o", "r", handler: new StubHandler(_ =>
            new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError)));

        UpdateCheckResult result = await checker.CheckLatestAsync();
        Assert.Equal(UpdateCheckOutcome.HttpError, result.Outcome);
        Assert.Null(result.Release);
    }

    // ---------- 失败诊断（结构化保留 HTTP 状态/速率限制/Retry-After/错误类别，供日志与退避决策） ----------

    [Test]
    public async Task CheckLatest_CapturesRetryAfter_And_ClassifiesRateLimited_When429()
    {
        var checker = new GitHubUpdateChecker("o", "r", handler: new StubHandler(_ =>
        {
            HttpResponseMessage resp = new HttpResponseMessage((System.Net.HttpStatusCode)429)
            {
                Content = new StringContent("""{"message":"You have exceeded a secondary rate limit."}""", Encoding.UTF8, "application/json"),
            };
            resp.Headers.TryAddWithoutValidation("Retry-After", "120");
            return resp;
        }));

        UpdateCheckResult result = await checker.CheckLatestAsync();
        Assert.Equal(UpdateCheckOutcome.HttpError, result.Outcome);
        UpdateCheckDiagnostics? d = result.Diagnostics;
        Assert.NotNull(d, "失败应携带结构化诊断");
        Assert.Equal<int?>(429, d!.HttpStatusCode);
        Assert.Equal<int?>(120, d.RetryAfterSeconds);
        Assert.Equal(UpdateFailureKind.RateLimited, d.FailureKind, "429 应判定为速率限制");
        Assert.Contains("secondary rate limit", d.ServerMessage ?? "");
    }

    [Test]
    public async Task CheckLatest_CapturesRateLimitHeaders_And_ClassifiesRateLimited_When403QuotaExhausted()
    {
        var checker = new GitHubUpdateChecker("o", "r", handler: new StubHandler(_ =>
        {
            HttpResponseMessage resp = new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden)
            {
                Content = new StringContent("""{"message":"API rate limit exceeded for user ID."}""", Encoding.UTF8, "application/json"),
            };
            resp.Headers.TryAddWithoutValidation("X-RateLimit-Limit", "60");
            resp.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "0");
            resp.Headers.TryAddWithoutValidation("X-RateLimit-Resource", "core");
            resp.Headers.TryAddWithoutValidation("X-RateLimit-Reset", "1700000000");
            return resp;
        }));

        UpdateCheckResult result = await checker.CheckLatestAsync();
        Assert.Equal(UpdateCheckOutcome.HttpError, result.Outcome);
        UpdateCheckDiagnostics? d = result.Diagnostics;
        Assert.NotNull(d);
        Assert.Equal<int?>(403, d!.HttpStatusCode);
        Assert.Equal<long?>(60L, d.RateLimitLimit);
        Assert.Equal<long?>(0L, d.RateLimitRemaining);
        Assert.Equal("core", d.RateLimitResource);
        Assert.Equal<DateTimeOffset?>(DateTimeOffset.FromUnixTimeSeconds(1700000000), d.RateLimitReset);
        Assert.Equal(UpdateFailureKind.RateLimited, d.FailureKind, "X-RateLimit-Remaining=0 应判定为速率限制");
    }

    [Test]
    public async Task CheckLatest_Classifies403WithoutRateLimitSignal_AsHttpOther()
    {
        var checker = new GitHubUpdateChecker("o", "r", handler: new StubHandler(_ =>
            new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden)
            {
                Content = new StringContent("""{"message":"Resource not accessible by integration."}""", Encoding.UTF8, "application/json"),
            }));

        UpdateCheckResult result = await checker.CheckLatestAsync();
        Assert.Equal(UpdateCheckOutcome.HttpError, result.Outcome);
        UpdateCheckDiagnostics? d = result.Diagnostics;
        Assert.NotNull(d);
        Assert.Equal<int?>(403, d!.HttpStatusCode);
        Assert.Equal(UpdateFailureKind.HttpOther, d.FailureKind, "无速率限制信号的 403 不应误判为 RateLimited");
        Assert.Contains("Resource not accessible", d.ServerMessage ?? "");
    }

    [Test]
    public async Task CheckLatest_Classifies403SecondaryRateLimitMessage_AsRateLimited()
    {
        // 审查修正 P2.4：GitHub 二级速率限制/滥用检测的 403 常常不带 X-RateLimit-Remaining/Retry-After，
        // 仅凭响应体 message 也应判定为速率限制（避免误判为 HttpOther 而被立即重试）。
        var checker = new GitHubUpdateChecker("o", "r", handler: new StubHandler(_ =>
            new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden)
            {
                Content = new StringContent("""{"message":"You have exceeded a secondary rate limit. Please wait a few minutes before trying again."}""", Encoding.UTF8, "application/json"),
            }));

        UpdateCheckResult result = await checker.CheckLatestAsync();
        Assert.Equal(UpdateCheckOutcome.HttpError, result.Outcome);
        UpdateCheckDiagnostics? d = result.Diagnostics;
        Assert.NotNull(d);
        Assert.Equal<int?>(403, d!.HttpStatusCode);
        Assert.Equal(UpdateFailureKind.RateLimited, d.FailureKind, "带二级速率限制 message 的 403 应判定为 RateLimited");
        Assert.Null(d.RateLimitRemaining, "该场景无 X-RateLimit-Remaining 头");
        Assert.Null(d.RetryAfterSeconds, "该场景无 Retry-After 头");
    }

    [Test]
    public async Task CheckLatest_ParsesRetryAfterHttpDate_AsSeconds()
    {
        // 审查修正 P2.5：Retry-After 既可为整数秒，也可为 HTTP-date；后者应换算为等待秒数。
        DateTimeOffset target = DateTimeOffset.UtcNow.AddSeconds(120);
        string httpDate = target.ToString("r", CultureInfo.InvariantCulture); // RFC1123，例如 "Wed, 21 Oct 2015 07:28:00 GMT"
        var checker = new GitHubUpdateChecker("o", "r", handler: new StubHandler(_ =>
        {
            HttpResponseMessage resp = new HttpResponseMessage((System.Net.HttpStatusCode)429)
            {
                Content = new StringContent("""{"message":"slow down"}""", Encoding.UTF8, "application/json"),
            };
            resp.Headers.TryAddWithoutValidation("Retry-After", httpDate);
            return resp;
        }));

        UpdateCheckResult result = await checker.CheckLatestAsync();
        UpdateCheckDiagnostics? d = result.Diagnostics;
        Assert.NotNull(d);
        Assert.Equal(UpdateFailureKind.RateLimited, d!.FailureKind);
        Assert.True(d.RetryAfterSeconds is >= 90 and <= 150, $"HTTP-date 应换算为约 120 秒（实际 {d.RetryAfterSeconds}）");
    }

    [Test]
    public async Task CheckLatest_HandlesOutOfRangeRateLimitReset_Gracefully()
    {
        // 审查修正 P2.6：X-RateLimit-Reset 为越界/非法时间戳时不得抛异常，应安全降级（Reset=null）并保留 HttpError 归类。
        var checker = new GitHubUpdateChecker("o", "r", handler: new StubHandler(_ =>
        {
            HttpResponseMessage resp = new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden)
            {
                Content = new StringContent("""{"message":"API rate limit exceeded."}""", Encoding.UTF8, "application/json"),
            };
            resp.Headers.TryAddWithoutValidation("X-RateLimit-Reset", "99999999999999"); // 超出 DateTimeOffset 可表示范围
            return resp;
        }));

        UpdateCheckResult result = await checker.CheckLatestAsync();
        Assert.Equal(UpdateCheckOutcome.HttpError, result.Outcome, "越界 Reset 不应导致抛异常而退化为 NetworkError");
        UpdateCheckDiagnostics? d = result.Diagnostics;
        Assert.NotNull(d);
        Assert.Equal<int?>(403, d!.HttpStatusCode);
        Assert.Null(d.RateLimitReset, "越界 Reset 应安全降级为 null");
    }

    [Test]
    public async Task CheckLatest_Classifies5xx_AsServerError()
    {
        var checker = new GitHubUpdateChecker("o", "r", handler: new StubHandler(_ =>
            new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("""{"message":"Server Error"}""", Encoding.UTF8, "application/json"),
            }));

        UpdateCheckResult result = await checker.CheckLatestAsync();
        UpdateCheckDiagnostics? d = result.Diagnostics;
        Assert.NotNull(d);
        Assert.Equal<int?>(500, d!.HttpStatusCode);
        Assert.Equal(UpdateFailureKind.ServerError, d.FailureKind);
    }

    [Test]
    public async Task CheckLatest_ClassifiesTimeout_AsTimeout()
    {
        var checker = new GitHubUpdateChecker("o", "r", handler: new StubHandler(_ =>
            throw new TaskCanceledException("simulated timeout")));

        UpdateCheckResult result = await checker.CheckLatestAsync();
        Assert.Equal(UpdateCheckOutcome.NetworkError, result.Outcome);
        UpdateCheckDiagnostics? d = result.Diagnostics;
        Assert.NotNull(d);
        Assert.Equal(UpdateFailureKind.Timeout, d!.FailureKind);
        Assert.Null(d.HttpStatusCode, "超时路径无 HTTP 状态码");
    }

    [Test]
    public async Task CheckLatest_ClassifiesHttpRequestException_AsNetworkError()
    {
        var checker = new GitHubUpdateChecker("o", "r", handler: new StubHandler(_ =>
            throw new HttpRequestException("simulated network down")));

        UpdateCheckResult result = await checker.CheckLatestAsync();
        UpdateCheckDiagnostics? d = result.Diagnostics;
        Assert.NotNull(d);
        Assert.Equal(UpdateFailureKind.NetworkError, d!.FailureKind);
        Assert.Null(d.HttpStatusCode);
    }

    [Test]
    public async Task CheckLatest_ClassifiesParseError_AsParseError()
    {
        var checker = new GitHubUpdateChecker("o", "r", handler: new StubHandler(_ =>
            new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("<html>gateway junk</html>", Encoding.UTF8, "text/html"),
            }));

        UpdateCheckResult result = await checker.CheckLatestAsync();
        Assert.Equal(UpdateCheckOutcome.ParseError, result.Outcome);
        UpdateCheckDiagnostics? d = result.Diagnostics;
        Assert.NotNull(d);
        Assert.Equal(UpdateFailureKind.ParseError, d!.FailureKind);
    }

    [Test]
    public async Task CheckLatest_Classifies404_AsNotFound()
    {
        var checker = new GitHubUpdateChecker("o", "r", handler: new StubHandler(_ =>
            new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)));

        UpdateCheckResult result = await checker.CheckLatestAsync();
        Assert.Equal(UpdateCheckOutcome.NotFound, result.Outcome);
        UpdateCheckDiagnostics? d = result.Diagnostics;
        Assert.NotNull(d);
        Assert.Equal(UpdateFailureKind.NotFound, d!.FailureKind);
        Assert.Equal<int?>(404, d.HttpStatusCode);
    }

    [Test]
    public async Task CheckLatest_Success_CarriesNoFailureDiagnostics()
    {
        const string json = """
        {"tag_name":"v9.9.9","name":"x","body":"n","published_at":"2026-01-01T00:00:00Z",
         "prerelease":false,"html_url":"https://github.com/o/r/releases/tag/v9.9.9","assets":[]}
        """;
        var checker = new GitHubUpdateChecker("o", "r", handler: new StubHandler(_ =>
            new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            }));

        UpdateCheckResult result = await checker.CheckLatestAsync();
        Assert.Equal(UpdateCheckOutcome.Success, result.Outcome);
        Assert.Null(result.Diagnostics, "成功路径不应携带失败诊断");
    }

    [Test]
    public async Task CheckLatest_HandlesNonJsonErrorBody_Gracefully()
    {
        var checker = new GitHubUpdateChecker("o", "r", handler: new StubHandler(_ =>
            new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden)
            {
                Content = new StringContent("<html>403 Forbidden</html>", Encoding.UTF8, "text/html"),
            }));

        UpdateCheckResult result = await checker.CheckLatestAsync();
        Assert.Equal(UpdateCheckOutcome.HttpError, result.Outcome);
        UpdateCheckDiagnostics? d = result.Diagnostics;
        Assert.NotNull(d);
        Assert.Equal<int?>(403, d!.HttpStatusCode);
        Assert.Null(d.ServerMessage, "非 JSON 正文不应误提取 message");
    }

    [Test]
    public async Task CheckLatest_OversizedErrorBody_StopsReadingAtCap()
    {
        // 审查修正 P1.3：错误响应体超过上限必须有界读取（不得完整缓冲超大正文），并安全归类为 HttpError。
        byte[] big = new byte[512 * 1024]; // 512KB，远超 64KB 错误正文上限
        CountingStream counting = new CountingStream(big);
        var checker = new GitHubUpdateChecker("o", "r", handler: new StubHandler(_ =>
            new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden)
            {
                Content = new StreamContent(counting), // 非可寻流 → 不声明 Content-Length → 走流式上限
            }));

        UpdateCheckResult result = await checker.CheckLatestAsync();
        Assert.Equal(UpdateCheckOutcome.HttpError, result.Outcome, "超大错误正文仍应安全归类为 HttpError");
        Assert.True(counting.BytesRead < big.Length, $"错误正文读取必须有界（实际读取 {counting.BytesRead}/{big.Length} 字节），上限应提前截断");
    }

    [Test]
    public async Task CheckLatest_OversizedSuccessBody_StopsReadingAtCap()
    {
        // 审查修正 P1.3：成功响应体同样评估大小上限；超限必须有界读取并安全失败（不得当作成功解析，也不得完整缓冲）。
        byte[] big = new byte[3 * 1024 * 1024]; // 3MB，超过 2MB 成功正文上限
        CountingStream counting = new CountingStream(big);
        var checker = new GitHubUpdateChecker("o", "r", handler: new StubHandler(_ =>
            new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StreamContent(counting),
            }));

        UpdateCheckResult result = await checker.CheckLatestAsync();
        Assert.NotEqual(UpdateCheckOutcome.Success, result.Outcome, "超过上限的正文不应被当作成功解析");
        Assert.True(counting.BytesRead < big.Length, $"成功正文读取必须有界（实际读取 {counting.BytesRead}/{big.Length} 字节）");
    }

    /// <summary>测试替身：只可顺序读取、统计实际读取字节数的流。CanSeek=false 使 StreamContent 不声明 Content-Length，强制走流式上限路径。</summary>
    private sealed class CountingStream : Stream
    {
        private readonly byte[] _data;
        private int _position;

        public CountingStream(byte[] data) => _data = data;

        public int BytesRead;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = Math.Min(count, _data.Length - _position);
            Array.Copy(_data, _position, buffer, offset, n);
            _position += n;
            BytesRead += n;
            return n;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => Task.FromResult(Read(buffer, offset, count));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>测试替身：按用例返回固定响应或抛出指定异常（仅模拟传输层，解析与分类逻辑全部走真实代码）。</summary>
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _reply;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> reply) => _reply = reply;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_reply(request));
    }
}
