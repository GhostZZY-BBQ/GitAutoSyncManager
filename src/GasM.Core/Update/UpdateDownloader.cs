using System.Diagnostics;
using GasM.Core.Localization;

namespace GasM.Core.Update;

/// <summary>
/// 更新包下载器：流式下载到 .part 临时文件，完成后原子改名到位；
/// 实时进度（已收字节/总大小/速度/剩余时间）；完成后核对声明大小。
/// <para>
/// 失败分类返回（NetworkError/DiskError/SizeMismatch），绝不把"HTTP 下载成功"当作完整可用；
/// 调用方传入的 ct 取消原样向上传播（OperationCanceledException），与 GitHubUpdateChecker 约定一致。
/// </para>
/// </summary>
public sealed class UpdateDownloader : IDisposable
{
    private const int ChunkSize = 81920; // 80 KB
    private const int ProgressIntervalMs = 200;

    private readonly HttpClient _http;
    private readonly TimeSpan _timeout;

    /// <param name="handler">传输层处理器（测试注入替身；null 使用默认处理器）。</param>
    /// <param name="timeout">单次下载超时；默认 120 秒（更新包可能较大）。</param>
    public UpdateDownloader(HttpMessageHandler? handler = null, TimeSpan? timeout = null)
    {
        _timeout = timeout ?? TimeSpan.FromSeconds(120);
        _http = handler != null ? new HttpClient(handler) : new HttpClient();
        _http.Timeout = _timeout;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("GitAutoSyncManager-UpdateDownloader/1.0");
    }

    /// <summary>
    /// 下载 url 到 targetPath（先写 targetPath.part，校验大小后原子改名）。
    /// expectedSizeBytes 为发布元数据声明的字节数（优先于 Content-Length）；null/负数表示不校验大小。
    /// </summary>
    public async Task<UpdateDownloadResult> DownloadAsync(
        string url,
        string targetPath,
        long? expectedSizeBytes,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url)) return Fail(UpdateDownloadOutcome.NetworkError, L10n.T("Msg_Update_DownloadUrlEmpty"), 0);
        if (string.IsNullOrWhiteSpace(targetPath)) return Fail(UpdateDownloadOutcome.DiskError, L10n.T("Msg_Update_TargetPathEmpty"), 0);

        string partPath = targetPath + ".part";
        long received = 0;
        try
        {
            string? dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            using HttpResponseMessage resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
                return Fail(UpdateDownloadOutcome.NetworkError,
                    L10n.F("Msg_Update_DownloadHttpFailed", (int)resp.StatusCode), 0);

            long? contentLength = resp.Content.Headers.ContentLength;
            var sw = Stopwatch.StartNew();
            long lastReportMs = -ProgressIntervalMs;

            using (Stream input = await resp.Content.ReadAsStreamAsync(ct))
            using (FileStream output = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                byte[] buffer = new byte[ChunkSize];
                while (true)
                {
                    int read;
                    try
                    {
                        read = await input.ReadAsync(buffer, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw; // 调用方取消：向上传播
                    }
                    catch (Exception ex) when (ex is IOException or HttpRequestException or ObjectDisposedException)
                    {
                        TryCleanupPart(output, partPath);
                        return Fail(UpdateDownloadOutcome.NetworkError, L10n.F("Msg_Update_DownloadInterrupted", ex.Message), received);
                    }
                    if (read <= 0) break;

                    try
                    {
                        await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        TryCleanupPart(output, partPath);
                        return Fail(UpdateDownloadOutcome.DiskError, L10n.F("Msg_Update_DiskWriteFailed", ex.Message), received);
                    }
                    received += read;

                    long nowMs = sw.ElapsedMilliseconds;
                    if (progress != null && (nowMs - lastReportMs >= ProgressIntervalMs || read < ChunkSize))
                    {
                        lastReportMs = nowMs;
                        progress.Report(BuildProgress(received, expectedSizeBytes ?? contentLength, sw, targetPath));
                    }
                }
                await output.FlushAsync(ct);
            }

            // 大小核对：发布元数据声明优先，其次服务器 Content-Length；任一声明存在即严格核对
            long expected = expectedSizeBytes ?? contentLength ?? -1;
            long actual = new FileInfo(partPath).Length;
            if (expected > 0 && actual != expected)
            {
                TryDeleteFile(partPath);
                return Fail(UpdateDownloadOutcome.SizeMismatch,
                    L10n.F("Msg_Update_SizeDeclaredMismatch", actual, expected), received);
            }

            File.Move(partPath, targetPath, overwrite: true);
            progress?.Report(BuildProgress(received, expectedSizeBytes ?? contentLength, sw, targetPath, complete: true));
            return new UpdateDownloadResult(UpdateDownloadOutcome.Success, targetPath, received, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryDeleteFile(partPath);
            throw; // 调用方主动取消：原样传播
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(partPath);
            return Fail(UpdateDownloadOutcome.NetworkError, L10n.F("Msg_Update_DownloadTimeout", _timeout.TotalSeconds.ToString("F0", System.Globalization.CultureInfo.InvariantCulture)), received);
        }
        catch (HttpRequestException ex)
        {
            TryDeleteFile(partPath);
            return Fail(UpdateDownloadOutcome.NetworkError, L10n.F("Msg_Update_NetworkRequestFailed", ex.Message), received);
        }
        catch (UnauthorizedAccessException ex)
        {
            TryDeleteFile(partPath);
            return Fail(UpdateDownloadOutcome.DiskError, L10n.F("Msg_Update_NoWritePermission", ex.Message), received);
        }
        catch (IOException ex)
        {
            TryDeleteFile(partPath);
            return Fail(UpdateDownloadOutcome.DiskError, L10n.F("Msg_Update_LocalIoError", ex.Message), received);
        }
        catch (Exception ex)
        {
            TryDeleteFile(partPath);
            return Fail(UpdateDownloadOutcome.NetworkError, L10n.F("Msg_Update_UnexpectedError", ex.Message), received);
        }
    }

    private static UpdateDownloadProgress BuildProgress(
        long received, long? total, Stopwatch sw, string target, bool complete = false)
    {
        double seconds = Math.Max(0.001, sw.Elapsed.TotalSeconds);
        double bps = received / seconds;
        long? totalOut = total is > 0 ? total : null;
        TimeSpan? eta = null;
        if (complete)
        {
            eta = TimeSpan.Zero;
        }
        else if (totalOut is > 0 && bps > 0)
        {
            double remain = Math.Max(0, totalOut.Value - received);
            eta = TimeSpan.FromSeconds(remain / bps);
        }
        return new UpdateDownloadProgress(received, totalOut, bps, eta, target);
    }

    private static UpdateDownloadResult Fail(UpdateDownloadOutcome outcome, string detail, long received) =>
        new(outcome, null, received, detail);

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* 清理失败不影响主流程 */ }
    }

    /// <summary>中断/写失败时清理 .part：先释放输出句柄（否则 Windows 下删除被占用文件必失败），再删除。</summary>
    private static void TryCleanupPart(Stream output, string partPath)
    {
        try { output.Dispose(); } catch { /* 关闭失败不影响后续删除尝试 */ }
        TryDeleteFile(partPath);
    }

    public void Dispose() => _http.Dispose();
}
