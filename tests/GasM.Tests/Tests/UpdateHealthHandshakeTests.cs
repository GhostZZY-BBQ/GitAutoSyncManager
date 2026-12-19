using System.Diagnostics;
using System.Text.Json;
using GasM.Core.Update;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// 启动健康确认协议（应用侧）：真实临时目录 + 真实当前进程身份。
/// 验证就绪标记绑定更新令牌与进程身份、确认前不清理待确认状态、确认后才清理、
/// 失败标记保留恢复依据，以及残留标记/非启动阶段状态不会被误认为成功。
/// </summary>
public sealed class UpdateHealthHandshakeTests
{
    [Test]
    public void HelperArguments_ConfirmReady_WritesBoundMarker_ThenClearsPendingState()
    {
        using Sandbox box = new();
        string token = Guid.NewGuid().ToString("N");
        string marker = box.MarkerPath(token);
        string pending = box.PendingPath;
        box.WritePendingState(token, "launching", marker);
        string[] args = UpdateHealthHandshake.Arguments(marker, token, pending);

        UpdateHealthHandshake handshake = UpdateHealthHandshake.TryCreate(args, box.AppDir, pending)
            ?? throw new AssertionException("合法辅助进程启动参数必须建立健康确认会话");

        Assert.True(handshake.LaunchedByHelper);
        Assert.Equal(token, handshake.Token);
        Assert.Equal(marker, handshake.MarkerPath);
        Assert.Equal(pending, handshake.PendingStatePath);
        Assert.Equal(box.AppDir, handshake.AppDirectory);
        Assert.False(File.Exists(marker), "应用尚未就绪前不得提前写入 ready 标记");
        Assert.True(File.Exists(pending), "未确认健康前必须保留待确认更新状态");
        Assert.True(Directory.Exists(box.BackupDir), "未确认健康前必须保留旧版本备份");

        handshake.ConfirmReady();

        Assert.True(File.Exists(marker));
        using (JsonDocument doc = JsonDocument.Parse(File.ReadAllText(marker)))
        {
            JsonElement root = doc.RootElement;
            Assert.Equal("ready", root.GetProperty("status").GetString());
            Assert.Equal(token, root.GetProperty("token").GetString());
            Assert.Equal(Environment.ProcessId, root.GetProperty("pid").GetInt32());
            Assert.Equal(CurrentProcessStartTicks(), root.GetProperty("processStartTimeUtcTicks").GetInt64());
            Assert.Contains("confirmedAtUtc", root.GetRawText());
        }
        Assert.False(File.Exists(pending), "进入就绪并写入 ready 标记后才可清理待确认状态");
        Assert.Equal("OLD-APP", File.ReadAllText(Path.Combine(box.BackupDir, "GasM.App.exe")),
            "确认成功只清理更新状态，旧版本备份作为恢复依据继续保留");
    }

    [Test]
    public void NoArguments_WhenHelperAlreadyExited_AdoptsMatchingPendingState_AndClearsAfterReady()
    {
        using Sandbox box = new();
        string token = Guid.NewGuid().ToString("N");
        string marker = box.MarkerPath(token);
        box.WritePendingState(token, "launching", marker, helperPid: int.MaxValue - 1);

        UpdateHealthHandshake handshake = UpdateHealthHandshake.TryCreate(Array.Empty<string>(), box.AppDir, box.PendingPath)
            ?? throw new AssertionException("辅助进程异常退出后，新版本再次正常启动仍应接续本次健康确认");

        Assert.False(handshake.LaunchedByHelper);
        Assert.Equal(token, handshake.Token);
        Assert.False(File.Exists(marker));

        handshake.ConfirmReady();

        Assert.True(File.Exists(marker));
        Assert.False(File.Exists(box.PendingPath));
        Assert.True(Directory.Exists(box.BackupDir), "健康确认后备份仍应保留");
    }

    [Test]
    public void StaleReadyMarker_AndRollbackFailedPendingState_AreNotMisjudgedAsHealthy()
    {
        using Sandbox box = new();
        string token = Guid.NewGuid().ToString("N");
        string marker = box.MarkerPath(token);
        Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
        File.WriteAllText(marker,
            "{\"status\":\"ready\",\"token\":\"" + token + "\",\"pid\":1,\"processStartTimeUtcTicks\":1}");
        box.WritePendingState(token, "rollback_failed", marker, error: "backup restore denied");

        UpdateHealthHandshake? handshake = UpdateHealthHandshake.TryCreate(Array.Empty<string>(), box.AppDir, box.PendingPath);

        Assert.Null(handshake, "回滚失败状态与残留 ready 标记不得被当作健康成功");
        Assert.True(File.Exists(marker), "不得删除残留标记/恢复现场用于错误归因");
        Assert.True(File.Exists(box.PendingPath), "待确认/回滚状态必须保留");
    }

    [Test]
    public void PendingState_ForAnotherAppDirectory_IsNotAdopted()
    {
        using Sandbox box = new();
        string token = Guid.NewGuid().ToString("N");
        string marker = box.MarkerPath(token);
        box.WritePendingState(token, "launching", marker, appDir: Path.Combine(box.Root, "another-app"));

        Assert.Null(UpdateHealthHandshake.TryCreate(Array.Empty<string>(), box.AppDir, box.PendingPath));
    }

