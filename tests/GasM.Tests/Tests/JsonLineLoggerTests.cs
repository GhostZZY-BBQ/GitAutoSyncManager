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
        Assert.Throws<ObjectDisposedException>(() => logger.ClearLogs());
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

    [Test]
    public void IsManagedLogFile_RequiresExactLogDirectoryNameAndCalendarDate()
    {
        string caseDir = NewCaseDir();
        string logDir = Path.Combine(caseDir, "logs");
        var logger = new JsonLineLogger(logDir);
        logger.Dispose();

        Assert.True(logger.IsManagedLogFile(logger.CurrentFilePath));
        Assert.True(logger.IsManagedLogFile(Path.Combine(logDir, "gasM-20240229.log")));

        Assert.False(logger.IsManagedLogFile(Path.Combine(caseDir, "gasM-20240229.log")));
        Assert.False(logger.IsManagedLogFile(Path.Combine(logDir, "nested", "gasM-20240229.log")));
        foreach (string invalidName in new[]
                 {
                     "gasm-20240229.log", "GASM-20240229.log", "gasM-20240229.LOG",
                     "gasM-2024022.log", "gasM-202402290.log", "gasM-abcdefgh.log",
                     "gasM-20240230.log", "gasM-20241301.log", "gasM-２０２４０２２９.log",
                     "other-20240229.log", "gasM-20240229.log.bak", "gasM-20240229.txt",
                 })
            Assert.False(logger.IsManagedLogFile(Path.Combine(logDir, invalidName)),
                $"不应视为本应用日志文件: {invalidName}");
    }

    [Test]
    public void ClearLogs_ClearsOnlyManagedLogFiles_AndPreservesUnrelatedData()
    {
        string caseDir = NewCaseDir();
        string logDir = Path.Combine(caseDir, "logs");
        Directory.CreateDirectory(logDir);
        var logger = new JsonLineLogger(logDir);
        try
        {
            logger.Log("INFO", "第一条日志");
            logger.Log("INFO", "第二条日志");
            string currentPath = logger.CurrentFilePath;

            string oldName1 = $"gasM-{DateTime.Today.AddDays(-1):yyyyMMdd}.log";
            string oldName2 = $"gasM-{DateTime.Today.AddDays(-2):yyyyMMdd}.log";
            string oldPath1 = Path.Combine(logDir, oldName1);
            string oldPath2 = Path.Combine(logDir, oldName2);
            File.WriteAllText(oldPath1, "old-log-1\n");
            File.WriteAllText(oldPath2, "old-log-2\n");

            // 日志目录内非本应用日志或非日志格式的文件必须原样保留。
            var preservedInLogDir = new Dictionary<string, string>
            {
                ["gasM.db"] = "database-sentinel",
                ["sync-history.json"] = "sync-history-sentinel",
                ["user-repo-file.txt"] = "user-repository-sentinel",
                ["other-20261220.log"] = "other-app-log",
                ["install.log"] = "updater-install-log",
                ["gasM-20261220.txt"] = "not-a-log-extension",
                ["gasM-20261220.log.bak"] = "backup-extension",
                ["gasM-2026122.log"] = "seven-digit-date",
                ["gasM-202612200.log"] = "nine-digit-date",
                ["gasM-abcdefgh.log"] = "non-digit-date",
                ["gasM-20261301.log"] = "invalid-month",
                ["gasM-20260230.log"] = "invalid-day",
                ["gasm-20200102.log"] = "wrong-prefix-case",
                ["GASM-20200103.log"] = "wrong-prefix-case-upper",
                ["gasM-２０２６１２２０.log"] = "non-ascii-digits",
                ["my-gasM-20261220.log"] = "prefixed-other-log",
            };
            foreach ((string name, string content) in preservedInLogDir)
                File.WriteAllText(Path.Combine(logDir, name), content);

            // 同名目录及嵌套、兄弟目录中的同名日志均不在清理范围内。
            string logNamedDir = Path.Combine(logDir, "gasM-20200101.log");
            Directory.CreateDirectory(logNamedDir);
            File.WriteAllText(Path.Combine(logNamedDir, "keep.txt"), "nested-sentinel");
            string nestedDir = Path.Combine(logDir, "nested");
            Directory.CreateDirectory(nestedDir);
            string nestedLog = Path.Combine(nestedDir, oldName1);
            File.WriteAllText(nestedLog, "nested-log-sentinel");
            string siblingLog = Path.Combine(caseDir, oldName1);
            File.WriteAllText(siblingLog, "sibling-log-sentinel");
            string baseDatabase = Path.Combine(caseDir, "gasM.db");
            File.WriteAllText(baseDatabase, "base-database-sentinel");
            string updateLog = Path.Combine(caseDir, "updates", "install.log");
            Directory.CreateDirectory(Path.GetDirectoryName(updateLog)!);
            File.WriteAllText(updateLog, "update-install-sentinel");

            int cleared = logger.ClearLogs();
            Assert.Equal(3, cleared, "应清理当前日志及 2 个历史日志");
            Assert.Equal(0L, new FileInfo(currentPath).Length);
            Assert.Equal(0L, new FileInfo(oldPath1).Length);
            Assert.Equal(0L, new FileInfo(oldPath2).Length);

            foreach ((string name, string content) in preservedInLogDir)
                Assert.Equal(content, File.ReadAllText(Path.Combine(logDir, name)), $"目录内文件被误改: {name}");
            Assert.Equal("nested-sentinel", File.ReadAllText(Path.Combine(logNamedDir, "keep.txt")));
            Assert.Equal("nested-log-sentinel", File.ReadAllText(nestedLog));
            Assert.Equal("sibling-log-sentinel", File.ReadAllText(siblingLog));
            Assert.Equal("base-database-sentinel", File.ReadAllText(baseDatabase));
            Assert.Equal("update-install-sentinel", File.ReadAllText(updateLog));

            // 清理后写入器仍可用，新日志从空文件重新开始。
            logger.Log("INFO", "清理后的新日志");
            logger.Dispose();
            string[] lines = File.ReadAllLines(currentPath);
            Assert.Equal(1, lines.Length);
            using var doc = JsonDocument.Parse(lines[0]);
            Assert.Equal("清理后的新日志", doc.RootElement.GetProperty("msg").GetString());
        }
        finally
        {
            logger.Dispose();
        }
    }

    [Test]
    public void ClearLogs_WhenManagedLogIsLocked_ThrowsAndKeepsLoggerUsable()
    {
        string caseDir = NewCaseDir();
        string logDir = Path.Combine(caseDir, "logs");
        Directory.CreateDirectory(logDir);
        var logger = new JsonLineLogger(logDir);
        try
        {
            logger.Log("INFO", "before-lock");
            string oldPath = Path.Combine(logDir, $"gasM-{DateTime.Today.AddDays(-1):yyyyMMdd}.log");
            File.WriteAllText(oldPath, "locked-old-log\n");
            using (new FileStream(oldPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Throws<IOException>(() => logger.ClearLogs());
                logger.Log("INFO", "after-failed-clear");
            }

            logger.Dispose();
            string[] lines = File.ReadAllLines(logger.CurrentFilePath);
            Assert.True(lines.Length >= 1, "清理失败后写入器必须已恢复并保留后续日志");
            using var last = JsonDocument.Parse(lines[^1]);
            Assert.Equal("after-failed-clear", last.RootElement.GetProperty("msg").GetString());
        }
        finally
        {
            logger.Dispose();
        }
    }

    [Test]
    public void ClearLogs_SkipsFileSymbolicLink_AndPreservesTarget()
    {
        string caseDir = NewCaseDir();
        string logDir = Path.Combine(caseDir, "logs");
        Directory.CreateDirectory(logDir);
        var logger = new JsonLineLogger(logDir);
        try
        {
            logger.Log("INFO", "own-log");
            string target = Path.Combine(caseDir, "gasM.db");
            File.WriteAllText(target, "database-must-survive");
            string linkPath = Path.Combine(logDir, $"gasM-{DateTime.Today.AddDays(-3):yyyyMMdd}.log");
            try
            {
                File.CreateSymbolicLink(linkPath, target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                Console.WriteLine("[JsonLineLoggerTests] 当前环境不允许创建文件符号链接，跳过重解析点场景: " + ex.GetType().Name);
                return;
            }

            int cleared = logger.ClearLogs();
            Assert.Equal(1, cleared, "符号链接即使名称匹配也不得清理");
            Assert.Equal("database-must-survive", File.ReadAllText(target));
            Assert.True(File.Exists(linkPath), "符号链接本身也必须保留，不能沿链接清空目标");
        }
        finally
        {
            logger.Dispose();
        }
    }
}
