#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using MediaTools.Modules.Resolve;
using MediaTools.Services.Resolve;

namespace MediaTools.WinUI.Pages;

internal sealed record HomeSegment(int Row, double Start, double Duration);
internal sealed record HomeDraft(DraftEntry Entry, string Detail, double Duration, HomeSegment[] Segments, string? CachedCoverPath = null)
{
    internal string? CoverPath => !string.IsNullOrEmpty(CachedCoverPath) && File.Exists(CachedCoverPath)
        ? CachedCoverPath
        : Stage4DraftDisplay.FindCover(Entry);
}

/// <summary>从既有发现服务与时间线缓存读取摘要；优先复用本地缓存，首页打开不拉起剪映原生解密组件。</summary>
internal static class HomePageSupport
{
    private static string? _activeDraftRoot;
    internal static void SetActiveDraftRoot(string root)
    {
        _activeDraftRoot = string.IsNullOrWhiteSpace(root) ? null : Path.GetFullPath(root.Trim());
    }

    internal static string DefaultDraftRoot => global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
        ? Path.Combine(global::MediaTools.Core.AppPaths.TestRoot, "Drafts")
        : DraftDiscoveryService.DefaultJianyingDraftRoot();

    internal static HomeDraft[] ReadDrafts(string root, TimelineDraftCache? cacheOverride = null)
    {
        IReadOnlyList<string> roots = ResolveEffectiveRoots(root);
        if (roots.Count == 0) return Array.Empty<HomeDraft>();

        TimelineDraftCache cache = cacheOverride ?? new TimelineDraftCache();
        IReadOnlyList<TimelineDraftCacheEntry> cachedEntries = cache.LoadMatchingEntries(
            roots, out DateTimeOffset? scannedAt, out bool coversAllRequestedRoots);

        if (cachedEntries.Count > 0 && coversAllRequestedRoots && scannedAt.HasValue
            && AreRootDirectoriesUnchanged(roots, scannedAt.Value))
        {
            List<TimelineDraftCacheEntry> topCached = cachedEntries
                .OrderByDescending(e => e.Modified)
                .Take(12)
                .ToList();
            if (AreCachedEntriesStillCurrent(topCached))
                return topCached.Select(CreateFromCacheEntry).ToArray();
        }

        var cacheByPath = new Dictionary<string, TimelineDraftCacheEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (TimelineDraftCacheEntry entry in cachedEntries)
            if (!string.IsNullOrWhiteSpace(entry.JsonPath))
                cacheByPath[entry.JsonPath] = entry;

        var discovery = new DraftDiscoveryService();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var discovered = new List<DraftEntry>();
        foreach (string candidateRoot in roots)
        {
            foreach (DraftEntry item in TimelinePageSupport.Flatten(discovery.Scan(candidateRoot)))
                if (seen.Add(item.JsonPath))
                    discovered.Add(item);
        }

        List<DraftEntry> top = discovered.OrderByDescending(d => d.Modified).Take(12).ToList();
        if (top.Count == 0) return Array.Empty<HomeDraft>();

        var result = new List<HomeDraft>(top.Count);
        using (Stage4DraftReader.BeginDecryptBatch())
        {
            for (int index = 0; index < top.Count; index++)
            {
                DraftEntry draft = top[index];
                if (TimelineDraftCache.TryStat(draft.JsonPath, out long len, out long ticks)
                    && cacheByPath.TryGetValue(draft.JsonPath, out TimelineDraftCacheEntry? cached)
                    && TimelineDraftCache.MatchesFile(cached, len, ticks))
                {
                    result.Add(CreateFromCacheEntry(cached with
                    {
                        Title = draft.Title,
                        ProjectPath = draft.ProjectPath,
                        ParentTimelinePath = draft.ParentTimelinePath,
                        OutputDirectory = draft.OutputDirectory,
                        Subtitle = draft.Subtitle,
                        IsSubTimeline = draft.IsSubTimeline,
                        Modified = draft.Modified
                    }));
                    continue;
                }

                // 首页卡片只展示第 1 条草稿的时长/帧率/轨道摘要；其余 11 条仅用于命令面板快速跳转，
                // 缓存未命中时不再对未展示条目触发解密，避免首页拉起不必要的工作负载。
                if (index == 0) result.Add(ReadDraft(draft));
                else result.Add(new HomeDraft(draft, "剪映草稿转达芬奇 XML", 0, []));
            }
        }
        return result.ToArray();
    }

    private static IReadOnlyList<string> ResolveEffectiveRoots(string root)
    {
        if (!string.IsNullOrWhiteSpace(_activeDraftRoot)) return new[] { _activeDraftRoot };
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
        {
            string isolated = string.IsNullOrWhiteSpace(root) ? DefaultDraftRoot : root.Trim();
            return string.IsNullOrWhiteSpace(isolated) ? Array.Empty<string>() : new[] { isolated };
        }
        string trimmed = (root ?? string.Empty).Trim();
        if (trimmed.Length > 0 && (Directory.Exists(trimmed) || File.Exists(trimmed)))
            return new[] { trimmed };
        IReadOnlyList<string> resolved = TimelinePageSupport.ResolveInitialDraftRoots(trimmed, DefaultDraftRoot);
        if (resolved.Count > 0) return resolved;
        string fallback = trimmed.Length > 0 ? trimmed : DefaultDraftRoot;
        return string.IsNullOrWhiteSpace(fallback) ? Array.Empty<string>() : new[] { fallback };
    }

