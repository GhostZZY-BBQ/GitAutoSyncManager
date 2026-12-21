using System.Text.Json;
using GasM.Core.Localization;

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
        if (string.IsNullOrWhiteSpace(owner)) throw new ArgumentException(L10n.T("Msg_Update_NotEmptyOwner"), nameof(owner));
        if (string.IsNullOrWhiteSpace(repo)) throw new ArgumentException(L10n.T("Msg_Update_NotEmptyRepo"), nameof(repo));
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
            // 审查修正 P1.3：改用 ResponseHeadersRead，先取响应头再按需有界读取正文，
            // 避免 ResponseContentRead 在检查正文大小之前就完整缓冲响应（超大正文 OOM 风险）。
            using HttpResponseMessage resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            int status = (int)resp.StatusCode;
            if (status == 404)
                return Fail(UpdateCheckOutcome.NotFound, L10n.T("Msg_Update_NotFound"), checkedAt,
                    new UpdateCheckDiagnostics { HttpStatusCode = 404, FailureKind = UpdateFailureKind.NotFound });
            if (!resp.IsSuccessStatusCode)
            {
                UpdateCheckDiagnostics diag = await ReadHttpDiagnosticsAsync(resp, ct);
                return Fail(UpdateCheckOutcome.HttpError, L10n.F("Msg_Update_HttpStatus", status), checkedAt, diag);
            }

            // 成功正文按上限有界读取；超限则安全失败（不当作成功解析，也不完整缓冲超大正文）。
            string? body = await ReadBodyCappedAsync(resp.Content, MaxReleaseBodyBytes, ct);
            if (body is null)
                return Fail(UpdateCheckOutcome.ParseError, L10n.T("Msg_Update_ResponseTooLarge"), checkedAt,
                    new UpdateCheckDiagnostics { HttpStatusCode = status, FailureKind = UpdateFailureKind.ParseError });
            if (!UpdateReleaseParser.TryParse(body, out UpdateReleaseInfo? info, out string? error))
                return Fail(UpdateCheckOutcome.ParseError, L10n.F("Msg_Update_ParseFailed", error ?? ""), checkedAt,
                    new UpdateCheckDiagnostics { HttpStatusCode = status, FailureKind = UpdateFailureKind.ParseError });

            return new UpdateCheckResult(UpdateCheckOutcome.Success, info, null, checkedAt);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // 调用方主动取消：原样传播
        }
        catch (OperationCanceledException)
        {
            // HttpClient.Timeout 触发的超时
            return Fail(UpdateCheckOutcome.NetworkError, L10n.F("Msg_Update_RequestTimeout", _timeout.TotalSeconds.ToString("F0", System.Globalization.CultureInfo.InvariantCulture)), checkedAt,
                new UpdateCheckDiagnostics { FailureKind = UpdateFailureKind.Timeout });
        }
        catch (HttpRequestException ex)
        {
            return Fail(UpdateCheckOutcome.NetworkError, L10n.F("Msg_Update_NetworkRequestFailed", ex.Message), checkedAt,
                new UpdateCheckDiagnostics { FailureKind = UpdateFailureKind.NetworkError });
        }
        catch (Exception ex)
        {
            return Fail(UpdateCheckOutcome.NetworkError, L10n.F("Msg_Update_UnexpectedError", ex.Message), checkedAt,
                new UpdateCheckDiagnostics { FailureKind = UpdateFailureKind.NetworkError });
        }
    }

    private static UpdateCheckResult Fail(UpdateCheckOutcome outcome, string detail, DateTimeOffset checkedAt, UpdateCheckDiagnostics? diagnostics = null)
        => new(outcome, null, detail, checkedAt, diagnostics);

    /// <summary>读取失败响应的速率限制头、Retry-After 与正文 message，并归类错误类别。</summary>
    private static async Task<UpdateCheckDiagnostics> ReadHttpDiagnosticsAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        int status = (int)resp.StatusCode;
        long? limit = ReadHeaderLong(resp, "X-RateLimit-Limit");
        long? remaining = ReadHeaderLong(resp, "X-RateLimit-Remaining");
        long? resetUnix = ReadHeaderLong(resp, "X-RateLimit-Reset");
        string? resource = ReadHeaderString(resp, "X-RateLimit-Resource");
        int? retryAfter = ReadRetryAfterSeconds(resp); // 审查修正 P2.5：支持整数秒与 HTTP-date 两种 Retry-After
        string? serverMessage = null;

        try
        {
            // 审查修正 P1.3：错误正文同样有界读取；超限返回 null，serverMessage 保持 null，不阻断诊断主体。
            string? body = await ReadBodyCappedAsync(resp.Content, MaxErrorBodyBytes, ct);
            if (body is not null)
                serverMessage = ExtractServerMessage(body);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 正文读取失败不阻断诊断主体（状态码/头/类别仍可用）；调用方取消仍向上传播
        }

        return new UpdateCheckDiagnostics
        {
            HttpStatusCode = status,
            ServerMessage = serverMessage,
            RateLimitLimit = limit,
            RateLimitRemaining = remaining,
            // 审查修正 P2.6：越界/非法的 X-RateLimit-Reset 安全降级为 null，绝不让 FromUnixTimeSeconds 抛异常。
            RateLimitReset = TryFromUnixTimeSeconds(resetUnix),
            RateLimitResource = resource,
            RetryAfterSeconds = retryAfter,
            // 审查修正 P2.4：归类纳入正文 message（二级速率限制/滥用检测的 403 常无速率限制头）。
            FailureKind = ClassifyHttpFailure(status, remaining, retryAfter, serverMessage),
        };
    }

    /// <summary>按状态码、速率限制信号与正文 message 归类错误类别（429/配额耗尽/Retry-After/二级速率限制 → 速率限制；5xx → 服务端；其余 4xx → 其他）。</summary>
    private static UpdateFailureKind ClassifyHttpFailure(int status, long? rateLimitRemaining, int? retryAfterSeconds, string? serverMessage)
    {
        if (status == 429) return UpdateFailureKind.RateLimited;
        if (status >= 500) return UpdateFailureKind.ServerError;
        if (status == 403 && (rateLimitRemaining == 0 || retryAfterSeconds.HasValue || IsSecondaryRateLimitMessage(serverMessage)))
            return UpdateFailureKind.RateLimited;
        return UpdateFailureKind.HttpOther;
    }

    /// <summary>审查修正 P2.4：识别 GitHub 二级速率限制/滥用检测的正文 message（此类 403 常不带速率限制头，仅凭 message 判定，避免误判为 HttpOther 而被立即重试）。</summary>
    private static bool IsSecondaryRateLimitMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        string m = message.ToLowerInvariant();
        return m.Contains("secondary rate limit")
            || m.Contains("abuse detection");
    }

    /// <summary>best-effort 从错误响应正文提取 message 字段并截断；非 JSON/缺失时返回 null。</summary>
    private static string? ExtractServerMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("message", out JsonElement msg)
                && msg.ValueKind == JsonValueKind.String
                && msg.GetString() is { } m && !string.IsNullOrWhiteSpace(m))
            {
                m = m.Trim();
                return m.Length > MaxServerMessageChars ? m.Substring(0, MaxServerMessageChars) : m;
            }
        }
        catch (JsonException)
        {
            // 非 JSON 正文：不提取
        }
        return null;
    }

    /// <summary>诊断用 ServerMessage 截断上限（字符）。</summary>
    private const int MaxServerMessageChars = 300;

    // 审查修正 P1.3：响应正文读取的字节上限，防止超大正文被完整缓冲导致内存压力/程序不稳定。
    // 错误正文仅用于提取 message，64KB 足够；releases/latest 成功正文含资源清单，给 2MB 宽裕上限。
    /// <summary>错误响应正文读取上限（字节）。</summary>
    private const int MaxErrorBodyBytes = 64 * 1024;
    /// <summary>成功（release）响应正文读取上限（字节）。</summary>
    private const int MaxReleaseBodyBytes = 2 * 1024 * 1024;

    private static long? ReadHeaderLong(HttpResponseMessage resp, string name)
        => TryReadHeader(resp, name, out long n) ? n : null;

    private static int? ReadHeaderInt(HttpResponseMessage resp, string name)
        => TryReadHeader(resp, name, out int n) ? n : null;

    private static string? ReadHeaderString(HttpResponseMessage resp, string name)
        => resp.Headers.TryGetValues(name, out IEnumerable<string>? values) ? values.FirstOrDefault() : null;

    private static bool TryReadHeader(HttpResponseMessage resp, string name, out long value)
    {
        value = 0;
        if (resp.Headers.TryGetValues(name, out IEnumerable<string>? values))
        {
            string? first = values.FirstOrDefault();
            if (first != null && long.TryParse(first, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long n))
            {
                value = n;
                return true;
            }
        }
        return false;
    }

    private static bool TryReadHeader(HttpResponseMessage resp, string name, out int value)
    {
        value = 0;
        if (resp.Headers.TryGetValues(name, out IEnumerable<string>? values))
        {
            string? first = values.FirstOrDefault();
            if (first != null && int.TryParse(first, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int n))
            {
                value = n;
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// 审查修正 P1.3：有界读取响应正文。先按 Content-Length 预检（声明超限则直接返回 null，避免读取/完整缓冲），
    /// 再流式读取至上限；一旦超过上限返回 null（调用方据此安全失败），绝不在内存中无界缓冲超大正文。
    /// </summary>
    private static async Task<string?> ReadBodyCappedAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        // 预检：声明大小已超限则无需读取正文（避免 ResponseContentRead 式的完整缓冲）。
        if (content.Headers.ContentLength is long declared && declared > maxBytes)
            return null;

        await using Stream stream = await content.ReadAsStreamAsync(ct);
        using MemoryStream ms = new MemoryStream(Math.Min(maxBytes + 1, 2 * 1024 * 1024));
        byte[] buffer = new byte[Math.Min(64 * 1024, maxBytes + 1)];
        long total = 0;
        while (true)
        {
            int toRead = (int)Math.Min(buffer.Length, maxBytes + 1 - total);
            if (toRead <= 0) break;
            int n = await stream.ReadAsync(buffer.AsMemory(0, toRead), ct);
            if (n == 0) break;
            total += n;
            if (total > maxBytes) return null; // 超过上限：安全失败，不返回部分内容
            ms.Write(buffer, 0, n);
        }
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>审查修正 P2.6：把 Unix 秒安全转换为 DateTimeOffset；越界/非法值降级为 null，绝不抛异常。</summary>
    private static DateTimeOffset? TryFromUnixTimeSeconds(long? seconds)
    {
        if (seconds is not long s) return null;
        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(s);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null; // 超出 DateTimeOffset 可表示范围
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    /// <summary>审查修正 P2.5：Retry-After 既可为整数秒，也可为 HTTP-date；统一换算为非负等待秒数（无法解析返回 null）。</summary>
    private static int? ReadRetryAfterSeconds(HttpResponseMessage resp)
    {
        if (ReadHeaderInt(resp, "Retry-After") is int seconds)
            return seconds >= 0 ? seconds : null;

        if (resp.Headers.TryGetValues("Retry-After", out IEnumerable<string>? values))
        {
            string? first = values.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(first) &&
                (DateTimeOffset.TryParseExact(first.Trim(), "r", System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None, out DateTimeOffset date)
                 || DateTimeOffset.TryParse(first.Trim(), System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out date)))
            {
                double delta = (date - DateTimeOffset.UtcNow).TotalSeconds;
                if (delta <= 0) return 0;
                return delta > int.MaxValue ? int.MaxValue : (int)delta;
            }
        }
        return null;
    }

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
            error = L10n.T("Msg_Update_ResponseEmpty");
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = L10n.T("Msg_Update_RootNotObject");
                return false;
            }

            if (!TryGetString(root, "tag_name", out string? tag) || string.IsNullOrWhiteSpace(tag))
            {
                error = L10n.T("Msg_Update_MissingTag");
                return false;
            }
            if (!UpdateVersion.TryParse(tag, out UpdateVersion version))
            {
                error = L10n.F("Msg_Update_TagNoVersion", tag);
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
            error = L10n.F("Msg_Update_JsonParseFailed", ex.Message);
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
