#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MediaTools.Modules.Resolve;
using MediaTools.Services.Native;
using MediaTools.Shared.Cache;

namespace MediaTools.Services.Resolve;

/// <summary>首页缩略条使用的轻量片段摘要。</summary>
public sealed record TimelineSegmentCacheEntry(int Row, long StartMicroseconds, long DurationMicroseconds);

/// <summary>草稿根或其子孙目录的修改时间；任一目录变化都会使首页缓存失效。</summary>
public sealed record TimelineDirectoryStamp(string Path, long LastWriteTimeUtcTicks);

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
    string? ThumbnailPath,
    bool ContentComplete = true,
    List<TimelineSegmentCacheEntry>? Segments = null);

/// <summary>某个草稿根目录下的时间线缓存快照。</summary>
public sealed record TimelineDraftCacheData(
    string RootPath,
    DateTimeOffset ScannedAt,
    List<TimelineDraftCacheEntry> Entries,
    List<TimelineDirectoryStamp>? DirectoryStamps = null);

/// <summary>
/// 时间线草稿列表的本地持久化缓存（复用 <see cref="LocalJsonCache{T}"/>）。
/// 归一化、失效戳采集、片段摘要与条目构建由原生后端完成，这里只保留本地存储与多根匹配界面。
/// </summary>
public sealed class TimelineDraftCache
{
    public const string FileName = "timeline-drafts-cache.json";
    public const int CurrentSchemaVersion = 2;

    private readonly LocalJsonCache<TimelineDraftCacheData> _store;

    public string CachePath => _store.CachePath;

    public TimelineDraftCache(string? explicitPath = null)
    {
        _store = new LocalJsonCache<TimelineDraftCacheData>(FileName, CurrentSchemaVersion, explicitPath);
    }

    public static string NormalizeRoot(string rootPath)
    {
        StringWire wire = ResolveNative.Execute<StringWire>("resolve.cache.normalizeroot", new { root = rootPath ?? string.Empty });
        return wire.Value ?? string.Empty;
    }

    public static string NormalizeRootsKey(IEnumerable<string> rootPaths)
    {
        StringListWire wire = ResolveNative.Execute<StringListWire>("resolve.cache.normalizekey",
            new { roots = (rootPaths ?? Array.Empty<string>()).ToArray() });
        return wire.Value ?? string.Empty;
    }

    public static bool TryStat(string jsonPath, out long fileLength, out long lastWriteTimeUtcTicks)
    {
        StatWire wire = ResolveNative.Execute<StatWire>("resolve.cache.trystat", new { path = jsonPath });
        fileLength = wire.Ok ? wire.FileLength : -1;
        lastWriteTimeUtcTicks = wire.Ok ? wire.LastWriteTimeUtcTicks : 0;
        return wire.Ok;
    }

    public static bool MatchesFile(TimelineDraftCacheEntry entry, long fileLength, long lastWriteTimeUtcTicks)
    {
        BoolWire wire = ResolveNative.Execute<BoolWire>("resolve.cache.matchesfile", new
        {
            entryFileLength = entry.FileLength,
            entryTicks = entry.LastWriteTimeUtcTicks,
            fileLength,
            ticks = lastWriteTimeUtcTicks
        });
        return wire.Result;
    }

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

    public IReadOnlyList<TimelineDraftCacheEntry> LoadMatchingEntries(
        IEnumerable<string> rootPaths,
        out DateTimeOffset? scannedAt,
        out bool coversAllRequestedRoots)
        => LoadMatchingEntries(rootPaths, out scannedAt, out coversAllRequestedRoots, out _);

