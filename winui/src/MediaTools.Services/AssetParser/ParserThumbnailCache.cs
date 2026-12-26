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