    private static bool AreRootDirectoriesUnchanged(IReadOnlyList<string> roots, DateTimeOffset scannedAt)
    {
        DateTime thresholdUtc = scannedAt.UtcDateTime;
        foreach (string root in roots)
        {
            try
            {
                if (!Directory.Exists(root)) return false;
                if (Directory.GetLastWriteTimeUtc(root) > thresholdUtc) return false;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return false;
            }
        }
        return true;
    }

    private static bool AreCachedEntriesStillCurrent(IReadOnlyList<TimelineDraftCacheEntry> entries)
    {
        if (entries.Count == 0) return false;
        foreach (TimelineDraftCacheEntry entry in entries)
        {
            if (!TimelineDraftCache.TryStat(entry.JsonPath, out long len, out long ticks)) return false;
            if (!TimelineDraftCache.MatchesFile(entry, len, ticks)) return false;
        }
        return true;
    }

    private static HomeDraft CreateFromCacheEntry(TimelineDraftCacheEntry entry)
    {
        var draft = new DraftEntry
        {
            Title = entry.Title,
            JsonPath = entry.JsonPath,
            ProjectPath = entry.ProjectPath,
            ParentTimelinePath = entry.ParentTimelinePath,
            OutputDirectory = entry.OutputDirectory,
            Subtitle = entry.Subtitle,
            IsSubTimeline = entry.IsSubTimeline,
            Modified = entry.Modified
        };
        if (entry.HasError)
        {
            string summary = entry.ErrorMessage.Contains("拒绝", StringComparison.Ordinal)
                ? "加密草稿 · 剪映拒绝外部解密 · 点击打开"
                : entry.ErrorMessage.Contains("缺", StringComparison.Ordinal)
                    ? "加密草稿 · 本机缺剪映解密组件 · 点击打开"
                    : "草稿预览暂不可读 · 点击打开";
            return new HomeDraft(draft, summary, 0, [], entry.ThumbnailPath);
        }
        double duration = entry.DurationMicroseconds > 0 ? entry.DurationMicroseconds / 1_000_000.0 : 0;
        string detail = duration > 0 ? TimeSpan.FromSeconds(duration).ToString(@"hh\:mm\:ss") : "时长未知";
        detail += entry.Fps > 0 ? $" · {entry.Fps:0.##} FPS" : " · 帧率未知";
        if (entry.Decrypted) detail += " · 已解密";
        return new HomeDraft(draft, detail, duration, [], entry.ThumbnailPath);
    }
    /// <summary>首页卡片读取单条草稿。internal 是为了让自测工程能对它做真实运行时验证。</summary>
    internal static HomeDraft ReadDraft(DraftEntry draft)
    {
        try
        {
            // 不存在／空／超过读取上限的唯一判定在 Stage4DraftReader.Read 里（全应用一个上限常量），
            // 这里不再自带 32MB 门槛——否则同一份草稿在首页与时间线页会得到两个结论。
            // 首页 03 时间线卡片必须走时间线页同一套解密读取入口。
            // 过去这里直接 File.ReadAllText + JsonDocument.Parse，加密草稿首字节是
            // base64 字符（'g' …），必然抛 JsonException，卡片就永远停在
            // 「草稿预览暂不可读 · 点击打开」——同一个草稿在首页看不到、进转换页才有。
            Stage4DraftText content = Stage4DraftReader.Read(draft.JsonPath);
            using var json = JsonDocument.Parse(content.Text, new JsonDocumentOptions { MaxDepth = 1024 });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("tracks", out var tracks) || tracks.ValueKind != JsonValueKind.Array)
                return new(draft, "缺少轨道列表 · 点击打开", 0, []);
            double duration = Number(root, "duration") / 1_000_000;
            double fps = Stage4Timeline.ProjectFps(root);
            var segments = new List<HomeSegment>();
            int row = 0;
            foreach (var track in tracks.EnumerateArray())
            {
                if (row == 3) break;
                if (track.ValueKind != JsonValueKind.Object || !track.TryGetProperty("segments", out var items) || items.ValueKind != JsonValueKind.Array)
                {
                    if (Stage4Timeline.IsEmptyTrack(track)) continue;
                    return new(draft, "无效轨道 · 点击打开", 0, []);
                }
                if (items.GetArrayLength() == 0) continue;
                foreach (var segment in items.EnumerateArray().Take(64))
                {
                    if (segment.ValueKind != JsonValueKind.Object || !segment.TryGetProperty("target_timerange", out var range) || range.ValueKind != JsonValueKind.Object)
                        return new(draft, "无效片段 · 点击打开", 0, []);
                    double start = Number(range, "start") / 1_000_000, length = Number(range, "duration") / 1_000_000;
                    if (start >= 0 && length > 0) { segments.Add(new(row, start, length)); duration = Math.Max(duration, start + length); }
                }
                row++;
            }
            string detail = duration > 0 ? TimeSpan.FromSeconds(duration).ToString(@"hh\:mm\:ss") : "时长未知";
            detail += fps > 0 ? $" · {fps:0.##} FPS" : " · 帧率未知";
            if (content.Decrypted) detail += " · 已解密";
            return new(draft, detail, duration, segments.ToArray());
        }
        catch (Stage4DraftReadException error)
        {
            // 加密但解不开：要说清是缺组件还是被剪映拒绝，别让用户以为草稿坏了。
            return new(draft, error.Summary + " · 点击打开", 0, []);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or OverflowException or InvalidOperationException or FormatException)
        { return new(draft, "草稿预览暂不可读 · 点击打开", 0, []); }
    }
    private static double Number(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return 0;
        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetDouble(out double number) && double.IsFinite(number) => number,
            JsonValueKind.String when double.TryParse(value.GetString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double parsed) && double.IsFinite(parsed) => parsed,
            _ => 0
        };
    }
}
