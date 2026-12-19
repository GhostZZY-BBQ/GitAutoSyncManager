using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace GasM.Core.Update;

/// <summary>待确认的 ZIP 更新状态（由安装器/辅助进程写入，应用与辅助进程只读共享）。</summary>
public sealed class UpdatePendingState
{
    public string Token { get; set; } = "";
    public string Phase { get; set; } = "";
    public string AppDir { get; set; } = "";
    public string BackupDir { get; set; } = "";
    public string StagingAppDir { get; set; } = "";
    public string AppExe { get; set; } = "";
    public string HealthMarker { get; set; } = "";
    public string PendingState { get; set; } = "";
    public string ScriptPath { get; set; } = "";
    public long HelperPid { get; set; }
    public long HelperStartTimeUtcTicks { get; set; }
    public long NewPid { get; set; }
    public long NewStartTimeUtcTicks { get; set; }
    public string CreatedAtUtc { get; set; } = "";
    public string UpdatedAtUtc { get; set; } = "";
    public string? Error { get; set; }
}

/// <summary>
/// ZIP 更新启动健康确认协议（应用侧）：
/// 辅助进程用一次性令牌启动新版本；新版本完成必要初始化并展示主窗口后才写 ready 标记。
/// 标记与更新令牌、当前进程 PID 与启动时间绑定，残留标记或旧进程不能被辅助进程误判为成功。
/// 待确认状态仅在 ready 标记落盘后清理；失败只上报 failed 标记，由辅助进程保留备份并回滚。
/// </summary>
public sealed class UpdateHealthHandshake
{
    public const string ReadyArgument = "--update-health-ready";
    public const string TokenArgument = "--update-health-token";
    public const string PendingStateArgument = "--update-health-state";
    public const int DefaultHealthTimeoutSeconds = 30;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private UpdateHealthHandshake(string token, string markerPath, string pendingStatePath,
        string appDirectory, bool launchedByHelper, string? backupPath)
    {
        Token = token;
        MarkerPath = markerPath;
        PendingStatePath = pendingStatePath;
        AppDirectory = appDirectory;
        LaunchedByHelper = launchedByHelper;
        BackupPath = backupPath;
    }

    public string Token { get; }
    public string MarkerPath { get; }
    public string PendingStatePath { get; }
    public string AppDirectory { get; }
    public bool LaunchedByHelper { get; }
    public string? BackupPath { get; }

    /// <summary>辅助进程重启新版本时附加的命令行参数。</summary>
    public static string[] Arguments(string markerPath, string token, string pendingStatePath) =>
    [
        ReadyArgument,
        markerPath,
        TokenArgument,
        token,
        PendingStateArgument,
        pendingStatePath,
    ];

    /// <summary>
    /// 建立当前进程的健康确认会话：
    /// 1) 优先解析辅助进程显式传入的 marker/token/state（三者必须齐全且令牌为 GUID）；
    /// 2) 无显式参数时，仅接续“待确认状态属于本应用目录且阶段为 launching/awaiting_health”的更新，
    ///    用于辅助进程异常退出后新版本再次启动、或重复启动时由唯一主实例继续确认。
    /// 残留标记与非待确认阶段（如 rollback_failed）不会建立会话，更不会被当作成功。
    /// </summary>
    public static UpdateHealthHandshake? TryCreate(IReadOnlyList<string>? args, string appDirectory,
        string? defaultPendingStatePath = null)
    {
        string appDir = NormalizeDirectory(appDirectory);
        bool hasHealthArgument = args != null && args.Any(a =>
            a == ReadyArgument || a == TokenArgument || a == PendingStateArgument);
        if (hasHealthArgument)
        {
            string? token = GetArgument(args!, TokenArgument);
            string? marker = GetArgument(args!, ReadyArgument);
            string? pending = GetArgument(args!, PendingStateArgument);
            if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(marker) ||
                string.IsNullOrWhiteSpace(pending) || !Guid.TryParseExact(token, "N", out _))
                return null;
            return new UpdateHealthHandshake(token, Path.GetFullPath(marker), Path.GetFullPath(pending),
                appDir, launchedByHelper: true, backupPath: null);
        }

