using GasM.Core.Data;
using GasM.Core.Models;
using GasM.Core.Sync;

namespace GasM.Core.App;

/// <summary>
/// 单个被管理仓库的会话：持有一个真实 SyncEngine 实例并转发其事件。
/// UI 层只依赖本类型，不直接构造引擎。
/// </summary>
public sealed class RepoSession : IDisposable
{
    private bool _disposed;

    internal RepoSession(Database db, RepoInfo repo)
    {
        Repo = repo;
        Engine = new SyncEngine(db, repo);
        Engine.StateChanged += s => StateChanged?.Invoke(s);
        Engine.HistoryLogged += e => HistoryLogged?.Invoke(e);
    }

    public RepoInfo Repo { get; }
    public SyncEngine Engine { get; }

    public event Action<RepoState>? StateChanged;
    public event Action<HistoryEvent>? HistoryLogged;

    public Task StartAsync(CancellationToken ct = default) => Engine.StartAsync(ct);
    public void Pause() => Engine.Pause();
    public void Resume() => Engine.Resume();
    public Task SyncNowAsync(CancellationToken ct = default) => Engine.SyncNowAsync(ct);

    /// <summary>本地计算的推送积压（领先提交数，不联网）；无推送目标或失败时返回 null。</summary>
    public Task<int?> GetLocalAheadCountAsync(CancellationToken ct = default) => Engine.GetLocalAheadCountAsync(ct);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Engine.Stop();
        Engine.Dispose();
    }
}
