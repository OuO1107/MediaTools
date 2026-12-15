#nullable enable
using System;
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
    public string Metadata { get; private set; } = "";
    public string? Thumbnail { get; private set; }
    public string CleanTitle => Title;
    public string ParentName { get; private set; } = "";
    public string HierarchyBadge => IsSubTimeline ? "子" : "主";
    public string ParentSubtitle => ParentName.Length > 0 ? "所属：" + ParentName : "";
    public bool HasError => Timeline.Error.Length > 0 || _fallbackError.Length > 0;
    public bool HasFlags => Timeline.Flags.Count > 0;
    public bool IsConvertible => !HasError && Timeline.HasExportableSegment;
    public double DurationSeconds => Timeline.Duration;
    public int ClipCount => Timeline.Clips.Count;
    public string StatusBadgeText => HasError ? "异常" : ClipCount > 0 && !IsConvertible ? "缺素材" : Timeline.Flags.Count > 0 ? $"{Timeline.Flags.Count} 标" : "";

    internal static Stage4DraftDisplay Create(DraftEntry draft)
    {
        bool testIsolation = global::MediaTools.Core.AppPaths.IsTestIsolationEnabled;
        if (testIsolation && !global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(draft.JsonPath))
            throw new InvalidDataException("隔离模式拒绝读取 TestRoot 外的草稿文件。");
        var display = new Stage4DraftDisplay
        {
            Title = draft.Title, JsonPath = draft.JsonPath, ProjectPath = draft.ProjectPath,
            OutputDirectory = draft.OutputDirectory, Subtitle = draft.Subtitle,
            IsSubTimeline = draft.IsSubTimeline, Modified = draft.Modified,
            ParentTimelinePath = draft.ParentTimelinePath,
            ParentName = ExtractProjectName(draft.IsSubTimeline ? draft.ParentTimelinePath : draft.ProjectPath)
        };
        display.Timeline = Stage4Timeline.Read(draft.JsonPath);
        display.Metadata = (display.Timeline.Duration > 0 ? display.Timeline.DurationText : "时长未知")
            + " · " + (display.Timeline.Fps > 0 ? display.Timeline.Fps.ToString("0.##", CultureInfo.InvariantCulture) + "fps" : "帧率未知")
            + " · " + draft.Modified.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
        display.Thumbnail = testIsolation ? null : FindCover(draft);
        return display;
    }

    internal static Stage4DraftDisplay CreateFallback(DraftEntry draft, string errorMessage)
    {
        var display = new Stage4DraftDisplay
        {
            Title = draft.Title, JsonPath = draft.JsonPath, ProjectPath = draft.ProjectPath,
            OutputDirectory = draft.OutputDirectory, Subtitle = "预览失败：" + errorMessage,
            IsSubTimeline = draft.IsSubTimeline, Modified = draft.Modified,
            ParentTimelinePath = draft.ParentTimelinePath,
            ParentName = ExtractProjectName(draft.IsSubTimeline ? draft.ParentTimelinePath : draft.ProjectPath),
            _fallbackError = errorMessage,
            Metadata = "预览失败 · " + draft.Modified.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)
        };
        return display;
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