        if (string.IsNullOrWhiteSpace(defaultPendingStatePath)) return null;
        string pendingPath = Path.GetFullPath(defaultPendingStatePath);
        UpdatePendingState? state = TryReadPendingState(pendingPath);
        if (state is null || !Guid.TryParseExact(state.Token, "N", out _) ||
            string.IsNullOrWhiteSpace(state.HealthMarker) ||
            (state.Phase != "launching" && state.Phase != "awaiting_health"))
            return null;
        if (!string.Equals(NormalizeDirectory(state.AppDir), appDir, StringComparison.OrdinalIgnoreCase))
            return null;
        return new UpdateHealthHandshake(state.Token, Path.GetFullPath(state.HealthMarker), pendingPath,
            appDir, launchedByHelper: false, backupPath: string.IsNullOrWhiteSpace(state.BackupDir) ? null : state.BackupDir);
    }

    /// <summary>应用已完成初始化并进入正常就绪状态：原子写入 ready 标记，随后仅清理当前令牌的待确认状态。</summary>
    public void ConfirmReady()
    {
        long startTicks = GetCurrentProcessStartTimeUtcTicks();
        WriteMarker(new Dictionary<string, object?>
        {
            ["status"] = "ready",
            ["token"] = Token,
            ["pid"] = Environment.ProcessId,
            ["processStartTimeUtcTicks"] = startTicks,
            ["confirmedAtUtc"] = DateTime.UtcNow.ToString("O"),
        });
        TryDeleteOwnedPendingState();
    }

    /// <summary>初始化失败：写入 failed 标记供辅助进程立即回滚；不删除待确认状态/备份。</summary>
    public void ReportFailure(string error)
    {
        long startTicks;
        try { startTicks = GetCurrentProcessStartTimeUtcTicks(); }
        catch { startTicks = 0; }
        WriteMarkerBestEffort(new Dictionary<string, object?>
        {
            ["status"] = "failed",
            ["token"] = Token,
            ["pid"] = Environment.ProcessId,
            ["processStartTimeUtcTicks"] = startTicks,
            ["error"] = error ?? "",
            ["failedAtUtc"] = DateTime.UtcNow.ToString("O"),
        });
    }

    private void WriteMarkerBestEffort(Dictionary<string, object?> payload)
    {
        try { WriteMarker(payload); } catch { /* 辅助进程仍会由超时/进程退出判定失败 */ }
    }

    private void WriteMarker(Dictionary<string, object?> payload)
    {
        string? dir = Path.GetDirectoryName(MarkerPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = MarkerPath + "." + Environment.ProcessId + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(payload, JsonOptions), new UTF8Encoding(false));
            File.Move(tmp, MarkerPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    private void TryDeleteOwnedPendingState()
    {
        try
        {
            UpdatePendingState? pending = TryReadPendingState(PendingStatePath);
            if (pending != null && string.Equals(pending.Token, Token, StringComparison.OrdinalIgnoreCase))
                File.Delete(PendingStatePath);
        }
        catch
        {
            // 清理失败不推翻已落盘的 ready；辅助进程看到 ready 后会再次清理并退出成功。
        }
    }

    public static UpdatePendingState? TryReadPendingState(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            UpdatePendingState? state = JsonSerializer.Deserialize<UpdatePendingState>(File.ReadAllText(path), JsonOptions);
            return string.IsNullOrWhiteSpace(state?.Token) ? null : state;
        }
        catch { return null; }
    }

    public static void WritePendingStateAtomic(string path, UpdatePendingState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        string full = Path.GetFullPath(path);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = full + "." + Environment.ProcessId + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(state, JsonOptions), new UTF8Encoding(false));
            File.Move(tmp, full, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    /// <summary>校验 PID 与进程启动时间（UTC ticks）是否同时匹配，避免 PID 复用误判或误杀。</summary>
    public static bool IsProcessIdentityAlive(int processId, long startTimeUtcTicks)
    {
        if (processId <= 0) return false;
        try
        {
            using Process process = Process.GetProcessById(processId);
            if (process.HasExited) return false;
            if (startTimeUtcTicks <= 0) return true;
            return process.StartTime.ToUniversalTime().Ticks == startTimeUtcTicks;
        }
        catch { return false; }
    }

    public static long GetCurrentProcessStartTimeUtcTicks()
    {
        using Process process = Process.GetCurrentProcess();
        return process.StartTime.ToUniversalTime().Ticks;
    }

    private static string? GetArgument(IReadOnlyList<string> args, string name)
    {
        for (int i = 0; i + 1 < args.Count; i++)
        {
            if (args[i] == name) return args[i + 1];
        }
        return null;
    }

    private static string NormalizeDirectory(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}
