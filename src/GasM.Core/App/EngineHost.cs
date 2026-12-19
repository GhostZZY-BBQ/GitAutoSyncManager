using GasM.Core.Data;
using GasM.Core.Git;
using GasM.Core.Localization;
using GasM.Core.Models;

namespace GasM.Core.App;

/// <summary>
/// 引擎宿主：管理多个 RepoSession（每仓库一个真实 SyncEngine），提供添加/移除/启停/暂停恢复，
/// 以及 Stop 时的确定性资源释放（引擎 Stop+Dispose → 数据库关闭）。
/// 这是 WPF UI 与同步引擎之间的唯一编排层，也是"关闭/重启恢复"行为的可测试边界。
/// </summary>
public sealed class EngineHost : IDisposable, IAsyncDisposable
{
    private readonly Database _db;
    private readonly Dictionary<long, RepoSession> _sessions = new();
    private readonly object _gate = new();
    private bool _stopped;

    private EngineHost(Database db) => _db = db;

    /// <summary>打开数据库并启动所有 Enabled 仓库的引擎（重启恢复入口）。</summary>
    public static async Task<EngineHost> OpenAsync(string databasePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        return await OpenAsync(Database.Open(databasePath));
    }

    public static async Task<EngineHost> OpenAsync(Database db)
    {
        var host = new EngineHost(db);
        foreach (RepoInfo repo in db.Repos.GetAll())
        {
            if (!repo.Enabled) continue;
            RepoSession session = host.CreateSession(repo);
            lock (host._gate) { host._sessions[repo.Id] = session; }
            try
            {
                await session.StartAsync();
            }
            catch
            {
                lock (host._gate) { host._sessions.Remove(repo.Id); }
                session.Dispose();
                throw;
            }
        }
        return host;
    }

    /// <summary>会话集合变化（增删/启停）时触发；UI 据此刷新列表。</summary>
    public event Action? SessionsChanged;

    public IReadOnlyList<RepoSession> Sessions
    {
        get { lock (_gate) return _sessions.Values.ToList(); }
    }

    public RepoSession? Get(long repoId)
    {
        lock (_gate) return _sessions.TryGetValue(repoId, out RepoSession? s) ? s : null;
    }

    /// <summary>添加仓库：校验路径与 git 仓库有效性 → 落库 → 创建并启动引擎。</summary>
    public async Task<RepoSession> AddRepoAsync(RepoInfo repo)
    {
        EnsureNotStopped();
        if (string.IsNullOrWhiteSpace(repo.Path) || !Directory.Exists(repo.Path))
            throw new ArgumentException(L10n.F("Msg_Host_RepoPathNotExist", repo.Path), nameof(repo));
        if (!await new GitRepo(repo.Path).IsRepoAsync())
            throw new ArgumentException(L10n.F("Msg_Host_NotGitRepo", repo.Path), nameof(repo));

        RepoSession session;
        lock (_gate)
        {
            EnsureNotStopped();
            if (_db.Repos.GetByPath(repo.Path) != null)
                throw new DuplicateRepoException(L10n.F("Msg_Host_DuplicatePath", repo.Path));
            repo.Id = _db.Repos.Add(repo);
            session = CreateSession(repo);
            _sessions[repo.Id] = session;
        }

        try
        {
            await session.StartAsync();
        }
        catch
        {
            lock (_gate) { _sessions.Remove(session.Repo.Id); }
            session.Dispose();
            throw;
        }

        SessionsChanged?.Invoke();
        return session;
    }

    /// <summary>
    /// 更新仓库设置。enabled=false 时停止并移除会话；enabled=true 且无会话时重建并启动。
    /// v3 起仓库不再有 自动提交/自动推送 开关（上传统一由 UploadService 按扫描间隔/一键执行），
    /// 本方法只处理启用/禁用。
    /// </summary>
    public async Task UpdateRepoAsync(long repoId, bool enabled)
    {
        EnsureNotStopped();
        RepoInfo repo;
        RepoSession? existing;
        lock (_gate)
        {
            EnsureNotStopped();
            repo = _db.Repos.Get(repoId) ?? throw new InvalidOperationException(L10n.F("Msg_Host_RepoNotFound", repoId));
            _sessions.TryGetValue(repoId, out existing);
        }

        // 有会话时必须修改引擎持有的同一 RepoInfo 对象（引擎每周期实时读取），否则运行中的引擎看不到设置变化
        RepoInfo target = existing?.Repo ?? repo;
        target.Enabled = enabled;
        _db.Repos.Update(target);

        if (!enabled)
        {
            if (existing != null)
            {
                lock (_gate) { _sessions.Remove(repoId); }
                existing.Dispose();
            }
        }
        else if (existing == null)
        {
            RepoSession session = CreateSession(repo);
            lock (_gate)
            {
                EnsureNotStopped();
                _sessions[repoId] = session;
            }
            try { await session.StartAsync(); }
            catch
            {
                lock (_gate) { _sessions.Remove(repoId); }
                session.Dispose();
                throw;
            }
        }

        SessionsChanged?.Invoke();
    }

