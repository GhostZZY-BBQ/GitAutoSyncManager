namespace GasM.Core.Data;

/// <summary>SQLite 操作失败。</summary>
public class SqliteException : Exception
{
    public SqliteException(string message) : base(message) { }
}

/// <summary>尝试添加已被管理的路径。</summary>
public sealed class DuplicateRepoException : Exception
{
    public DuplicateRepoException(string message) : base(message) { }
}
