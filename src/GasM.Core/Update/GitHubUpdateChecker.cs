using System.Text.Json;

namespace GasM.Core.Update;

/// <summary>
/// 基于 GitHub Releases API 的更新检查器（独立、可复用：应用与后续组件可各自持有实例；
/// 零第三方依赖，仅 BCL 的 System.Net.Http + System.Text.Json）。
/// <para>
/// 所有失败（网络/HTTP/解析）都以 <see cref="UpdateCheckOutcome"/> 分类返回，绝不向调用方抛异常；
/// 调用方的主动取消（传入的 ct）会原样向上传播。
/// </para>
/// </summary>
public sealed class GitHubUpdateChecker : IDisposable
{
    /// <summary>GitHub API 默认基地址。</summary>
    public const string DefaultApiBase = "https://api.github.com";

    private readonly string _owner;
    private readonly string _repo;
    private readonly HttpClient _http;
    private readonly TimeSpan _timeout;
    private readonly string _apiBase;

    /// <param name="owner">仓库属主（如 GhostZZY-BBQ）。</param>
    /// <param name="repo">仓库名（如 GitAutoSyncManager）。</param>
    /// <param name="handler">传输层处理器（测试注入替身；null 使用默认处理器）。</param>
    /// <param name="timeout">单次请求超时；默认 15 秒。</param>
    /// <param name="apiBase">更新 API 基地址；null/空使用 https://api.github.com（本地源测试可注入）。</param>
    public GitHubUpdateChecker(string owner, string repo, HttpMessageHandler? handler = null, TimeSpan? timeout = null, string? apiBase = null)
    {
        if (string.IsNullOrWhiteSpace(owner)) throw new ArgumentException("仓库属主不能为空", nameof(owner));
        if (string.IsNullOrWhiteSpace(repo)) throw new ArgumentException("仓库名不能为空", nameof(repo));
        _owner = owner.Trim();
        _repo = repo.Trim();
        _timeout = timeout ?? TimeSpan.FromSeconds(15);
        _apiBase = string.IsNullOrWhiteSpace(apiBase) ? DefaultApiBase : apiBase.Trim().TrimEnd('/');
        _http = handler != null ? new HttpClient(handler) : new HttpClient();
        _http.Timeout = _timeout;
        // GitHub API 要求 User-Agent；Accept 锁定 releases API 媒体类型
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("GitAutoSyncManager-UpdateChecker/1.0");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    /// <summary>查询仓库最新 release（releases/latest）。任何失败均以分类结果返回，不抛异常。</summary>
    public async Task<UpdateCheckResult> CheckLatestAsync(CancellationToken ct = default)
    {
        DateTimeOffset checkedAt = DateTimeOffset.UtcNow;
        string url = $"{_apiBase}/repos/{Uri.EscapeDataString(_owner)}/{Uri.EscapeDataString(_repo)}/releases/latest";
        try
        {
            using HttpResponseMessage resp = await _http.GetAsync(url, HttpCompletionOption.ResponseContentRead, ct);
            int status = (int)resp.StatusCode;
            if (status == 404)
                return Fail(UpdateCheckOutcome.NotFound, "仓库存在但尚无发布（GitHub 返回 404）", checkedAt);
            if (!resp.IsSuccessStatusCode)
                return Fail(UpdateCheckOutcome.HttpError, $"更新源返回 HTTP {status}", checkedAt);

            string body = await resp.Content.ReadAsStringAsync(ct);
            if (!UpdateReleaseParser.TryParse(body, out UpdateReleaseInfo? info, out string? error))
                return Fail(UpdateCheckOutcome.ParseError, "无法解析发布信息：" + error, checkedAt);

            return new UpdateCheckResult(UpdateCheckOutcome.Success, info, null, checkedAt);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // 调用方主动取消：原样传播
        }
        catch (OperationCanceledException)
        {
            // HttpClient.Timeout 触发的超时
            return Fail(UpdateCheckOutcome.NetworkError, $"请求超时（{_timeout.TotalSeconds:F0} 秒）", checkedAt);
        }
        catch (HttpRequestException ex)
        {
            return Fail(UpdateCheckOutcome.NetworkError, "网络请求失败：" + ex.Message, checkedAt);
        }
        catch (Exception ex)
        {
            return Fail(UpdateCheckOutcome.NetworkError, "意外异常：" + ex.Message, checkedAt);
        }
    }

    private static UpdateCheckResult Fail(UpdateCheckOutcome outcome, string detail, DateTimeOffset checkedAt)
        => new(outcome, null, detail, checkedAt);

    public void Dispose() => _http.Dispose();
}

/// <summary>发布 JSON 解析器（GitHub Releases API 的 releases/latest 响应结构）。</summary>
internal static class UpdateReleaseParser
{
    public static bool TryParse(string json, out UpdateReleaseInfo? info, out string? error)
    {
        info = null;
        error = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "响应内容为空";
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "响应根节点不是对象";
                return false;
            }

            if (!TryGetString(root, "tag_name", out string? tag) || string.IsNullOrWhiteSpace(tag))
            {
                error = "缺少 tag_name";
                return false;
            }
            if (!UpdateVersion.TryParse(tag, out UpdateVersion version))
            {
                error = $"tag_name 不含有效版本号: {tag}";
                return false;
            }

            bool prerelease = root.TryGetProperty("prerelease", out JsonElement pre)
                              && pre.ValueKind == JsonValueKind.True;
            string? name = TryGetString(root, "name", out string? n) ? n : null;
            string? body = TryGetString(root, "body", out string? b) ? b : null;
            string? html = TryGetString(root, "html_url", out string? h) ? h : null;

            DateTimeOffset? published = null;
            if (root.TryGetProperty("published_at", out JsonElement pub)
                && pub.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(pub.GetString(), out DateTimeOffset parsed))
                published = parsed;

            string? asset = null;
            string? assetName = null;
            long assetSize = -1;
            if (root.TryGetProperty("assets", out JsonElement assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement a in assets.EnumerateArray())
                {
                    if (a.ValueKind != JsonValueKind.Object) continue;
                    if (!TryGetString(a, "browser_download_url", out string? url) || string.IsNullOrWhiteSpace(url))
                        continue;
                    if (asset is null)
                    {
                        asset = url; // 首个可用资源作为兜底
                        assetName = TryGetString(a, "name", out string? firstName) ? firstName : null;
                        assetSize = ReadSize(a);
                    }
                    string lower = url.ToLowerInvariant();
                    if (lower.EndsWith(".exe") || lower.EndsWith(".msi") || lower.EndsWith(".zip"))
                    {
                        asset = url; // 优先可执行安装资源
                        assetName = TryGetString(a, "name", out string? prefName) ? prefName : assetName;
                        assetSize = ReadSize(a);
                        break;
                    }
                }
            }

            info = new UpdateReleaseInfo(version, tag, name, body, published, prerelease, html, asset, assetName, assetSize);
            return true;
        }
        catch (JsonException ex)
        {
            error = "JSON 解析失败：" + ex.Message;
            return false;
        }
    }

    private static long ReadSize(JsonElement asset)
    {
        if (asset.TryGetProperty("size", out JsonElement size)
            && size.ValueKind == JsonValueKind.Number
            && size.TryGetInt64(out long n) && n >= 0)
            return n;
        return -1;
    }

    private static bool TryGetString(JsonElement obj, string propertyName, out string? value)
    {
        value = null;
        if (obj.TryGetProperty(propertyName, out JsonElement el) && el.ValueKind == JsonValueKind.String)
            value = el.GetString();
        return value != null;
    }
}
