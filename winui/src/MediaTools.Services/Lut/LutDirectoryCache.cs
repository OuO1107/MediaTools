#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using MediaTools.Shared.Cache;

namespace MediaTools.Services.Lut;

/// <summary>单条 .cube 目录缓存项（mtime + size 失效键与已解析网格尺寸）。</summary>
public sealed record LutDirectoryCacheEntry(
    string Path,
    long FileLength,
    long LastWriteTimeUtcTicks,
    int GridSize);

/// <summary>某个 LUT 文件夹库的持久化缓存快照。</summary>
public sealed record LutDirectoryCacheData(
    string RootPath,
    DateTimeOffset ScannedAt,
    List<LutDirectoryCacheEntry> Entries);

/// <summary>
/// 分离 LUT 文件夹库的本地持久化缓存（复用 <see cref="LocalJsonCache{T}"/>）。
/// 落在 <c>Roaming\MediaTools\cache\lut-directory-cache.json</c>，自动排除在配置导出包之外。
/// </summary>
public sealed class LutDirectoryCache
{
    public const string FileName = "lut-directory-cache.json";
    public const int CurrentSchemaVersion = 1;

    private readonly LocalJsonCache<LutDirectoryCacheData> _store;

    public string CachePath => _store.CachePath;

    public LutDirectoryCache(string? explicitPath = null)
    {
        _store = new LocalJsonCache<LutDirectoryCacheData>(FileName, CurrentSchemaVersion, explicitPath);
    }

    public static string NormalizeRoot(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath)) return string.Empty;
        string trimmed = rootPath.Trim();
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed)); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        { return trimmed; }
    }

    public static bool TryStat(string filePath, out long fileLength, out long lastWriteTimeUtcTicks)
    {
        fileLength = -1;
        lastWriteTimeUtcTicks = 0;
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists) return false;
            fileLength = info.Length;
            lastWriteTimeUtcTicks = info.LastWriteTimeUtc.Ticks;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    public static bool MatchesFile(LutDirectoryCacheEntry entry, long fileLength, long lastWriteTimeUtcTicks)
        => entry.FileLength >= 0
            && entry.FileLength == fileLength
            && entry.LastWriteTimeUtcTicks == lastWriteTimeUtcTicks;

    public IReadOnlyList<LutDirectoryCacheEntry> LoadForRoot(string rootPath)
    {
        string normalized = NormalizeRoot(rootPath);
        if (normalized.Length == 0) return Array.Empty<LutDirectoryCacheEntry>();
        LocalCacheEnvelope<LutDirectoryCacheData>? envelope = _store.Load();
        if (envelope?.Payload is null) return Array.Empty<LutDirectoryCacheEntry>();
        if (!string.Equals(NormalizeRoot(envelope.Payload.RootPath), normalized, StringComparison.OrdinalIgnoreCase))
            return Array.Empty<LutDirectoryCacheEntry>();
        return envelope.Payload.Entries ?? (IReadOnlyList<LutDirectoryCacheEntry>)Array.Empty<LutDirectoryCacheEntry>();
    }

    public bool SaveForRoot(string rootPath, IEnumerable<LutDirectoryCacheEntry> entries)
    {
        string normalized = NormalizeRoot(rootPath);
        if (normalized.Length == 0) return false;
        var list = entries is List<LutDirectoryCacheEntry> ready ? ready : new List<LutDirectoryCacheEntry>(entries);
        return _store.Save(new LutDirectoryCacheData(normalized, DateTimeOffset.Now, list));
    }

    public void Clear() => _store.Clear();
}
