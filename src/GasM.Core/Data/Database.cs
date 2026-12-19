using GasM.Core.Models;

namespace GasM.Core.Data;

/// <summary>
/// SQLite 数据库入口：建库、迁移、仓储访问。
/// 数据库文件默认建议放在 %LOCALAPPDATA%\GasM\gasM.db。
/// </summary>
public sealed class Database : IDisposable
{
    private readonly SqliteConnection _conn;

    /// <summary>数据库文件路径。</summary>
    public string FileName => _conn.FileName;

    public RepoRepository Repos { get; }
    public SettingsRepository Settings { get; }
    public HistoryRepository History { get; }

    private Database(SqliteConnection conn)
    {
        _conn = conn;
        Repos = new RepoRepository(this);
        Settings = new SettingsRepository(this);
        History = new HistoryRepository(this);
    }

    public static Database Open(string path)
    {
        var db = new Database(SqliteConnection.Open(path));
        db.Migrate();
        return db;
    }

    internal SqliteConnection Connection => _conn;

    /// <summary>当前架构版本（PRAGMA user_version）。</summary>
    public int UserVersion => Convert.ToInt32(_conn.Scalar("PRAGMA user_version"));

    /// <summary>检查表是否存在（诊断/迁移用）。</summary>
    public bool TableExists(string name) =>
        _conn.Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=?", name) is long c && c > 0;

    /// <summary>
    /// 迁移：按 user_version 逐级升级。当前为版本 2。
    /// </summary>
    public void Migrate()
    {
        int version = UserVersion;

        if (version < 1)
        {
            _conn.Execute(@"
CREATE TABLE IF NOT EXISTS repositories(
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    name TEXT NOT NULL,
    path TEXT NOT NULL UNIQUE,
    auto_commit INTEGER NOT NULL DEFAULT 1,
    auto_push INTEGER NOT NULL DEFAULT 1,
    debounce_seconds INTEGER NOT NULL DEFAULT 60,
    enabled INTEGER NOT NULL DEFAULT 1,
    state TEXT NOT NULL DEFAULT 'Idle',
    last_sync_at TEXT NULL,
    last_error TEXT NULL,
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL
);");
            _conn.Execute(@"
CREATE TABLE IF NOT EXISTS settings(
    key TEXT PRIMARY KEY,
    value TEXT NOT NULL
);");
            _conn.Execute(@"
CREATE TABLE IF NOT EXISTS history(
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    repo_id INTEGER NULL,
    kind TEXT NOT NULL,
    message TEXT NOT NULL,
    detail TEXT NULL,
    files_json TEXT NULL,
    created_at TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_history_repo ON history(repo_id);
CREATE INDEX IF NOT EXISTS idx_history_created ON history(created_at);");
            _conn.Execute("PRAGMA user_version=1");
        }

        if (version < 2)
        {
            // v2：自动提交与自动上传分离。
            // 旧版 auto_push=1 表示提交后由引擎自动推送；现在上传仅通过"一键上传/定时上传"执行。
            // 存量 auto_push=1 一律翻转为 0（自动提交行为不变），并写入迁移标记（幂等）。
            long affected = Convert.ToInt64(_conn.Scalar("SELECT COUNT(*) FROM repositories WHERE auto_push=1"));
            _conn.Execute("UPDATE repositories SET auto_push=0, updated_at=? WHERE auto_push=1", Db.F(DateTime.UtcNow));
            _conn.Execute(
                "INSERT INTO settings(key,value) VALUES(?,?) ON CONFLICT(key) DO NOTHING",
                "upload.policy.migrated.v2", Db.F(DateTime.UtcNow) + "|affected=" + affected);
            _conn.Execute("PRAGMA user_version=2");
        }
    }

    public void Dispose() => _conn.Dispose();
}

/// <summary>数据层共享的格式化/解析工具。</summary>
internal static class Db
{
    public static string F(DateTime dt) => dt.ToString("O");

    public static DateTime? ParseDt(string? s) =>
        DateTime.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind, out var d) ? d : null;

    public static RepoState ParseState(string? s) =>
        Enum.TryParse<RepoState>(s, true, out var v) ? v : RepoState.Idle;
}
