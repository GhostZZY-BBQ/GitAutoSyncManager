using GasM.Core.Models;

namespace GasM.Core.Data;

/// <summary>仓库管理记录 CRUD。Remove 只删除管理记录与历史，绝不触碰用户文件。</summary>
public sealed class RepoRepository
{
    private readonly Database _db;

    internal RepoRepository(Database db) => _db = db;

    private SqliteConnection C => _db.Connection;

    public long Add(RepoInfo repo)
    {
        if (GetByPath(repo.Path) != null)
            throw new DuplicateRepoException($"路径已被管理: {repo.Path}");

        DateTime now = DateTime.UtcNow;
        repo.CreatedAt = now;
        repo.UpdatedAt = now;
        try
        {
            C.Execute(@"
INSERT INTO repositories(name,path,auto_commit,auto_push,debounce_seconds,enabled,state,last_sync_at,last_error,created_at,updated_at)
VALUES(?,?,?,?,?,?,?,?,?,?,?)",
                repo.Name, repo.Path, repo.AutoCommit, repo.AutoPush, repo.DebounceSeconds,
                repo.Enabled, repo.State.ToString(), (string?)null, repo.LastError, Db.F(now), Db.F(now));
        }
        catch (SqliteException ex) when (ex.Message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase))
        {
            throw new DuplicateRepoException($"路径已被管理: {repo.Path}");
        }
        repo.Id = C.LastInsertRowId;
        return repo.Id;
    }

    public RepoInfo? Get(long id) =>
        MapOne(C.Query("SELECT * FROM repositories WHERE id=?", id));

    public RepoInfo? GetByPath(string path) =>
        MapOne(C.Query("SELECT * FROM repositories WHERE path=?", path));

    public List<RepoInfo> GetAll() =>
        C.Query("SELECT * FROM repositories ORDER BY name COLLATE NOCASE").Select(MapRow).ToList();

    public void Update(RepoInfo repo)
    {
        repo.UpdatedAt = DateTime.UtcNow;
        C.Execute(@"
UPDATE repositories SET name=?,path=?,auto_commit=?,auto_push=?,debounce_seconds=?,enabled=?,state=?,last_sync_at=?,last_error=?,updated_at=?
WHERE id=?",
            repo.Name, repo.Path, repo.AutoCommit, repo.AutoPush, repo.DebounceSeconds,
            repo.Enabled, repo.State.ToString(),
            repo.LastSyncAt.HasValue ? Db.F(repo.LastSyncAt.Value) : null,
            repo.LastError, Db.F(repo.UpdatedAt), repo.Id);
    }

    /// <summary>更新运行状态与错误信息。</summary>
    public void UpdateState(long id, RepoState state, string? error) =>
        C.Execute("UPDATE repositories SET state=?, last_error=?, updated_at=? WHERE id=?",
            state.ToString(), error, Db.F(DateTime.UtcNow), id);

    /// <summary>记录一次成功同步。</summary>
    public void UpdateLastSync(long id, RepoState state) =>
        C.Execute("UPDATE repositories SET state=?, last_sync_at=?, last_error=NULL, updated_at=? WHERE id=?",
            state.ToString(), Db.F(DateTime.UtcNow), Db.F(DateTime.UtcNow), id);

    /// <summary>上传成功后仅刷新 last_sync_at 与 updated_at（不改状态、不清错误——清错误是引擎职责）。</summary>
    public void TouchLastSync(long id) =>
        C.Execute("UPDATE repositories SET last_sync_at=?, updated_at=? WHERE id=?",
            Db.F(DateTime.UtcNow), Db.F(DateTime.UtcNow), id);

    /// <summary>移除管理记录（不删除用户文件），同时清理该仓库的历史记录。</summary>
    public void Remove(long id)
    {
        C.Execute("DELETE FROM repositories WHERE id=?", id);
        C.Execute("DELETE FROM history WHERE repo_id=?", id);
    }

    private RepoInfo? MapOne(List<SqliteRow> rows) => rows.Count > 0 ? MapRow(rows[0]) : null;

    private static RepoInfo MapRow(SqliteRow r) => new()
    {
        Id = r.GetInt64("id"),
        Name = r.GetString("name") ?? "",
        Path = r.GetString("path") ?? "",
        AutoCommit = r.GetBoolean("auto_commit"),
        AutoPush = r.GetBoolean("auto_push"),
        DebounceSeconds = (int)r.GetInt64("debounce_seconds"),
        Enabled = r.GetBoolean("enabled"),
        State = Db.ParseState(r.GetString("state")),
        LastSyncAt = Db.ParseDt(r.GetString("last_sync_at")),
        LastError = r.GetString("last_error"),
        CreatedAt = Db.ParseDt(r.GetString("created_at")) ?? DateTime.UtcNow,
        UpdatedAt = Db.ParseDt(r.GetString("updated_at")) ?? DateTime.UtcNow,
    };
}
