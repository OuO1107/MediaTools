#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using MediaTools.Services.AssetParser;

namespace MediaTools.WinUI.Pages;

/// <summary>媒体解析页无 UI 协调器：负责链接入队、结果分组与清晰度排序、筛选统计、下载请求构造与快照。</summary>
internal sealed class AssetParserQueueCoordinator
{
    internal const string SupportedPlatformsShort = "抖音 · 视频号 · 小红书 · B站 · 快手等";
    internal const string SupportedPlatformsTooltip =
        "支持：抖音、快手、小红书、微信视频号、B站、微博、微视、皮皮虾、西瓜视频、好看视频、火山小视频、YouTube、TikTok、Instagram、Twitter（未解析到视频时自动展示图片结果）";
    internal const string ParseVideoPlatformsShort = "parse-video（本地免账号）：抖音 · 小红书 · B站 · 快手 · 微博 · 西瓜等 20+ 平台（不支持微信视频号，请切换 flyparse）";
    internal const string ParseVideoPlatformsTooltip =
        "parse-video 本地引擎（wujunwei928/parse-video，MIT，免账号）：支持抖音、快手、小红书、B站、微博、皮皮虾、火山、微视、西瓜、好看、皮皮搞笑、最右、梨视频、虎牙、AcFun、腾讯视频、搜狐、央视网、X/Twitter 等；不支持微信视频号，如需解析视频号请手动切换为 flyparse。";
    internal const string FlyparsePlatformsShort = "flyparse（需自备账号）：抖音 · 微信视频号 · 小红书 · B站 · 快手等";
    internal const string FlyparsePlatformsTooltip =
        "flyparse 解析通道（parse.flyinglife.cn）：需在「账号管理」或「设置」填写自己的账号；支持抖音、微信视频号、小红书、B站、快手、微博、YouTube、TikTok、Instagram 等。";

