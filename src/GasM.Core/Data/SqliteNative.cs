using System.Runtime.InteropServices;
using System.Text;

namespace GasM.Core.Data;

/// <summary>
/// sqlite3 C API 的 P/Invoke 封装（离线环境无法使用 Microsoft.Data.Sqlite NuGet 包）。
/// 原生库为 third_party/sqlite3.dll：SQLitePCLRaw 的 e_sqlite3 amalgamation 构建
/// （来源：本机 Visual Studio PublicAssemblies\SQLite\runtimes\win-x64\native\e_sqlite3.dll；
/// SQLite 本体为公有领域授权，SQLitePCLRaw 为 MIT 授权）。
/// 注意：曾尝试使用 Python 运行库附带的 sqlite3.dll，但其 open 系列调用必现
/// 0xC0000005 访问崩溃（构建配置不适合外部调用），已弃用。
/// 构建时随应用/测试输出目录分发。所有字符串按 UTF-8 处理。
/// </summary>
internal static class SqliteNative
{
    public const int OpenReadOnly = 0x00000001;
    public const int OpenReadWrite = 0x00000002;
    public const int OpenCreate = 0x00000004;

    public const int Row = 100;  // SQLITE_ROW
    public const int Done = 101; // SQLITE_DONE

    // 列类型
    public const int TypeInteger = 1;
    public const int TypeFloat = 2;
    public const int TypeText = 3;
    public const int TypeBlob = 4;

    /// <summary>SQLITE_TRANSIENT：SQLite 立即复制数据，调用方可释放缓冲区。</summary>
    public static readonly IntPtr Transient = new(-1);

    [DllImport("sqlite3")]
    public static extern int sqlite3_open_v2(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string filename,
        out IntPtr db, int flags,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? vfs);

    [DllImport("sqlite3")]
    public static extern int sqlite3_close_v2(IntPtr db);

    [DllImport("sqlite3")]
    public static extern int sqlite3_exec(
        IntPtr db,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string sql,
        IntPtr callback, IntPtr userData, out IntPtr errMsg);

    [DllImport("sqlite3")]
    public static extern IntPtr sqlite3_errmsg(IntPtr db);

    [DllImport("sqlite3")]
    public static extern int sqlite3_busy_timeout(IntPtr db, int ms);

    [DllImport("sqlite3")]
    public static extern int sqlite3_prepare_v2(
        IntPtr db,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string sql,
        int nByte, out IntPtr stmt, IntPtr tail);

    [DllImport("sqlite3")]
    public static extern int sqlite3_step(IntPtr stmt);

    [DllImport("sqlite3")]
    public static extern int sqlite3_finalize(IntPtr stmt);

    [DllImport("sqlite3")]
    public static extern int sqlite3_column_count(IntPtr stmt);

    [DllImport("sqlite3")]
    public static extern IntPtr sqlite3_column_name(IntPtr stmt, int index);

    [DllImport("sqlite3")]
    public static extern int sqlite3_column_type(IntPtr stmt, int index);

    [DllImport("sqlite3")]
    public static extern long sqlite3_column_int64(IntPtr stmt, int index);

    [DllImport("sqlite3")]
    public static extern double sqlite3_column_double(IntPtr stmt, int index);

    [DllImport("sqlite3")]
    public static extern IntPtr sqlite3_column_text(IntPtr stmt, int index);

    [DllImport("sqlite3")]
    public static extern IntPtr sqlite3_column_blob(IntPtr stmt, int index);

    [DllImport("sqlite3")]
    public static extern int sqlite3_column_bytes(IntPtr stmt, int index);

    [DllImport("sqlite3")]
    public static extern int sqlite3_bind_null(IntPtr stmt, int index);

    [DllImport("sqlite3")]
    public static extern int sqlite3_bind_int64(IntPtr stmt, int index, long value);

    [DllImport("sqlite3")]
    public static extern int sqlite3_bind_double(IntPtr stmt, int index, double value);

    [DllImport("sqlite3")]
    public static extern int sqlite3_bind_text(IntPtr stmt, int index, IntPtr text, int nByte, IntPtr flags);

    [DllImport("sqlite3")]
    public static extern int sqlite3_bind_blob(IntPtr stmt, int index, IntPtr data, int nByte, IntPtr flags);

    [DllImport("sqlite3")]
    public static extern long sqlite3_last_insert_rowid(IntPtr db);

    [DllImport("sqlite3")]
    public static extern int sqlite3_changes(IntPtr db);

    public static string? PtrToUtf8(IntPtr ptr) =>
        ptr == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(ptr);

    /// <summary>复制 UTF-8 字符串到非托管内存（以 NUL 结尾，调用方负责释放）。</summary>
    public static IntPtr DupUtf8(string s)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(s);
        IntPtr mem = Marshal.AllocHGlobal(bytes.Length + 1);
        Marshal.Copy(bytes, 0, mem, bytes.Length);
        Marshal.WriteByte(mem, bytes.Length, 0);
        return mem;
    }
}