    public IReadOnlyList<TimelineDraftCacheEntry> LoadMatchingEntries(
        IEnumerable<string> rootPaths,
        out DateTimeOffset? scannedAt,
        out bool coversAllRequestedRoots,
        out IReadOnlyList<TimelineDirectoryStamp>? directoryStamps)
    {
        scannedAt = null;
        coversAllRequestedRoots = false;
        directoryStamps = null;
        string requestedKey = NormalizeRootsKey(rootPaths);
        if (requestedKey.Length == 0) return Array.Empty<TimelineDraftCacheEntry>();

        LocalCacheEnvelope<TimelineDraftCacheData>? envelope = _store.Load();
        if (envelope?.Payload is null) return Array.Empty<TimelineDraftCacheEntry>();
        List<TimelineDraftCacheEntry> allEntries = envelope.Payload.Entries ?? new List<TimelineDraftCacheEntry>();

        string cachedKey = NormalizeRoot(envelope.Payload.RootPath);
        if (cachedKey.Length == 0) return Array.Empty<TimelineDraftCacheEntry>();

        string[] requestedParts = requestedKey.Split('|', StringSplitOptions.RemoveEmptyEntries);
        var cachedSet = new HashSet<string>(cachedKey.Split('|', StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);

        if (string.Equals(cachedKey, requestedKey, StringComparison.OrdinalIgnoreCase))
        {
            scannedAt = envelope.Payload.ScannedAt;
            coversAllRequestedRoots = true;
            directoryStamps = envelope.Payload.DirectoryStamps;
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
        directoryStamps = envelope.Payload.DirectoryStamps;
        return matched;
    }

    public bool SaveForRoot(string rootPath, IEnumerable<TimelineDraftCacheEntry> entries)
    {
        string normalized = NormalizeRoot(rootPath);
        if (normalized.Length == 0) return false;
        var list = entries is List<TimelineDraftCacheEntry> ready ? ready : new List<TimelineDraftCacheEntry>(entries);
        List<TimelineDirectoryStamp> stamps = CaptureDirectoryStamps(normalized.Split('|', StringSplitOptions.RemoveEmptyEntries));
        return _store.Save(new TimelineDraftCacheData(normalized, DateTimeOffset.Now, list, stamps));
    }

    public void Clear() => _store.Clear();

    public static List<TimelineDirectoryStamp> CaptureDirectoryStamps(IEnumerable<string> roots)
    {
        StampsWire wire = ResolveNative.Execute<StampsWire>("resolve.cache.capturestamps",
            new { roots = (roots ?? Array.Empty<string>()).ToArray() });
        return wire.Stamps ?? new List<TimelineDirectoryStamp>();
    }

    public static bool AreDirectoriesUnchanged(
        IEnumerable<string> roots,
        DateTimeOffset scannedAt,
        IReadOnlyList<TimelineDirectoryStamp>? cachedStamps)
    {
        BoolWire wire = ResolveNative.Execute<BoolWire>("resolve.cache.dirsunchanged", new
        {
            roots = (roots ?? Array.Empty<string>()).ToArray(),
            scannedAtTicks = scannedAt.UtcDateTime.Ticks,
            stamps = cachedStamps
        });
        return wire.Result;
    }

    public static List<TimelineSegmentCacheEntry> BuildSegments(Stage4Timeline timeline)
    {
        SegmentsWire wire = ResolveNative.Execute<SegmentsWire>("resolve.cache.buildsegments",
            new { timeline = TimelinePayload(timeline) });
        return wire.Segments ?? new List<TimelineSegmentCacheEntry>();
    }

    public static TimelineDraftCacheEntry BuildPlaceholder(
        DraftEntry draft,
        long fileLength,
        long lastWriteTimeUtcTicks,
        string? thumbnailPath,
        string errorMessage = "")
        => BuildEntry(draft, new Stage4Timeline(), fileLength, lastWriteTimeUtcTicks, thumbnailPath, errorMessage)
            with { ContentComplete = false, Segments = null };

    public static TimelineDraftCacheEntry BuildEntry(
        DraftEntry draft,
        Stage4Timeline timeline,
        long fileLength,
        long lastWriteTimeUtcTicks,
        string? thumbnailPath,
        string errorMessage = "",
        bool contentComplete = true,
        IEnumerable<TimelineSegmentCacheEntry>? segments = null)
    {
        EntryWire wire = ResolveNative.Execute<EntryWire>("resolve.cache.buildentry", new
        {
            timeline = TimelinePayload(timeline),
            errorMessage = errorMessage ?? string.Empty,
            contentComplete,
            segments
        });
        EntryData data = wire.Entry ?? new EntryData();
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
            HasError: data.HasError,
            ErrorMessage: data.Error ?? string.Empty,
            Decrypted: data.Decrypted,
            DecryptComponent: data.DecryptComponent ?? string.Empty,
            Note: data.Note ?? string.Empty,
            DurationMicroseconds: data.DurationMicroseconds,
            Fps: data.Fps,
            Resolution: data.Resolution ?? "未知",
            ClipCount: data.ClipCount,
            FlagCount: data.FlagCount,
            SpeedCount: data.SpeedCount,
            TransitionCount: data.TransitionCount,
            EffectCount: data.EffectCount,
            KeyframeCount: data.KeyframeCount,
            HasExportableSegment: data.HasExportableSegment,
            ThumbnailPath: thumbnailPath,
            ContentComplete: data.ContentComplete,
            Segments: data.Segments);
    }

    private static object TimelinePayload(Stage4Timeline timeline) => new
    {
        durationMicroseconds = timeline.DurationMicroseconds,
        fps = timeline.Fps,
        resolution = timeline.Resolution,
        error = timeline.Error,
        note = timeline.Note,
        decryptComponent = timeline.DecryptComponent,
        isSummaryOnly = timeline.IsSummaryOnly,
        cachedClipCount = timeline.CachedClipCount,
        cachedFlagCount = timeline.CachedFlagCount,
        cachedSpeedCount = timeline.CachedSpeedCount,
        cachedTransitionCount = timeline.CachedTransitionCount,
        cachedEffectCount = timeline.CachedEffectCount,
        cachedKeyframeCount = timeline.CachedKeyframeCount,
        displayClipCount = timeline.DisplayClipCount,
        displayFlagCount = timeline.DisplayFlagCount,
        hasExportableSegment = timeline.HasExportableSegment,
        clips = timeline.Clips.Select(clip => new { lane = clip.Lane, start = clip.Start, duration = clip.Duration }).ToArray(),
        speeds = new object[timeline.IsSummaryOnly ? 0 : timeline.Speeds.Count],
        transitions = new object[timeline.IsSummaryOnly ? 0 : timeline.Transitions.Count],
        effects = new object[timeline.IsSummaryOnly ? 0 : timeline.Effects.Count],
        keyframes = new object[timeline.IsSummaryOnly ? 0 : timeline.Keyframes.Count]
    };
}

internal sealed class StringWire { public string? Value { get; set; } }
internal sealed class StringListWire { public string? Value { get; set; } }
internal sealed class StatWire { public bool Ok { get; set; } public long FileLength { get; set; } public long LastWriteTimeUtcTicks { get; set; } }
internal sealed class StampsWire { public List<TimelineDirectoryStamp>? Stamps { get; set; } }
internal sealed class SegmentsWire { public List<TimelineSegmentCacheEntry>? Segments { get; set; } }
internal sealed class EntryWire { public EntryData? Entry { get; set; } }
internal sealed class EntryData
{
    public string? Error { get; set; }
    public bool HasError { get; set; }
    public bool Decrypted { get; set; }
    public string? DecryptComponent { get; set; }
    public string? Note { get; set; }
    public long DurationMicroseconds { get; set; }
    public double Fps { get; set; }
    public string? Resolution { get; set; }
    public int ClipCount { get; set; }
    public int FlagCount { get; set; }
    public int SpeedCount { get; set; }
    public int TransitionCount { get; set; }
    public int EffectCount { get; set; }
    public int KeyframeCount { get; set; }
    public bool HasExportableSegment { get; set; }
    public bool ContentComplete { get; set; }
    public List<TimelineSegmentCacheEntry>? Segments { get; set; }
}
