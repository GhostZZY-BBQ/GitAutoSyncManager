using System.Runtime.InteropServices;

namespace GasM.Core.Data;

/// <summary>
/// 线程安全的 SQLite 连接封装：单数据库句柄 + 串行化门闩。
/// 支持参数化查询（object? 自动绑定：null/bool/int/long/double/string/byte[]）。
/// </summary>
public sealed class SqliteConnection : IDisposable
{
    private IntPtr _db;
    private readonly object _gate = new();
    private bool _disposed;

    /// <summary>数据库文件路径。</summary>
    public string FileName { get; }

    private SqliteConnection(string fileName, IntPtr db)
    {
        FileName = fileName;
        _db = db;
    }

    public static SqliteConnection Open(string path, bool readOnly = false)
    {
        string? dir = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        int flags = readOnly
            ? SqliteNative.OpenReadOnly
            : SqliteNative.OpenReadWrite | SqliteNative.OpenCreate;

        int rc = SqliteNative.sqlite3_open_v2(path, out IntPtr db, flags, null);
        if (rc != 0)
        {
            string? msg = SqliteNative.PtrToUtf8(SqliteNative.sqlite3_errmsg(db));
            if (db != IntPtr.Zero) SqliteNative.sqlite3_close_v2(db);
            throw new SqliteException($"无法打开数据库 {path}：{msg ?? "rc=" + rc}");
        }

        var conn = new SqliteConnection(path, db);
        conn.Execute("PRAGMA busy_timeout=5000");
        if (!readOnly) conn.Execute("PRAGMA journal_mode=WAL");
        return conn;
    }

    /// <summary>执行 DDL/DML，返回受影响行数。</summary>
    public int Execute(string sql, params object?[] ps)
    {
        lock (_gate)
        {
            EnsureOpen();
            IntPtr stmt = Prepare(sql);
            try
            {
                BindAll(stmt, ps);
                int rc = SqliteNative.sqlite3_step(stmt);
                if (rc != SqliteNative.Done && rc != SqliteNative.Row)
                    throw LastError($"执行失败: {sql}");
                return SqliteNative.sqlite3_changes(_db);
            }
            finally
            {
                SqliteNative.sqlite3_finalize(stmt);
            }
        }
    }

    /// <summary>最近一次插入的 rowid。</summary>
    public long LastInsertRowId
    {
        get { lock (_gate) { EnsureOpen(); return SqliteNative.sqlite3_last_insert_rowid(_db); } }
    }

    /// <summary>查询多行。</summary>
    public List<SqliteRow> Query(string sql, params object?[] ps)
    {
        lock (_gate)
        {
            EnsureOpen();
            IntPtr stmt = Prepare(sql);
            try
            {
                BindAll(stmt, ps);
                int cols = SqliteNative.sqlite3_column_count(stmt);
                var names = new string[cols];
                for (int i = 0; i < cols; i++)
                    names[i] = SqliteNative.PtrToUtf8(SqliteNative.sqlite3_column_name(stmt, i)) ?? ("col" + i);

                var rows = new List<SqliteRow>();
                int rc;
                while ((rc = SqliteNative.sqlite3_step(stmt)) == SqliteNative.Row)
                {
                    var values = new Dictionary<string, object?>(cols, StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < cols; i++)
                    {
                        object? v = SqliteNative.sqlite3_column_type(stmt, i) switch
                        {
                            SqliteNative.TypeInteger => SqliteNative.sqlite3_column_int64(stmt, i),
                            SqliteNative.TypeFloat => SqliteNative.sqlite3_column_double(stmt, i),
                            SqliteNative.TypeText => SqliteNative.PtrToUtf8(SqliteNative.sqlite3_column_text(stmt, i)),
                            SqliteNative.TypeBlob => ReadBlob(stmt, i),
                            _ => null,
                        };
                        values[names[i]] = v;
                    }
                    rows.Add(new SqliteRow(values));
                }
                if (rc != SqliteNative.Done) throw LastError($"查询失败: {sql}");
                return rows;
            }
            finally
            {
                SqliteNative.sqlite3_finalize(stmt);
            }
        }
    }

