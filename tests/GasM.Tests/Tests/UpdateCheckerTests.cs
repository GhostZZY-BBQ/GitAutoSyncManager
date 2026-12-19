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