using System.Text.Json;
using GasM.Core.App;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// JSON Lines 日志测试：每行一个合法 JSON 对象，线程安全，Dispose 后拒绝写入。
/// 注意：测试运行器对每个测试类只实例化一次，各用例必须使用独立子目录，避免共享文件累积。
/// </summary>
public sealed class JsonLineLoggerTests : IDisposable
{
    private readonly string _root;

    public JsonLineLoggerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "GasM.LoggerTests." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private string NewCaseDir()
    {
        string dir = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Test]
    public void Log_WritesValidJsonLines_WithLevelMsgAndData()
    {
        string dir = NewCaseDir();
        var logger = new JsonLineLogger(dir);
        logger.Log("INFO", "应用启动");
        logger.Log("WARN", "磁盘空间不足", new { free = 1024 });

        string file = logger.CurrentFilePath;
        Assert.NotEmpty(file);
        Assert.True(File.Exists(file));
        logger.Dispose(); // 先关闭写入句柄，再以默认共享读取（避免共享冲突）

        string[] lines = File.ReadAllLines(file);
        Assert.Equal(2, lines.Length);

        using var doc0 = JsonDocument.Parse(lines[0]);
        Assert.Equal("INFO", doc0.RootElement.GetProperty("level").GetString());
        Assert.Equal("应用启动", doc0.RootElement.GetProperty("msg").GetString());
        Assert.True(doc0.RootElement.TryGetProperty("ts", out _), "应包含时间戳字段");

        using var doc1 = JsonDocument.Parse(lines[1]);
        Assert.Equal("WARN", doc1.RootElement.GetProperty("level").GetString());
        Assert.Equal(1024, doc1.RootElement.GetProperty("data").GetProperty("free").GetInt64());
    }

    [Test]
    public void Log_FileName_HasPrefixAndDate()
    {
        var logger = new JsonLineLogger(NewCaseDir());
        string name = Path.GetFileName(logger.CurrentFilePath);
        Assert.True(name.StartsWith("gasM-", StringComparison.Ordinal), $"文件名应以 gasM- 开头: {name}");
        Assert.True(name.EndsWith(".log", StringComparison.Ordinal), $"文件名应以 .log 结尾: {name}");
        Assert.Contains(DateTime.Now.ToString("yyyyMMdd"), name);
    }

    [Test]
    public void Log_AfterDispose_ThrowsObjectDisposedException()
    {
        var logger = new JsonLineLogger(NewCaseDir());
        logger.Log("INFO", "x");
        logger.Dispose();
        logger.Dispose(); // 幂等
        Assert.Throws<ObjectDisposedException>(() => logger.Log("INFO", "y"));
    }

    [Test]
    public void Log_ConcurrentWrites_AllLinesSurvive()
    {
        var logger = new JsonLineLogger(NewCaseDir());
        const int writers = 4;
        const int perWriter = 50;
        var tasks = new Task[writers];
        for (int w = 0; w < writers; w++)
        {
            int id = w;
            tasks[w] = Task.Run(() =>
            {
                for (int i = 0; i < perWriter; i++)
                    logger.Log("INFO", $"writer-{id}-line-{i}");
            });
        }
        Task.WaitAll(tasks);
        logger.Dispose(); // 先关闭写入句柄再读取

        string[] lines = File.ReadAllLines(logger.CurrentFilePath);
        Assert.Equal(writers * perWriter, lines.Length);
        foreach (string line in lines)
            using (JsonDocument.Parse(line)) { } // 每行都必须是合法 JSON
    }
}