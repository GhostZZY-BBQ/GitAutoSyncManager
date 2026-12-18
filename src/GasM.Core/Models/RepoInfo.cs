namespace GasM.Core.Models;

/// <summary>被管理仓库的持久化记录。</summary>
public sealed class RepoInfo
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public bool AutoCommit { get; set; } = true;
    public bool AutoPush { get; set; } = true;
    /// <summary>防抖秒数，默认 60。</summary>
    public int DebounceSeconds { get; set; } = 60;
    public bool Enabled { get; set; } = true;
    public RepoState State { get; set; } = RepoState.Idle;
    public DateTime? LastSyncAt { get; set; }
    public string? LastError { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
