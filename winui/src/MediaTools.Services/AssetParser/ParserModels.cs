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
    public List<ParserMediaItem> MediaItems
    {
        get => _mediaItems;
        set
        {
            _mediaItems = value ?? new();
            OnPropertyChanged();
            OnPropertyChanged(nameof(MediaCountDisplay));
            OnPropertyChanged(nameof(HistorySummaryDisplay));
        }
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
