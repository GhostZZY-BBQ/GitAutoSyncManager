namespace GasM.Core.Update;

/// <summary>下载进度快照（真实字节数/速度/剩余时间；TotalBytes 可能为 null，表示服务器未声明长度）。</summary>
public sealed record UpdateDownloadProgress(
    long ReceivedBytes,
    long? TotalBytes,
    double BytesPerSecond,
    TimeSpan? Eta,
    string TargetFile);

/// <summary>下载结果分类（下载器对业务失败绝不抛异常；调用方 ct 取消除外，原样向上传播）。</summary>
public enum UpdateDownloadOutcome
{
    /// <summary>下载完成且大小校验通过。</summary>
    Success,
    /// <summary>网络失败：连接错误/超时/传输中断。</summary>
    NetworkError,
    /// <summary>本地写入失败：磁盘/权限/路径问题。</summary>
    DiskError,
    /// <summary>实际字节数与发布元数据声明大小不一致。</summary>
    SizeMismatch,
    /// <summary>完整性校验失败（SHA256 或 ZIP 结构）。</summary>
    VerificationFailed,
}

/// <summary>一次下载（含校验）的结果。Success 时 FilePath 为已落盘并通过校验的文件完整路径。</summary>
public sealed record UpdateDownloadResult(
    UpdateDownloadOutcome Outcome,
    string? FilePath,
    long BytesReceived,
    string? ErrorDetail);
