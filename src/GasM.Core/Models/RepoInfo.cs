namespace GasM.Core.Models;

/// <summary>被管理仓库的持久化记录。</summary>
public sealed class RepoInfo
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    /// <summary>
    /// 旧版「自动提交/自动推送」开关：v3 起已取消（上传统一由 UploadService 执行：
    /// 扫描变化 → 安全检查 → 自动生成提交摘要 → Commit → Push）。
    /// 新仓库一律为 false；列保留仅为旧数据库兼容。
    /// </summary>
    public bool AutoCommit { get; set; } = false;
    public bool AutoPush { get; set; } = false;
    /// <summary>防抖秒数，默认 60。</summary>
    public int DebounceSeconds { get; set; } = 60;
    public bool Enabled { get; set; } = true;
    public RepoState State { get; set; } = RepoState.Idle;
    public DateTime? LastSyncAt { get; set; }
    public string? LastError { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