    private static readonly HashSet<string> GenericItemNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "stodownload", "download", "media", "file", "video", "image", "audio", "untitled", "index"
    };

    private readonly Queue<QueuedLink> _pendingLinks = new();
    private readonly HashSet<string> _processingLinks = new(StringComparer.OrdinalIgnoreCase);

    internal bool IsRunning { get; private set; }
    internal int PendingCount => _pendingLinks.Count;

    internal bool BeginQueue()
    {
        if (IsRunning) return false;
        IsRunning = true;
        return true;
    }

    internal void EndQueue() => IsRunning = false;

    internal EnqueueResult EnqueueLinks(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
            return new EnqueueResult(0, 0, 0, HasInput: false, StartingNewBatch: false, NoLinkFound: false);

        string[] links = ExtractLinks(rawText);
        if (links.Length == 0)
            return new EnqueueResult(0, 0, 0, HasInput: true, StartingNewBatch: false, NoLinkFound: true);

        bool startingNewBatch = !IsRunning && _pendingLinks.Count == 0;
        int enqueued = 0;
        int invalid = 0;
        int duplicate = 0;
        foreach (string link in links)
        {
            if (!IsWebLink(link))
            {
                invalid++;
                continue;
            }
            string key = NormalizeLink(link);
            if (!_processingLinks.Add(key))
            {
                duplicate++;
                continue;
            }
            _pendingLinks.Enqueue(new QueuedLink(link.Trim(), key));
            enqueued++;
        }
        return new EnqueueResult(enqueued, invalid, duplicate, HasInput: true, StartingNewBatch: startingNewBatch, NoLinkFound: enqueued == 0 && duplicate == 0 && invalid > 0);
    }

    internal QueuedLink? TryDequeue() => _pendingLinks.Count > 0 ? _pendingLinks.Dequeue() : null;

    internal void ReleaseLink(string key) => _processingLinks.Remove(key);

    internal void CancelPending()
    {
        _pendingLinks.Clear();
        _processingLinks.Clear();
    }

    internal string FormatQueueStatus(string? currentLink)
    {
        if (IsRunning)
            return _pendingLinks.Count == 0
                ? "正在解析：" + GetLinkDisplayName(currentLink ?? string.Empty)
                : $"正在解析，余 {_pendingLinks.Count} 条";
        if (_pendingLinks.Count > 0)
            return $"排队中：{_pendingLinks.Count} 条";
        return "准备就绪";
    }

    internal static List<ParserResultGroup> BuildResultGroups(ParserHistoryEntry entry)
    {
        bool allowIsolatedLocalFile = global::MediaTools.Core.AppPaths.IsTestIsolationEnabled;
        HashSet<string> videoUrls = ParserResponseAdapter.CollectVideoUrlSet(entry.MediaItems);
        Dictionary<string, string> fallbackMap = ParserResponseAdapter.ResolveFallbackThumbnailMap(entry.MediaItems, allowIsolatedLocalFile);
        var groups = new List<ParserResultGroup>();
        int ordinal = 0;
        foreach (IGrouping<string, ParserMediaItem> group in entry.MediaItems.GroupBy(ParserResponseAdapter.GetResultGroupKey))
        {
            ordinal++;
            List<ParserMediaItem> variants = group.ToList();
            ParserMediaItem preferred = variants
                .OrderByDescending(GetQualityScore)
                .ThenByDescending(GetBitrateScore)
                .First();
            string displayName = ResolveGroupDisplayName(entry, preferred, ordinal);
            fallbackMap.TryGetValue(group.Key, out string? fallbackThumbnail);
            groups.Add(new ParserResultGroup(entry.Id, variants, preferred, displayName, fallbackThumbnail, videoUrls, allowIsolatedLocalFile));
        }
        return groups;
    }

    internal static FilterCounts CountFilters(IReadOnlyList<ParserResultGroup> groups)
    {
        int images = 0, videos = 0, audio = 0;
        foreach (ParserResultGroup group in groups)
        {
            switch (group.Type)
            {
                case "图片": images++; break;
                case "视频": videos++; break;
                case "音频": audio++; break;
            }
        }
        return new FilterCounts(groups.Count, images, videos, audio);
    }

    internal static IEnumerable<ParserResultGroup> FilterGroups(IEnumerable<ParserResultGroup> groups, string filter)
        => filter == "全部"
            ? groups
            : groups.Where(item => string.Equals(item.Type, filter, StringComparison.Ordinal));

    internal static int GetQualityScore(ParserMediaItem item)
    {
        Match match = Regex.Match(item.Quality, @"(?<number>\d+(?:\.\d+)?)\s*(?<unit>[KkPp]?)");
        if (!match.Success) return 0;
        if (!double.TryParse(match.Groups["number"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)) return 0;
        if (match.Groups["unit"].Value.Equals("K", StringComparison.OrdinalIgnoreCase)) value *= 1000;
        return (int)Math.Clamp(Math.Round(value), 0, int.MaxValue);
    }

    internal static double GetBitrateScore(ParserMediaItem item)
    {
        Match match = Regex.Match(item.Bitrate, @"(?<number>\d+(?:\.\d+)?)\s*(?<unit>[KMG]?)", RegexOptions.IgnoreCase);
        if (!match.Success || !double.TryParse(match.Groups["number"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)) return 0;
        return match.Groups["unit"].Value.ToUpperInvariant() switch
        {
            "K" => value * 1_000,
            "M" => value * 1_000_000,
            "G" => value * 1_000_000_000,
            _ => value
        };
    }

    internal static string ResolveGroupDisplayName(ParserHistoryEntry entry, ParserMediaItem item, int ordinal)
    {
        string raw = (item.Name ?? string.Empty).Trim();
        string stem = Path.GetFileNameWithoutExtension(raw).Trim();
        bool generic = string.IsNullOrWhiteSpace(stem) || GenericItemNames.Contains(stem);
        int duplicates = entry.MediaItems.Count(other =>
            string.Equals(other.Name, item.Name, StringComparison.OrdinalIgnoreCase));
        if (!generic && duplicates <= 1) return raw;
        return $"{item.Type} {ordinal}";
    }

    internal static ParserDownloadRequest CreateDownloadRequest(ParserHistoryEntry entry, ParserMediaItem item, string downloadDirectory)
        => new()
        {
            EntryId = entry.Id,
            ItemId = item.Id,
            Url = item.Url,
            OriginalLink = entry.OriginalLink,
            Title = entry.Title,
            ItemName = BuildDescriptiveItemName(entry, item),
            Type = item.Type,
            Format = ResolveFallbackFormat(item),
            DownloadDirectory = downloadDirectory,
            AllowFlyparseProxy = !string.Equals(entry.Source, ParserSource.ParseVideo, StringComparison.OrdinalIgnoreCase)
        };

    internal static string BuildDescriptiveItemName(ParserHistoryEntry entry, ParserMediaItem item)
    {
        string raw = (item.Name ?? string.Empty).Trim();
        string stem = Path.GetFileNameWithoutExtension(raw).Trim();
        bool generic = string.IsNullOrWhiteSpace(stem) || GenericItemNames.Contains(stem);
        int duplicateCount = entry.MediaItems.Count(other =>
            string.Equals(other.Name, item.Name, StringComparison.OrdinalIgnoreCase));
        if (!generic && duplicateCount <= 1) return raw;

        int index = Math.Max(1, entry.MediaItems.IndexOf(item) + 1);
        string quality = string.IsNullOrWhiteSpace(item.Quality) ? string.Empty : "_" + item.Quality.Trim();
        string prefix = string.IsNullOrWhiteSpace(item.Type) ? "素材" : item.Type;
        return $"{prefix}_{index:00}{quality}";
    }

    internal static string ResolveFallbackFormat(ParserMediaItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.Format)) return item.Format;
        if (Uri.TryCreate(item.Url, UriKind.Absolute, out Uri? uri))
        {
            string ext = Path.GetExtension(uri.AbsolutePath);
            if (ext.Length is > 1 and <= 10 && ext.Skip(1).All(char.IsLetterOrDigit))
                return ext.TrimStart('.');
        }
        return item.Type switch
        {
            "视频" => "mp4",
            "图片" => "jpg",
            "音频" => "mp3",
            _ => string.Empty
        };
    }

    internal static string SummarizeDownloadStatus(IEnumerable<ParserMediaItem> items)
    {
        ParserDownloadStatus[] statuses = items.Select(item => item.DownloadStatus).ToArray();
        if (statuses.Length == 0) return "未下载";
        if (statuses.Any(status => status == ParserDownloadStatus.Downloading)) return "下载中";
        if (statuses.Any(status => status == ParserDownloadStatus.Queued)) return "排队中";
        if (statuses.All(status => status == ParserDownloadStatus.Completed)) return "已完成";
        if (statuses.Any(status => status == ParserDownloadStatus.Failed)) return "有下载失败项";
        if (statuses.Any(status => status == ParserDownloadStatus.Paused)) return "已暂停";
        if (statuses.Any(status => status == ParserDownloadStatus.Completed)) return "部分完成";
        if (statuses.Any(status => status == ParserDownloadStatus.Cancelled)) return "已取消";
        return "未下载";
    }

    internal static ParserMediaItem[] SelectAutoDownloadItems(
        IReadOnlyList<ParserResultGroup> groups,
        ParserAppOptions options)
    {
        if (groups is null || groups.Count == 0 || options is null)
            return Array.Empty<ParserMediaItem>();

        var selected = new List<ParserMediaItem>(groups.Count);
        foreach (ParserResultGroup group in groups)
        {
            bool match = group.Type switch
            {
                "音频" => options.AutoDownloadAudio,
                "视频" => options.AutoDownloadVideo,
                "图片" => options.AutoDownloadImage,
                _ => false
            };
            group.IsSelected = match;
            if (match) selected.Add(group.SelectedVariant);
        }
        return selected.ToArray();
    }

    internal static bool ShouldAutoSaveText(ParserHistoryEntry entry, ParserAppOptions options)
        => entry is not null
            && options is not null
            && options.AutoDownloadText
            && !string.IsNullOrWhiteSpace(entry.Text);

    internal static ParserLocalData CreateSnapshot(ParserLocalData source, string downloadMode, string? parseSource = null)
    {
        var snapshot = new ParserLocalData
        {
            Options = new ParserAppOptions
            {
                DownloadDirectory = source.Options.DownloadDirectory,
                DownloadMode = downloadMode,
                ParseSource = ParserSource.Normalize(parseSource ?? source.Options.ParseSource),
                OpenFolderAfterDownload = source.Options.OpenFolderAfterDownload,
                AutoDownloadAudio = source.Options.AutoDownloadAudio,
                AutoDownloadVideo = source.Options.AutoDownloadVideo,
                AutoDownloadImage = source.Options.AutoDownloadImage,
                AutoDownloadText = source.Options.AutoDownloadText
            }
        };
        foreach (ParserHistoryEntry entry in source.History)
        {
            var copy = new ParserHistoryEntry
            {
                Id = entry.Id,
                OriginalLink = entry.OriginalLink,
                CreatedAt = entry.CreatedAt,
                Source = entry.Source,
                Title = entry.Title,
                Text = entry.Text,
                Status = entry.Status,
                Summary = entry.Summary,
                DownloadStatus = entry.DownloadStatus,
                LocalPath = entry.LocalPath,
                ThumbnailUrl = entry.ThumbnailUrl,
                ThumbnailCacheFile = entry.ThumbnailCacheFile,
                ThumbnailPixelWidth = entry.ThumbnailPixelWidth,
                ThumbnailPixelHeight = entry.ThumbnailPixelHeight
            };
            foreach (ParserMediaItem item in entry.MediaItems)
            {
                copy.MediaItems.Add(new ParserMediaItem
                {
                    Id = item.Id,
                    GroupKey = item.GroupKey,
                    CoverGroupId = item.CoverGroupId,
                    CoverGroupScope = item.CoverGroupScope,
                    Name = item.Name,
                    Url = item.Url,
                    ThumbnailUrl = item.ThumbnailUrl,
                    Type = item.Type,
                    Quality = item.Quality,
                    Bitrate = item.Bitrate,
                    Format = item.Format,
                    Size = item.Size,
                    IsSelected = false,
                    DownloadStatus = item.DownloadStatus,
                    Progress = item.Progress,
                    LocalPath = item.LocalPath,
                    ErrorMessage = item.ErrorMessage
                });
            }
            snapshot.History.Add(copy);
        }
        return snapshot;
    }

    internal static string[] ExtractLinks(string? text)
        => ParserLinkExtractor.ExtractWebLinks(text);

    internal static bool IsWebLink(string? value)
        => ParserLinkExtractor.IsWebLink(value);

    internal static string NormalizeLink(string value)
        => Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) ? uri.AbsoluteUri : value.Trim();

    internal static string GetLinkDisplayName(string link)
        => Uri.TryCreate(link, UriKind.Absolute, out Uri? uri) ? uri.Host : link;

    internal static string SanitizeTextFileName(string value)
    {
        string name = string.Concat((value ?? string.Empty).Select(character =>
            Path.GetInvalidFileNameChars().Contains(character) || "<>:\"/\\|?*".Contains(character) ? '_' : character));
        if (name.Length > 140) name = name[..140];
        return string.IsNullOrWhiteSpace(name.Trim('.', ' ')) ? "文案" : name.Trim().TrimEnd('.', ' ');
    }

    internal static string FindUniqueTextPath(string directory, string baseName)
    {
        string path = Path.Combine(directory, baseName + ".txt");
        for (int index = 2; File.Exists(path); index++)
            path = Path.Combine(directory, baseName + " (" + index.ToString(CultureInfo.InvariantCulture) + ").txt");
        return path;
    }

    internal sealed record QueuedLink(string Link, string Key);
    internal sealed record EnqueueResult(int EnqueuedCount, int InvalidCount, int DuplicateCount, bool HasInput, bool StartingNewBatch, bool NoLinkFound);
    internal sealed record FilterCounts(int All, int Image, int Video, int Audio);
}