    /// <summary>返回首行首列，无结果返回 null。</summary>
    public object? Scalar(string sql, params object?[] ps)
    {
        List<SqliteRow> rows = Query(sql, ps);
        if (rows.Count == 0) return null;
        foreach (var kv in rows[0].Values) return kv.Value;
        return null;
    }

    private IntPtr Prepare(string sql)
    {
        int rc = SqliteNative.sqlite3_prepare_v2(_db, sql, -1, out IntPtr stmt, IntPtr.Zero);
        if (rc != 0 || stmt == IntPtr.Zero) throw LastError($"准备语句失败: {sql}");
        return stmt;
    }

    private static void BindAll(IntPtr stmt, object?[] ps)
    {
        for (int i = 0; i < ps.Length; i++)
        {
            int idx = i + 1;
            switch (ps[i])
            {
                case null:
                    SqliteNative.sqlite3_bind_null(stmt, idx);
                    break;
                case bool b:
                    SqliteNative.sqlite3_bind_int64(stmt, idx, b ? 1 : 0);
                    break;
                case int n:
                    SqliteNative.sqlite3_bind_int64(stmt, idx, n);
                    break;
                case long l:
                    SqliteNative.sqlite3_bind_int64(stmt, idx, l);
                    break;
                case double d:
                    SqliteNative.sqlite3_bind_double(stmt, idx, d);
                    break;
                case string s:
                {
                    IntPtr mem = SqliteNative.DupUtf8(s);
                    try { SqliteNative.sqlite3_bind_text(stmt, idx, mem, -1, SqliteNative.Transient); }
                    finally { Marshal.FreeHGlobal(mem); }
                    break;
                }
                case byte[] b:
                {
                    IntPtr mem = Marshal.AllocHGlobal(Math.Max(b.Length, 1));
                    if (b.Length > 0) Marshal.Copy(b, 0, mem, b.Length);
                    try { SqliteNative.sqlite3_bind_blob(stmt, idx, mem, b.Length, SqliteNative.Transient); }
                    finally { Marshal.FreeHGlobal(mem); }
                    break;
                }
                default:
                    throw new SqliteException($"不支持的参数类型: {ps[i]?.GetType().Name ?? "null"}");
            }
        }
    }

    private static byte[] ReadBlob(IntPtr stmt, int i)
    {
        int len = SqliteNative.sqlite3_column_bytes(stmt, i);
        IntPtr p = SqliteNative.sqlite3_column_blob(stmt, i);
        if (len <= 0 || p == IntPtr.Zero) return Array.Empty<byte>();
        var bytes = new byte[len];
        Marshal.Copy(p, bytes, 0, len);
        return bytes;
    }

    private SqliteException LastError(string context)
    {
        string? msg = SqliteNative.PtrToUtf8(SqliteNative.sqlite3_errmsg(_db));
        return new SqliteException(msg != null ? context + ": " + msg : context);
    }

    private void EnsureOpen()
    {
        if (_disposed || _db == IntPtr.Zero) throw new SqliteException("数据库连接已关闭");
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (!_disposed && _db != IntPtr.Zero)
            {
                SqliteNative.sqlite3_close_v2(_db);
                _db = IntPtr.Zero;
                _disposed = true;
            }
        }
    }
}

/// <summary>一行查询结果。</summary>
public sealed class SqliteRow
{
    private readonly Dictionary<string, object?> _values;

    internal SqliteRow(Dictionary<string, object?> values) => _values = values;

    public IEnumerable<KeyValuePair<string, object?>> Values => _values;

    public object? this[string key] => _values.TryGetValue(key, out var v) ? v : null;

    public string? GetString(string key) => this[key] as string;

    public long GetInt64(string key) => Convert.ToInt64(this[key]);

    public bool GetBoolean(string key)
    {
        object? v = this[key];
        return v != null && Convert.ToInt64(v) != 0;
    }
}
