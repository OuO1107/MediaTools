#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace MediaTools.Services.AssetParser;

public sealed class ParserAuthData
{
    public string Email { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty;
}

public sealed class ParserAppOptions
{
    public string DownloadDirectory { get; set; } = string.Empty;
    public string DownloadMode { get; set; } = "manual";
    public string ParseSource { get; set; } = ParserSource.Default;
    public bool OpenFolderAfterDownload { get; set; }
    public bool AutoDownloadAudio { get; set; } = true;
    public bool AutoDownloadVideo { get; set; } = true;
    public bool AutoDownloadImage { get; set; } = true;
    public bool AutoDownloadText { get; set; }

    [JsonIgnore]
    public bool HasAnyAutoDownloadTarget => AutoDownloadAudio || AutoDownloadVideo || AutoDownloadImage || AutoDownloadText;

    public string FormatAutoTargetsSummary()
    {
        var names = new List<string>(4);
        if (AutoDownloadAudio) names.Add("音频");
        if (AutoDownloadVideo) names.Add("视频");
        if (AutoDownloadImage) names.Add("图片");
        if (AutoDownloadText) names.Add("文案");
        return names.Count == 0 ? "未勾选" : string.Join(" · ", names);
    }
}

public enum ParserHistoryOrientation
{
    None,
    Landscape,
    Portrait,
    Square
}

public readonly record struct ParserHistoryLayoutMetrics(
    ParserHistoryOrientation Orientation,
    double InlineCardWidth,
    double InlineThumbWidth,
    double InlineThumbHeight,
    int InlineTitleMaxLines,
    bool DrawerThumbOnTop,
    double DrawerThumbWidth,
    double DrawerThumbHeight)
{
    public string OrientationLabel => Orientation switch
    {
        ParserHistoryOrientation.Landscape => "横版",
        ParserHistoryOrientation.Portrait => "竖版",
        ParserHistoryOrientation.Square => "方版",
        _ => string.Empty
    };
}

public static class ParserHistoryThumbnailLayout
{
    public const double LandscapeThreshold = 1.15d;
    public const double PortraitThreshold = 0.85d;
    public const double UniformCardHeight = 118d;
    public const double ThumbnailStageHeight = 96d;
    public const double LandscapeThumbWidth = 120d;
    public const double PortraitThumbWidth = 64d;
    public const double SquareThumbWidth = 96d;
    public const double CompactPlaceholderSize = 48d;

