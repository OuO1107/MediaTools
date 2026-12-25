#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MediaTools.Services.AssetParser;

public sealed class ParserDownloadManager : IDisposable
{
    private const int MaxRetries = 3;
    private const int MaxConcurrentDownloads = 5;
    private const int RangeWorkerCount = 4;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;
    private readonly string _workingDirectory;
    private readonly SemaphoreSlim _slots = new(MaxConcurrentDownloads, MaxConcurrentDownloads);
    private readonly ConcurrentDictionary<string, DownloadJob> _jobs = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _pathSync = new();
    private readonly HashSet<string> _reservedPaths = new(StringComparer.OrdinalIgnoreCase);

    public ParserDownloadManager(string? workingDirectory = null, HttpClient? httpClient = null)
    {
        _workingDirectory = Path.GetFullPath(workingDirectory ?? Path.Combine(global::MediaTools.Core.AppPaths.AppFolder, "asset-parser", "partials"));
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(20) };
        _ownsClient = httpClient is null;
        if (_httpClient.DefaultRequestHeaders.UserAgent.Count == 0)
            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
    }

    public event EventHandler<ParserDownloadUpdateEventArgs>? Changed;

    public bool Enqueue(ParserDownloadRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        string key = JobKey(request.EntryId, request.ItemId);
        var job = new DownloadJob(request);
        if (!_jobs.TryAdd(key, job)) return false;
        Raise(request, ParserDownloadStatus.Queued);
        _ = RunJobAsync(key, job);
        return true;
    }

    public bool Pause(string entryId, string itemId)
    {
        if (!_jobs.TryGetValue(JobKey(entryId, itemId), out DownloadJob? job)) return false;
        lock (job.Sync)
        {
            if (job.Cancelled || job.Paused) return false;
            job.Paused = true;
            job.Cancellation.Cancel();
        }
        return true;
    }

    public bool Cancel(string entryId, string itemId)
    {
        if (!_jobs.TryGetValue(JobKey(entryId, itemId), out DownloadJob? job)) return false;
        lock (job.Sync)
        {
            if (job.Cancelled) return false;
            job.Cancelled = true;
            job.Cancellation.Cancel();
        }
        return true;
    }

    public bool Cancel(ParserDownloadRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_jobs.TryGetValue(JobKey(request.EntryId, request.ItemId), out DownloadJob? job))
        {
            lock (job.Sync)
            {
                if (!job.Cancelled)
                {
                    job.Cancelled = true;
                    job.Cancellation.Cancel();
                }
            }
            return true;
        }
        DeletePartialFiles(request);
        Raise(request, ParserDownloadStatus.Cancelled, 0);
        return true;
    }

    public void CancelEntry(string entryId)
    {
        foreach (DownloadJob job in _jobs.Values)
        {
            if (!string.Equals(job.Request.EntryId, entryId, StringComparison.OrdinalIgnoreCase)) continue;
            lock (job.Sync)
            {
                job.Cancelled = true;
                job.Cancellation.Cancel();
            }
        }
    }

    private async Task RunJobAsync(string key, DownloadJob job)
    {
        bool acquired = false;
        ParserDownloadStatus finalStatus;
        string finalPath = string.Empty;
        string errorMessage = string.Empty;
        double lastProgress = 0;
        try
        {
            await _slots.WaitAsync(job.Cancellation.Token).ConfigureAwait(false);
            acquired = true;
            Raise(job.Request, ParserDownloadStatus.Downloading);
            Directory.CreateDirectory(_workingDirectory);
            TransferResult transfer = await DownloadWithRetriesAsync(job, p =>
            {
                lastProgress = p;
                Raise(job.Request, ParserDownloadStatus.Downloading, p);
            }).ConfigureAwait(false);
            string extension = GetFinalExtension(job.Request, transfer);
            try
            {
                finalPath = ReserveDestination(job.Request, extension);
                try
                {
                    string stagedPath = finalPath + "." + Guid.NewGuid().ToString("N") + ".part";
                    try
                    {
                        File.Copy(transfer.PartPath, stagedPath, false);
                        File.Move(stagedPath, finalPath, false);
                    }
                    finally { if (File.Exists(stagedPath)) File.Delete(stagedPath); }
                }
                finally { ReleaseDestination(finalPath); }
            }
            catch (Exception copyError) when (copyError is IOException or UnauthorizedAccessException)
            {
                throw new IOException("写入下载目录失败。", copyError);
            }
            DeletePartialFiles(job.Request);
            finalStatus = ParserDownloadStatus.Completed;
        }
        catch (OperationCanceledException)
        {
            bool paused;
            bool cancelled;
            lock (job.Sync) { paused = job.Paused; cancelled = job.Cancelled; }
            finalStatus = paused && !cancelled ? ParserDownloadStatus.Paused : ParserDownloadStatus.Cancelled;
            if (finalStatus == ParserDownloadStatus.Cancelled) DeletePartialFiles(job.Request);
        }
        catch (IOException ex) when (ex.InnerException is UnauthorizedAccessException or DirectoryNotFoundException)
        {
            finalStatus = ParserDownloadStatus.Failed;
            global::MediaTools.Core.Logging.AppLog.Warn("AssetParser", $"下载目标写入失败（{job.Request.DownloadDirectory}）：{ex.GetType().Name} HRESULT=0x{ex.HResult:X8}", ex);
            errorMessage = global::MediaTools.Core.AppPaths.FormatStorageError("保存下载文件", job.Request.DownloadDirectory, ex.InnerException ?? ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            finalStatus = ParserDownloadStatus.Failed;
            global::MediaTools.Core.Logging.AppLog.Warn("AssetParser", $"下载目录无写入权限（{job.Request.DownloadDirectory}）：HRESULT=0x{ex.HResult:X8}", ex);
            errorMessage = global::MediaTools.Core.AppPaths.FormatStorageError("保存下载文件", job.Request.DownloadDirectory, ex);
        }
        catch (Exception ex)
        {
            finalStatus = ParserDownloadStatus.Failed;
            global::MediaTools.Core.Logging.AppLog.Warn("AssetParser", $"下载失败，资源ID={job.Request.ItemId}，目标={SafeHost(job.Request.Url)}，异常={ex.GetType().Name}，HRESULT=0x{ex.HResult:X8}。", ex);
            errorMessage = FormatDownloadError(ex, job.Request.DownloadDirectory, job.Request.AllowFlyparseProxy);
        }
        finally
        {
            if (acquired) _slots.Release();
            _jobs.TryRemove(key, out _);
            job.Cancellation.Dispose();
        }

        double finalProgress = finalStatus == ParserDownloadStatus.Completed ? 100 : finalStatus == ParserDownloadStatus.Cancelled ? 0 : lastProgress;
        Raise(job.Request, finalStatus, finalProgress, finalPath, errorMessage);
    }

    private async Task<TransferResult> DownloadWithRetriesAsync(DownloadJob job, Action<double> reportProgress)
    {
        Exception? lastError = null;
        for (int retry = 0; retry <= MaxRetries; retry++)
        {
            job.Cancellation.Token.ThrowIfCancellationRequested();
            bool useProxy = job.Request.AllowFlyparseProxy && retry >= 2;
            try
            {
                return await DownloadTransferAsync(job.Request, useProxy, job.Cancellation.Token, reportProgress).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (job.Cancellation.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                lastError = error;
                global::MediaTools.Core.Logging.AppLog.Warn("AssetParser",
                    $"下载尝试 {retry + 1}/{MaxRetries + 1} 失败（{(useProxy ? "代理" : "直连")}，{SafeHost(job.Request.Url)}）：{error.GetType().Name} {error.Message}");
                if (retry == MaxRetries) break;
                // 若直连明确返回 401/403/410 防盗链错误且允许 flyparse 代理，下一轮直接切代理重试，不空耗直连次数。
                if (job.Request.AllowFlyparseProxy && !useProxy && error is HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized or HttpStatusCode.Gone })
                    retry = 1;
                await Task.Delay(TimeSpan.FromMilliseconds(350 * (retry + 1)), job.Cancellation.Token).ConfigureAwait(false);
            }
        }
        throw new IOException("下载重试次数已用完。", lastError);
    }

    private async Task<TransferResult> DownloadTransferAsync(ParserDownloadRequest request, bool useProxy, CancellationToken cancellationToken, Action<double> reportProgress)
    {
        if (!Uri.TryCreate(request.Url, UriKind.Absolute, out Uri? rawUri)
            || (rawUri.Scheme != Uri.UriSchemeHttp && rawUri.Scheme != Uri.UriSchemeHttps))
            throw new InvalidDataException("下载链接无效。");

        Uri uri = useProxy ? BuildProxyUri(rawUri, request) : rawUri;
        string? referer = useProxy ? null : ResolveReferer(rawUri, request.OriginalLink);
        string partPath = GetPartialPath(request);
        if (useProxy)
        {
            // 代理流直接走完整请求，避免对 PHP 代理发 Range 探测。
            using HttpResponseMessage proxyResponse = await SendFullRequestAsync(uri, referer, cancellationToken).ConfigureAwait(false);
            EnsureSuccess(proxyResponse);
            long? proxyLength = proxyResponse.Content.Headers.ContentLength;
            string proxyContentType = proxyResponse.Content.Headers.ContentType?.MediaType ?? string.Empty;
            string proxyContentName = proxyResponse.Content.Headers.ContentDisposition?.FileNameStar ?? string.Empty;
            await CopyResponseAsync(proxyResponse, partPath, cancellationToken, reportProgress, proxyLength).ConfigureAwait(false);
            return new TransferResult(partPath, proxyContentType, proxyContentName, proxyLength ?? 0);
        }

        using var probeRequest = CreateRequest(uri, referer);
        probeRequest.Headers.Range = new RangeHeaderValue(0, 0);
        using HttpResponseMessage probe = await _httpClient.SendAsync(probeRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (probe.StatusCode == HttpStatusCode.PartialContent && probe.Content.Headers.ContentRange?.Length is long totalLength)
        {
            if (totalLength <= 1)
            {
                await CopyResponseAsync(probe, partPath, cancellationToken, reportProgress, totalLength).ConfigureAwait(false);
                return new TransferResult(partPath, probe.Content.Headers.ContentType?.MediaType ?? string.Empty, probe.Content.Headers.ContentDisposition?.FileNameStar ?? string.Empty, totalLength);
            }
            string contentType = probe.Content.Headers.ContentType?.MediaType ?? string.Empty;
            string contentName = probe.Content.Headers.ContentDisposition?.FileNameStar ?? string.Empty;
            await DownloadRangesAsync(uri, referer, request, partPath, totalLength, cancellationToken, reportProgress).ConfigureAwait(false);
            return new TransferResult(partPath, contentType, contentName, totalLength);
        }

        if (probe.IsSuccessStatusCode && probe.StatusCode != HttpStatusCode.PartialContent)
        {
            long? length = probe.Content.Headers.ContentLength;
            string contentType = probe.Content.Headers.ContentType?.MediaType ?? string.Empty;
            string contentName = probe.Content.Headers.ContentDisposition?.FileNameStar ?? string.Empty;
            for (int index = 0; index < RangeWorkerCount; index++) TryDelete(GetSegmentPath(request, index));
            await CopyResponseAsync(probe, partPath, cancellationToken, reportProgress, length).ConfigureAwait(false);
            return new TransferResult(partPath, contentType, contentName, length ?? 0);
        }

        using HttpResponseMessage response = await SendFullRequestAsync(uri, referer, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(response);
        long? fullLength = response.Content.Headers.ContentLength;
        string fullContentType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
        string fullContentName = response.Content.Headers.ContentDisposition?.FileNameStar ?? string.Empty;
        await CopyResponseAsync(response, partPath, cancellationToken, reportProgress, fullLength).ConfigureAwait(false);
        return new TransferResult(partPath, fullContentType, fullContentName, fullLength ?? 0);
    }

    private async Task DownloadRangesAsync(Uri uri, string? referer, ParserDownloadRequest request, string partPath, long totalLength, CancellationToken cancellationToken, Action<double> reportProgress)
    {
        int segmentCount = (int)Math.Min(RangeWorkerCount, totalLength);
        long segmentLength = (totalLength + segmentCount - 1) / segmentCount;
        var ranges = new List<RangeSegment>(segmentCount);
        long initialBytes = 0;
        for (int index = 0; index < segmentCount; index++)
        {
            long start = segmentLength * index;
            long end = Math.Min(totalLength - 1, start + segmentLength - 1);
            if (start > end) break;
            string segmentPath = GetSegmentPath(request, index);
            long existing = File.Exists(segmentPath) ? new FileInfo(segmentPath).Length : 0;
            long expected = end - start + 1;
            if (existing > expected) { File.Delete(segmentPath); existing = 0; }
            initialBytes += existing;
            ranges.Add(new RangeSegment(start, end, segmentPath));
        }

        long downloaded = initialBytes;
        long lastReport = 0;
        bool rangeUnsupported = false;
        using var rangeCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task[] work = ranges.Select(segment => DownloadSegmentAsync(uri, referer, segment, totalLength, rangeCancellation.Token,
            bytes =>
            {
                long value = Interlocked.Add(ref downloaded, bytes);
                long now = Stopwatch.GetTimestamp();
                long previous = Interlocked.Read(ref lastReport);
                if (value == totalLength || now - previous >= Stopwatch.Frequency / 5)
                {
                    Interlocked.Exchange(ref lastReport, now);
                    reportProgress(100.0 * Math.Min(value, totalLength) / totalLength);
                }
            }, () => { rangeUnsupported = true; rangeCancellation.Cancel(); })).ToArray();

        try { await Task.WhenAll(work).ConfigureAwait(false); }
        catch
        {
            rangeCancellation.Cancel();
            if (!rangeUnsupported) throw;
            foreach (RangeSegment segment in ranges) TryDelete(segment.Path);
            using HttpResponseMessage full = await SendFullRequestAsync(uri, referer, cancellationToken).ConfigureAwait(false);
            EnsureSuccess(full);
            await CopyResponseAsync(full, partPath, cancellationToken, reportProgress, full.Content.Headers.ContentLength).ConfigureAwait(false);
            return;
        }

        TryDelete(partPath);
        await using (var output = new FileStream(partPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true))
        {
            byte[] buffer = new byte[131072];
            foreach (RangeSegment segment in ranges)
            {
                await using var input = new FileStream(segment.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, true);
                int read;
                while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        foreach (RangeSegment segment in ranges) TryDelete(segment.Path);
    }

    private async Task DownloadSegmentAsync(Uri uri, string? referer, RangeSegment segment, long totalLength, CancellationToken cancellationToken, Action<int> progress, Action markUnsupported)
    {
        cancellationToken.ThrowIfCancellationRequested();
        long expectedLength = segment.End - segment.Start + 1;
        long currentLength = File.Exists(segment.Path) ? new FileInfo(segment.Path).Length : 0;
        if (currentLength == expectedLength) return;
        if (currentLength > expectedLength) { File.Delete(segment.Path); currentLength = 0; }
        long rangeStart = segment.Start + currentLength;
        using var request = CreateRequest(uri, referer);
        request.Headers.Range = new RangeHeaderValue(rangeStart, segment.End);
        using HttpResponseMessage response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.OK)
        {
            markUnsupported();
            throw new RangeNotSupportedException();
        }
        EnsureSuccess(response);
        ContentRangeHeaderValue? contentRange = response.Content.Headers.ContentRange;
        if (response.StatusCode != HttpStatusCode.PartialContent || contentRange?.From != rangeStart || contentRange.To is null)
            throw new InvalidDataException("服务器返回了不匹配的分片。");
        if (contentRange.Length is long reportedLength && reportedLength != totalLength)
            throw new InvalidDataException("服务器分片总长度不一致。");

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var output = new FileStream(segment.Path, currentLength == 0 ? FileMode.Create : FileMode.Append, FileAccess.Write, FileShare.None, 131072, true);
        byte[] buffer = new byte[131072];
        long written = currentLength;
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            written += read;
            if (written > expectedLength) throw new InvalidDataException("服务器分片长度超出范围。");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            progress(read);
        }
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        if (written != expectedLength) throw new IOException("服务器分片未完整返回。");
    }

    private async Task CopyResponseAsync(HttpResponseMessage response, string partPath, CancellationToken cancellationToken, Action<double> reportProgress, long? totalLength)
    {
        EnsureSuccess(response);
        TryDelete(partPath);
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var output = new FileStream(partPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true);
        byte[] buffer = new byte[131072];
        long written = 0;
        long lastReport = Stopwatch.GetTimestamp();
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            written += read;
            long now = Stopwatch.GetTimestamp();
            if (totalLength is > 0 && (written == totalLength || now - lastReport >= Stopwatch.Frequency / 5))
            {
                reportProgress(100.0 * Math.Min(written, totalLength.Value) / totalLength.Value);
                lastReport = now;
            }
        }
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        if (totalLength is > 0 && written != totalLength.Value) throw new IOException("文件未完整下载。");
    }

    private async Task<HttpResponseMessage> SendFullRequestAsync(Uri uri, string? referer, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(uri, referer);
        return await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
    }

    private static HttpRequestMessage CreateRequest(Uri uri, string? referer)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.AcceptEncoding.ParseAdd("identity");
        if (!string.IsNullOrWhiteSpace(referer) && Uri.TryCreate(referer, UriKind.Absolute, out Uri? refUri))
            request.Headers.Referrer = refUri;
        return request;
    }

    private static string? ResolveReferer(Uri uri, string? originalLink)
    {
        string host = uri.Host.ToLowerInvariant();
        if (host.Contains("sinaimg", StringComparison.Ordinal) || host.Contains("weibo", StringComparison.Ordinal))
            return "https://weibo.com/";
        if (host.Contains("hdslb", StringComparison.Ordinal) || host.Contains("bilivideo", StringComparison.Ordinal) || host.Contains("bilibili", StringComparison.Ordinal))
            return "https://www.bilibili.com/";
        if (host.Contains("douyin", StringComparison.Ordinal))
            return "https://www.douyin.com/";
        if (host.Contains("kuaishou", StringComparison.Ordinal) || host.Contains("yximgs", StringComparison.Ordinal))
            return "https://www.kuaishou.com/";
        if (host.Contains("xhscdn", StringComparison.Ordinal) || host.Contains("xiaohongshu", StringComparison.Ordinal))
            return "https://www.xiaohongshu.com/";
        if (!string.IsNullOrWhiteSpace(originalLink) && Uri.TryCreate(originalLink, UriKind.Absolute, out Uri? orig)
            && orig.Scheme is "http" or "https")
            return orig.GetLeftPart(UriPartial.Authority) + "/";
        return null;
    }

    private static Uri BuildProxyUri(Uri rawUri, ParserDownloadRequest request)
    {
        string referer = ResolveReferer(rawUri, request.OriginalLink) ?? string.Empty;
        string raw = rawUri.AbsoluteUri;
        bool isM3u8 = raw.Contains(".m3u8", StringComparison.OrdinalIgnoreCase);
        string mediaType = request.Type switch
        {
            "视频" => "video",
            "图片" => "image",
            "音频" => "audio",
            _ => "file"
        };
        string fileName = SanitizeFileName(string.IsNullOrWhiteSpace(request.Title) ? request.ItemName : request.Title);
        if (string.IsNullOrWhiteSpace(fileName)) fileName = "media";
        string endpoint = isM3u8 ? "m3u8_download.php" : "media_proxy.php";
        string query = isM3u8
            ? $"url={Uri.EscapeDataString(raw)}&referer={Uri.EscapeDataString(referer)}&filename={Uri.EscapeDataString(fileName)}"
            : $"url={Uri.EscapeDataString(raw)}&referer={Uri.EscapeDataString(referer)}&type={mediaType}&download=1&filename={Uri.EscapeDataString(fileName)}";
        return new Uri(MediaParserApiClient.DefaultBaseAddress, endpoint + "?" + query);
    }

    private static string SafeHost(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ? uri.Host : "无效地址";

    private static string FormatDownloadError(Exception ex, string directory, bool allowFlyparseProxy)
    {
        Exception leaf = ex is IOException && ex.InnerException is not null ? ex.InnerException : ex;
        if (leaf is UnauthorizedAccessException || leaf.HResult == unchecked((int)0x80070005))
            return global::MediaTools.Core.AppPaths.FormatStorageError("保存下载文件", directory, leaf);
        if (leaf is HttpRequestException http && http.StatusCode is HttpStatusCode status)
            return status switch
            {
                HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized => allowFlyparseProxy
                    ? $"服务器拒绝访问（HTTP {(int)status}），已尝试代理仍失败。"
                    : $"服务器拒绝访问（HTTP {(int)status}），可重新解析或切换解析源后重试。",
                HttpStatusCode.NotFound or HttpStatusCode.Gone => $"链接已失效（HTTP {(int)status}），请重新解析。",
                _ => allowFlyparseProxy
                    ? $"下载失败（HTTP {(int)status}），已重试与切换代理。"
                    : $"下载失败（HTTP {(int)status}），已自动重试。"
            };
        if (leaf is TimeoutException or TaskCanceledException)
            return allowFlyparseProxy
                ? "下载超时，已自动重试与切换代理，请稍后重试。"
                : "下载超时，已自动重试，请稍后重试。";
        return allowFlyparseProxy
            ? "下载失败，已自动重试并尝试代理。任务已保留，可稍后重新下载。"
            : "下载失败，已自动重试。任务已保留，可稍后重新下载。";
    }

    private static void EnsureSuccess(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode) throw new HttpRequestException("下载服务器返回失败状态。", null, response.StatusCode);
    }

    private string ReserveDestination(ParserDownloadRequest request, string extension)
    {
        Directory.CreateDirectory(request.DownloadDirectory);
        string title = SanitizeFileName(string.IsNullOrWhiteSpace(request.Title) ? request.ItemName : request.Title);
        string itemName = Path.GetFileNameWithoutExtension(SanitizeFileName(request.ItemName));
        string baseName = string.IsNullOrWhiteSpace(itemName) || itemName.Equals(title, StringComparison.OrdinalIgnoreCase)
            ? title
            : title + " - " + itemName;
        if (string.IsNullOrWhiteSpace(baseName)) baseName = "素材";
        if (extension.Length == 0 || extension[0] != '.') extension = "." + extension;
        lock (_pathSync)
        {
            for (int index = 1; ; index++)
            {
                string suffix = index == 1 ? string.Empty : " (" + index.ToString(CultureInfo.InvariantCulture) + ")";
                string candidate = Path.GetFullPath(Path.Combine(request.DownloadDirectory, baseName + suffix + extension));
                if (!File.Exists(candidate) && _reservedPaths.Add(candidate)) return candidate;
            }
        }
    }

    private void ReleaseDestination(string path)
    {
        lock (_pathSync) _reservedPaths.Remove(path);
    }

    private static string GetFinalExtension(ParserDownloadRequest request, TransferResult transfer)
    {
        string fileName = transfer.ContentDispositionName.Trim('"');
        string fromDisposition = Path.GetExtension(fileName);
        if (IsSafeExtension(fromDisposition)) return fromDisposition.ToLowerInvariant();
        string format = request.Format.Trim().TrimStart('.');
        if (format.Contains('/')) format = format[(format.LastIndexOf('/') + 1)..];
        if (IsSafeExtension("." + format)) return "." + format.ToLowerInvariant();
        if (Uri.TryCreate(request.Url, UriKind.Absolute, out Uri? uri))
        {
            string fromUrl = Path.GetExtension(uri.AbsolutePath);
            if (IsSafeExtension(fromUrl)) return fromUrl.ToLowerInvariant();
        }
        string contentType = transfer.ContentType.ToLowerInvariant();
        return contentType switch
        {
            "video/mp4" => ".mp4",
            "video/webm" => ".webm",
            "image/jpeg" => ".jpg",
            "image/png" => ".png",
            "image/webp" => ".webp",
            "image/gif" => ".gif",
            "image/avif" => ".avif",
            "image/bmp" => ".bmp",
            _ => ".download"
        };
    }

    private static bool IsSafeExtension(string value)
        => value.Length is > 1 and <= 10 && value[0] == '.' && value.Skip(1).All(char.IsLetterOrDigit);

    private string GetPartialPath(ParserDownloadRequest request)
        => Path.Combine(_workingDirectory, SafeKey(request.EntryId) + "-" + SafeKey(request.ItemId) + ".part");

    private string GetSegmentPath(ParserDownloadRequest request, int index)
        => Path.Combine(_workingDirectory, SafeKey(request.EntryId) + "-" + SafeKey(request.ItemId) + ".seg" + index.ToString(CultureInfo.InvariantCulture));

    private void DeletePartialFiles(ParserDownloadRequest request)
    {
        TryDelete(GetPartialPath(request));
        for (int index = 0; index < RangeWorkerCount; index++) TryDelete(GetSegmentPath(request, index));
    }

    private static string SafeKey(string value)
    {
        string safe = string.Concat((value ?? string.Empty).Where(char.IsLetterOrDigit));
        return safe.Length == 0 ? Guid.NewGuid().ToString("N") : safe;
    }

    private static string SanitizeFileName(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        foreach (char character in "<>:\"/\\|?*") invalid.Add(character);
        var builder = new StringBuilder(value.Length);
        foreach (char character in value)
            builder.Append(invalid.Contains(character) || char.IsControl(character) ? '_' : character);
        string cleaned = builder.ToString().Trim().TrimEnd('.', ' ');
        if (cleaned.Length > 140) cleaned = cleaned[..140].TrimEnd('.', ' ');
        string root = Path.GetFileNameWithoutExtension(cleaned);
        if (new[] { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" }.Contains(root, StringComparer.OrdinalIgnoreCase))
            cleaned = "_" + cleaned;
        return cleaned;
    }

    private static string JobKey(string entryId, string itemId) => entryId + ":" + itemId;

    private void Raise(ParserDownloadRequest request, ParserDownloadStatus status, double progress = -1, string? path = null, string? error = null)
    {
        try { Changed?.Invoke(this, new ParserDownloadUpdateEventArgs(request.EntryId, request.ItemId, status, progress, path, error)); }
        catch (Exception callbackError)
        {
            global::MediaTools.Core.Logging.AppLog.Warn("AssetParser", $"下载状态通知回调异常：{request.EntryId}/{request.ItemId}", callbackError);
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        foreach (DownloadJob job in _jobs.Values)
        {
            lock (job.Sync)
            {
                job.Cancelled = true;
                job.Cancellation.Cancel();
            }
        }
        if (_ownsClient) _httpClient.Dispose();
        _slots.Dispose();
    }

    private sealed class DownloadJob(ParserDownloadRequest request)
    {
        public ParserDownloadRequest Request { get; } = request;
        public object Sync { get; } = new();
        public CancellationTokenSource Cancellation { get; } = new();
        public bool Paused { get; set; }
        public bool Cancelled { get; set; }
    }

    private sealed record RangeSegment(long Start, long End, string Path);
    private sealed record TransferResult(string PartPath, string ContentType, string ContentDispositionName, long Length);
    private sealed class RangeNotSupportedException : Exception { }
}
