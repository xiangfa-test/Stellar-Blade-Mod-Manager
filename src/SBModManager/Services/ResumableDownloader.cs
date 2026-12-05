using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SBModManager.Services;

/// <summary>
/// Resumable download: keeps a .part file next to the target and continues with a Range request.
/// A sidecar .meta records a SHA-256 hash of the URL (never raw signed CDN credentials) plus
/// ETag/Last-Modified for If-Range validation. Includes per-path concurrency locking, stall
/// timeout on stalled TCP reads, strict 206 Content-Range verification, and safe 416 restart.
/// </summary>
public static class ResumableDownloader
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> PathLocks =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Abort and retry if a single stream ReadAsync stalls for this long (half-open TCP).</summary>
    private static readonly TimeSpan ReadStallTimeout = TimeSpan.FromSeconds(45);

    private sealed class DownloadMeta
    {
        public string UrlHash { get; set; } = "";
        public string? ETag { get; set; }
        public DateTimeOffset? LastModified { get; set; }
    }

    public static void CleanupArtifacts(string targetPath)
    {
        try
        {
            var fullTarget = Path.GetFullPath(targetPath);
            var gate = PathLocks.GetOrAdd(fullTarget, _ => new SemaphoreSlim(1, 1));
            if (!gate.Wait(TimeSpan.FromSeconds(5))) return;
            try
            {
                TryDelete(fullTarget);
                TryDelete(fullTarget + ".part");
                TryDelete(fullTarget + ".meta");
            }
            finally
            {
                gate.Release();
            }
        }
        catch
        {
            TryDelete(targetPath);
            TryDelete(targetPath + ".part");
            TryDelete(targetPath + ".meta");
        }
    }

    public static async Task DownloadAsync(string url, string targetPath, IProgress<double>? progress = null,
        CancellationToken ct = default, bool keepMetaForCache = false)
    {
        var fullTarget = Path.GetFullPath(targetPath);
        var gate = PathLocks.GetOrAdd(fullTarget, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await DownloadCoreAsync(url, fullTarget, progress, ct, keepMetaForCache).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task DownloadCoreAsync(string url, string targetPath, IProgress<double>? progress,
        CancellationToken ct, bool keepMetaForCache)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        var partPath = targetPath + ".part";
        var metaPath = targetPath + ".meta";
        var urlHash = HashUrl(url);

        var existingMeta = ReadMeta(metaPath);

        // A completed target is reusable only when cache reuse was opted in, the file is non-empty,
        // and the URL hash matches.
        if (keepMetaForCache && File.Exists(targetPath) && new FileInfo(targetPath).Length > 0 &&
            existingMeta is not null && string.Equals(existingMeta.UrlHash, urlHash, StringComparison.Ordinal))
        {
            progress?.Report(100);
            return;
        }

        if (File.Exists(targetPath))
        {
            TryDelete(targetPath);
        }

        long existing = 0;
        if (File.Exists(partPath))
        {
            if (existingMeta is null || !string.Equals(existingMeta.UrlHash, urlHash, StringComparison.Ordinal))
            {
                TryDelete(partPath);
                TryDelete(metaPath);
                existingMeta = null;
            }
            else
            {
                existing = new FileInfo(partPath).Length;
            }
        }

        var meta = existingMeta ?? new DownloadMeta { UrlHash = urlHash };
        WriteMeta(metaPath, meta);

        var restartedFrom416 = false;
        var downloadCompleted = false;
        Exception? lastError = null;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var resumed = false;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (existing > 0)
                {
                    request.Headers.Range = new RangeHeaderValue(existing, null);
                    // RFC 9110 §13.1.5: weak ETags (W/"...") are forbidden in If-Range; fall back to Last-Modified.
                    if (!string.IsNullOrWhiteSpace(meta.ETag) &&
                        EntityTagHeaderValue.TryParse(meta.ETag, out var etag) &&
                        !etag.IsWeak)
                    {
                        request.Headers.IfRange = new RangeConditionHeaderValue(etag);
                    }
                    else if (meta.LastModified is { } lm)
                    {
                        request.Headers.IfRange = new RangeConditionHeaderValue(lm);
                    }
                }

                HttpResponseMessage response;
                using (var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    headerCts.CancelAfter(ReadStallTimeout);
                    try
                    {
                        response = await HttpClients.Download.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerCts.Token)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new IOException($"等待服务器响应头超过 {(int)ReadStallTimeout.TotalSeconds} 秒（连接超时）");
                    }
                }
                using var ownedResponse = response;

                if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && existing > 0)
                {
                    Log.Warn("断点续传范围无效（416），重新完整下载: " + Path.GetFileName(targetPath));
                    TryDelete(partPath);
                    existing = 0;
                    if (!restartedFrom416)
                    {
                        restartedFrom416 = true;
                        attempt--; // allow a fresh full attempt even if 416 happened on attempt 3
                        continue;
                    }
                    throw new IOException("服务器持续返回 416 Range Not Satisfiable");
                }

                if (existing > 0 && response.StatusCode == HttpStatusCode.PartialContent)
                {
                    var rangeFrom = response.Content.Headers.ContentRange?.From;
                    if (rangeFrom is null || rangeFrom.Value != existing)
                    {
                        var actual = rangeFrom?.ToString() ?? "(missing)";
                        Log.Warn($"服务器返回 206 Content-Range 无效或不匹配（期望 {existing}，实际 {actual}），重新下载");
                        TryDelete(partPath);
                        existing = 0;
                        if (!restartedFrom416)
                        {
                            restartedFrom416 = true;
                            attempt--;
                            continue;
                        }
                        throw new IOException($"206 Content-Range 无效或不匹配（{actual} != {existing}）");
                    }
                    resumed = true;
                }
                else if (existing > 0 && response.StatusCode == HttpStatusCode.OK)
                {
                    Log.Warn("服务器不支持断点续传或文件已更新，重新下载: " + Path.GetFileName(targetPath));
                    existing = 0;
                    TryDelete(partPath);
                }

                response.EnsureSuccessStatusCode();

                // Persist ETag / Last-Modified for safe If-Range resume on retry.
                var newEtag = response.Headers.ETag?.ToString();
                var newLastMod = response.Content.Headers.LastModified;
                if (newEtag != meta.ETag || newLastMod != meta.LastModified)
                {
                    meta.ETag = newEtag;
                    meta.LastModified = newLastMod;
                    WriteMeta(metaPath, meta);
                }

                long total = -1;
                if (response.Content.Headers.ContentRange?.Length is { } rangeTotal)
                {
                    total = rangeTotal;
                }
                else if (response.Content.Headers.ContentLength is { } length)
                {
                    total = length + (resumed ? existing : 0);
                }

                var done = resumed ? existing : 0;
                await using (var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                await using (var output = new FileStream(partPath, resumed ? FileMode.Append : FileMode.Create,
                                 FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[81920];
                    while (true)
                    {
                        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        readCts.CancelAfter(ReadStallTimeout);
                        int read;
                        try
                        {
                            read = await input.ReadAsync(buffer, readCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            throw new IOException($"下载流超过 {(int)ReadStallTimeout.TotalSeconds} 秒无响应（连接停滞）");
                        }

                        if (read <= 0) break;
                        await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        done += read;
                        if (total > 0)
                        {
                            progress?.Report(Math.Clamp(done * 100.0 / total, 0, 100));
                        }
                    }

                    await output.FlushAsync(ct).ConfigureAwait(false);
                }

                if (done == 0)
                {
                    throw new IOException("下载到的内容为空（0 字节）");
                }

                if (total >= 0 && done != total)
                {
                    throw new IOException($"下载不完整：{done}/{total} 字节");
                }

                if (total < 0)
                {
                    Log.Warn($"服务器未提供文件长度（chunked），无法按长度校验完整性: " +
                             $"{Path.GetFileName(targetPath)}（{done} 字节）");
                }

                downloadCompleted = true;
                break;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
                if (File.Exists(partPath)) existing = new FileInfo(partPath).Length;
                if (attempt >= 3)
                {
                    if (existing > 0 && ex is HttpRequestException or IOException)
                    {
                        TryDelete(partPath);
                        TryDelete(metaPath);
                    }
                    throw new InvalidOperationException($"下载失败（已重试 3 次）：{ex.Message}", ex);
                }

                Log.Warn($"下载失败（第 {attempt} 次），保留已下载部分并重试: {ex.Message}");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(attempt * 2), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
            }
        }

        if (downloadCompleted)
        {
            // Keep MoveWithRetry outside the HTTP retry loop so a transient AV scan lock on the
            // completed .part file never triggers a 416/delete of the finished download.
            MoveWithRetry(partPath, targetPath);
            if (keepMetaForCache)
            {
                WriteMeta(metaPath, meta);
            }
            else
            {
                TryDelete(metaPath);
            }
            progress?.Report(100);
            return;
        }

        throw new InvalidOperationException("下载未完成：" + (lastError?.Message ?? "未知错误"), lastError);
    }

    private static string HashUrl(string url)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url))).ToLowerInvariant();

    private static DownloadMeta? ReadMeta(string metaPath)
    {
        try
        {
            if (!File.Exists(metaPath)) return null;
            var text = File.ReadAllText(metaPath, Encoding.UTF8).Trim();
            if (text.StartsWith('{'))
            {
                return JsonSerializer.Deserialize<DownloadMeta>(text);
            }
            // Legacy plain-URL .meta file: hash on the fly for compatibility.
            return new DownloadMeta { UrlHash = HashUrl(text) };
        }
        catch
        {
            return null;
        }
    }

    private static void WriteMeta(string metaPath, DownloadMeta meta)
    {
        try
        {
            FileSafe.WriteAllText(metaPath, JsonSerializer.Serialize(meta));
        }
        catch
        {
            // non-fatal
        }
    }

    /// <summary>Antivirus/indexers can briefly hold the freshly written file; retry the move.</summary>
    private static void MoveWithRetry(string source, string target)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                FileSafe.ClearReadOnly(target);
                File.Move(source, target, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(150 * (attempt + 1));
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            FileSafe.DeleteFileForce(path);
        }
        catch
        {
            // ignore
        }
    }
}
