#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using MediaTools.Modules.Resolve;
using MediaTools.Shared.Cache;

namespace MediaTools.Services.Resolve;

/// <summary>单条时间线草稿的本地持久化缓存摘要（含 mtime+size 失效键与解密解析结果摘要）。</summary>
public sealed record TimelineDraftCacheEntry(
    string Title,
    string JsonPath,
    string ProjectPath,
    string ParentTimelinePath,
    string OutputDirectory,
    string Subtitle,
    bool IsSubTimeline,
    DateTime Modified,
    long FileLength,
    long LastWriteTimeUtcTicks,
    bool HasError,
    string ErrorMessage,
    bool Decrypted,
    string DecryptComponent,
    string Note,
    long DurationMicroseconds,
    double Fps,
    string Resolution,
    int ClipCount,
    int FlagCount,
    int SpeedCount,
    int TransitionCount,
    int EffectCount,
    int KeyframeCount,
    bool HasExportableSegment,
    string? ThumbnailPath);

/// <summary>某个草稿根目录下的时间线缓存快照。</summary>
public sealed record TimelineDraftCacheData(
    string RootPath,
    DateTimeOffset ScannedAt,
    List<TimelineDraftCacheEntry> Entries);

/// <summary>
/// 时间线草稿列表的本地持久化缓存（复用 <see cref="LocalJsonCache{T}"/>）。
/// 放在配置家 <c>Roaming\MediaTools\cache\timeline-drafts-cache.json</c>，不进配置导出包。
/// 失效判定只比较草稿文件修改时间（UTC ticks）+ 字节数，不做全量哈希。
/// </summary>
public sealed class TimelineDraftCache
{
    public const string FileName = "timeline-drafts-cache.json";
    public const int CurrentSchemaVersion = 1;

    private readonly LocalJsonCache<TimelineDraftCacheData> _store;

    public string CachePath => _store.CachePath;

    public TimelineDraftCache(string? explicitPath = null)
    {
        _store = new LocalJsonCache<TimelineDraftCacheData>(FileName, CurrentSchemaVersion, explicitPath);
    }