public sealed class ParserResultGroup : INotifyPropertyChanged
{
    private readonly string _fallbackThumbnailUrl;
    private readonly HashSet<string> _videoUrls;
    private readonly bool _allowIsolatedLocalFile;
    private ParserMediaItem _selectedVariant;
    private bool _isSelected;
    private string _thumbnailStatus;
    private bool _thumbnailFailureLogged;
    private string _measuredThumbnailUrl = string.Empty;
    private ParserCardMetrics _cardMetrics = AssetParserCardLayout.Compute(null);

    public string EntryId { get; }
    public ObservableCollection<ParserMediaItem> Variants { get; }
    public string Name => Variants[0].Name;
    public string DisplayName { get; }
    public string Type => Variants[0].Type;

    public string TypeGlyph => Type switch
    {
        "视频" => "\uE714",
        "图片" => "\uEB9F",
        "音频" => "\uE8D6",
        _ => "\uE7C3"
    };

    public string ThumbnailUrl
    {
        get
        {
            string? explicitThumb = Variants
                .Select(item => item.ThumbnailUrl)
                .FirstOrDefault(url => ParserResponseAdapter.IsValidCoverUrl(url, _videoUrls, _allowIsolatedLocalFile));
            if (!string.IsNullOrWhiteSpace(explicitThumb)) return explicitThumb.Trim();
            if (string.Equals(Type, "图片", StringComparison.Ordinal))
            {
                string? imageUrl = Variants
                    .Select(item => item.Url)
                    .FirstOrDefault(url => ParserResponseAdapter.IsValidCoverUrl(url, _videoUrls, _allowIsolatedLocalFile));
                if (!string.IsNullOrWhiteSpace(imageUrl)) return imageUrl.Trim();
            }
            if (string.Equals(Type, "视频", StringComparison.Ordinal)
                && ParserResponseAdapter.IsValidCoverUrl(_fallbackThumbnailUrl, _videoUrls, _allowIsolatedLocalFile))
                return _fallbackThumbnailUrl.Trim();
            return string.Empty;
        }
    }

