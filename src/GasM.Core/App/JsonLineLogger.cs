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
        _directory = directory;
        _prefix = prefix;
        Directory.CreateDirectory(directory);
        _currentDate = DateTime.Now.ToString("yyyyMMdd");
        CurrentFilePath = Path.Combine(directory, $"{_prefix}-{_currentDate}.log");
    }

    /// <summary>当前日志文件完整路径（随本地日期滚动；构造时即确定）。</summary>
    public string CurrentFilePath { get; private set; } = "";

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