    /// <summary>移除仓库：停止并释放引擎 → 删除数据库行。</summary>
    public async Task RemoveRepoAsync(long repoId)
    {
        EnsureNotStopped();
        RepoSession? session;
        lock (_gate)
        {
            EnsureNotStopped();
            _sessions.TryGetValue(repoId, out session);
            _sessions.Remove(repoId);
        }
        session?.Dispose();
        _db.Repos.Remove(repoId);
        SessionsChanged?.Invoke();
    }

    public void Pause(long repoId) => Get(repoId)?.Pause();
    public void Resume(long repoId) => Get(repoId)?.Resume();
    public Task SyncNowAsync(long repoId) => Get(repoId)?.SyncNowAsync() ?? Task.CompletedTask;

    /// <summary>从数据库实时读取单个仓库记录（UI 刷新用；停止后抛 InvalidOperationException）。</summary>
    public RepoInfo? GetRepo(long repoId)
    {
        EnsureNotStopped();
        return _db.Repos.Get(repoId);
    }

    /// <summary>从数据库实时读取全部管理仓库（UI 列表刷新用；停止后抛 InvalidOperationException）。</summary>
    public IReadOnlyList<RepoInfo> GetRepos()
    {
        EnsureNotStopped();
        return _db.Repos.GetAll();
    }

    /// <summary>读取同步历史（UI 历史页展示用，最新在前；支持 beforeId 分页；停止后抛 InvalidOperationException）。</summary>
    public IReadOnlyList<HistoryEvent> GetHistory(long? repoId = null, int limit = 200, long? beforeId = null)
    {
        EnsureNotStopped();
        return _db.History.Query(repoId, null, limit, beforeId);
    }

    /// <summary>全局设置键值存储（UI 设置页读写；停止后抛 InvalidOperationException）。</summary>
    public SettingsRepository Settings
    {
        get
        {
            EnsureNotStopped();
            return _db.Settings;
        }
    }

    /// <summary>历史仓储（上传服务写入 ManualUpload/ScheduledUpload 等历史；停止后抛 InvalidOperationException）。</summary>
    public HistoryRepository History
    {
        get
        {
            EnsureNotStopped();
            return _db.History;
        }
    }

    /// <summary>仓库记录仓储（上传服务刷新 last_sync_at 等；停止后抛 InvalidOperationException）。</summary>
    public RepoRepository Repos
    {
        get
        {
            EnsureNotStopped();
            return _db.Repos;
        }
    }

    /// <summary>数据库文件路径（UI 诊断展示；停止后仍可读）。</summary>
    public string DatabasePath => _db.FileName;

    /// <summary>
    /// 指定仓库的推送积压（本地计算的领先提交数，不联网）。
    /// 仓库不存在、会话已停止、无推送目标或计算失败时返回 null，不抛异常。
    /// </summary>
    public Task<int?> GetPushBacklogAsync(long repoId)
        => Get(repoId)?.GetLocalAheadCountAsync() ?? Task.FromResult<int?>(null);

    /// <summary>停止主机：所有引擎 Stop+Dispose → 数据库关闭。幂等；之后所有操作抛 InvalidOperationException。</summary>
    public void Stop()
    {
        List<RepoSession> sessions;
        lock (_gate)
        {
            if (_stopped) return;
            _stopped = true;
            sessions = _sessions.Values.ToList();
            _sessions.Clear();
        }
        foreach (RepoSession s in sessions)
        {
            try { s.Dispose(); } catch { /* 单个引擎释放失败不阻断其余清理 */ }
        }
        _db.Dispose();
        SessionsChanged?.Invoke();
    }

    public void Dispose() => Stop();

    public ValueTask DisposeAsync()
    {
        Stop();
        return ValueTask.CompletedTask;
    }

    private RepoSession CreateSession(RepoInfo repo) => new(_db, repo);

    private void EnsureNotStopped()
    {
        if (_stopped) throw new InvalidOperationException(L10n.T("Msg_Host_Stopped"));
    }
}