    public string VariantCountLabel => Variants.Count > 1 ? $"{Variants.Count} 档画质" : "单档";
    public string QualityHint => Variants.Count > 1 ? "默认最高画质，点击切换清晰度" : "仅此一档清晰度";

    public bool CanChooseQuality => Variants.Count > 1 && !Variants.Any(item =>
        item.DownloadStatus is ParserDownloadStatus.Queued or ParserDownloadStatus.Downloading or ParserDownloadStatus.Paused);

    public ParserMediaItem SelectedVariant
    {
        get => _selectedVariant;
        set
        {
            if (value is null || !Variants.Contains(value) || ReferenceEquals(_selectedVariant, value)) return;
            _selectedVariant.IsSelected = false;
            _selectedVariant = value;
            _selectedVariant.IsSelected = _isSelected;
            ResetThumbnailDimensionsIfUrlChanged(ThumbnailUrl);
            OnPropertyChanged(nameof(SelectedVariant));
            OnPropertyChanged(nameof(Name));
            OnPropertyChanged(nameof(Type));
            OnPropertyChanged(nameof(ThumbnailUrl));
        }
    }

    public double CardWidth => _cardMetrics.CardWidth;
    public double CoverHeight => _cardMetrics.CoverHeight;
    public double CoverAspectRatio => _cardMetrics.AspectRatio;
    public bool HasMeasuredCoverAspect => !_cardMetrics.UsedDefaultAspect;