    public static ParserHistoryLayoutMetrics Compute(int pixelWidth, int pixelHeight, bool hasThumbnail)
    {
        if (!hasThumbnail || pixelWidth <= 0 || pixelHeight <= 0)
        {
            // 无缩略图：紧凑 48x48 图标徽章，不空出一大片空白占位块，同时保持整卡统一高度与底部按钮对齐
            return new ParserHistoryLayoutMetrics(
                ParserHistoryOrientation.None,
                InlineCardWidth: 340d,
                InlineThumbWidth: CompactPlaceholderSize,
                InlineThumbHeight: CompactPlaceholderSize,
                InlineTitleMaxLines: 2,
                DrawerThumbOnTop: false,
                DrawerThumbWidth: CompactPlaceholderSize,
                DrawerThumbHeight: CompactPlaceholderSize);
        }

        double ratio = (double)pixelWidth / pixelHeight;
        if (ratio >= LandscapeThreshold)
        {
            // 横版：固定 96px 高宽幅缩略图区（128x96），配合 Stretch=Uniform 完整展示横版主体不裁切
            return new ParserHistoryLayoutMetrics(
                ParserHistoryOrientation.Landscape,
                InlineCardWidth: 340d,
                InlineThumbWidth: LandscapeThumbWidth,
                InlineThumbHeight: ThumbnailStageHeight,
                InlineTitleMaxLines: 2,
                DrawerThumbOnTop: false,
                DrawerThumbWidth: LandscapeThumbWidth,
                DrawerThumbHeight: ThumbnailStageHeight);
        }

        if (ratio <= PortraitThreshold)
        {
            // 竖版：固定 96px 高立式缩略图区（64x96），完整展示竖版构图不压扁裁切，右侧留足标题与按钮空间
            return new ParserHistoryLayoutMetrics(
                ParserHistoryOrientation.Portrait,
                InlineCardWidth: 340d,
                InlineThumbWidth: PortraitThumbWidth,
                InlineThumbHeight: ThumbnailStageHeight,
                InlineTitleMaxLines: 2,
                DrawerThumbOnTop: false,
                DrawerThumbWidth: PortraitThumbWidth,
                DrawerThumbHeight: ThumbnailStageHeight);
        }

        // 方版（1:1 附近）：96x96 固定区，完整展示不裁切
        return new ParserHistoryLayoutMetrics(
            ParserHistoryOrientation.Square,
            InlineCardWidth: 340d,
            InlineThumbWidth: SquareThumbWidth,
            InlineThumbHeight: ThumbnailStageHeight,
            InlineTitleMaxLines: 2,
            DrawerThumbOnTop: false,
            DrawerThumbWidth: SquareThumbWidth,
            DrawerThumbHeight: ThumbnailStageHeight);
    }
}

public sealed class ParserLocalData
{
    public ParserAppOptions Options { get; set; } = new();
    public List<ParserHistoryEntry> History { get; set; } = new();
}

public sealed class ParserHistoryEntry : INotifyPropertyChanged
{
    private DateTimeOffset _createdAt = DateTimeOffset.Now;
    private string _title = string.Empty;
    private string _text = string.Empty;
    private string _status = string.Empty;
    private string _summary = string.Empty;
    private string _downloadStatus = string.Empty;
    private string _localPath = string.Empty;
    private string _thumbnailUrl = string.Empty;
    private string _thumbnailCacheFile = string.Empty;
    private int _thumbnailPixelWidth;
    private int _thumbnailPixelHeight;
    private bool _hasDisplayThumbnail;
    private List<ParserMediaItem> _mediaItems = new();

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string OriginalLink { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt
    {
        get => _createdAt;
        set
        {
            if (!Set(ref _createdAt, value)) return;
            OnPropertyChanged(nameof(CreatedAtDisplay));
            OnPropertyChanged(nameof(HistorySummaryDisplay));
            OnPropertyChanged(nameof(HistoryCompactMetaDisplay));
        }
    }
    public string Source { get; set; } = "parse.flyinglife.cn";
    public string Title
    {
        get => _title;
        set => Set(ref _title, value ?? string.Empty);
    }
    public string Text
    {
        get => _text;
        set => Set(ref _text, value ?? string.Empty);
    }
    public string Status
    {
        get => _status;
        set => Set(ref _status, value ?? string.Empty);
    }
    public string Summary
    {
        get => _summary;
        set => Set(ref _summary, value ?? string.Empty);
    }
    public string DownloadStatus
    {
        get => _downloadStatus;
        set => Set(ref _downloadStatus, value ?? string.Empty);
    }
    public string LocalPath
    {
        get => _localPath;
        set => Set(ref _localPath, value ?? string.Empty);
    }
    public string ThumbnailUrl
    {
        get => _thumbnailUrl;
        set => SetThumbnailProperty(ref _thumbnailUrl, value ?? string.Empty);
    }
    public string ThumbnailCacheFile
    {
        get => _thumbnailCacheFile;
        set => SetThumbnailProperty(ref _thumbnailCacheFile, value ?? string.Empty);
    }
    public int ThumbnailPixelWidth
    {
        get => _thumbnailPixelWidth;
        set => SetThumbnailDimension(ref _thumbnailPixelWidth, Math.Max(0, value));
    }
    public int ThumbnailPixelHeight
    {
        get => _thumbnailPixelHeight;
        set => SetThumbnailDimension(ref _thumbnailPixelHeight, Math.Max(0, value));
    }
    public List<ParserMediaItem> MediaItems
    {
        get => _mediaItems;
        set
        {
            _mediaItems = value ?? new();
            OnPropertyChanged();
            OnPropertyChanged(nameof(MediaCountDisplay));
            OnPropertyChanged(nameof(HistorySummaryDisplay));
            OnPropertyChanged(nameof(HistoryCompactMetaDisplay));
            OnPropertyChanged(nameof(PrimaryTypeGlyph));
        }
    }

    [JsonIgnore]
    public bool HasDisplayThumbnail
    {
        get => _hasDisplayThumbnail;
        set
        {
            if (_hasDisplayThumbnail == value) return;
            _hasDisplayThumbnail = value;
            NotifyThumbnailLayoutChanged();
        }
    }

    [JsonIgnore]
    public ParserHistoryLayoutMetrics ThumbnailLayout
        => ParserHistoryThumbnailLayout.Compute(_thumbnailPixelWidth, _thumbnailPixelHeight, _hasDisplayThumbnail);

    [JsonIgnore]
    public double InlineCardWidth => ThumbnailLayout.InlineCardWidth;

    [JsonIgnore]
    public double InlineThumbWidth => ThumbnailLayout.InlineThumbWidth;

    [JsonIgnore]
    public double InlineThumbHeight => ThumbnailLayout.InlineThumbHeight;

    [JsonIgnore]
    public int InlineTitleMaxLines => ThumbnailLayout.InlineTitleMaxLines;

    [JsonIgnore]
    public bool DrawerThumbOnTop => ThumbnailLayout.DrawerThumbOnTop;

    [JsonIgnore]
    public double DrawerThumbWidth => ThumbnailLayout.DrawerThumbWidth;

    [JsonIgnore]
    public double DrawerThumbHeight => ThumbnailLayout.DrawerThumbHeight;

    [JsonIgnore]
    public string OrientationLabel => ThumbnailLayout.OrientationLabel;

    [JsonIgnore]
    public string PrimaryTypeGlyph
    {
        get
        {
            if (MediaItems.Any(item => string.Equals(item.Type, "视频", StringComparison.Ordinal))) return "\uE714";
            if (MediaItems.Any(item => string.Equals(item.Type, "图片", StringComparison.Ordinal))) return "\uEB9F";
            if (MediaItems.Any(item => string.Equals(item.Type, "音频", StringComparison.Ordinal))) return "\uE8D6";
            return !string.IsNullOrWhiteSpace(Text) ? "\uE8A5" : "\uE81C";
        }
    }

    public void UpdateThumbnailMetadata(string? coverUrl, string? cacheFile, int pixelWidth, int pixelHeight, bool hasDisplayThumbnail)
    {
        bool changed = false;
        string normalizedUrl = coverUrl?.Trim() ?? string.Empty;
        string normalizedFile = cacheFile?.Trim() ?? string.Empty;
        int w = Math.Max(0, pixelWidth);
        int h = Math.Max(0, pixelHeight);
        if (!string.Equals(_thumbnailUrl, normalizedUrl, StringComparison.Ordinal)) { _thumbnailUrl = normalizedUrl; changed = true; OnPropertyChanged(nameof(ThumbnailUrl)); }
        if (!string.Equals(_thumbnailCacheFile, normalizedFile, StringComparison.Ordinal)) { _thumbnailCacheFile = normalizedFile; changed = true; OnPropertyChanged(nameof(ThumbnailCacheFile)); }
        if (_thumbnailPixelWidth != w) { _thumbnailPixelWidth = w; changed = true; OnPropertyChanged(nameof(ThumbnailPixelWidth)); }
        if (_thumbnailPixelHeight != h) { _thumbnailPixelHeight = h; changed = true; OnPropertyChanged(nameof(ThumbnailPixelHeight)); }
        if (_hasDisplayThumbnail != hasDisplayThumbnail) { _hasDisplayThumbnail = hasDisplayThumbnail; changed = true; }
        if (changed) NotifyThumbnailLayoutChanged();
    }

    private void SetThumbnailProperty(ref string field, string value, [CallerMemberName] string? propertyName = null)
    {
        if (string.Equals(field, value, StringComparison.Ordinal)) return;
        field = value;
        OnPropertyChanged(propertyName);
        NotifyThumbnailLayoutChanged();
    }

    private void SetThumbnailDimension(ref int field, int value, [CallerMemberName] string? propertyName = null)
    {
        if (field == value) return;
        field = value;
        OnPropertyChanged(propertyName);
        NotifyThumbnailLayoutChanged();
    }

    private void NotifyThumbnailLayoutChanged()
    {
        OnPropertyChanged(nameof(HasDisplayThumbnail));
        OnPropertyChanged(nameof(ThumbnailLayout));
        OnPropertyChanged(nameof(InlineCardWidth));
        OnPropertyChanged(nameof(InlineThumbWidth));
        OnPropertyChanged(nameof(InlineThumbHeight));
        OnPropertyChanged(nameof(InlineTitleMaxLines));
        OnPropertyChanged(nameof(DrawerThumbOnTop));
        OnPropertyChanged(nameof(DrawerThumbWidth));
        OnPropertyChanged(nameof(DrawerThumbHeight));
        OnPropertyChanged(nameof(OrientationLabel));
    }

    [JsonIgnore]
    public string CreatedAtDisplay => CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    [JsonIgnore]
    public string MediaCountDisplay => $"视频 {CountType("视频")} · 图片 {CountType("图片")} · 音频 {CountType("音频")} · 其他 {CountType("其他")}";

    [JsonIgnore]
    public string HistorySummaryDisplay => $"{CreatedAtDisplay} · {Source} · {Status} · {Summary} · {MediaCountDisplay} · {DownloadStatus}";

    [JsonIgnore]
    public string HistoryStatusDisplay => $"{CreatedAtDisplay} · {Source} · {Status}";

    [JsonIgnore]
    public string HistoryDownloadSummaryDisplay => $"{MediaCountDisplay} · {DownloadStatus}";

    [JsonIgnore]
    public string HistoryCompactMetaDisplay
    {
        get
        {
            var parts = new List<string>(4) { CreatedAt.ToLocalTime().ToString("MM-dd HH:mm") };
            int v = CountType("视频"), img = CountType("图片"), aud = CountType("音频"), oth = CountType("其他");
            var counts = new List<string>(4);
            if (v > 0) counts.Add($"视频 {v}");
            if (img > 0) counts.Add($"图片 {img}");
            if (aud > 0) counts.Add($"音频 {aud}");
            if (oth > 0) counts.Add($"其他 {oth}");
            if (counts.Count > 0) parts.Add(string.Join(" ", counts));
            else if (!string.IsNullOrWhiteSpace(Text)) parts.Add("文案");
            else if (!string.IsNullOrWhiteSpace(Source)) parts.Add(Source);

            string state = !string.IsNullOrWhiteSpace(DownloadStatus) && !string.Equals(DownloadStatus, "待下载", StringComparison.Ordinal)
                ? DownloadStatus
                : (!string.IsNullOrWhiteSpace(Status) ? Status : DownloadStatus);
            if (!string.IsNullOrWhiteSpace(state)) parts.Add(state);
            return string.Join(" · ", parts);
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private int CountType(string type)
    {
        int count = 0;
        foreach (ParserMediaItem item in MediaItems)
            if (string.Equals(item.Type, type, StringComparison.Ordinal)) count++;
        return count;
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        OnPropertyChanged(nameof(HistorySummaryDisplay));
        OnPropertyChanged(nameof(HistoryStatusDisplay));
        OnPropertyChanged(nameof(HistoryDownloadSummaryDisplay));
        OnPropertyChanged(nameof(HistoryCompactMetaDisplay));
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed class ParserParseResult
{
    public string Title { get; init; } = string.Empty;
    public string Text { get; init; } = string.Empty;
    public string AdditionalInfo { get; init; } = string.Empty;
    public List<ParserMediaItem> MediaItems { get; init; } = new();
    public string Summary { get; init; } = string.Empty;
    public bool UsedImageFallback { get; set; }
    public string FallbackReason { get; set; } = string.Empty;
    public bool IsEmpty => MediaItems.Count == 0 && string.IsNullOrWhiteSpace(Text);
}

public enum ParserDownloadStatus
{
    None,
    Queued,
    Downloading,
    Paused,
    Completed,
    Failed,
    Cancelled
}

public sealed class ParserMediaItem : INotifyPropertyChanged
{
    private bool _isSelected;
    private ParserDownloadStatus _downloadStatus;
    private double _progress;
    private string _localPath = string.Empty;
    private string _errorMessage = string.Empty;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string GroupKey { get; set; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CoverGroupId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CoverGroupScope { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string ThumbnailUrl { get; set; } = string.Empty;
    public string Type { get; set; } = "其他";
    public string Quality { get; set; } = string.Empty;
    public string Bitrate { get; set; } = string.Empty;
    public string Format { get; set; } = string.Empty;
    public string Size { get; set; } = string.Empty;

    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }

    public ParserDownloadStatus DownloadStatus
    {
        get => _downloadStatus;
        set
        {
            if (!Set(ref _downloadStatus, value)) return;
            OnPropertyChanged(nameof(DownloadStatusDisplay));
            OnPropertyChanged(nameof(IsDownloading));
            OnPropertyChanged(nameof(IsPaused));
            OnPropertyChanged(nameof(IsProgressVisible));
            OnPropertyChanged(nameof(CanCancel));
            OnPropertyChanged(nameof(CanStartDownload));
            OnPropertyChanged(nameof(DownloadActionLabel));
        }
    }

    public double Progress
    {
        get => _progress;
        set
        {
            if (!Set(ref _progress, Math.Clamp(value, 0, 100))) return;
            OnPropertyChanged(nameof(DownloadStatusDisplay));
        }
    }

    public string LocalPath
    {
        get => _localPath;
        set => Set(ref _localPath, value ?? string.Empty);
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        set
        {
            if (!Set(ref _errorMessage, value ?? string.Empty)) return;
            OnPropertyChanged(nameof(HasErrorMessage));
        }
    }

    [JsonIgnore]
    public bool HasErrorMessage => !string.IsNullOrWhiteSpace(_errorMessage);

    [JsonIgnore]
    public string DownloadStatusDisplay => DownloadStatus switch
    {
        ParserDownloadStatus.Queued => "排队中",
        ParserDownloadStatus.Downloading => $"下载中 {Progress:0}%",
        ParserDownloadStatus.Paused => "已暂停",
        ParserDownloadStatus.Completed => "已完成",
        ParserDownloadStatus.Failed => "下载失败",
        ParserDownloadStatus.Cancelled => "已取消",
        _ => "待下载"
    };

    [JsonIgnore]
    public bool IsDownloading => DownloadStatus == ParserDownloadStatus.Downloading;

    [JsonIgnore]
    public bool IsPaused => DownloadStatus == ParserDownloadStatus.Paused;

    [JsonIgnore]
    public bool IsProgressVisible => DownloadStatus is ParserDownloadStatus.Downloading or ParserDownloadStatus.Paused;

    [JsonIgnore]
    public bool CanCancel => DownloadStatus is ParserDownloadStatus.Queued or ParserDownloadStatus.Downloading or ParserDownloadStatus.Paused;

    [JsonIgnore]
    public string MetadataDisplay => string.Join(" · ", new[] { Quality, Bitrate, Format, Size }.Where(value => !string.IsNullOrWhiteSpace(value)));

    [JsonIgnore]
    public string QualityOptionDisplay => string.Join(" · ", new[]
    {
        string.IsNullOrWhiteSpace(Quality) ? "清晰度未提供" : Quality,
        string.IsNullOrWhiteSpace(Bitrate) ? "码率未提供" : Bitrate,
        string.IsNullOrWhiteSpace(Size) ? "大小未提供" : Size
    });

    [JsonIgnore]
    public string DownloadActionLabel => DownloadStatus switch
    {
        ParserDownloadStatus.Downloading => "暂停",
        ParserDownloadStatus.Paused => "继续",
        ParserDownloadStatus.Queued => "排队中",
        ParserDownloadStatus.Completed => "重新下载",
        _ => "下载此项"
    };

    [JsonIgnore]
    public bool CanStartDownload => DownloadStatus is ParserDownloadStatus.None or ParserDownloadStatus.Failed or ParserDownloadStatus.Cancelled or ParserDownloadStatus.Completed;

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed class ParserDownloadRequest
{
    public string EntryId { get; init; } = string.Empty;
    public string ItemId { get; init; } = string.Empty;
    public string Url { get; init; } = string.Empty;
    public string OriginalLink { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string ItemName { get; init; } = string.Empty;
    public string Type { get; init; } = string.Empty;
    public string Format { get; init; } = string.Empty;
    public string DownloadDirectory { get; init; } = string.Empty;
    public bool AllowFlyparseProxy { get; init; } = true;
}

public sealed class ParserDownloadUpdateEventArgs : EventArgs
{
    public ParserDownloadUpdateEventArgs(string entryId, string itemId, ParserDownloadStatus status, double progress = -1, string? localPath = null, string? errorMessage = null)
    {
        EntryId = entryId;
        ItemId = itemId;
        Status = status;
        Progress = progress;
        LocalPath = localPath ?? string.Empty;
        ErrorMessage = errorMessage ?? string.Empty;
    }

    public string EntryId { get; }
    public string ItemId { get; }
    public ParserDownloadStatus Status { get; }
    public double Progress { get; }
    public string LocalPath { get; }
    public string ErrorMessage { get; }
}
