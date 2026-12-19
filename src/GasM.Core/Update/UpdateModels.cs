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

/// <summary>一次更新检查的结果。</summary>
public sealed record UpdateCheckResult(
    UpdateCheckOutcome Outcome,
    UpdateReleaseInfo? Release,
    string? ErrorDetail,
    DateTimeOffset CheckedAtUtc)
{
    public bool IsSuccess => Outcome == UpdateCheckOutcome.Success;

    /// <summary>是否存在比 current 更新的版本（仅 IsSuccess 时有意义）。</summary>
    public bool IsUpdateAvailable(UpdateVersion current) =>
        IsSuccess && Release is not null && Release.Version.CompareTo(current) > 0;
}