    [Test]
    public void MalformedOrPartialArguments_DoNotCreateHandshake()
    {
        using Sandbox box = new();
        string token = Guid.NewGuid().ToString("N");
        string marker = box.MarkerPath(token);
        string pending = box.PendingPath;

        Assert.Null(UpdateHealthHandshake.TryCreate(new[] { UpdateHealthHandshake.ReadyArgument, marker }, box.AppDir, pending));
        Assert.Null(UpdateHealthHandshake.TryCreate(
            new[] { UpdateHealthHandshake.ReadyArgument, marker, UpdateHealthHandshake.TokenArgument, "not-a-guid",
                UpdateHealthHandshake.PendingStateArgument, pending }, box.AppDir, pending));
    }

    [Test]
    public void ConfirmReady_DoesNotDeletePendingStateOwnedByAnotherToken()
    {
        using Sandbox box = new();
        string ownToken = Guid.NewGuid().ToString("N");
        string otherToken = Guid.NewGuid().ToString("N");
        string ownMarker = box.MarkerPath(ownToken);
        box.WritePendingState(otherToken, "launching", box.MarkerPath(otherToken));
        UpdateHealthHandshake handshake = UpdateHealthHandshake.TryCreate(
            UpdateHealthHandshake.Arguments(ownMarker, ownToken, box.PendingPath), box.AppDir, box.PendingPath)!;

        handshake.ConfirmReady();

        Assert.True(File.Exists(ownMarker));
        Assert.True(File.Exists(box.PendingPath), "只允许清理与当前更新令牌匹配的待确认状态");
        string pendingText = File.ReadAllText(box.PendingPath);
        Assert.Contains(otherToken, pendingText);
    }

    [Test]
    public void ReportFailure_WritesFailedMarker_PreservesPendingStateAndBackup()
    {
        using Sandbox box = new();
        string token = Guid.NewGuid().ToString("N");
        string marker = box.MarkerPath(token);
        box.WritePendingState(token, "launching", marker);
        UpdateHealthHandshake handshake = UpdateHealthHandshake.TryCreate(
            UpdateHealthHandshake.Arguments(marker, token, box.PendingPath), box.AppDir, box.PendingPath)!;

        handshake.ReportFailure("simulated initialization failure");

        Assert.True(File.Exists(marker));
        using (JsonDocument doc = JsonDocument.Parse(File.ReadAllText(marker)))
        {
            Assert.Equal("failed", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal(token, doc.RootElement.GetProperty("token").GetString());
            Assert.Contains("simulated initialization failure",
                doc.RootElement.GetProperty("error").GetString() ?? "");
        }
        Assert.True(File.Exists(box.PendingPath), "失败时由辅助进程回滚，不得先删除待确认状态");
        Assert.True(File.Exists(Path.Combine(box.BackupDir, "GasM.App.exe")), "失败时备份必须保留");
    }

    [Test]
    public void ProcessIdentity_RequiresMatchingPidAndStartTime()
    {
        int pid = Environment.ProcessId;
        long ticks = CurrentProcessStartTicks();

        Assert.True(UpdateHealthHandshake.IsProcessIdentityAlive(pid, ticks));
        Assert.False(UpdateHealthHandshake.IsProcessIdentityAlive(pid, ticks + TimeSpan.TicksPerSecond),
            "同 PID 但启动时间不符（PID 复用/另一进程）不得被视为同一旧进程");
        Assert.False(UpdateHealthHandshake.IsProcessIdentityAlive(int.MaxValue - 1, 0));
    }

    private static long CurrentProcessStartTicks()
    {
        using Process p = Process.GetCurrentProcess();
        return p.StartTime.ToUniversalTime().Ticks;
    }

    private sealed class Sandbox : IDisposable
    {
        public string Root { get; }
        public string AppDir { get; }
        public string BackupDir { get; }
        public string PendingPath { get; }

        public Sandbox()
        {
            Root = Path.Combine(Path.GetTempPath(), "gasM-health-tests-" + Guid.NewGuid().ToString("N"));
            AppDir = Path.Combine(Root, "app dir with spaces");
            BackupDir = Path.Combine(Root, "updates", "backup", "prev");
            PendingPath = Path.Combine(Root, "updates", "pending-update.json");
            Directory.CreateDirectory(AppDir);
            Directory.CreateDirectory(BackupDir);
            File.WriteAllText(Path.Combine(AppDir, "GasM.App.exe"), "NEW-APP");
            File.WriteAllText(Path.Combine(BackupDir, "GasM.App.exe"), "OLD-APP");
        }

        public string MarkerPath(string token) => Path.Combine(Root, "updates", "health", token + ".json");

        public void WritePendingState(string token, string phase, string marker,
            string? appDir = null, int helperPid = 0, string? error = null)
        {
            var state = new UpdatePendingState
            {
                Token = token,
                Phase = phase,
                AppDir = appDir ?? AppDir,
                BackupDir = BackupDir,
                HealthMarker = marker,
                PendingState = PendingPath,
                HelperPid = helperPid,
                HelperStartTimeUtcTicks = 0,
                Error = error,
            };
            UpdateHealthHandshake.WritePendingStateAtomic(PendingPath, state);
        }

        public void Dispose()
        {
            try { Directory.Delete(Root, true); } catch { }
        }
    }
}
