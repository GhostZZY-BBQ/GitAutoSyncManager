namespace GasM.Core.Models;

/// <summary>历史记录类型。</summary>
public enum HistoryKind
{
    Info,
    UserAction,
    Commit,
    Push,
    PushFailed,
    Retry,
    Conflict,
    SecurityBlock,
    Excluded,
    Error,
    /// <summary>手动一键上传成功（v2+；以字符串存库，新增值向后兼容）。</summary>
    ManualUpload,
    /// <summary>定时上传成功（v2+）。</summary>
    ScheduledUpload,
    /// <summary>选择性上传成功（v1.1.0+；仅提交用户勾选的文件）。</summary>
    SelectiveUpload,
}

/// <summary>一条历史记录（提交、推送、失败、重试、用户操作等）。</summary>
public sealed class HistoryEvent
{
    public long Id { get; set; }
    public long? RepoId { get; set; }
    public HistoryKind Kind { get; set; }
    public string Message { get; set; } = "";
    public string? Detail { get; set; }
    /// <summary>本次提交涉及的文件清单（JSON 数组）。</summary>
    public string? FilesJson { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
