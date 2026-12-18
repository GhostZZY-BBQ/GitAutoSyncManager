using GasM.Core.Models;

namespace GasM.Core.Data;

/// <summary>历史记录存储与查询。</summary>
public sealed class HistoryRepository
{
    private readonly Database _db;

    internal HistoryRepository(Database db) => _db = db;

    private SqliteConnection C => _db.Connection;

    public long Add(HistoryEvent e)
    {
        if (e.CreatedAt == default) e.CreatedAt = DateTime.UtcNow;
        C.Execute("INSERT INTO history(repo_id,kind,message,detail,files_json,created_at) VALUES(?,?,?,?,?,?)",
            e.RepoId, e.Kind.ToString(), e.Message, e.Detail, e.FilesJson, Db.F(e.CreatedAt));
        e.Id = C.LastInsertRowId;
        return e.Id;
    }

    /// <summary>查询历史（最新在前）。</summary>
    public List<HistoryEvent> Query(long? repoId = null, HistoryKind? kind = null, int limit = 200, long? beforeId = null)
    {
        var sql = new System.Text.StringBuilder("SELECT * FROM history WHERE 1=1");
        var ps = new List<object?>();
        if (repoId.HasValue) { sql.Append(" AND repo_id=?"); ps.Add(repoId.Value); }
        if (kind.HasValue) { sql.Append(" AND kind=?"); ps.Add(kind.Value.ToString()); }
        if (beforeId.HasValue) { sql.Append(" AND id<?"); ps.Add(beforeId.Value); }
        sql.Append(" ORDER BY id DESC LIMIT ?");
        ps.Add(limit);
        return C.Query(sql.ToString(), ps.ToArray()).Select(MapRow).ToList();
    }

    private static HistoryEvent MapRow(SqliteRow r) => new()
    {
        Id = r.GetInt64("id"),
        RepoId = r["repo_id"] is long rid ? rid : null,
        Kind = Enum.TryParse<HistoryKind>(r.GetString("kind"), true, out var k) ? k : HistoryKind.Info,
        Message = r.GetString("message") ?? "",
        Detail = r.GetString("detail"),
        FilesJson = r.GetString("files_json"),
        CreatedAt = Db.ParseDt(r.GetString("created_at")) ?? DateTime.UtcNow,
    };
}
