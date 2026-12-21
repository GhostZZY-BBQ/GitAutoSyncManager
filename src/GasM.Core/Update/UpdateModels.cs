namespace GasM.Core.Update;

/// <summary>更新源返回的发布信息。</summary>
/// <param name="Version">从 tag 解析出的版本号。</param>
/// <param name="TagName">原始 tag 名。</param>
/// <param name="ReleaseName">发布标题。</param>
/// <param name="Body">发布说明。</param>
/// <param name="PublishedAt">发布时间（UTC）。</param>
/// <param name="Prerelease">是否预发布。</param>
/// <param name="HtmlUrl">发布页面链接。</param>
/// <param name="DownloadAssetUrl">首选下载资源链接（优先可执行安装资源）。</param>
/// <param name="DownloadAssetName">首选下载资源文件名（用于包类型判定与本地命名；可能为 null）。</param>
/// <param name="DownloadAssetSizeBytes">首选下载资源声明大小（字节；-1 表示发布元数据未提供）。</param>
public sealed record UpdateReleaseInfo(
    UpdateVersion Version,
    string TagName,
    string? ReleaseName,
    string? Body,
    DateTimeOffset? PublishedAt,
    bool Prerelease,
    string? HtmlUrl,
    string? DownloadAssetUrl,
    string? DownloadAssetName = null,
    long DownloadAssetSizeBytes = -1);

/// <summary>更新检查结果分类（任何失败都被归类返回，检查器绝不向调用方抛异常）。</summary>
public enum UpdateCheckOutcome
{
    /// <summary>检查成功，Release 非空。</summary>
    Success,
    /// <summary>仓库存在但没有发布（GitHub 返回 404）。</summary>
    NotFound,
    /// <summary>无法到达更新源（DNS/连接/超时/传输层异常）。</summary>
    NetworkError,
    /// <summary>更新源返回错误状态码（非 404）。</summary>
    HttpError,
/// <summary>响应内容无法解析为有效发布。</summary>
    ParseError,
}

/// <summary>更新检查失败的结构化错误类别（用于失败退避决策与日志诊断；与 <see cref="UpdateCheckOutcome"/> 并行，不替代之）。</summary>
public enum UpdateFailureKind
{
    /// <summary>无失败（成功路径）。</summary>
    None = 0,
    /// <summary>速率限制：429，或 403 且带配额耗尽/Retry-After 信号。</summary>
    RateLimited,
    /// <summary>更新源服务端错误：5xx。</summary>
    ServerError,
    /// <summary>网络/传输层错误：DNS、连接失败、HttpRequestException。</summary>
    NetworkError,
    /// <summary>请求超时。</summary>
    Timeout,
    /// <summary>响应解析失败。</summary>
    ParseError,
    /// <summary>仓库存在但无发布（404）。</summary>
    NotFound,
    /// <summary>其他非成功 HTTP 状态（如非限流的 403、其他 4xx）。</summary>
    HttpOther,
}

/// <summary>
/// 一次失败更新检查的结构化诊断：HTTP 状态码、响应正文 message、GitHub 速率限制头、Retry-After 与错误类别。
/// 仅失败路径携带；用于 JSONL 日志诊断与失败退避决策，不改变既有 <see cref="UpdateCheckResult"/> 语义。
/// </summary>
public sealed record UpdateCheckDiagnostics
{
    /// <summary>HTTP 状态码（无 HTTP 响应时为 null，如纯超时/断网）。</summary>
    public int? HttpStatusCode { get; init; }

    /// <summary>响应正文中的 message 字段（best-effort 提取并截断；非 JSON 正文时为 null）。</summary>
    public string? ServerMessage { get; init; }

    /// <summary>X-RateLimit-Limit 请求头。</summary>
    public long? RateLimitLimit { get; init; }

    /// <summary>X-RateLimit-Remaining 请求头。</summary>
    public long? RateLimitRemaining { get; init; }

    /// <summary>X-RateLimit-Reset 请求头（Unix 秒解析为 DateTimeOffset）。</summary>
    public DateTimeOffset? RateLimitReset { get; init; }

    /// <summary>X-RateLimit-Resource 请求头。</summary>
    public string? RateLimitResource { get; init; }

    /// <summary>Retry-After 请求头（秒；仅解析整数秒，HTTP-date 形式不解析）。</summary>
    public int? RetryAfterSeconds { get; init; }

    /// <summary>结构化错误类别。</summary>
    public UpdateFailureKind FailureKind { get; init; }
}

/// <summary>一次更新检查的结果。</summary>
public sealed record UpdateCheckResult(
    UpdateCheckOutcome Outcome,
    UpdateReleaseInfo? Release,
    string? ErrorDetail,
    DateTimeOffset CheckedAtUtc,
    UpdateCheckDiagnostics? Diagnostics = null)
{
    public bool IsSuccess => Outcome == UpdateCheckOutcome.Success;

    /// <summary>是否存在比 current 更新的版本（仅 IsSuccess 时有意义）。</summary>
    public bool IsUpdateAvailable(UpdateVersion current) =>
        IsSuccess && Release is not null && Release.Version.CompareTo(current) > 0;
}