    public static string NormalizeRoot(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath)) return string.Empty;
        string trimmed = rootPath.Trim();
        // 复合多根键（以 '|' 分隔）逐段归一化并去重，不直接交给 Path.GetFullPath。
        if (trimmed.Contains('|'))
            return NormalizeRootsKey(trimmed.Split('|', StringSplitOptions.RemoveEmptyEntries));
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed)); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        { return trimmed; }
    }

    /// <summary>多根目录组合时的统一缓存键（归一化后去重拼接，顺序保留优先级）。</summary>
    public static string NormalizeRootsKey(IEnumerable<string> rootPaths)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parts = new List<string>();
        foreach (string raw in rootPaths)
        {
            string normalized = NormalizeRoot(raw);
            if (normalized.Length > 0 && seen.Add(normalized))
                parts.Add(normalized);
        }
        return string.Join("|", parts);
    }

    public static bool TryStat(string jsonPath, out long fileLength, out long lastWriteTimeUtcTicks)
    {
        fileLength = -1;
        lastWriteTimeUtcTicks = 0;
        try
        {
            var info = new FileInfo(jsonPath);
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

    /// <summary>仅以文件大小 + 修改时间判断是否仍有效，不做全量哈希。</summary>
    public static bool MatchesFile(TimelineDraftCacheEntry entry, long fileLength, long lastWriteTimeUtcTicks)
        => entry.FileLength >= 0
            && entry.FileLength == fileLength
            && entry.LastWriteTimeUtcTicks == lastWriteTimeUtcTicks;

    public IReadOnlyList<TimelineDraftCacheEntry> LoadForRoot(string rootPath)
    {
        string normalized = NormalizeRoot(rootPath);
        if (normalized.Length == 0) return Array.Empty<TimelineDraftCacheEntry>();
        LocalCacheEnvelope<TimelineDraftCacheData>? envelope = _store.Load();
        if (envelope?.Payload is null) return Array.Empty<TimelineDraftCacheEntry>();
        if (!string.Equals(NormalizeRoot(envelope.Payload.RootPath), normalized, StringComparison.OrdinalIgnoreCase))
            return Array.Empty<TimelineDraftCacheEntry>();
        return envelope.Payload.Entries ?? (IReadOnlyList<TimelineDraftCacheEntry>)Array.Empty<TimelineDraftCacheEntry>();
    }

    /// <summary>
    /// 供首页等轻量入口复用时间线缓存：支持命中单根或包含该根的多根组合缓存（如 A|B），
    /// 并返回缓存扫描时间与位于目标根目录下的条目子集，避免首页打开时绕过缓存重复扫描与解密。
    /// </summary>
    public IReadOnlyList<TimelineDraftCacheEntry> LoadMatchingEntries(
        IEnumerable<string> rootPaths,
        out DateTimeOffset? scannedAt,
        out bool coversAllRequestedRoots)
    {
        scannedAt = null;
        coversAllRequestedRoots = false;
        string requestedKey = NormalizeRootsKey(rootPaths);
        if (requestedKey.Length == 0) return Array.Empty<TimelineDraftCacheEntry>();

        LocalCacheEnvelope<TimelineDraftCacheData>? envelope = _store.Load();
        if (envelope?.Payload is null) return Array.Empty<TimelineDraftCacheEntry>();
        List<TimelineDraftCacheEntry>? allEntries = envelope.Payload.Entries;
        if (allEntries is null || allEntries.Count == 0) return Array.Empty<TimelineDraftCacheEntry>();

        string cachedKey = NormalizeRoot(envelope.Payload.RootPath);
        if (cachedKey.Length == 0) return Array.Empty<TimelineDraftCacheEntry>();

        string[] requestedParts = requestedKey.Split('|', StringSplitOptions.RemoveEmptyEntries);
        var cachedSet = new HashSet<string>(cachedKey.Split('|', StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);

        if (string.Equals(cachedKey, requestedKey, StringComparison.OrdinalIgnoreCase))
        {
            scannedAt = envelope.Payload.ScannedAt;
            coversAllRequestedRoots = true;
            return allEntries;
        }

        bool allCovered = true;
        bool anyCovered = false;
        foreach (string part in requestedParts)
        {
            if (cachedSet.Contains(part)) anyCovered = true;
            else allCovered = false;
        }
        if (!anyCovered) return Array.Empty<TimelineDraftCacheEntry>();

        var prefixes = new string[requestedParts.Length];
        for (int i = 0; i < requestedParts.Length; i++)
            prefixes[i] = requestedParts[i] + Path.DirectorySeparatorChar;

        var matched = new List<TimelineDraftCacheEntry>();
        foreach (TimelineDraftCacheEntry entry in allEntries)
        {
            if (string.IsNullOrWhiteSpace(entry.JsonPath)) continue;
            string fullJson = NormalizeRoot(entry.JsonPath);
            for (int i = 0; i < requestedParts.Length; i++)
            {
                if (fullJson.Equals(requestedParts[i], StringComparison.OrdinalIgnoreCase)
                    || fullJson.StartsWith(prefixes[i], StringComparison.OrdinalIgnoreCase))
                {
                    matched.Add(entry);
                    break;
                }
            }
        }
        scannedAt = envelope.Payload.ScannedAt;
        coversAllRequestedRoots = allCovered;
        return matched;
    }

    public bool SaveForRoot(string rootPath, IEnumerable<TimelineDraftCacheEntry> entries)
    {
        string normalized = NormalizeRoot(rootPath);
        if (normalized.Length == 0) return false;
        var list = entries is List<TimelineDraftCacheEntry> ready ? ready : new List<TimelineDraftCacheEntry>(entries);
        return _store.Save(new TimelineDraftCacheData(normalized, DateTimeOffset.Now, list));
    }

    public void Clear() => _store.Clear();

    public static TimelineDraftCacheEntry BuildEntry(
        DraftEntry draft,
        Stage4Timeline timeline,
        long fileLength,
        long lastWriteTimeUtcTicks,
        string? thumbnailPath,
        string errorMessage = "")
    {
        string error = errorMessage.Length > 0 ? errorMessage : timeline.Error;
        return new TimelineDraftCacheEntry(
            Title: draft.Title,
            JsonPath: draft.JsonPath,
            ProjectPath: draft.ProjectPath,
            ParentTimelinePath: draft.ParentTimelinePath,
            OutputDirectory: draft.OutputDirectory,
            Subtitle: draft.Subtitle,
            IsSubTimeline: draft.IsSubTimeline,
            Modified: draft.Modified,
            FileLength: fileLength,
            LastWriteTimeUtcTicks: lastWriteTimeUtcTicks,
            HasError: error.Length > 0,
            ErrorMessage: error,
            Decrypted: timeline.Note.Length > 0,
            DecryptComponent: timeline.DecryptComponent,
            Note: timeline.Note,
            DurationMicroseconds: timeline.DurationMicroseconds,
            Fps: timeline.Fps,
            Resolution: timeline.Resolution,
            ClipCount: timeline.DisplayClipCount,
            FlagCount: timeline.DisplayFlagCount,
            SpeedCount: timeline.IsSummaryOnly ? timeline.CachedSpeedCount : timeline.Speeds.Count,
            TransitionCount: timeline.IsSummaryOnly ? timeline.CachedTransitionCount : timeline.Transitions.Count,
            EffectCount: timeline.IsSummaryOnly ? timeline.CachedEffectCount : timeline.Effects.Count,
            KeyframeCount: timeline.IsSummaryOnly ? timeline.CachedKeyframeCount : timeline.Keyframes.Count,
            HasExportableSegment: timeline.HasExportableSegment,
            ThumbnailPath: thumbnailPath);
    }
}
