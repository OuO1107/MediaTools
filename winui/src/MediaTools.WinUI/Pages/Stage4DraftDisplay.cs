#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.ComponentModel;
using MediaTools.Modules.Resolve;
using MediaTools.Services.Resolve;

namespace MediaTools.WinUI.Pages;

internal sealed partial class Stage4DraftDisplay : DraftEntry, INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    private bool _selected;
    public double SelectionOpacity => _selected ? 1 : 0;
    internal void Select(bool selected) { _selected = selected; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectionOpacity))); }
    internal Stage4Timeline Timeline { get; private set; } = new();
    private string _fallbackError = "";
    private bool _contentComplete = true;
    private List<TimelineSegmentCacheEntry>? _cachedSegments;
    public long FileLength { get; private set; } = -1;
    public long LastWriteTimeUtcTicks { get; private set; }
    public bool IsFromCache => Timeline.IsSummaryOnly;
    public string Metadata { get; private set; } = "";
    public string? Thumbnail { get; private set; }
    public string CleanTitle => Title;
    public string ParentName { get; private set; } = "";
    public string HierarchyBadge => IsSubTimeline ? "子" : "主";
    public string ParentSubtitle => ParentName.Length > 0 ? "所属：" + ParentName : "";
    public bool HasError => Timeline.Error.Length > 0 || _fallbackError.Length > 0;
    internal string ErrorMessage => Timeline.Error.Length > 0 ? Timeline.Error : _fallbackError;
    public bool HasFlags => Timeline.DisplayFlagCount > 0;
    public bool IsConvertible => !HasError && Timeline.HasExportableSegment;
    public double DurationSeconds => Timeline.Duration;
    public int ClipCount => Timeline.DisplayClipCount;
    public string StatusBadgeText => HasError ? "异常" : ClipCount > 0 && !IsConvertible ? "缺素材" : Timeline.DisplayFlagCount > 0 ? $"{Timeline.DisplayFlagCount} 标" : "";

    /// <summary>原地更新条目内容并通知列表刷新，不重建 ListView 行、不丢选中与滚动位置。</summary>
    internal void ApplyFresh(Stage4DraftDisplay fresh)
    {
        Title = fresh.Title;
        ProjectPath = fresh.ProjectPath;
        ParentTimelinePath = fresh.ParentTimelinePath;
        OutputDirectory = fresh.OutputDirectory;
        Subtitle = fresh.Subtitle;
        IsSubTimeline = fresh.IsSubTimeline;
        Modified = fresh.Modified;
        ParentName = fresh.ParentName;
        Timeline = fresh.Timeline;
        _fallbackError = fresh._fallbackError;
        FileLength = fresh.FileLength;
        LastWriteTimeUtcTicks = fresh.LastWriteTimeUtcTicks;
        Metadata = fresh.Metadata;
        Thumbnail = fresh.Thumbnail;
        _contentComplete = true;
        _cachedSegments = null;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    internal TimelineDraftCacheEntry ToCacheEntry() =>
        TimelineDraftCache.BuildEntry(this, Timeline, FileLength, LastWriteTimeUtcTicks, Thumbnail, _fallbackError,
            _contentComplete, _cachedSegments);

    /// <summary>判断缓存条目与磁盘文件元数据是否一致（仅 size + mtime，不做哈希）。</summary>
    internal bool MatchesDisk(long fileLength, long lastWriteTimeUtcTicks) =>
        FileLength >= 0 && FileLength == fileLength && LastWriteTimeUtcTicks == lastWriteTimeUtcTicks;

    internal static Stage4DraftDisplay CreateFromCache(TimelineDraftCacheEntry entry)
    {
        var timeline = Stage4Timeline.FromSummary(entry);
        var display = new Stage4DraftDisplay
        {
            Title = entry.Title,
            JsonPath = entry.JsonPath,
            ProjectPath = entry.ProjectPath,
            OutputDirectory = entry.OutputDirectory,
            Subtitle = entry.Subtitle,
            IsSubTimeline = entry.IsSubTimeline,
            Modified = entry.Modified,
            ParentTimelinePath = entry.ParentTimelinePath,
            ParentName = ExtractProjectName(entry.IsSubTimeline ? entry.ParentTimelinePath : entry.ProjectPath),
            FileLength = entry.FileLength,
            LastWriteTimeUtcTicks = entry.LastWriteTimeUtcTicks,
            Timeline = timeline,
            _fallbackError = entry.HasError && timeline.Error.Length == 0 ? entry.ErrorMessage : "",
            Thumbnail = global::MediaTools.Core.AppPaths.IsTestIsolationEnabled ? null : entry.ThumbnailPath,
            _contentComplete = entry.ContentComplete,
            _cachedSegments = entry.Segments is null ? null : new List<TimelineSegmentCacheEntry>(entry.Segments)
        };
        display.Metadata = FormatMetadata(display.Timeline, entry.Modified, display.HasError && display.Timeline.Error.Length == 0);
        return display;
    }

    internal static Stage4DraftDisplay Create(DraftEntry draft)
    {
        bool testIsolation = global::MediaTools.Core.AppPaths.IsTestIsolationEnabled;
        if (testIsolation && !global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(draft.JsonPath))
            throw new InvalidDataException("隔离模式拒绝读取 TestRoot 外的草稿文件。");
        TimelineDraftCache.TryStat(draft.JsonPath, out long fileLength, out long lastWriteTicks);
        var display = new Stage4DraftDisplay
        {
            Title = draft.Title, JsonPath = draft.JsonPath, ProjectPath = draft.ProjectPath,
            OutputDirectory = draft.OutputDirectory, Subtitle = draft.Subtitle,
            IsSubTimeline = draft.IsSubTimeline, Modified = draft.Modified,
            ParentTimelinePath = draft.ParentTimelinePath,
            ParentName = ExtractProjectName(draft.IsSubTimeline ? draft.ParentTimelinePath : draft.ProjectPath),
            FileLength = fileLength,
            LastWriteTimeUtcTicks = lastWriteTicks
        };
        display.Timeline = Stage4Timeline.Read(draft.JsonPath);
        display.Metadata = FormatMetadata(display.Timeline, draft.Modified, fallbackFailed: false);
        display.Thumbnail = testIsolation ? null : FindCover(draft);
        display._contentComplete = true;
        display._cachedSegments = null;
        return display;
    }

    internal static Stage4DraftDisplay CreateFallback(DraftEntry draft, string errorMessage)
    {
        TimelineDraftCache.TryStat(draft.JsonPath, out long fileLength, out long lastWriteTicks);
        var display = new Stage4DraftDisplay
        {
            Title = draft.Title, JsonPath = draft.JsonPath, ProjectPath = draft.ProjectPath,
            OutputDirectory = draft.OutputDirectory, Subtitle = "预览失败：" + errorMessage,
            IsSubTimeline = draft.IsSubTimeline, Modified = draft.Modified,
            ParentTimelinePath = draft.ParentTimelinePath,
            ParentName = ExtractProjectName(draft.IsSubTimeline ? draft.ParentTimelinePath : draft.ProjectPath),
            FileLength = fileLength,
            LastWriteTimeUtcTicks = lastWriteTicks,
            _fallbackError = errorMessage,
            Metadata = "预览失败 · " + draft.Modified.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)
        };
        return display;
    }

    private static string FormatMetadata(Stage4Timeline timeline, DateTime modified, bool fallbackFailed)
    {
        if (fallbackFailed) return "预览失败 · " + modified.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
        return (timeline.Duration > 0 ? timeline.DurationText : "时长未知")
            + " · " + (timeline.Fps > 0 ? timeline.Fps.ToString("0.##", CultureInfo.InvariantCulture) + "fps" : "帧率未知")
            + " · " + modified.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    private static string ExtractProjectName(string projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath)) return string.Empty;
        string trimmed = Path.TrimEndingDirectorySeparator(projectPath);
        return Path.GetFileName(trimmed);
    }

    internal static string? FindCover(DraftEntry draft)
    {
        foreach (string name in new[] { "draft_cover.jpg", "draft_cover.png" })
        {
            string path = Path.Combine(draft.ProjectPath, name);
            if (File.Exists(path)) return path;
        }
        return null;
    }
}
