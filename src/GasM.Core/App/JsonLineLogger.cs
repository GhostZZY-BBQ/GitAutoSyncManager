using System.Globalization;
using System.Text.Json;

namespace GasM.Core.App;

/// <summary>
/// JSON Lines 日志：每行一个合法 JSON 对象（ts/level/msg/data），按日本地日期分文件
/// （gasM-yyyyMMdd.log），线程安全，写入即刷新。Dispose 后拒绝写入（ObjectDisposedException）。
/// </summary>
public sealed class JsonLineLogger : IDisposable
{
    private readonly object _gate = new();
    private readonly string _directory;
    private readonly string _prefix;
    private StreamWriter? _writer;
    private string _currentDate = "";
    private bool _disposed;

    public JsonLineLogger(string directory, string prefix = "gasM")
    {
        _directory = Path.GetFullPath(directory);
        _prefix = prefix;
        Directory.CreateDirectory(_directory);
        _currentDate = DateTime.Now.ToString("yyyyMMdd");
        CurrentFilePath = Path.Combine(_directory, $"{_prefix}-{_currentDate}.log");
    }

    /// <summary>当前日志文件完整路径（随本地日期滚动；构造时即确定）。</summary>
    public string CurrentFilePath { get; private set; } = "";

    /// <summary>日志目录完整路径。</summary>
    public string DirectoryPath => _directory;

    /// <summary>
    /// 校验路径是否为本写入器可清理的日志文件：必须直接位于日志目录内，
    /// 文件名精确为「前缀-yyyyMMdd.log」（ASCII 数字、真实日期、区分大小写）。
    /// </summary>
    public bool IsManagedLogFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string full;
        try { full = Path.GetFullPath(path); } catch { return false; }
        string dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_directory));
        string parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(full)) ?? "";
        if (!string.Equals(parent, dir, StringComparison.OrdinalIgnoreCase)) return false;

        string name = Path.GetFileName(full);
        string expectedPrefix = _prefix + "-";
        const string extension = ".log";
        if (!name.StartsWith(expectedPrefix, StringComparison.Ordinal)
            || !name.EndsWith(extension, StringComparison.Ordinal)
            || name.Length != expectedPrefix.Length + 8 + extension.Length)
            return false;

        ReadOnlySpan<char> date = name.AsSpan(expectedPrefix.Length, 8);
        foreach (char ch in date)
        {
            if (ch is < '0' or > '9') return false;
        }
        return DateOnly.TryParseExact(date, "yyyyMMdd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out _);
    }

    /// <summary>
    /// 清空本写入器目录内匹配 gasM-yyyyMMdd.log 的日志文件。
    /// 只枚举 _directory 一级文件并逐个校验目录、精确文件名与日期，跳过重解析点（符号链接），
    /// 不删除数据库、历史、同步状态、其他日志或子目录；调用期间持锁，
    /// 阻止本写入器的并发写入在清理中途继续向文件追加。
    /// </summary>
    public int ClearLogs()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            int cleared = 0;
            try
            {
                try { _writer?.Dispose(); } finally { _writer = null; }
                Directory.CreateDirectory(_directory);
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = false,
                    AttributesToSkip = 0,
                    IgnoreInaccessible = false,
                    ReturnSpecialDirectories = false,
                };
                foreach (string path in Directory.EnumerateFiles(_directory, "*", options)
                             .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    if (!IsManagedLogFile(path)) continue;
                    FileAttributes attributes;
                    try { attributes = File.GetAttributes(path); }
                    catch (FileNotFoundException) { continue; }
                    catch (DirectoryNotFoundException) { continue; }
                    if ((attributes & FileAttributes.ReparsePoint) != 0) continue;

                    using (new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None)) { }
                    if (new FileInfo(path).Length == 0) cleared++;
                }
                return cleared;
            }
            finally
            {
                _currentDate = "";
                RotateIfNeeded();
            }
        }
    }

    public void Log(string level, string message, object? data = null)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            RotateIfNeeded();

            var payload = new Dictionary<string, object?>
            {
                ["ts"] = DateTimeOffset.Now.ToString("o"),
                ["level"] = level,
                ["msg"] = message,
            };
            if (data != null) payload["data"] = data;

            _writer!.WriteLine(JsonSerializer.Serialize(payload));
            _writer.Flush();
        }
    }

    private void RotateIfNeeded()
    {
        string today = DateTime.Now.ToString("yyyyMMdd");
        if (_writer != null && today == _currentDate) return;

        _writer?.Dispose();
        _currentDate = today;
        string path = Path.Combine(_directory, $"{_prefix}-{today}.log");
        _writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write,
            FileShare.ReadWrite)) { AutoFlush = false };
        CurrentFilePath = path;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try { _writer?.Dispose(); } finally { _writer = null; }
        }
    }
}
