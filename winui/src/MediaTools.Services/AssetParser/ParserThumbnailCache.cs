#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core;
using MediaTools.Core.Platform;
using MediaTools.Core.Settings;
using MediaTools.Services.Native;

namespace MediaTools.Services.AssetParser;

public readonly record struct ParserThumbnailCacheUsage(long TotalBytes, int FileCount, string CacheDirectory);

public readonly record struct ParserThumbnailCacheClearResult(long FreedBytes, int DeletedFiles, int FailedFiles, string CacheDirectory);

public readonly record struct ParserCachedThumbnailInfo(
    string FileName,
    string FullPath,
    int PixelWidth,
    int PixelHeight,
    long FileBytes);

/// <summary>
/// 媒体解析历史缩略图磁盘缓存：
/// - 将封面图持久化到本地独立缓存目录（AppFolder\asset-parser\thumbnails），避免远程 CDN 链接过期；
/// - 纯内存解析主流图片头（PNG/JPEG/GIF/WebP/BMP）得出精确宽高，供横版/竖版差异化排版；
/// - 提供占用统计与一键清理能力，供设置页查看与清理。
/// </summary>
public sealed class ParserThumbnailCache : IDisposable
{
    private const long MaxThumbnailBytes = 10 * 1024 * 1024;
    private static readonly string[] AllowedImageExtensions = { ".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp" };
    private readonly string _cacheDirectory;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _fileLocks = new(StringComparer.OrdinalIgnoreCase);

    public static event EventHandler? CacheCleared;

    public string CacheDirectory => _cacheDirectory;

    public ParserThumbnailCache(string? cacheDirectory = null, HttpClient? httpClient = null)
    {
        _cacheDirectory = Path.GetFullPath(cacheDirectory ?? GetDefaultCacheDirectory());
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _ownsHttpClient = httpClient is null;
        if (_httpClient.DefaultRequestHeaders.UserAgent.Count == 0)
            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
    }

    public static string GetDefaultCacheDirectory()
        => Path.Combine(AppPaths.AppFolder, "asset-parser", "thumbnails");