    public void UpdateThumbnailDimensions(string? thumbnailUrl, int pixelWidth, int pixelHeight)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0 || string.IsNullOrWhiteSpace(thumbnailUrl))
        {
            ClearThumbnailDimensions();
            return;
        }
        ApplyCardMetrics(thumbnailUrl.Trim(), AssetParserCardLayout.ComputeForDimensions(pixelWidth, pixelHeight));
    }

    public void ClearThumbnailDimensions()
        => ApplyCardMetrics(string.Empty, AssetParserCardLayout.Compute(null));

    public void ResetThumbnailDimensionsIfUrlChanged(string? currentUrl)
    {
        string normalized = currentUrl?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(normalized)
            || (!string.IsNullOrEmpty(_measuredThumbnailUrl) && !string.Equals(_measuredThumbnailUrl, normalized, StringComparison.Ordinal)))
        {
            ClearThumbnailDimensions();
        }
    }

    private void ApplyCardMetrics(string measuredUrl, ParserCardMetrics next)
    {
        _measuredThumbnailUrl = measuredUrl;
        bool widthChanged = Math.Abs(_cardMetrics.CardWidth - next.CardWidth) > 0.01d;
        bool heightChanged = Math.Abs(_cardMetrics.CoverHeight - next.CoverHeight) > 0.01d;
        bool ratioChanged = Math.Abs(_cardMetrics.AspectRatio - next.AspectRatio) > 0.0001d;
        bool flagChanged = _cardMetrics.UsedDefaultAspect != next.UsedDefaultAspect;
        _cardMetrics = next;
        if (widthChanged) OnPropertyChanged(nameof(CardWidth));
        if (heightChanged) OnPropertyChanged(nameof(CoverHeight));
        if (ratioChanged) OnPropertyChanged(nameof(CoverAspectRatio));
        if (flagChanged) OnPropertyChanged(nameof(HasMeasuredCoverAspect));
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            foreach (ParserMediaItem item in Variants) item.IsSelected = value && ReferenceEquals(item, _selectedVariant);
            OnPropertyChanged();
        }
    }

    public string ThumbnailStatus
    {
        get => _thumbnailStatus;
        set
        {
            if (string.Equals(_thumbnailStatus, value, StringComparison.Ordinal)) return;
            _thumbnailStatus = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ParserResultGroup(string entryId, IEnumerable<ParserMediaItem> variants, ParserMediaItem preferred, string displayName)
        : this(entryId, variants, preferred, displayName, fallbackThumbnailUrl: null, videoUrls: null, allowIsolatedLocalFile: false)
    {
    }

    public ParserResultGroup(
        string entryId,
        IEnumerable<ParserMediaItem> variants,
        ParserMediaItem preferred,
        string displayName,
        string? fallbackThumbnailUrl,
        ISet<string>? videoUrls,
        bool allowIsolatedLocalFile)
    {
        EntryId = entryId;
        DisplayName = string.IsNullOrWhiteSpace(displayName) ? preferred.Name : displayName;
        Variants = new ObservableCollection<ParserMediaItem>(variants);
        if (Variants.Count == 0) throw new ArgumentException("素材分组至少需要一个清晰度选项。", nameof(variants));
        _fallbackThumbnailUrl = fallbackThumbnailUrl?.Trim() ?? string.Empty;
        _videoUrls = videoUrls is not null
            ? new HashSet<string>(videoUrls, StringComparer.OrdinalIgnoreCase)
            : ParserResponseAdapter.CollectVideoUrlSet(Variants);
        _allowIsolatedLocalFile = allowIsolatedLocalFile;
        _selectedVariant = preferred;
        _isSelected = Variants.Any(item => item.IsSelected);
        _thumbnailStatus = string.IsNullOrWhiteSpace(ThumbnailUrl) ? "暂无封面" : "加载封面中…";
        foreach (ParserMediaItem item in Variants)
        {
            item.PropertyChanged += OnVariantChanged;
            item.IsSelected = _isSelected && ReferenceEquals(item, _selectedVariant);
        }
    }

    public void CommitQualitySelection()
    {
        foreach (ParserMediaItem item in Variants) item.IsSelected = _isSelected && ReferenceEquals(item, _selectedVariant);
        OnPropertyChanged(nameof(SelectedVariant));
    }

    public bool TryMarkThumbnailFailureLogged()
    {
        if (_thumbnailFailureLogged) return false;
        _thumbnailFailureLogged = true;
        return true;
    }

    private void OnVariantChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ParserMediaItem.DownloadStatus) or nameof(ParserMediaItem.Progress))
            OnPropertyChanged(nameof(CanChooseQuality));
    }

    private void OnPropertyChanged([System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
