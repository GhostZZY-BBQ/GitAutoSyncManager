using System.Text;
using System.Diagnostics;
using GasM.Core.Data;
using GasM.Core.Update;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// UpdateManager 编排测试：以注入的 API/下载处理器驱动「检查→下载→校验→安装」全链路，
/// 覆盖资源元数据透传、SHA256 不符即拒装、无声明即按大小+ZIP 结构放行、中断归类网络错误，
/// 以及自动检查调度（禁用/从未检查/刚检查过/手动检查不重置）。每个测试自建独立沙盒，互不共享状态。
/// </summary>
public sealed class UpdateManagerTests
{
    private static byte[] BuildZip()
    {
        using var ms = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true))
        {
            var entry = zip.CreateEntry("GasM.App.exe");
            using var w = new StreamWriter(entry.Open(), Encoding.UTF8);
            w.Write("NEW-APP");
        }
        return ms.ToArray();
    }

    [Test]
    public async Task CheckAsync_ParsesRelease_AndAssetMetadata()
    {
        using Sandbox box = new();
        byte[] zip = BuildZip();
        string sha = Convert.ToHexString(zip).ToLowerInvariant();
        var handler = new RoutingHandler(zip, sha);
        using UpdateManager manager = NewManager(box, handler);

        UpdateCheckResult check = await manager.CheckAsync(isAuto: false);

        Assert.Equal(UpdateCheckOutcome.Success, check.Outcome, check.ErrorDetail);
        Assert.NotNull(check.Release);
        UpdateReleaseInfo release = check.Release!;
        Assert.Equal("v2.0.0", release.TagName);
        Assert.Equal(2, release.Version.Major);
        Assert.Equal("http://local.test/dl/gasm.zip", release.DownloadAssetUrl);
        Assert.Equal("gasM-2.0.0.zip", release.DownloadAssetName);
        Assert.Equal((long)zip.Length, release.DownloadAssetSizeBytes);
        // 检查走注入的 apiBase，而非真实 GitHub
        Assert.Contains("http://local.test/repos/o/r/releases/latest", handler.LastReleaseUri ?? "");
        Assert.True(check.IsSuccess);
        Assert.True(check.IsUpdateAvailable(new UpdateVersion(1, 0, 0, null)));
        Assert.False(check.IsUpdateAvailable(new UpdateVersion(2, 0, 0, null)));
    }

    [Test]
    public async Task DownloadAndVerify_ThenInstall_CompletesFullChain()
    {
        using Sandbox box = new();
        byte[] zip = BuildZip();
        string sha = Convert.ToHexString(zip).ToLowerInvariant();
        var handler = new RoutingHandler(zip, sha);
        int shutdownCalls = 0;
        var launched = new List<ProcessStartInfo>();
        using UpdateManager manager = NewManager(box, handler,
            requestShutdown: () => shutdownCalls++,
            launcher: psi => launched.Add(psi));

        UpdateCheckResult check = await manager.CheckAsync(isAuto: false);
        Assert.True(check.IsSuccess, check.ErrorDetail);
        UpdateReleaseInfo release = check.Release!;

        UpdateDownloadResult download = await manager.DownloadAndVerifyAsync(release);
        Assert.Equal(UpdateDownloadOutcome.Success, download.Outcome, download.ErrorDetail);
        Assert.NotNull(download.FilePath);
        Assert.Equal(Path.Combine(box.UpdatesDir, "downloads", "v2.0.0", "gasM-2.0.0.zip"), download.FilePath);
        Assert.Equal((long)zip.Length, download.BytesReceived);

        UpdateInstallResult install = await manager.InstallAsync(release, download);
        Assert.Equal(UpdateInstallOutcome.RestartScheduled, install.Outcome, install.Message);
        Assert.Equal(1, shutdownCalls);
        Assert.Equal(1, launched.Count);
        // 安装只准备 staging/备份/脚本，不直接改写应用目录（交换由辅助进程在应用退出后完成）
        Assert.Equal("OLD-APP", File.ReadAllText(Path.Combine(box.AppDir, "GasM.App.exe")));
        Assert.True(File.Exists(Path.Combine(install.BackupPath!, "GasM.App.exe")));
        Assert.Equal("OLD-APP", File.ReadAllText(Path.Combine(install.BackupPath!, "GasM.App.exe")));
    }

    [Test]
    public async Task DownloadAndVerify_WrongDeclaredSha_FailsAndRemovesFile()
    {
        using Sandbox box = new();
        byte[] zip = BuildZip();
        string wrongSha = new string('0', 64);
        var handler = new RoutingHandler(zip, wrongSha);
        using UpdateManager manager = NewManager(box, handler);

        UpdateCheckResult check = await manager.CheckAsync(isAuto: false);
        UpdateDownloadResult download = await manager.DownloadAndVerifyAsync(check.Release!);

        Assert.Equal(UpdateDownloadOutcome.VerificationFailed, download.Outcome);
        Assert.Contains("SHA256 校验失败", download.ErrorDetail ?? "");
        Assert.Null(download.FilePath);
        // 校验失败的文件必须删除，不得残留待安装
        string dir = Path.Combine(box.UpdatesDir, "downloads", "v2.0.0");
        Assert.Empty(Directory.Exists(dir) ? Directory.GetFiles(dir) : Array.Empty<string>());
    }

    [Test]
    public async Task DownloadAndVerify_NoShaDeclared_PassesSizeAndZipStructure()
    {
        using Sandbox box = new();
        byte[] zip = BuildZip();
        var handler = new RoutingHandler(zip, sha: null);
        using UpdateManager manager = NewManager(box, handler);

        UpdateCheckResult check = await manager.CheckAsync(isAuto: false);
        UpdateDownloadResult download = await manager.DownloadAndVerifyAsync(check.Release!);

        Assert.Equal(UpdateDownloadOutcome.Success, download.Outcome, download.ErrorDetail);
        Assert.NotNull(download.FilePath);
    }

    [Test]
    public async Task DownloadAndVerify_StreamInterrupted_ClassifiedNetworkError()
    {
        using Sandbox box = new();
        byte[] zip = BuildZip();
        string sha = Convert.ToHexString(zip).ToLowerInvariant();
        var handler = new RoutingHandler(zip, sha, interruptDownload: true);
        using UpdateManager manager = NewManager(box, handler);

        UpdateCheckResult check = await manager.CheckAsync(isAuto: false);
        UpdateDownloadResult download = await manager.DownloadAndVerifyAsync(check.Release!);

        Assert.Equal(UpdateDownloadOutcome.NetworkError, download.Outcome);
        Assert.Null(download.FilePath);
    }

    [Test]
    public async Task RunAutoCheckIfDue_Disabled_ReturnsNull_AndMakesNoRequest()
    {
        using Sandbox box = new();
        UpdateSettings.Save(box.Settings, enabled: false, intervalHours: 24);
        var handler = new RoutingHandler(null, null);
        using UpdateManager manager = NewManager(box, handler);

        UpdateCheckResult? result = await manager.RunAutoCheckIfDueAsync();

        Assert.Null(result);
        Assert.Equal(0, handler.TotalRequests);
    }

    [Test]
    public async Task RunAutoCheckIfDue_NeverChecked_ChecksAndRecordsTimestamp()
    {
        using Sandbox box = new();
        byte[] zip = BuildZip();
        var handler = new RoutingHandler(zip, null);
        using UpdateManager manager = NewManager(box, handler);

        UpdateCheckResult? result = await manager.RunAutoCheckIfDueAsync();

        Assert.NotNull(result);
        Assert.Equal(UpdateCheckOutcome.Success, result!.Outcome);
        Assert.Equal(1, handler.TotalRequests);
        UpdateSettings s = manager.ReadSettings();
        Assert.NotNull(s.LastCheckUtc);
        Assert.Equal(DateTimeKind.Utc, s.LastCheckUtc!.Value.Kind);
    }

    [Test]
    public async Task RunAutoCheckIfDue_RecentLastCheck_SkipsRequest()
    {
        using Sandbox box = new();
        UpdateSettings.SaveLastCheckUtc(box.Settings, DateTime.UtcNow); // 刚刚检查过
        var handler = new RoutingHandler(null, null);
        using UpdateManager manager = NewManager(box, handler);

        UpdateCheckResult? result = await manager.RunAutoCheckIfDueAsync();

        Assert.Null(result, "间隔未到不得重复请求更新源");
        Assert.Equal(0, handler.TotalRequests);
    }

    [Test]
    public async Task ManualCheck_DoesNotResetAutoSchedule()
    {
        using Sandbox box = new();
        byte[] zip = BuildZip();
        var handler = new RoutingHandler(zip, null);
        using UpdateManager manager = NewManager(box, handler);

        DateTime before = DateTime.UtcNow.AddMinutes(-1);
        await manager.CheckAsync(isAuto: false); // 手动检查
        UpdateSettings afterManual = manager.ReadSettings();
        Assert.Null(afterManual.LastCheckUtc, "手动检查不得记录自动调度时间");

        UpdateSettings.SaveLastCheckUtc(box.Settings, before);
        await manager.CheckAsync(isAuto: false); // 再次手动
        UpdateSettings s = manager.ReadSettings();
        Assert.NotNull(s.LastCheckUtc);
        Assert.Equal(before.ToUniversalTime(), s.LastCheckUtc!.Value, "手动检查不得重置自动调度记录");
    }

    [Test]
    public async Task ReleaseWithoutAssets_DownloadReportsFailed()
    {
        using Sandbox box = new();
        string releaseJson =
            "{\"tag_name\":\"v3.0.0\",\"name\":\"v3.0.0\",\"body\":\"no assets\"," +
            "\"published_at\":\"2026-01-01T00:00:00Z\",\"prerelease\":false," +
            "\"html_url\":\"https://github.com/o/r/releases/tag/v3.0.0\",\"assets\":[]}";
        var handler = new RoutingHandler(null, null, releaseJson: releaseJson);
        using UpdateManager manager = NewManager(box, handler);

        UpdateCheckResult check = await manager.CheckAsync(isAuto: false);
        Assert.True(check.IsSuccess, check.ErrorDetail);
        UpdateDownloadResult download = await manager.DownloadAndVerifyAsync(check.Release!);

        Assert.Equal(UpdateDownloadOutcome.NetworkError, download.Outcome);
        Assert.Contains("不含任何可下载资源", download.ErrorDetail ?? "");
    }

    // ---------- 测试替身 ----------

    private static UpdateManager NewManager(Sandbox box, RoutingHandler handler,
        Action? requestShutdown = null, Action<ProcessStartInfo>? launcher = null) =>
        new UpdateManager(box.Settings, "o", "r", box.AppDir,
            updatesDirectory: box.UpdatesDir,
            apiBase: "http://local.test",
            handler: handler,
            timeout: TimeSpan.FromSeconds(10),
            requestShutdown: requestShutdown,
            helperLauncher: launcher);

    /// <summary>按路径分发：/releases/latest 返回发布 JSON，/dl/ 返回（可中断的）ZIP 下载。</summary>
    private sealed class RoutingHandler : HttpMessageHandler
    {
        private readonly byte[]? _zip;
        private readonly string _releaseJson;
        private readonly bool _interruptDownload;
        public string? LastReleaseUri { get; private set; }
        public int TotalRequests { get; private set; }
        public int ReleaseRequests { get; private set; }

        public RoutingHandler(byte[]? zip, string? sha, bool interruptDownload = false, string? releaseJson = null)
        {
            _zip = zip;
            _interruptDownload = interruptDownload;
            _releaseJson = releaseJson ?? (zip is null ? "{}" : BuildReleaseJson(zip.Length, sha));
        }

        private static string BuildReleaseJson(long assetSize, string? sha)
        {
            string bodyLine = sha is null ? "Release notes." : $"Release notes. 校验值 SHA256={sha}";
            var sb = new StringBuilder();
            sb.Append('{');
            sb.Append("\"tag_name\":\"v2.0.0\",\"name\":\"v2.0.0\",");
            sb.Append("\"body\":\"").Append(EscapeJson(bodyLine)).Append("\",");
            sb.Append("\"published_at\":\"2026-01-01T00:00:00Z\",\"prerelease\":false,");
            sb.Append("\"html_url\":\"https://github.com/o/r/releases/tag/v2.0.0\",");
            sb.Append("\"assets\":[{\"name\":\"gasM-2.0.0.zip\",\"size\":").Append(assetSize).Append(',')
              .Append("\"browser_download_url\":\"http://local.test/dl/gasm.zip\"}]}");
            return sb.ToString();
        }

        private static string EscapeJson(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            TotalRequests++;
            string path = request.RequestUri!.AbsolutePath;
            if (path.Contains("/releases/latest"))
            {
                LastReleaseUri = request.RequestUri.ToString();
                ReleaseRequests++;
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(_releaseJson, Encoding.UTF8, "application/json")
                });
            }
            if (path.StartsWith("/dl/"))
            {
                Stream content = _interruptDownload
                    ? new InterruptStream(_zip ?? Array.Empty<byte>())
                    : new MemoryStream(_zip ?? Array.Empty<byte>());
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StreamContent(content) });
            }
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        }
    }

    private sealed class InterruptStream : Stream
    {
        private readonly byte[] _data;
        private int _pos;
        public InterruptStream(byte[] data) => _data = data;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _data.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (_pos >= _data.Length) throw new IOException("connection reset (simulated)");
            int n = Math.Min(count, _data.Length - _pos);
            Array.Copy(_data, _pos, buffer, offset, n);
            _pos += n;
            return Task.FromResult(n);
        }
    }

    private sealed class Sandbox : IDisposable
    {
        public string Root { get; }
        public string AppDir { get; }
        public string UpdatesDir { get; }
        public SettingsRepository Settings { get; }
        private readonly Database _db;

        public Sandbox()
        {
            Root = Path.Combine(Path.GetTempPath(), "gasM-mgr-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            _db = Database.Open(Path.Combine(Root, "gasM.db"));
            Settings = _db.Settings;
            AppDir = Path.Combine(Root, "app");
            UpdatesDir = Path.Combine(Root, "updates");
            Directory.CreateDirectory(Path.Combine(AppDir, "data"));
            File.WriteAllText(Path.Combine(AppDir, "GasM.App.exe"), "OLD-APP");
            File.WriteAllText(Path.Combine(AppDir, "GasM.Core.dll"), "OLD-CORE");
            File.WriteAllText(Path.Combine(AppDir, "data", "config.txt"), "OLD-CONFIG");
        }

        public void Dispose()
        {
            _db.Dispose();
            try { Directory.Delete(Root, true); } catch { /* 清理失败不影响测试结果 */ }
        }
    }
}