    public ParserThumbnailCacheUsage GetUsage()
    {
        if (!Directory.Exists(_cacheDirectory))
            return new ParserThumbnailCacheUsage(0, 0, _cacheDirectory);

        long totalBytes = 0;
        int fileCount = 0;
        try
        {
            foreach (string path in Directory.EnumerateFiles(_cacheDirectory, "*", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var info = new FileInfo(path);
                    if (!info.Exists) continue;
                    totalBytes += info.Length;
                    fileCount++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        return new ParserThumbnailCacheUsage(totalBytes, fileCount, _cacheDirectory);
    }

    public ParserThumbnailCacheClearResult Clear()
    {
        if (!Directory.Exists(_cacheDirectory))
        {
            CacheCleared?.Invoke(this, EventArgs.Empty);
            return new ParserThumbnailCacheClearResult(0, 0, 0, _cacheDirectory);
        }

        long freedBytes = 0;
        int deletedFiles = 0;
        int failedFiles = 0;
        try
        {
            foreach (string path in Directory.EnumerateFiles(_cacheDirectory, "*", SearchOption.TopDirectoryOnly))
            {
                long size = 0;
                try { size = new FileInfo(path).Length; } catch { }
                try
                {
                    File.Delete(path);
                    freedBytes += size;
                    deletedFiles++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failedFiles++;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failedFiles++;
        }

        CacheCleared?.Invoke(this, EventArgs.Empty);
        return new ParserThumbnailCacheClearResult(freedBytes, deletedFiles, failedFiles, _cacheDirectory);
    }

    public string? ResolveCachedFilePath(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;
        string trimmed = Path.GetFileName(fileName.Trim());
        if (string.IsNullOrWhiteSpace(trimmed)) return null;
        string full = Path.Combine(_cacheDirectory, trimmed);
        return File.Exists(full) ? full : null;
    }

    public void TryDeleteCachedFile(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return;
        string trimmed = Path.GetFileName(fileName.Trim());
        if (string.IsNullOrWhiteSpace(trimmed)) return;
        string full = Path.Combine(_cacheDirectory, trimmed);
        try
        {
            if (File.Exists(full)) File.Delete(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public async Task<ParserCachedThumbnailInfo?> EnsureCachedAsync(
        string? coverUrl,
        string? originalLink = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(coverUrl)) return null;
        string trimmedUrl = coverUrl.Trim();
        if (!Uri.TryCreate(trimmedUrl, UriKind.Absolute, out Uri? uri)) return null;

        bool isHttp = uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;
        bool isIsolatedFile = uri.IsFile
            && AppPaths.IsTestIsolationEnabled
            && AppPaths.IsPathWithinTestRoot(uri.LocalPath)
            && File.Exists(uri.LocalPath);
        if (!isHttp && !isIsolatedFile) return null;

        string keyHash = ComputeUrlHash(trimmedUrl);
        SemaphoreSlim gate = _fileLocks.GetOrAdd(keyHash, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // 先查本地是否已缓存同链接缩略图，避免重复下载
            if (TryFindExistingFile(keyHash) is string existingPath)
            {
                byte[] existingBytes = await File.ReadAllBytesAsync(existingPath, cancellationToken).ConfigureAwait(false);
                TryReadImageDimensions(existingBytes, out int w, out int h, out _);
                return new ParserCachedThumbnailInfo(Path.GetFileName(existingPath), existingPath, w, h, existingBytes.Length);
            }

            byte[]? payload;
            string? contentType = null;
            if (isIsolatedFile)
            {
                var info = new FileInfo(uri.LocalPath);
                if (!info.Exists || info.Length <= 0 || info.Length > MaxThumbnailBytes) return null;
                payload = await File.ReadAllBytesAsync(uri.LocalPath, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                (payload, contentType) = await FetchRemoteImageBytesAsync(uri, originalLink, cancellationToken).ConfigureAwait(false);
            }

            if (payload is null || payload.Length == 0 || payload.Length > MaxThumbnailBytes)
                return null;

            bool parsedHeader = TryReadImageDimensions(payload, out int pixelWidth, out int pixelHeight, out string detectedExt);
            string ext = !string.IsNullOrEmpty(detectedExt)
                ? detectedExt
                : ResolveExtensionFromContentTypeOrUrl(contentType, uri);
            if (!parsedHeader && string.IsNullOrEmpty(ext))
                return null;
            if (string.IsNullOrEmpty(ext)) ext = ".jpg";

            Directory.CreateDirectory(_cacheDirectory);
            string fileName = keyHash + ext;
            string finalPath = Path.Combine(_cacheDirectory, fileName);
            string tempPath = finalPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(tempPath, payload, cancellationToken).ConfigureAwait(false);
                File.Move(tempPath, finalPath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }

            return new ParserCachedThumbnailInfo(fileName, finalPath, pixelWidth, pixelHeight, payload.Length);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException)
        {
            global::MediaTools.Core.Logging.AppLog.Warn("AssetParser", $"缩略图缓存写入失败：{ex.Message}", ex);
            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    public static string? ResolvePrimaryCoverUrl(ParserHistoryEntry entry, bool allowIsolatedLocalFile = false)
    {
        if (entry is null) return null;
        HashSet<string> videoUrls = ParserResponseAdapter.CollectVideoUrlSet(entry.MediaItems);
        if (ParserResponseAdapter.IsValidCoverUrl(entry.ThumbnailUrl, videoUrls, allowIsolatedLocalFile))
            return entry.ThumbnailUrl.Trim();

        foreach (ParserMediaItem item in entry.MediaItems)
        {
            if (ParserResponseAdapter.IsValidCoverUrl(item.ThumbnailUrl, videoUrls, allowIsolatedLocalFile))
                return item.ThumbnailUrl.Trim();
        }
        foreach (ParserMediaItem item in entry.MediaItems)
        {
            if (string.Equals(item.Type, "图片", StringComparison.Ordinal)
                && ParserResponseAdapter.IsValidCoverUrl(item.Url, videoUrls, allowIsolatedLocalFile))
                return item.Url.Trim();
        }
        Dictionary<string, string> fallback = ParserResponseAdapter.ResolveFallbackThumbnailMap(entry.MediaItems, allowIsolatedLocalFile);
        foreach (string value in fallback.Values)
        {
            if (ParserResponseAdapter.IsValidCoverUrl(value, videoUrls, allowIsolatedLocalFile))
                return value.Trim();
        }
        return null;
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        int unit = 0;
        while (value >= 1024d && unit < units.Length - 1)
        {
            value /= 1024d;
            unit++;
        }
        return unit == 0
            ? string.Create(CultureInfo.InvariantCulture, $"{(long)value} {units[unit]}")
            : string.Create(CultureInfo.InvariantCulture, $"{value:0.##} {units[unit]}");
    }

    /// <summary>无第三方依赖读取 PNG / JPEG / GIF / WebP / BMP 像素尺寸，用于横竖版布局分流。</summary>
    public static bool TryReadImageDimensions(ReadOnlySpan<byte> data, out int width, out int height, out string extension)
    {
        width = 0;
        height = 0;
        extension = string.Empty;
        if (data.Length < 10) return false;

        // PNG: 89 50 4E 47 0D 0A 1A 0A, IHDR width@16, height@20 (big-endian)
        if (data.Length >= 24
            && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47
            && data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A)
        {
            width = ReadInt32BE(data, 16);
            height = ReadInt32BE(data, 20);
            extension = ".png";
            return width > 0 && height > 0;
        }

        // GIF: GIF87a / GIF89a, width@6, height@8 (little-endian uint16)
        if (data.Length >= 10
            && data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F'
            && data[3] == (byte)'8' && (data[4] == (byte)'7' || data[4] == (byte)'9') && data[5] == (byte)'a')
        {
            width = data[6] | (data[7] << 8);
            height = data[8] | (data[9] << 8);
            extension = ".gif";
            return width > 0 && height > 0;
        }

        // BMP: BM, BITMAPINFOHEADER width@18, height@22 (little-endian int32)
        if (data.Length >= 26 && data[0] == (byte)'B' && data[1] == (byte)'M')
        {
            width = ReadInt32LE(data, 18);
            height = Math.Abs(ReadInt32LE(data, 22));
            extension = ".bmp";
            return width > 0 && height > 0;
        }

        // WebP: RIFF....WEBP
        if (data.Length >= 30
            && data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F'
            && data[8] == (byte)'W' && data[9] == (byte)'E' && data[10] == (byte)'B' && data[11] == (byte)'P')
        {
            extension = ".webp";
            if (data[12] == (byte)'V' && data[13] == (byte)'P' && data[14] == (byte)'8' && data[15] == (byte)'X')
            {
                width = 1 + (data[24] | (data[25] << 8) | (data[26] << 16));
                height = 1 + (data[27] | (data[28] << 8) | (data[29] << 16));
                return width > 0 && height > 0;
            }
            if (data[12] == (byte)'V' && data[13] == (byte)'P' && data[14] == (byte)'8' && data[15] == (byte)' '
                && data[23] == 0x9D && data[24] == 0x01 && data[25] == 0x2A)
            {
                width = (data[26] | (data[27] << 8)) & 0x3FFF;
                height = (data[28] | (data[29] << 8)) & 0x3FFF;
                return width > 0 && height > 0;
            }
            if (data[12] == (byte)'V' && data[13] == (byte)'P' && data[14] == (byte)'8' && data[15] == (byte)'L'
                && data[20] == 0x2F)
            {
                uint bits = (uint)(data[21] | (data[22] << 8) | (data[23] << 16) | (data[24] << 24));
                width = (int)((bits & 0x3FFF) + 1);
                height = (int)(((bits >> 14) & 0x3FFF) + 1);
                return width > 0 && height > 0;
            }
            return false;
        }

        // JPEG: FF D8 ... SOF0..SOF15 (excl. DHT C4, JPG C8, DAC CC)
        if (data[0] == 0xFF && data[1] == 0xD8)
        {
            extension = ".jpg";
            int offset = 2;
            while (offset + 4 <= data.Length)
            {
                if (data[offset] != 0xFF)
                {
                    offset++;
                    continue;
                }
                while (offset < data.Length && data[offset] == 0xFF) offset++;
                if (offset >= data.Length) break;
                byte marker = data[offset++];
                if (marker == 0xD9 || marker == 0xDA) break; // EOI / SOS
                if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7)) continue;
                if (offset + 2 > data.Length) break;
                int segmentLength = (data[offset] << 8) | data[offset + 1];
                if (segmentLength < 2 || offset + segmentLength > data.Length) break;

                bool isSof = marker >= 0xC0 && marker <= 0xCF
                    && marker != 0xC4 && marker != 0xC8 && marker != 0xCC;
                if (isSof && segmentLength >= 7)
                {
                    height = (data[offset + 3] << 8) | data[offset + 4];
                    width = (data[offset + 5] << 8) | data[offset + 6];
                    return width > 0 && height > 0;
                }
                offset += segmentLength;
            }
        }

        return false;
    }

    private static readonly HashSet<string> LocalVideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".m4v", ".mkv", ".webm", ".avi", ".wmv", ".flv", ".ts", ".mts", ".m2ts", ".3gp"
    };

    private static readonly HashSet<string> LocalImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".tif", ".tiff", ".heic", ".heif"
    };

    /// <summary>
    /// 为本地图片或视频生成限定长边的缩略图并原子落盘到缓存目录；解码缩放由 Rust 原生后端执行。
    /// 输入只读，失败/取消清理自有暂存，不留下半成品。
    /// </summary>
    public async Task<ParserCachedThumbnailInfo?> EnsureLocalThumbnailAsync(
        string? sourcePath,
        int maxEdge,
        CancellationToken cancellationToken = default)
    {
        if (maxEdge <= 0) throw new ArgumentOutOfRangeException(nameof(maxEdge));
        if (string.IsNullOrWhiteSpace(sourcePath)) return null;
        string fullPath;
        FileInfo sourceInfo;
        try
        {
            fullPath = Path.GetFullPath(sourcePath);
            sourceInfo = new FileInfo(fullPath);
            if (!sourceInfo.Exists) return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
        string extension = Path.GetExtension(fullPath);
        bool isVideo = LocalVideoExtensions.Contains(extension);
        bool isImage = LocalImageExtensions.Contains(extension);
        if (!isVideo && !isImage) return null;

        string keySource = $"local-thumb|{fullPath.ToLowerInvariant()}|{sourceInfo.Length}|{sourceInfo.LastWriteTimeUtc.Ticks}|{maxEdge}";
        string keyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keySource)), 0, 12).ToLowerInvariant();
        SemaphoreSlim gate = _fileLocks.GetOrAdd(keyHash, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            string fileName = keyHash + ".thumb.png";
            string finalPath = Path.Combine(_cacheDirectory, fileName);
            if (File.Exists(finalPath))
            {
                byte[] cached = await File.ReadAllBytesAsync(finalPath, cancellationToken).ConfigureAwait(false);
                TryReadImageDimensions(cached, out int cachedWidth, out int cachedHeight, out _);
                return new ParserCachedThumbnailInfo(fileName, finalPath, cachedWidth, cachedHeight, cached.Length);
            }

            string stageRoot = Path.Combine(_cacheDirectory, ".stage");
            string stageDir = Path.Combine(stageRoot, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stageDir);
            try
            {
                string stagedPath = Path.Combine(stageDir, "thumb.png");
                int width, height;
                if (isVideo)
                {
                    string? ffmpeg = LocalThumbnailBackend.ResolveFfmpegPath();
                    if (ffmpeg is null)
                    {
                        global::MediaTools.Core.Logging.AppLog.Warn("AssetParser", "本地视频缩略图失败：未找到 ffmpeg.exe。");
                        return null;
                    }
                    string? ffprobe = LocalThumbnailBackend.ResolveFfprobePath();
                    LocalVideoThumbnailResult result = await Task.Run(
                        () => LocalThumbnailBackend.WriteVideoThumbnailPng(
                            fullPath, ffmpeg, ffprobe ?? string.Empty, stagedPath, maxEdge, 0.1, cancellationToken),
                        cancellationToken).ConfigureAwait(false);
                    width = result.Width;
                    height = result.Height;
                }
                else
                {
                    (width, height) = await Task.Run(
                        () => LocalThumbnailBackend.WriteImageThumbnailPng(fullPath, stagedPath, maxEdge, cancellationToken),
                        cancellationToken).ConfigureAwait(false);
                }
                cancellationToken.ThrowIfCancellationRequested();
                Directory.CreateDirectory(_cacheDirectory);
                try
                {
                    File.Move(stagedPath, finalPath, overwrite: false);
                }
                catch (IOException) when (File.Exists(finalPath))
                {
                    // 另一路已发布同名缓存，保留已存在成品。
                }
                byte[] published = await File.ReadAllBytesAsync(finalPath, cancellationToken).ConfigureAwait(false);
                TryReadImageDimensions(published, out int parsedWidth, out int parsedHeight, out _);
                return new ParserCachedThumbnailInfo(fileName, finalPath,
                    parsedWidth > 0 ? parsedWidth : width, parsedHeight > 0 ? parsedHeight : height, published.Length);
            }
            finally
            {
                try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true); } catch { }
                try { if (Directory.Exists(stageRoot) && !Directory.EnumerateFileSystemEntries(stageRoot).Any()) Directory.Delete(stageRoot); } catch { }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or TimeoutException)
        {
            global::MediaTools.Core.Logging.AppLog.Warn("AssetParser", $"本地缩略图生成失败：{ex.Message}", ex);
            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// 批量生成本地图片/视频缩略图并逐项回报成败：图片整批交 Rust thumbnail.image.batch、
    /// 视频整批交 thumbnail.video.batch；私有暂存同卷、成功项原子改名发布，失败/取消/超时清理未发布暂存。
    /// </summary>
    public async Task<LocalThumbnailBatchResult> EnsureLocalThumbnailsBatchAsync(
        IReadOnlyList<string> sourcePaths,
        int maxEdge,
        CancellationToken cancellationToken = default)
    {
        if (maxEdge <= 0) throw new ArgumentOutOfRangeException(nameof(maxEdge));
        ArgumentNullException.ThrowIfNull(sourcePaths);
        if (sourcePaths.Count == 0)
            return new LocalThumbnailBatchResult(0, Array.Empty<LocalThumbnailBatchItem>(), false, false, null);
        string batchId = Guid.NewGuid().ToString("N");
        string stageRoot = Path.Combine(_cacheDirectory, ".stage");
        string stageDir = Path.Combine(stageRoot, "batch-" + batchId);
        Directory.CreateDirectory(stageDir);
        var items = new LocalThumbnailBatchItem[sourcePaths.Count];
        int workerThreads = 0;
        bool batchCancelled = false, batchTimedOut = false;
        string? batchError = null;
        try
        {
            var imageJobs = new List<LocalThumbnailBackend.LocalImageBatchJob>();
            var videoJobs = new List<LocalThumbnailBackend.LocalVideoBatchJob>();
            var targets = new Dictionary<int, (string FileName, string FinalPath, string StagedPath, bool IsVideo)>();
            for (int index = 0; index < sourcePaths.Count; index++)
            {
                string? source = sourcePaths[index];
                if (string.IsNullOrWhiteSpace(source) || !File.Exists(source))
                {
                    items[index] = new LocalThumbnailBatchItem(index, source ?? string.Empty, false, false, false,
                        "本地缩略图源文件不存在。", null);
                    continue;
                }
                string fullPath = Path.GetFullPath(source);
                string extension = Path.GetExtension(fullPath);
                bool isImage = LocalImageExtensions.Contains(extension);
                bool isVideo = LocalVideoExtensions.Contains(extension);
                if (!isImage && !isVideo)
                {
                    items[index] = new LocalThumbnailBatchItem(index, fullPath, false, false, false,
                        "不支持的本地缩略图格式。", null);
                    continue;
                }
                var info = new FileInfo(fullPath);
                string keySource = $"local-thumb|{fullPath.ToLowerInvariant()}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{maxEdge}";
                string keyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keySource)), 0, 12).ToLowerInvariant();
                string fileName = keyHash + ".thumb.png";
                string finalPath = Path.Combine(_cacheDirectory, fileName);
                if (File.Exists(finalPath))
                {
                    byte[] cached = await File.ReadAllBytesAsync(finalPath, cancellationToken).ConfigureAwait(false);
                    TryReadImageDimensions(cached, out int cachedWidth, out int cachedHeight, out _);
                    items[index] = new LocalThumbnailBatchItem(index, fullPath, true, false, false, null,
                        new ParserCachedThumbnailInfo(fileName, finalPath, cachedWidth, cachedHeight, cached.Length));
                    continue;
                }
                string staged = Path.Combine(stageDir, (isImage ? "image-" : "video-") + index + ".png");
                targets[index] = (fileName, finalPath, staged, isVideo);
                if (isImage)
                    imageJobs.Add(new LocalThumbnailBackend.LocalImageBatchJob(fullPath, staged, index));
                else
                    videoJobs.Add(new LocalThumbnailBackend.LocalVideoBatchJob(fullPath, staged, index));
            }

            if (imageJobs.Count > 0)
            {
                LocalThumbnailBackend.LocalImageBatchOutcome outcome = await Task.Run(
                    () => LocalThumbnailBackend.WriteImageThumbnailsPngBatch(imageJobs, maxEdge, cancellationToken),
                    cancellationToken).ConfigureAwait(false);
                if (outcome.WorkerThreads > 0) workerThreads = outcome.WorkerThreads;
                batchCancelled |= outcome.Cancelled;
                batchTimedOut |= outcome.TimedOut;
                batchError ??= outcome.Error;
                foreach (var result in outcome.Items)
                {
                    int index = result.Index;
                    if (index < 0 || index >= items.Length) continue;
                    string fullPath = Path.GetFullPath(sourcePaths[index]!);
                    if (!result.Ok || !targets.TryGetValue(index, out var target))
                    {
                        items[index] = new LocalThumbnailBatchItem(index, fullPath, false, result.Cancelled,
                            result.TimedOut, result.Error ?? "本地图片缩略图失败。", null);
                        continue;
                    }
                    if (outcome.Cancelled || outcome.TimedOut || cancellationToken.IsCancellationRequested)
                    {
                        items[index] = new LocalThumbnailBatchItem(index, fullPath, false, outcome.Cancelled || cancellationToken.IsCancellationRequested,
                            outcome.TimedOut, outcome.Cancelled || cancellationToken.IsCancellationRequested ? "批次已取消，未发布。" : "批次超时，未发布。", null);
                        continue;
                    }
                    items[index] = PublishBatchThumbnail(index, fullPath, target.FileName, target.FinalPath, target.StagedPath,
                        result.Width, result.Height, result.Cancelled, result.TimedOut, result.Error);
                }
            }

            if (videoJobs.Count > 0)
            {
                string? ffmpeg = LocalThumbnailBackend.ResolveFfmpegPath();
                if (ffmpeg is null)
                {
                    foreach (var job in videoJobs)
                        items[job.Index] = new LocalThumbnailBatchItem(job.Index, job.InputPath, false, false, false,
                            "本地视频缩略图失败：未找到 ffmpeg.exe。", null);
                }
                else
                {
                    string? ffprobe = LocalThumbnailBackend.ResolveFfprobePath();
                    LocalThumbnailBackend.LocalVideoBatchOutcome outcome = await Task.Run(
                        () => LocalThumbnailBackend.WriteVideoThumbnailsPngBatch(videoJobs, ffmpeg, ffprobe ?? string.Empty,
                            maxEdge, 0.1, cancellationToken), cancellationToken).ConfigureAwait(false);
                    if (outcome.WorkerThreads > 0) workerThreads = outcome.WorkerThreads;
                    batchCancelled |= outcome.Cancelled;
                    batchTimedOut |= outcome.TimedOut;
                    batchError ??= outcome.Error;
                    foreach (var result in outcome.Items)
                    {
                        int index = result.Index;
                        if (index < 0 || index >= items.Length) continue;
                        string fullPath = Path.GetFullPath(sourcePaths[index]!);
                        if (!result.Ok || !targets.TryGetValue(index, out var target))
                        {
                            items[index] = new LocalThumbnailBatchItem(index, fullPath, false, result.Cancelled,
                                result.TimedOut, result.Error ?? "本地视频缩略图失败。", null);
                            continue;
                        }
                        if (outcome.Cancelled || outcome.TimedOut || cancellationToken.IsCancellationRequested)
                        {
                            items[index] = new LocalThumbnailBatchItem(index, fullPath, false, outcome.Cancelled || cancellationToken.IsCancellationRequested,
                                outcome.TimedOut, outcome.Cancelled || cancellationToken.IsCancellationRequested ? "批次已取消，未发布。" : "批次超时，未发布。", null);
                            continue;
                        }
                        items[index] = PublishBatchThumbnail(index, fullPath, target.FileName, target.FinalPath, target.StagedPath,
                            result.Width, result.Height, result.Cancelled, result.TimedOut, result.Error);
                    }
                }
            }

            for (int index = 0; index < items.Length; index++)
            {
                if (items[index] is not null) continue;
                string fullPath = string.IsNullOrWhiteSpace(sourcePaths[index]) ? string.Empty : Path.GetFullPath(sourcePaths[index]!);
                items[index] = new LocalThumbnailBatchItem(index, fullPath, false, batchCancelled, batchTimedOut,
                    batchError ?? "本地缩略图批次未返回该项结果。", null);
            }
            return new LocalThumbnailBatchResult(workerThreads, items, batchCancelled, batchTimedOut, batchError);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        finally
        {
            try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true); } catch { }
            try { if (Directory.Exists(stageRoot) && !Directory.EnumerateFileSystemEntries(stageRoot).Any()) Directory.Delete(stageRoot); } catch { }
        }
    }

    private static bool IsCompletePng(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < 128) return false;
            using var stream = File.OpenRead(path);
            Span<byte> signature = stackalloc byte[8];
            return stream.Read(signature) == 8
                && signature.SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private LocalThumbnailBatchItem PublishBatchThumbnail(int index, string fullPath, string fileName, string finalPath,
        string stagedPath, int width, int height, bool cancelled, bool timedOut, string? error)
    {
        if (!File.Exists(stagedPath) || !IsCompletePng(stagedPath))
            return new LocalThumbnailBatchItem(index, fullPath, false, cancelled, timedOut,
                error ?? "本地缩略图暂存文件缺失或不完整。", null);
        try
        {
            Directory.CreateDirectory(_cacheDirectory);
            try { File.Move(stagedPath, finalPath, overwrite: false); }
            catch (IOException) when (File.Exists(finalPath)) { }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new LocalThumbnailBatchItem(index, fullPath, false, false, false, "本地缩略图发布失败：" + ex.Message, null);
        }
        if (!File.Exists(finalPath))
            return new LocalThumbnailBatchItem(index, fullPath, false, false, false, "本地缩略图发布失败。", null);
        var publishedInfo = new FileInfo(finalPath);
        return new LocalThumbnailBatchItem(index, fullPath, true, false, false, null,
            new ParserCachedThumbnailInfo(fileName, finalPath, width, height, publishedInfo.Length));
    }

    private string? TryFindExistingFile(string keyHash)
    {
        if (!Directory.Exists(_cacheDirectory)) return null;
        foreach (string ext in AllowedImageExtensions)
        {
            string candidate = Path.Combine(_cacheDirectory, keyHash + ext);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private async Task<(byte[]? Bytes, string? ContentType)> FetchRemoteImageBytesAsync(
        Uri uri,
        string? originalLink,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        string? referer = ResolveReferer(uri, originalLink);
        if (!string.IsNullOrWhiteSpace(referer) && Uri.TryCreate(referer, UriKind.Absolute, out Uri? refUri))
            request.Headers.Referrer = refUri;

        using HttpResponseMessage response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return (null, null);

        string? mediaType = response.Content.Headers.ContentType?.MediaType;
        if (!string.IsNullOrWhiteSpace(mediaType)
            && !mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(mediaType, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
            return (null, null);

        if (response.Content.Headers.ContentLength is long knownLength && knownLength > MaxThumbnailBytes)
            return (null, null);

        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxThumbnailBytes) return (null, null);
            buffer.Write(chunk, 0, read);
        }
        return (buffer.ToArray(), mediaType);
    }

    private static string ResolveExtensionFromContentTypeOrUrl(string? contentType, Uri uri)
    {
        string normalized = (contentType ?? string.Empty).Trim().ToLowerInvariant();
        string fromMime = normalized switch
        {
            "image/jpeg" or "image/jpg" => ".jpg",
            "image/png" => ".png",
            "image/webp" => ".webp",
            "image/gif" => ".gif",
            "image/bmp" => ".bmp",
            _ => string.Empty
        };
        if (!string.IsNullOrEmpty(fromMime)) return fromMime;

        string fromPath = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
        return AllowedImageExtensions.Contains(fromPath, StringComparer.OrdinalIgnoreCase) ? fromPath : string.Empty;
    }

    private static string? ResolveReferer(Uri uri, string? originalLink)
    {
        string host = uri.Host.ToLowerInvariant();
        if (host.Contains("sinaimg", StringComparison.Ordinal) || host.Contains("weibo", StringComparison.Ordinal))
            return "https://weibo.com/";
        if (host.Contains("hdslb", StringComparison.Ordinal) || host.Contains("bilivideo", StringComparison.Ordinal) || host.Contains("bilibili", StringComparison.Ordinal))
            return "https://www.bilibili.com/";
        if (host.Contains("douyin", StringComparison.Ordinal) || host.Contains("douyinpic", StringComparison.Ordinal))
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

    private static string ComputeUrlHash(string url)
    {
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(url));
        return Convert.ToHexString(digest.AsSpan(0, 12)).ToLowerInvariant();
    }

    private static int ReadInt32BE(ReadOnlySpan<byte> data, int offset)
        => (data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3];

    private static int ReadInt32LE(ReadOnlySpan<byte> data, int offset)
        => data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24);

    public void Dispose()
    {
        if (_ownsHttpClient) _httpClient.Dispose();
        foreach (SemaphoreSlim gate in _fileLocks.Values)
            gate.Dispose();
        _fileLocks.Clear();
    }
}


public sealed record LocalThumbnailPixels(int Width, int Height, byte[] BgraPremultiplied);

public sealed record LocalVideoThumbnailResult(int Width, int Height, long Bytes, double SeekSeconds);
public sealed record LocalThumbnailBatchItem(
    int Index, string SourcePath, bool Ok, bool Cancelled, bool TimedOut, string? Error, ParserCachedThumbnailInfo? Thumbnail);

public sealed record LocalThumbnailBatchResult(
    int WorkerThreads, LocalThumbnailBatchItem[] Items, bool Cancelled, bool TimedOut, string? Error);


/// <summary>
/// 本地图像/视频缩略图 Rust 原生后端封装（thumbnail.image.batch / thumbnail.video.batch）。
/// 仅做请求组装与暂存文件交接；拒绝时按传输层异常或业务错误抛出，不做静默回退。
/// </summary>
public static class LocalThumbnailBackend
{
    private sealed record ImageData(int Width, int Height, int OrientedWidth, int OrientedHeight, long? Bytes);
    internal sealed record ProbeData(long? Width, long? Height, long Rotation, long? DisplayWidth, long? DisplayHeight,
        double DurationSeconds, string Container, string Source, bool Review, string? Error);
    private sealed record VideoThumbnailData(int Width, int Height, long Bytes, double SeekSeconds);
    internal sealed record FrameAttemptData(string Tail, int ExitCode, double ElapsedMs);
    internal sealed record KeyframeData(int Width, int Height, double TimestampSeconds, long Bytes, string Decoder);
    internal sealed record LocalImageBatchJob(string InputPath, string OutputPath, int Index);
    internal sealed record LocalImageBatchOutcomeItem(int Index, bool Ok, bool Cancelled, bool TimedOut, string? Error, int Width, int Height, long Bytes);
    internal sealed record LocalImageBatchOutcome(int WorkerThreads, LocalImageBatchOutcomeItem[] Items, bool Cancelled, bool TimedOut, string? Error);
    internal sealed record LocalVideoBatchJob(string InputPath, string OutputPath, int Index);
    internal sealed record LocalVideoBatchOutcomeItem(int Index, bool Ok, bool Cancelled, bool TimedOut, string? Error, int Width, int Height, long Bytes, double SeekSeconds);
    internal sealed record LocalVideoBatchOutcome(int WorkerThreads, LocalVideoBatchOutcomeItem[] Items, bool Cancelled, bool TimedOut, string? Error);

    public static string? ResolveFfmpegPath()
    {
        ToolStatus status = ToolLocator.LocateFfmpeg(new ToolOptions(), probeVersion: false);
        return status.Found ? status.Path : null;
    }

    public static string? ResolveFfprobePath()
    {
        ToolStatus status = ToolLocator.LocateFfprobe(new ToolOptions(), probeVersion: false);
        return status.Found ? status.Path : null;
    }

    public static string? ResolveIsolatedTool(string exeName)
    {
        foreach (string root in new[] { Path.Combine(AppPaths.TestRoot, "Tools"), AppPaths.ToolsFolder })
        {
            string candidate = Path.Combine(root, exeName);
            try
            {
                var info = new FileInfo(candidate);
                if (info.Exists && info.Length > 0) return candidate;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    private static NativeBatch<T> ExecuteBatch<T>(string operation, object payload, CancellationToken token, Func<bool>? cancelled = null) where T : class
    {
        if (token.IsCancellationRequested || cancelled?.Invoke() == true) throw new OperationCanceledException(token);
        NativeResponse<NativeBatch<T>> response = NativeBackendHost.Execute<object, NativeBatch<T>>(
            operation, payload, binaryData: null, getCancellationStatus: () => cancelled?.Invoke() == true || token.IsCancellationRequested ? 1 : 0);
        if (response.Cancelled) throw new OperationCanceledException(token);
        if (response.TimedOut) throw new TimeoutException(response.Error ?? "本地缩略图后端超时。");
        if (response.Payload is null || response.Payload.Items is null)
            throw new InvalidOperationException(response.Error ?? "本地缩略图后端未返回批次结果。");
        return response.Payload;
    }

    private static T RequireSingleItem<T>(NativeBatch<T> batch, int expectedIndex, CancellationToken token) where T : class
    {
        if (batch.Items.Length != 1)
            throw new InvalidOperationException($"本地缩略图后端返回项数异常：{batch.Items.Length}。");
        NativeItem<T> item = batch.Items[0];
        if (item.Index != expectedIndex)
            throw new InvalidOperationException($"本地缩略图后端返回序号异常：{item.Index}。");
        if (item.Cancelled) throw new OperationCanceledException(token);
        if (item.TimedOut) throw new TimeoutException(item.Error ?? "本地缩略图后端超时。");
        if (!item.Ok || item.Data is null)
            throw new InvalidDataException(item.Error ?? "本地缩略图处理失败。");
        return item.Data;
    }

    public static (int Width, int Height) ProbeImage(string path, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path)) throw new FileNotFoundException("找不到图片文件。", path);
        NativeBatch<ImageData> batch = ExecuteBatch<ImageData>("thumbnail.image.batch", new
        {
            items = new[] { new { index = 0, inputPath = path, mode = "probe" } }
        }, token);
        ImageData data = RequireSingleItem(batch, 0, token);
        return (data.OrientedWidth, data.OrientedHeight);
    }

    public static (int Width, int Height) ValidatePng(string path, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path)) throw new FileNotFoundException("找不到图片文件。", path);
        NativeBatch<ImageData> batch = ExecuteBatch<ImageData>("thumbnail.image.batch", new
        {
            items = new[] { new { index = 0, inputPath = path, mode = "validatePng" } }
        }, token);
        ImageData data = RequireSingleItem(batch, 0, token);
        return (data.OrientedWidth, data.OrientedHeight);
    }

    public static LocalThumbnailPixels ReadThumbnailBgra(string path, int maxEdge, CancellationToken token)
    {
        if (maxEdge <= 0) throw new ArgumentOutOfRangeException(nameof(maxEdge));
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path)) throw new FileNotFoundException("找不到图片文件。", path);
        string stageRoot = Path.Combine(AppPaths.AppFolder, "native-stage");
        string stageDir = Path.Combine(stageRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stageDir);
        try
        {
            string outputPath = Path.Combine(stageDir, "thumb.bgra");
            NativeBatch<ImageData> batch = ExecuteBatch<ImageData>("thumbnail.image.batch", new
            {
                maxEdge,
                items = new[] { new { index = 0, inputPath = path, mode = "thumbnailBgra", outputPath } }
            }, token);
            ImageData data = RequireSingleItem(batch, 0, token);
            byte[] bytes = File.ReadAllBytes(outputPath);
            long expected = (long)data.Width * data.Height * 4;
            if (bytes.Length != expected)
                throw new InvalidDataException($"本地缩略图像素长度异常：{bytes.Length}，期望 {expected}。");
            return new LocalThumbnailPixels(data.Width, data.Height, bytes);
        }
        finally
        {
            try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true); } catch { }
        }
    }

    public static (int Width, int Height) WriteImageThumbnailPng(string inputPath, string outputPngPath, int maxEdge, CancellationToken token)
    {
        if (maxEdge <= 0) throw new ArgumentOutOfRangeException(nameof(maxEdge));
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPngPath);
        string? directory = Path.GetDirectoryName(outputPngPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        NativeBatch<ImageData> batch = ExecuteBatch<ImageData>("thumbnail.image.batch", new
        {
            maxEdge,
            items = new[] { new { index = 0, inputPath, mode = "thumbnailPng", outputPath = outputPngPath } }
        }, token);
        ImageData data = RequireSingleItem(batch, 0, token);
        return (data.Width, data.Height);
    }

    public static LocalVideoThumbnailResult WriteVideoThumbnailPng(
        string inputPath, string ffmpegPath, string ffprobePath, string outputPngPath,
        int maxEdge, double seekFraction, CancellationToken token)
    {
        if (maxEdge <= 0) throw new ArgumentOutOfRangeException(nameof(maxEdge));
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(ffmpegPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPngPath);
        string? directory = Path.GetDirectoryName(outputPngPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        NativeBatch<VideoThumbnailData> batch = ExecuteBatch<VideoThumbnailData>("thumbnail.video.batch", new
        {
            ffmpegPath,
            ffprobePath = ffprobePath ?? string.Empty,
            items = new[] { new { index = 0, inputPath, outputPath = outputPngPath, maxEdge, seekFraction } }
        }, token);
        VideoThumbnailData data = RequireSingleItem(batch, 0, token);
        return new LocalVideoThumbnailResult(data.Width, data.Height, data.Bytes, data.SeekSeconds);
    }

    internal static NativeBatch<ProbeData> ProbeVideos(string ffprobePath, IReadOnlyList<(string Path, int Index)> items, CancellationToken token)
    {
        if (items.Count == 0) throw new ArgumentException("探测列表不能为空。", nameof(items));
        return ExecuteBatch<ProbeData>("media.probe.batch", new
        {
            ffprobePath = ffprobePath ?? string.Empty,
            items = items.Select(item => new { index = item.Index, path = item.Path }).ToArray()
        }, token);
    }

    internal static NativeBatch<KeyframeData> ExtractKeyframes(string ffmpegPath, string ffprobePath, IReadOnlyList<(string Path, double Fraction, string RgbPath, int Index)> items, int decoderThreads, Func<bool>? cancelled = null)
    {
        return ExecuteBatch<KeyframeData>("media.keyframe.batch", new
        {
            ffmpegPath,
            ffprobePath = ffprobePath ?? string.Empty,
            items = items.Select(item => new
            {
                index = item.Index,
                videoPath = item.Path,
                fraction = item.Fraction,
                rgbPath = item.RgbPath,
                decoderThreads
            }).ToArray()
        }, CancellationToken.None, cancelled);
    }

    internal static NativeBatch<FrameAttemptData> ExecuteFrameAttempt(
        string ffmpegPath, string videoPath, string outputPath, string mode, long seekMilliseconds,
        string filter, int timeoutMilliseconds, Func<bool>? cancelled = null)
    {
        return ExecuteBatch<FrameAttemptData>("media.frame.batch", new
        {
            ffmpegPath,
            items = new[]
            {
                new
                {
                    index = 0,
                    videoPath,
                    outputPath,
                    mode,
                    seekMilliseconds,
                    filter,
                    timeoutMs = timeoutMilliseconds
                }
            }
        }, CancellationToken.None, cancelled);
    }

    internal static LocalImageBatchOutcome WriteImageThumbnailsPngBatch(
        IReadOnlyList<LocalImageBatchJob> jobs, int maxEdge, CancellationToken token)
    {
        if (maxEdge <= 0) throw new ArgumentOutOfRangeException(nameof(maxEdge));
        var payloadItems = jobs.Select((job, position) => new
        {
            index = position,
            inputPath = job.InputPath,
            mode = "thumbnailPng",
            outputPath = job.OutputPath
        }).ToArray();
        NativeResponse<NativeBatch<ImageData>> response = NativeBackendHost.Execute<object, NativeBatch<ImageData>>(
            "thumbnail.image.batch",
            new { maxEdge, items = payloadItems },
            binaryData: null,
            getCancellationStatus: () => token.IsCancellationRequested ? 1 : 0);
        var outcomeItems = new List<LocalImageBatchOutcomeItem>();
        int workerThreads = response.Payload?.WorkerThreads ?? 0;
        if (response.Payload?.Items is not null)
        {
            foreach (NativeItem<ImageData> item in response.Payload.Items)
            {
                int originalIndex = item.Index >= 0 && item.Index < jobs.Count ? jobs[item.Index].Index : item.Index;
                bool ok = item.Ok && item.Data is not null;
                outcomeItems.Add(new LocalImageBatchOutcomeItem(
                    originalIndex, ok, item.Cancelled, item.TimedOut,
                    ok ? null : item.Error ?? response.Error ?? "本地图片缩略图失败。",
                    item.Data?.Width ?? 0, item.Data?.Height ?? 0, item.Data?.Bytes ?? 0));
            }
        }
        return new LocalImageBatchOutcome(workerThreads, outcomeItems.ToArray(),
            response.Cancelled, response.TimedOut, response.Error);
    }

    internal static LocalVideoBatchOutcome WriteVideoThumbnailsPngBatch(
        IReadOnlyList<LocalVideoBatchJob> jobs, string ffmpegPath, string ffprobePath, int maxEdge,
        double seekFraction, CancellationToken token)
    {
        if (maxEdge <= 0) throw new ArgumentOutOfRangeException(nameof(maxEdge));
        var payloadItems = jobs.Select((job, position) => new
        {
            index = position,
            inputPath = job.InputPath,
            outputPath = job.OutputPath,
            maxEdge,
            seekFraction
        }).ToArray();
        NativeResponse<NativeBatch<VideoThumbnailData>> response = NativeBackendHost.Execute<object, NativeBatch<VideoThumbnailData>>(
            "thumbnail.video.batch",
            new { ffmpegPath, ffprobePath = ffprobePath ?? string.Empty, items = payloadItems },
            binaryData: null,
            getCancellationStatus: () => token.IsCancellationRequested ? 1 : 0);
        var outcomeItems = new List<LocalVideoBatchOutcomeItem>();
        if (response.Payload?.Items is not null)
        {
            foreach (NativeItem<VideoThumbnailData> item in response.Payload.Items)
            {
                int originalIndex = item.Index >= 0 && item.Index < jobs.Count ? jobs[item.Index].Index : item.Index;
                bool ok = item.Ok && item.Data is not null;
                outcomeItems.Add(new LocalVideoBatchOutcomeItem(
                    originalIndex, ok, item.Cancelled, item.TimedOut,
                    ok ? null : item.Error ?? response.Error ?? "本地视频缩略图失败。",
                    item.Data?.Width ?? 0, item.Data?.Height ?? 0, item.Data?.Bytes ?? 0,
                    item.Data?.SeekSeconds ?? 0));
            }
        }
        return new LocalVideoBatchOutcome(response.Payload?.WorkerThreads ?? 0, outcomeItems.ToArray(),
            response.Cancelled, response.TimedOut, response.Error);
    }

    internal static T RequireSingle<T>(NativeBatch<T> batch, CancellationToken token) where T : class
        => RequireSingleItem(batch, 0, token);
}
