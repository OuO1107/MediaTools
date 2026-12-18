#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using MediaTools.Services.AssetParser;

namespace MediaTools.WinUI.Pages;

public sealed partial class AssetParserPage : Page
{
    private const string ModeManual = "manual";
    private const string ModeAutomatic = "automatic";

    private static readonly HashSet<string> GenericItemNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "stodownload", "download", "media", "file", "video", "image", "audio", "untitled", "index"
    };

    private readonly ObservableCollection<ParserMediaItem> _results = new();
    private readonly ObservableCollection<ParserHistoryEntry> _history = new();
    private readonly List<ParserResultGroup> _allResultGroups = new();
    private readonly ObservableCollection<ParserResultGroup> _visibleResultGroups = new();
    private readonly Queue<QueuedLink> _pendingLinks = new();
    private readonly HashSet<string> _processingLinks = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _autoOpenedEntries = new(StringComparer.OrdinalIgnoreCase);
    private readonly DpapiParserAuthStore _authStore = new();
    private readonly ParserLocalStore _localStore = new();
    private readonly MediaParserApiClient _apiClient;
    private readonly ParserDownloadManager _downloadManager;
    private readonly DispatcherTimer _persistTimer;
    private ParserLocalData _localData = new();
    private ParserHistoryEntry? _currentEntry;
    private bool _initialized;
    private bool _queueRunning;
    private string _activeFilter = "全部";
    private string _downloadMode = ModeManual;

    public AssetParserPage()
    {
        InitializeComponent();
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
        ResultsList.ItemsSource = _visibleResultGroups;
        HistoryList.ItemsSource = _history;
        _apiClient = new MediaParserApiClient(_authStore);
        _downloadManager = new ParserDownloadManager();
        _downloadManager.Changed += OnDownloadChanged;
        _persistTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _persistTimer.Tick += async (_, _) => { _persistTimer.Stop(); await SaveStateAsync(); };
        SetFilter("全部");
        UpdateDownloadModeUi(notify: false);
        UpdateSelectionSummary();
        ActualThemeChanged += (_, _) =>
        {
            SetFilter(_activeFilter);
            UpdateDownloadModeUi(notify: false);
        };
        SizeChanged += OnPageSizeChanged;
        Loaded += OnPageLoaded;
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs args)
    {
        SideColumn.Width = new GridLength(args.NewSize.Width < 1040 ? 216 : 244);
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs args)
    {
        SetFilter(_activeFilter);
        UpdateDownloadModeUi(notify: false);
        if (!_initialized)
        {
            _initialized = true;
            await InitializeAsync();
            if (string.Equals(Environment.GetEnvironmentVariable("MEDIATOOLS_UI_CAPTURE_PAGE"), "parser-account", StringComparison.Ordinal))
                await ManageAccountAsync();
            return;
        }
        if (!global::MediaTools.Core.AppPaths.IsTestIsolationEnabled && string.IsNullOrWhiteSpace(LinksBox.Text))
            await FillFromClipboardAsync();
    }

    private async Task InitializeAsync()
    {
        try
        {
            _localData = await _localStore.LoadAsync();
            _localData.Options ??= new ParserAppOptions();
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
                _localData.Options.DownloadDirectory = Path.Combine(global::MediaTools.Core.AppPaths.TestRoot, "Downloads");
            else if (string.IsNullOrWhiteSpace(_localData.Options.DownloadDirectory))
                _localData.Options.DownloadDirectory = DefaultDownloadDirectory();

            _downloadMode = NormalizeDownloadMode(_localData.Options.DownloadMode);
            _localData.Options.DownloadMode = _downloadMode;
            UpdateDownloadModeUi(notify: false);

            foreach (ParserHistoryEntry entry in _localData.History.OrderByDescending(item => item.CreatedAt))
            {
                foreach (ParserMediaItem item in entry.MediaItems) item.IsSelected = false;
                _history.Add(entry);
            }
            SetDownloadPathText(_localData.Options.DownloadDirectory);
            OpenFolderCheckBox.IsChecked = _localData.Options.OpenFolderAfterDownload;
            UpdateHistorySummary();
            RestorePendingDownloads();
            if (!global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) await FillFromClipboardAsync();

            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
                && string.Equals(Environment.GetEnvironmentVariable("MEDIATOOLS_PARSER_DEMO"), "1", StringComparison.Ordinal))
                await ShowDemoResultAsync();
            await SaveStateAsync();
            if (string.Equals(Environment.GetEnvironmentVariable("MEDIATOOLS_UI_CAPTURE_PAGE"), "assetparser-history", StringComparison.Ordinal))
            {
                ParserHistoryCard.StartBringIntoView();
                await Task.Delay(350);
                await TestScreenshotCapture.CaptureAsync("assetparser-history");
            }
            else if (string.Equals(Environment.GetEnvironmentVariable("MEDIATOOLS_UI_CAPTURE_PAGE"), "assetparser-error", StringComparison.Ordinal))
            {
                ShowFeedback("示例解析失败：网站返回无效链接或需要登录验证。", InfoBarSeverity.Error);
                ShowAccountFeedback("账号已加密保存在本机，后续解析会自动登录。", InfoBarSeverity.Success);
                await Task.Delay(350);
                await TestScreenshotCapture.CaptureAsync("assetparser-error");
            }
            else await TestScreenshotCapture.CaptureAsync("assetparser");
        }
        catch (Exception error)
        {
            global::MediaTools.Core.Logging.AppLog.Error("AssetParser", "解析历史读取失败，路径：" + _localStore.HistoryPath, error);
            ShowFeedback(global::MediaTools.Core.AppPaths.FormatStorageError("读取本机解析历史", _localStore.HistoryPath, error), InfoBarSeverity.Warning);
        }
    }

    private static string NormalizeDownloadMode(string? raw)
        => string.Equals(raw, ModeAutomatic, StringComparison.OrdinalIgnoreCase) ? ModeAutomatic : ModeManual;

    private void OnDownloadModeButtonClick(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string mode }) return;
        string normalized = NormalizeDownloadMode(mode);
        if (string.Equals(_downloadMode, normalized, StringComparison.Ordinal))
        {
            UpdateDownloadModeUi(notify: true);
            return;
        }
        _downloadMode = normalized;
        _localData.Options.DownloadMode = normalized;
        UpdateDownloadModeUi(notify: true);
        ScheduleSave();
    }

    private void UpdateDownloadModeUi(bool notify)
    {
        bool manual = _downloadMode == ModeManual;
        ApplyModeButtonVisual(ModeManualButton, active: manual);
        ApplyModeButtonVisual(ModeAutoButton, active: !manual);
        DownloadModeBadgeText.Text = manual ? "先预览" : "自动下载";
        DownloadModeBadge.Background = StudioMotion.Brush(DownloadModeBadge, manual ? "StudioAccentSubtleBrush" : "StudioWarningSubtleBrush");
        DownloadModeBadge.BorderBrush = StudioMotion.Brush(DownloadModeBadge, manual ? "StudioAccentBorderBrush" : "StudioWarningBorderBrush");
        DownloadModeBadgeText.Foreground = StudioMotion.Brush(DownloadModeBadgeText, manual ? "StudioAccentBrush" : "StudioWarningBrush");
        DownloadModeHint.Text = manual
            ? "解析只出结果，勾选确认后再下载（推荐）"
            : "解析完成后自动按最高画质下载全部素材";
        if (notify)
        {
            MainWindow.ActiveShell?.ShowToast(manual
                ? "已切换为「先预览再下」：解析后需手动勾选确认"
                : "已切换为「自动下最高画质」：解析完成即开始下载");
        }
    }

    private static void ApplyModeButtonVisual(Button button, bool active)
    {
        button.Background = StudioMotion.Brush(button, active ? "StudioAccentBrush" : "StudioSurfaceInsetBrush");
        button.Foreground = StudioMotion.Brush(button, active ? "StudioTextOnAccentBrush" : "StudioTextPrimaryBrush");
        button.BorderBrush = StudioMotion.Brush(button, active ? "StudioAccentBrush" : "StudioBorderBrush");
    }

    private void SetDownloadPathText(string path)
    {
        DownloadPathBox.Text = path;
        ToolTipService.SetToolTip(DownloadPathBox, path);
    }

    private void RestorePendingDownloads()
    {
        foreach (ParserHistoryEntry entry in _localData.History)
        {
            bool hasPendingItems = false;
            foreach (ParserMediaItem item in entry.MediaItems)
            {
                if (item.DownloadStatus is not (ParserDownloadStatus.Queued or ParserDownloadStatus.Downloading or ParserDownloadStatus.Paused)) continue;
                hasPendingItems = true;
                if (item.DownloadStatus != ParserDownloadStatus.Paused)
                {
                    item.DownloadStatus = ParserDownloadStatus.Queued;
                    item.ErrorMessage = string.Empty;
                }
                if (item.DownloadStatus == ParserDownloadStatus.Queued)
                    _downloadManager.Enqueue(CreateDownloadRequest(entry, item));
            }
            if (hasPendingItems && _currentEntry is null)
            {
                _currentEntry = entry;
                _results.Clear();
                foreach (ParserMediaItem item in entry.MediaItems) _results.Add(item);
                CurrentTitle.Text = entry.Title;
                CurrentSummary.Text = "已恢复未完成下载";
                BuildResultGroups(entry);
                DisplayResult(entry, string.Empty);
            }
            UpdateEntryDownloadSummary(entry);
        }
    }

    private async Task FillFromClipboardAsync()
    {
        try
        {
            DataPackageView clipboard = Clipboard.GetContent();
            if (!clipboard.Contains(StandardDataFormats.Text)) return;
            string text = await clipboard.GetTextAsync();
            string[] links = ExtractLinks(text).Where(IsWebLink).ToArray();
            if (links.Length > 0) LinksBox.Text = string.Join(Environment.NewLine, links);
        }
        catch (Exception) { }
    }

    private void OnParseClick(object sender, RoutedEventArgs args)
    {
        string[] links = ExtractLinks(LinksBox.Text);
        if (links.Length == 0)
        {
            ShowFeedback("请先粘贴一个或多个链接。", InfoBarSeverity.Warning);
            return;
        }

        bool startingNewBatch = !_queueRunning && _pendingLinks.Count == 0;
        if (startingNewBatch)
        {
            _results.Clear();
            _allResultGroups.Clear();
            _visibleResultGroups.Clear();
            _currentEntry = null;
            CurrentTitle.Text = "正在解析…";
            CurrentSummary.Text = string.Empty;
            SetEmptyResults("正在获取解析结果…");
            UpdateFilterCounts();
            UpdateSelectionSummary();
        }

        int enqueued = 0;
        foreach (string link in links)
        {
            if (!IsWebLink(link))
            {
                ShowFeedback("链接格式不正确，请使用 http:// 或 https:// 链接。", InfoBarSeverity.Warning);
                continue;
            }
            string key = NormalizeLink(link);
            if (!_processingLinks.Add(key))
            {
                MainWindow.ActiveShell?.ShowToast("该链接正在处理中，请稍候");
                continue;
            }
            _pendingLinks.Enqueue(new QueuedLink(link.Trim(), key));
            enqueued++;
        }

        if (enqueued == 0) return;
        ParserFeedback.IsOpen = false;
        global::MediaTools.Core.Logging.AppLog.Info("AssetParser", $"开始解析 {enqueued} 条链接；当前模式={_downloadMode}。");
        _ = ProcessParseQueueAsync();
    }

    private async Task ProcessParseQueueAsync()
    {
        if (_queueRunning) return;
        _queueRunning = true;
        QueueProgress.IsActive = true;
        try
        {
            while (_pendingLinks.Count > 0)
            {
                QueuedLink queued = _pendingLinks.Dequeue();
                UpdateQueueStatus(queued.Link);
                var entry = new ParserHistoryEntry
                {
                    OriginalLink = queued.Link,
                    CreatedAt = DateTimeOffset.Now,
                    Status = "解析中",
                    Summary = "正在请求解析服务",
                    DownloadStatus = "待下载"
                };
                try
                {
                    ParserParseResult result = await _apiClient.ParseAsync(queued.Link);
                    global::MediaTools.Core.Logging.AppLog.Info("AssetParser", $"解析完成，素材数={result.MediaItems.Count}，模式={_downloadMode}。");
                    entry.Title = string.IsNullOrWhiteSpace(result.Title) ? GetLinkDisplayName(queued.Link) : result.Title;
                    entry.Text = result.Text;
                    entry.MediaItems = result.MediaItems;
                    entry.Status = result.IsEmpty ? "结果为空" : "解析完成";
                    entry.Summary = result.IsEmpty ? "结果为空，网站没有返回可用素材或文案。" : result.Summary;
                    _localData.History.Insert(0, entry);
                    _history.Insert(0, entry);
                    _currentEntry = entry;
                    _results.Clear();
                    foreach (ParserMediaItem item in result.MediaItems) _results.Add(item);
                    DisplayResult(entry, result.AdditionalInfo, result.UsedImageFallback, result.FallbackReason);
                    ApplyDownloadMode(entry);
                    await SaveStateAsync();
                }
                catch (ParserAuthenticationException error)
                {
                    LogParseFailure("登录", error);
                    AddFailedHistory(entry, "登录失败", error.Message);
                }
                catch (ParserApiException error)
                {
                    LogParseFailure("解析服务", error);
                    AddFailedHistory(entry, "解析失败", error.Message);
                }
                catch (HttpRequestException error)
                {
                    LogParseFailure("网络", error);
                    AddFailedHistory(entry, "网络异常", "网络异常，请检查连接后点击重新解析。");
                }
                catch (OperationCanceledException error)
                {
                    LogParseFailure("超时或取消", error);
                    AddFailedHistory(entry, "解析失败", "请求超时或已取消，请稍后重试。");
                }
                catch (Exception error)
                {
                    LogParseFailure("未知", error);
                    AddFailedHistory(entry, "解析失败", "解析暂时失败，请稍后重试。");
                }
                finally
                {
                    _processingLinks.Remove(queued.Key);
                    UpdateQueueStatus(null);
                }
            }
        }
        finally
        {
            _queueRunning = false;
            QueueProgress.IsActive = false;
            UpdateQueueStatus(null);
        }

        if (_pendingLinks.Count > 0) _ = ProcessParseQueueAsync();
    }

    private void AddFailedHistory(ParserHistoryEntry entry, string status, string message)
    {
        entry.Title = GetLinkDisplayName(entry.OriginalLink);
        entry.Status = status;
        entry.Summary = message;
        entry.DownloadStatus = "未下载";
        _localData.History.Insert(0, entry);
        _history.Insert(0, entry);
        _currentEntry = entry;
        _results.Clear();
        _allResultGroups.Clear();
        _visibleResultGroups.Clear();
        CurrentTitle.Text = entry.Title;
        CurrentSummary.Text = status;
        FallbackBadge.Visibility = Visibility.Collapsed;
        SetEmptyResults("解析失败，修正链接后可重新解析。");
        UpdateFilterCounts();
        UpdateSelectionSummary();
        UpdateHistorySummary();
        ShowFeedback(message, InfoBarSeverity.Error);
        _ = SaveStateAsync();
    }

    private void ApplyDownloadMode(ParserHistoryEntry entry)
    {
        foreach (ParserMediaItem item in entry.MediaItems) item.IsSelected = false;
        BuildResultGroups(entry);
        if (entry.MediaItems.Count == 0)
            SetEmptyResults("网站没有返回可展示的素材。");
        else
            ShowResultsGrid();

        if (_downloadMode == ModeAutomatic && _allResultGroups.Count > 0)
        {
            foreach (ParserResultGroup group in _allResultGroups) group.IsSelected = true;
            ParserMediaItem[] autoTargets = _allResultGroups.Select(group => group.SelectedVariant).ToArray();
            global::MediaTools.Core.Logging.AppLog.Info("AssetParser", $"自动下载模式已触发，素材数={autoTargets.Length}。");
            QueueDownloads(entry, autoTargets);
            MainWindow.ActiveShell?.ShowToast($"已自动加入下载队列（{autoTargets.Length} 项）");
        }
        UpdateSelectionSummary();
        UpdateHistorySummary();
    }

    private static int GetQualityScore(ParserMediaItem item)
    {
        Match match = Regex.Match(item.Quality, @"(?<number>\d+(?:\.\d+)?)\s*(?<unit>[KkPp]?)");
        if (!match.Success) return 0;
        if (!double.TryParse(match.Groups["number"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)) return 0;
        string unit = match.Groups["unit"].Value;
        if (unit.Equals("K", StringComparison.OrdinalIgnoreCase)) value *= 1000;
        return (int)Math.Clamp(Math.Round(value), 0, int.MaxValue);
    }

    private static double GetBitrateScore(ParserMediaItem item)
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

    private void DisplayResult(ParserHistoryEntry entry, string additionalInfo, bool usedImageFallback = false, string fallbackReason = "")
    {
        CurrentTitle.Text = entry.Title;
        CurrentSummary.Text = entry.Summary;
        FallbackBadge.Visibility = usedImageFallback ? Visibility.Visible : Visibility.Collapsed;
        if (usedImageFallback)
        {
            FallbackBadgeText.Text = string.IsNullOrWhiteSpace(fallbackReason) ? "已自动切图片接口" : "已自动切图片结果";
            ToolTipService.SetToolTip(FallbackBadge, string.IsNullOrWhiteSpace(fallbackReason) ? "视频接口返回失败或无视频，已自动改用图片结果。" : fallbackReason);
        }
        CaptionText.Text = entry.Text;
        CaptionPanel.Visibility = string.IsNullOrWhiteSpace(entry.Text) ? Visibility.Collapsed : Visibility.Visible;
        CopyTextButton.IsEnabled = !string.IsNullOrWhiteSpace(entry.Text);
        SaveTextButton.IsEnabled = !string.IsNullOrWhiteSpace(entry.Text);
        ExtraInfoText.Text = additionalInfo;
        ToolTipService.SetToolTip(ExtraInfoText, additionalInfo);
        ExtraInfoPanel.Visibility = string.IsNullOrWhiteSpace(additionalInfo) ? Visibility.Collapsed : Visibility.Visible;
        if (entry.MediaItems.Count == 0)
            SetEmptyResults("网站没有返回可展示的素材。");
        else
            ShowResultsGrid();
        UpdateHistorySummary();
    }

    private void SetEmptyResults(string message)
    {
        EmptyResults.Text = message;
        EmptyResultsPanel.Visibility = Visibility.Visible;
        ResultsList.Visibility = Visibility.Collapsed;
    }

    private void ShowResultsGrid()
    {
        EmptyResultsPanel.Visibility = Visibility.Collapsed;
        ResultsList.Visibility = Visibility.Visible;
    }

    private async Task DownloadSelectedAsync()
    {
        ParserMediaItem[] selected = _currentEntry?.MediaItems.Where(item => item.IsSelected).ToArray() ?? Array.Empty<ParserMediaItem>();
        if (selected.Length == 0)
        {
            MainWindow.ActiveShell?.ShowToast("先勾选要下载的素材");
            return;
        }
        global::MediaTools.Core.Logging.AppLog.Info("AssetParser", $"用户确认下载已选素材，数量={selected.Length}。");
        QueueDownloads(_currentEntry!, selected);
        await SaveStateAsync();
    }

    private void QueueDownloads(ParserHistoryEntry entry, IEnumerable<ParserMediaItem> items)
    {
        foreach (ParserMediaItem item in items)
        {
            if (item.DownloadStatus is ParserDownloadStatus.Queued or ParserDownloadStatus.Downloading)
            {
                item.ErrorMessage = "该素材正在下载。";
                continue;
            }
            item.ErrorMessage = string.Empty;
            item.Progress = 0;
            item.DownloadStatus = ParserDownloadStatus.Queued;
            if (!_downloadManager.Enqueue(CreateDownloadRequest(entry, item)))
            {
                item.ErrorMessage = "该素材正在下载。";
                continue;
            }
        }
        entry.DownloadStatus = SummarizeDownloadStatus(entry.MediaItems);
        UpdateHistorySummary();
        ScheduleSave();
    }

    private ParserDownloadRequest CreateDownloadRequest(ParserHistoryEntry entry, ParserMediaItem item)
    {
        string safeItemName = BuildDescriptiveItemName(entry, item);
        string safeFormat = ResolveFallbackFormat(item);
        return new ParserDownloadRequest
        {
            EntryId = entry.Id,
            ItemId = item.Id,
            Url = item.Url,
            OriginalLink = entry.OriginalLink,
            Title = entry.Title,
            ItemName = safeItemName,
            Type = item.Type,
            Format = safeFormat,
            DownloadDirectory = _localData.Options.DownloadDirectory
        };
    }

    private static string BuildDescriptiveItemName(ParserHistoryEntry entry, ParserMediaItem item)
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

    private static string ResolveFallbackFormat(ParserMediaItem item)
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

    private void OnDownloadChanged(object? sender, ParserDownloadUpdateEventArgs args)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            ParserHistoryEntry? entry = _localData.History.FirstOrDefault(record => record.Id == args.EntryId);
            ParserMediaItem? item = entry?.MediaItems.FirstOrDefault(media => media.Id == args.ItemId);
            if (entry is null || item is null) return;
            item.DownloadStatus = args.Status;
            if (args.Progress >= 0) item.Progress = args.Progress;
            if (!string.IsNullOrWhiteSpace(args.LocalPath)) item.LocalPath = args.LocalPath;
            if (!string.IsNullOrWhiteSpace(args.ErrorMessage)) item.ErrorMessage = args.ErrorMessage;
            if (args.Status == ParserDownloadStatus.Completed) entry.LocalPath = args.LocalPath;
            entry.DownloadStatus = SummarizeDownloadStatus(entry.MediaItems);
            UpdateHistorySummary();
            UpdateSelectionSummary();
            if (args.Status == ParserDownloadStatus.Completed && _localData.Options.OpenFolderAfterDownload
                && entry.MediaItems.Count > 0
                && entry.MediaItems.All(media => media.DownloadStatus == ParserDownloadStatus.Completed)
                && _autoOpenedEntries.Add(entry.Id))
                OpenContainingFolder(args.LocalPath);
            if (args.Status is ParserDownloadStatus.Completed or ParserDownloadStatus.Failed or ParserDownloadStatus.Paused or ParserDownloadStatus.Cancelled)
                _ = SaveStateAsync();
            else ScheduleSave();
        });
    }

    private static string SummarizeDownloadStatus(IEnumerable<ParserMediaItem> items)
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

    private void UpdateEntryDownloadSummary(ParserHistoryEntry entry)
        => entry.DownloadStatus = SummarizeDownloadStatus(entry.MediaItems);

    private void OnResumeDownload(object sender, RoutedEventArgs args)
    {
        if (GetItem(sender) is ParserMediaItem item && FindEntry(item) is ParserHistoryEntry entry)
        {
            item.DownloadStatus = ParserDownloadStatus.Queued;
            item.ErrorMessage = string.Empty;
            _downloadManager.Enqueue(CreateDownloadRequest(entry, item));
        }
    }

    private void OnDownloadOne(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement element || element.DataContext is not ParserResultGroup group
            || FindEntry(group.SelectedVariant) is not ParserHistoryEntry entry) return;
        group.IsSelected = true;
        ParserMediaItem item = group.SelectedVariant;
        if (item.DownloadStatus == ParserDownloadStatus.Downloading)
            _downloadManager.Pause(entry.Id, item.Id);
        else if (item.DownloadStatus == ParserDownloadStatus.Paused)
            OnResumeDownload(element, args);
        else if (item.DownloadStatus == ParserDownloadStatus.Queued)
            MainWindow.ActiveShell?.ShowToast("该素材已在下载队列中");
        else
        {
            global::MediaTools.Core.Logging.AppLog.Info("AssetParser", $"用户确认下载单项素材，资源ID={item.Id}。");
            QueueDownloads(entry, new[] { item });
        }
        UpdateSelectionSummary();
    }

    private void OnCopyMediaLink(object sender, RoutedEventArgs args)
    {
        if (GetItem(sender) is not ParserMediaItem item || string.IsNullOrWhiteSpace(item.Url)) return;
        var package = new DataPackage();
        package.SetText(item.Url);
        Clipboard.SetContent(package);
        MainWindow.ActiveShell?.ShowToast("素材链接已复制");
    }

    private void OnCancelDownload(object sender, RoutedEventArgs args)
    {
        if (GetItem(sender) is ParserMediaItem item && FindEntry(item) is ParserHistoryEntry entry)
            _downloadManager.Cancel(CreateDownloadRequest(entry, item));
    }

    private static ParserMediaItem? GetItem(object sender)
    {
        if (sender is not FrameworkElement element) return null;
        if (element.Tag is ParserMediaItem tagged) return tagged;
        return element.DataContext switch
        {
            ParserMediaItem item => item,
            ParserResultGroup group => group.SelectedVariant,
            _ => null
        };
    }

    private ParserHistoryEntry? FindEntry(ParserMediaItem item)
        => _localData.History.FirstOrDefault(entry => entry.MediaItems.Contains(item));

    private void OnClearInput(object sender, RoutedEventArgs args) => LinksBox.Text = string.Empty;

    private async void OnPasteClick(object sender, RoutedEventArgs args) => await FillFromClipboardAsync();

    private void OnFilterClick(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: string filter }) SetFilter(filter);
    }

    private void OnResultSelectionChanged(object sender, RoutedEventArgs args)
    {
        if (sender is CheckBox { DataContext: ParserResultGroup group } checkbox)
            group.IsSelected = checkbox.IsChecked == true;
        UpdateSelectionSummary();
    }

    private void OnQualitySelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_initialized || sender is not ComboBox { DataContext: ParserResultGroup group }) return;
        group.CommitQualitySelection();
        if (sender is DependencyObject element)
        {
            if (FindCardChild<ProgressBar>(element) is ProgressBar bar)
            {
                DetachProgressBinding(bar);
                AttachProgressBinding(bar);
            }
            if (FindCardChildByTag<TextBlock>(element, "item-error-text") is TextBlock errorText)
            {
                DetachErrorBinding(errorText);
                AttachErrorBinding(errorText);
            }
            if (FindCardChild<Button>(element, "ParserMediaCancel") is Button cancel)
            {
                DetachCancelBinding(cancel);
                AttachCancelBinding(cancel);
            }
        }
        UpdateSelectionSummary();
    }

    private void OnSelectAllClick(object sender, RoutedEventArgs args) => SelectGroups(_ => true);
    private void OnSelectVideosClick(object sender, RoutedEventArgs args) => SelectGroups(group => group.Type == "视频");
    private void OnSelectImagesClick(object sender, RoutedEventArgs args) => SelectGroups(group => group.Type == "图片");
    private void OnClearSelectionClick(object sender, RoutedEventArgs args) => SelectGroups(_ => false);

    private void OnOpenFolderSettingChanged(object sender, RoutedEventArgs args)
    {
        if (!_initialized) return;
        _localData.Options.OpenFolderAfterDownload = OpenFolderCheckBox.IsChecked == true;
        ScheduleSave();
    }

    private async void OnChooseDownloadDirectory(object sender, RoutedEventArgs args)
    {
        MainWindow? window = MainWindow.ActiveShell;
        if (window is null) return;
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.Downloads };
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(window));
        global::Windows.Storage.StorageFolder? folder = await picker.PickSingleFolderAsync();
        if (folder is null) return;
        _localData.Options.DownloadDirectory = folder.Path;
        SetDownloadPathText(folder.Path);
        await SaveStateAsync();
    }

    private void OnDownloadSelected(object sender, RoutedEventArgs args) => _ = DownloadSelectedAsync();

    private async void OnManageParserAccount(object sender, RoutedEventArgs args) => await ManageAccountAsync();

    private async Task ManageAccountAsync()
    {
        try
        {
            bool saved = await ParserAccountDialog.ShowAsync(XamlRoot, ActualTheme, _authStore, _apiClient);
            if (saved)
            {
                global::MediaTools.Core.Logging.AppLog.Info("AssetParser", "账号凭据已通过本机保护存储保存，路径：" + _authStore.ActivePath);
                string message = _authStore.FallbackNotice is not null
                    ? $"账号已加密保存至备用目录（{_authStore.ActivePath}），后续解析会自动登录。"
                    : $"账号已加密保存在本机（{_authStore.ActivePath}），后续解析会自动登录。";
                ShowAccountFeedback(message, InfoBarSeverity.Success);
            }
        }
        catch (Exception error)
        {
            global::MediaTools.Core.Logging.AppLog.Warn("AssetParser", $"账号管理失败，路径：{_authStore.ActivePath}，HRESULT=0x{error.HResult:X8}。", error);
            string detail = error is IOException or UnauthorizedAccessException
                ? (error is IOException && error.InnerException is AggregateException
                    ? error.Message
                    : global::MediaTools.Core.AppPaths.FormatStorageError("保存账号", _authStore.ActivePath, error))
                : "账号管理失败，请检查填写内容后重试。";
            ShowAccountFeedback(detail, InfoBarSeverity.Error);
        }
    }

    private async void OnCopyText(object sender, RoutedEventArgs args)
    {
        if (_currentEntry is null || string.IsNullOrWhiteSpace(_currentEntry.Text)) return;
        var package = new DataPackage();
        package.SetText(_currentEntry.Text);
        Clipboard.SetContent(package);
        MainWindow.ActiveShell?.ShowToast("文案已复制");
        await Task.CompletedTask;
    }

    private async void OnSaveText(object sender, RoutedEventArgs args)
    {
        if (_currentEntry is null || string.IsNullOrWhiteSpace(_currentEntry.Text)) return;
        try
        {
            Directory.CreateDirectory(_localData.Options.DownloadDirectory);
            string baseName = SanitizeTextFileName(_currentEntry.Title);
            string path = FindUniqueTextPath(_localData.Options.DownloadDirectory, baseName);
            await File.WriteAllTextAsync(path, _currentEntry.Text, new System.Text.UTF8Encoding(false));
            MainWindow.ActiveShell?.ShowToast("文案已保存：" + Path.GetFileName(path));
        }
        catch (Exception)
        {
            ShowFeedback("文案保存失败，请检查下载目录权限。", InfoBarSeverity.Error);
        }
    }

    private async void OnReparseHistory(object sender, RoutedEventArgs args)
    {
        if (GetHistoryId(sender) is not string id) return;
        ParserHistoryEntry? entry = _localData.History.FirstOrDefault(record => record.Id == id);
        if (entry is null) return;
        LinksBox.Text = entry.OriginalLink;
        OnParseClick(sender, args);
        await Task.CompletedTask;
    }

    private async void OnRedownloadHistory(object sender, RoutedEventArgs args)
    {
        if (GetHistoryId(sender) is not string id) return;
        ParserHistoryEntry? entry = _localData.History.FirstOrDefault(record => record.Id == id);
        if (entry is null || entry.MediaItems.Count == 0)
        {
            MainWindow.ActiveShell?.ShowToast("这条历史记录没有可重新下载的素材");
            return;
        }
        _currentEntry = entry;
        _results.Clear();
        foreach (ParserMediaItem media in entry.MediaItems)
        {
            media.IsSelected = false;
            _results.Add(media);
        }
        BuildResultGroups(entry);
        foreach (ParserResultGroup group in _allResultGroups) group.IsSelected = true;
        DisplayResult(entry, string.Empty);
        ParserMediaItem[] selected = _allResultGroups.Select(group => group.SelectedVariant).ToArray();
        global::MediaTools.Core.Logging.AppLog.Info("AssetParser", $"用户从历史记录确认重下载，素材数={selected.Length}。");
        QueueDownloads(entry, selected);
        UpdateSelectionSummary();
        await SaveStateAsync();
    }

    private async void OnDeleteHistory(object sender, RoutedEventArgs args)
    {
        if (GetHistoryId(sender) is not string id) return;
        ParserHistoryEntry? entry = _localData.History.FirstOrDefault(record => record.Id == id);
        if (entry is null) return;
        _downloadManager.CancelEntry(entry.Id);
        foreach (ParserMediaItem item in entry.MediaItems)
            _downloadManager.Cancel(CreateDownloadRequest(entry, item));
        _localData.History.Remove(entry);
        _history.Remove(entry);
        foreach (ParserMediaItem item in entry.MediaItems) _results.Remove(item);
        if (ReferenceEquals(_currentEntry, entry))
        {
            _currentEntry = _localData.History.FirstOrDefault(record => record.MediaItems.Any(item => item.DownloadStatus is ParserDownloadStatus.Queued or ParserDownloadStatus.Downloading or ParserDownloadStatus.Paused));
            if (_currentEntry is null)
            {
                _results.Clear();
                _allResultGroups.Clear();
                _visibleResultGroups.Clear();
                CurrentTitle.Text = "尚无解析结果";
                CurrentSummary.Text = string.Empty;
                SetEmptyResults("粘贴链接并点击「解析链接」，素材将显示在这里。");
            }
            else
            {
                _results.Clear();
                foreach (ParserMediaItem item in _currentEntry.MediaItems) _results.Add(item);
                BuildResultGroups(_currentEntry);
                DisplayResult(_currentEntry, string.Empty);
            }
        }
        else if (_currentEntry is not null) BuildResultGroups(_currentEntry);
        UpdateFilterCounts();
        UpdateSelectionSummary();
        UpdateHistorySummary();
        await SaveStateAsync();
    }

    private async void OnRefreshHistory(object sender, RoutedEventArgs args)
    {
        try
        {
            ParserLocalData latest = await _localStore.LoadAsync();
            foreach (ParserHistoryEntry entry in latest.History)
            {
                if (_localData.History.Any(current => current.Id == entry.Id)) continue;
                _localData.History.Add(entry);
                _history.Add(entry);
            }
            UpdateHistorySummary();
        }
        catch (Exception) { ShowFeedback("刷新解析历史失败。", InfoBarSeverity.Warning); }
    }

    private static string? GetHistoryId(object sender) => (sender as FrameworkElement)?.Tag as string;

    private void OnThumbnailLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is Image image) LoadThumbnail(image);
    }

    private void OnThumbnailDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is Image image) LoadThumbnail(image);
    }

    private void LoadThumbnail(Image image)
    {
        if (image.DataContext is not ParserResultGroup group) return;
        image.Visibility = Visibility.Collapsed;
        image.Source = null;
        string thumbnail = group.ThumbnailUrl;
        image.Tag = thumbnail;

        if (string.IsNullOrWhiteSpace(thumbnail))
        {
            group.ThumbnailStatus = "接口未提供封面";
            ShowThumbnailPlaceholder(image, group.TypeGlyph, group.ThumbnailStatus);
            if (group.TryMarkThumbnailFailureLogged())
                global::MediaTools.Core.Logging.AppLog.Warn("AssetParser", $"缩略图缺失，资源ID={group.SelectedVariant.Id}。");
            return;
        }
        if (!Uri.TryCreate(thumbnail, UriKind.Absolute, out Uri? uri))
        {
            group.ThumbnailStatus = "封面地址无效";
            ShowThumbnailPlaceholder(image, group.TypeGlyph, group.ThumbnailStatus);
            if (group.TryMarkThumbnailFailureLogged())
                global::MediaTools.Core.Logging.AppLog.Warn("AssetParser", $"缩略图地址无效，资源ID={group.SelectedVariant.Id}。");
            return;
        }
        bool remote = uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;
        bool isolatedFile = uri.IsFile && global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
            && global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(uri.LocalPath) && File.Exists(uri.LocalPath);
        if (!remote && !isolatedFile)
        {
            group.ThumbnailStatus = "封面协议不支持";
            ShowThumbnailPlaceholder(image, group.TypeGlyph, group.ThumbnailStatus);
            if (group.TryMarkThumbnailFailureLogged())
                global::MediaTools.Core.Logging.AppLog.Warn("AssetParser", $"缩略图协议不受支持，资源ID={group.SelectedVariant.Id}。");
            return;
        }

        group.ThumbnailStatus = "加载封面中…";
        ShowThumbnailPlaceholder(image, group.TypeGlyph, group.ThumbnailStatus);
        try
        {
            image.Source = new BitmapImage(uri) { DecodePixelWidth = 480 };
        }
        catch (Exception error)
        {
            group.ThumbnailStatus = "封面加载失败：地址不可用";
            if (group.TryMarkThumbnailFailureLogged())
                global::MediaTools.Core.Logging.AppLog.Warn("AssetParser", $"缩略图加载失败，资源ID={group.SelectedVariant.Id}，HRESULT=0x{error.HResult:X8}。");
            ShowThumbnailPlaceholder(image, group.TypeGlyph, group.ThumbnailStatus);
        }
    }

    private void OnThumbnailOpened(object sender, RoutedEventArgs args)
    {
        if (sender is not Image image || image.DataContext is not ParserResultGroup group) return;
        if (!string.Equals(image.Tag as string, group.ThumbnailUrl, StringComparison.Ordinal)) return;
        image.Visibility = Visibility.Visible;
        group.ThumbnailStatus = string.Empty;
        ShowThumbnailPlaceholder(image, group.TypeGlyph, string.Empty, collapsed: true);
    }

    private void OnThumbnailFailed(object sender, ExceptionRoutedEventArgs args)
    {
        if (sender is not Image image || image.DataContext is not ParserResultGroup group) return;
        if (!string.Equals(image.Tag as string, group.ThumbnailUrl, StringComparison.Ordinal)) return;
        image.Visibility = Visibility.Collapsed;
        string reason = string.IsNullOrWhiteSpace(args.ErrorMessage) ? "网络或地址不可用" : "网络或防盗链限制";
        group.ThumbnailStatus = "封面加载失败：" + reason;
        if (group.TryMarkThumbnailFailureLogged())
            global::MediaTools.Core.Logging.AppLog.Warn("AssetParser", $"缩略图加载失败，资源ID={group.SelectedVariant.Id}。");
        ShowThumbnailPlaceholder(image, group.TypeGlyph, group.ThumbnailStatus);
    }

    private void OnItemProgressLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is ProgressBar bar) AttachProgressBinding(bar);
    }

    private void OnItemProgressDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is ProgressBar bar) AttachProgressBinding(bar);
    }

    private void OnItemProgressUnloaded(object sender, RoutedEventArgs args)
    {
        if (sender is ProgressBar bar) DetachProgressBinding(bar);
    }

    private void OnItemErrorLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is TextBlock block) AttachErrorBinding(block);
    }

    private void OnItemErrorDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is TextBlock block) AttachErrorBinding(block);
    }

    private void OnItemErrorUnloaded(object sender, RoutedEventArgs args)
    {
        if (sender is TextBlock block) DetachErrorBinding(block);
    }

    private static void AttachErrorBinding(TextBlock block)
    {
        DetachErrorBinding(block);
        if (block.DataContext is not ParserResultGroup group) return;
        ParserMediaItem item = group.SelectedVariant;
        void Sync()
        {
            string msg = item.ErrorMessage ?? string.Empty;
            block.Text = msg;
            ToolTipService.SetToolTip(block, string.IsNullOrWhiteSpace(msg) ? null : msg);
            block.Visibility = string.IsNullOrWhiteSpace(msg) ? Visibility.Collapsed : Visibility.Visible;
        }
        PropertyChangedEventHandler handler = (_, change) =>
        {
            if (change.PropertyName is nameof(ParserMediaItem.ErrorMessage) or nameof(ParserMediaItem.HasErrorMessage))
                Sync();
        };
        item.PropertyChanged += handler;
        block.Tag = new ErrorBinding(item, handler);
        Sync();
    }

    private static void DetachErrorBinding(TextBlock block)
    {
        if (block.Tag is ErrorBinding binding)
        {
            binding.Item.PropertyChanged -= binding.Handler;
            block.Tag = "item-error-text";
        }
    }

    private static void AttachProgressBinding(ProgressBar bar)
    {
        DetachProgressBinding(bar);
        if (bar.DataContext is not ParserResultGroup group) return;
        ParserMediaItem item = group.SelectedVariant;
        PropertyChangedEventHandler handler = (_, change) =>
        {
            if (change.PropertyName is nameof(ParserMediaItem.Progress) or nameof(ParserMediaItem.IsProgressVisible))
            {
                bar.Value = item.Progress;
                bar.Visibility = item.IsProgressVisible ? Visibility.Visible : Visibility.Collapsed;
            }
        };
        item.PropertyChanged += handler;
        bar.Tag = new ProgressBinding(item, handler);
        bar.Value = item.Progress;
        bar.Visibility = item.IsProgressVisible ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void DetachProgressBinding(ProgressBar bar)
    {
        if (bar.Tag is ProgressBinding binding)
        {
            binding.Item.PropertyChanged -= binding.Handler;
            bar.Tag = null;
        }
    }

    private void OnCancelButtonLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is Button button) AttachCancelBinding(button);
    }

    private void OnCancelButtonDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is Button button) AttachCancelBinding(button);
    }

    private void OnCancelButtonUnloaded(object sender, RoutedEventArgs args)
    {
        if (sender is Button button) DetachCancelBinding(button);
    }

    private static void AttachCancelBinding(Button button)
    {
        DetachCancelBinding(button);
        if (button.DataContext is not ParserResultGroup group) return;
        ParserMediaItem item = group.SelectedVariant;
        PropertyChangedEventHandler handler = (_, change) =>
        {
            if (change.PropertyName is nameof(ParserMediaItem.CanCancel) or nameof(ParserMediaItem.DownloadStatus))
                button.Visibility = item.CanCancel ? Visibility.Visible : Visibility.Collapsed;
        };
        item.PropertyChanged += handler;
        button.Tag = new CancelBinding(item, handler);
        button.Visibility = item.CanCancel ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void DetachCancelBinding(Button button)
    {
        if (button.Tag is CancelBinding binding)
        {
            binding.Item.PropertyChanged -= binding.Handler;
            button.Tag = binding.Item;
        }
    }

    private void UpdateQueueStatus(string? current)
    {
        QueueProgress.IsActive = _queueRunning || _pendingLinks.Count > 0;
        if (_queueRunning)
            QueueStatus.Text = _pendingLinks.Count == 0 ? "正在解析：" + GetLinkDisplayName(current ?? string.Empty) : $"正在解析，余 {_pendingLinks.Count} 条";
        else if (_pendingLinks.Count > 0) QueueStatus.Text = $"排队中：{_pendingLinks.Count} 条";
        else QueueStatus.Text = "准备就绪";
    }

    private void UpdateHistorySummary()
    {
        HistoryCount.Text = _history.Count == 0 ? string.Empty : $"{_history.Count} 条";
        EmptyHistory.Visibility = _history.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        HistoryList.Visibility = _history.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void BuildResultGroups(ParserHistoryEntry entry)
    {
        _allResultGroups.Clear();
        int ordinal = 0;
        foreach (IGrouping<string, ParserMediaItem> group in entry.MediaItems.GroupBy(item =>
            item.Type + ":" + (string.IsNullOrWhiteSpace(item.GroupKey) ? item.Id : item.GroupKey)))
        {
            ordinal++;
            List<ParserMediaItem> variants = group.ToList();
            ParserMediaItem preferred = variants.OrderByDescending(GetQualityScore)
                .ThenByDescending(GetBitrateScore).First();
            string displayName = ResolveGroupDisplayName(entry, preferred, ordinal);
            _allResultGroups.Add(new ParserResultGroup(entry.Id, variants, preferred, displayName));
        }
        UpdateFilterCounts();
        RefreshVisibleResultGroups();
        UpdateSelectionSummary();
    }

    private static string ResolveGroupDisplayName(ParserHistoryEntry entry, ParserMediaItem item, int ordinal)
    {
        string raw = (item.Name ?? string.Empty).Trim();
        string stem = Path.GetFileNameWithoutExtension(raw).Trim();
        bool generic = string.IsNullOrWhiteSpace(stem) || GenericItemNames.Contains(stem);
        int duplicates = entry.MediaItems.Count(other =>
            string.Equals(other.Name, item.Name, StringComparison.OrdinalIgnoreCase));
        if (!generic && duplicates <= 1) return raw;
        return $"{item.Type} {ordinal}";
    }

    private void SetFilter(string filter)
    {
        _activeFilter = filter;
        foreach (Button button in new[] { AllFilterButton, ImageFilterButton, VideoFilterButton, AudioFilterButton })
        {
            bool active = string.Equals(button.Tag as string, filter, StringComparison.Ordinal);
            button.Background = StudioMotion.Brush(button, active ? "StudioAccentBrush" : "StudioSurfaceInsetBrush");
            button.Foreground = StudioMotion.Brush(button, active ? "StudioTextOnAccentBrush" : "StudioTextPrimaryBrush");
            button.BorderBrush = StudioMotion.Brush(button, active ? "StudioAccentBrush" : "StudioBorderBrush");
        }
        RefreshVisibleResultGroups();
    }

    private void UpdateFilterCounts()
    {
        AllFilterButton.Content = $"全部 {_allResultGroups.Count}";
        ImageFilterButton.Content = $"图片 {_allResultGroups.Count(group => group.Type == "图片")}";
        VideoFilterButton.Content = $"视频 {_allResultGroups.Count(group => group.Type == "视频")}";
        AudioFilterButton.Content = $"音频 {_allResultGroups.Count(group => group.Type == "音频")}";
    }

    private void RefreshVisibleResultGroups()
    {
        _visibleResultGroups.Clear();
        foreach (ParserResultGroup group in _allResultGroups.Where(item =>
            _activeFilter == "全部" || string.Equals(item.Type, _activeFilter, StringComparison.Ordinal)))
            _visibleResultGroups.Add(group);
    }

    private void SelectGroups(Func<ParserResultGroup, bool> predicate)
    {
        foreach (ParserResultGroup group in _allResultGroups) group.IsSelected = predicate(group);
        UpdateSelectionSummary();
    }

    private void UpdateSelectionSummary()
    {
        int selected = _allResultGroups.Count(group => group.IsSelected);
        SelectionSummary.Text = selected == 0
            ? "已选 0 项 · 默认最高画质"
            : $"已选 {selected} 项 · 点击右上按钮开始下载";
        DownloadSelectedButton.Content = $"下载已选 ({selected})";
        DownloadSelectedButton.IsEnabled = selected > 0 && _currentEntry is not null;
    }

    private void LogParseFailure(string category, Exception error)
        => global::MediaTools.Core.Logging.AppLog.Warn("AssetParser",
            $"解析失败，类别={category}，异常={error.GetType().Name}，HRESULT=0x{error.HResult:X8}。");

    private static void ShowThumbnailPlaceholder(Image image, string glyph, string message, bool collapsed = false)
    {
        if (VisualTreeHelper.GetParent(image) is not Grid host) return;
        foreach (UIElement child in host.Children)
        {
            if (child is StackPanel panel && string.Equals(panel.Tag as string, "thumbnail-placeholder", StringComparison.Ordinal))
            {
                panel.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
                foreach (UIElement inner in panel.Children)
                {
                    if (inner is FontIcon icon) icon.Glyph = glyph;
                    else if (inner is TextBlock reason) reason.Text = message;
                }
                return;
            }
        }
    }

    private static T? FindVisualChild<T>(DependencyObject root, string? automationId = null) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int index = 0; index < count; index++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, index);
            if (child is T match && (automationId is null
                || string.Equals(Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(child), automationId, StringComparison.Ordinal)))
                return match;
            T? nested = FindVisualChild<T>(child, automationId);
            if (nested is not null) return nested;
        }
        return null;
    }

    private static T? FindCardChild<T>(DependencyObject element, string? automationId = null) where T : DependencyObject
    {
        for (DependencyObject? current = VisualTreeHelper.GetParent(element); current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is Border border && FindVisualChild<T>(border, automationId) is T match) return match;
        }
        return null;
    }

    private static T? FindCardChildByTag<T>(DependencyObject element, string tag) where T : FrameworkElement
    {
        for (DependencyObject? current = VisualTreeHelper.GetParent(element); current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is Border border && FindVisualChildByTag<T>(border, tag) is T match) return match;
        }
        return null;
    }

    private static T? FindVisualChildByTag<T>(DependencyObject root, string tag) where T : FrameworkElement
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int index = 0; index < count; index++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, index);
            if (child is T match && (string.Equals(match.Tag as string, tag, StringComparison.Ordinal)
                || (match.Tag is ErrorBinding && tag == "item-error-text")))
                return match;
            T? nested = FindVisualChildByTag<T>(child, tag);
            if (nested is not null) return nested;
        }
        return null;
    }

    private void ScheduleSave()
    {
        _persistTimer.Stop();
        _persistTimer.Start();
    }

    private async Task SaveStateAsync()
    {
        try
        {
            await _localStore.SaveAsync(CreateSnapshot());
            if (_localStore.FallbackError is Exception fallbackError)
            {
                global::MediaTools.Core.Logging.AppLog.Warn("AssetParser", "默认历史目录不可写，已切换备用目录：" + _localStore.HistoryPath, fallbackError);
                string notice = _localStore.FallbackNotice ?? $"历史已保存到本机备用目录：{_localStore.HistoryPath}";
                _localStore.ClearFallbackError();
                ShowFeedback(notice, InfoBarSeverity.Warning);
            }
        }
        catch (Exception error)
        {
            global::MediaTools.Core.Logging.AppLog.Error("AssetParser", "解析历史保存失败，路径：" + _localStore.HistoryPath, error);
            ShowFeedback(_localStore.FormatFailureMessage(error), InfoBarSeverity.Warning);
        }
    }

    private ParserLocalData CreateSnapshot()
    {
        var snapshot = new ParserLocalData
        {
            Options = new ParserAppOptions
            {
                DownloadDirectory = _localData.Options.DownloadDirectory,
                DownloadMode = _downloadMode,
                OpenFolderAfterDownload = _localData.Options.OpenFolderAfterDownload
            }
        };
        foreach (ParserHistoryEntry entry in _localData.History)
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
                LocalPath = entry.LocalPath
            };
            foreach (ParserMediaItem item in entry.MediaItems)
                copy.MediaItems.Add(new ParserMediaItem
                {
                    Id = item.Id,
                    GroupKey = item.GroupKey,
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
            snapshot.History.Add(copy);
        }
        return snapshot;
    }

    private static string[] ExtractLinks(string text)
        => (text ?? string.Empty).Split(new[] { '\r', '\n', '\t', ' ', ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => value.Trim().Trim('"', '\'', '<', '>'))
            .Where(value => value.Length > 0)
            .ToArray();

    private static bool IsWebLink(string value)
        => Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static string NormalizeLink(string value)
        => Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) ? uri.AbsoluteUri : value.Trim();

    private static string GetLinkDisplayName(string link)
    {
        if (Uri.TryCreate(link, UriKind.Absolute, out Uri? uri)) return uri.Host;
        return link;
    }

    private static string DefaultDownloadDirectory()
        => ParserLocalStore.GetDefaultDownloadDirectory();

    private static string SanitizeTextFileName(string value)
    {
        string name = string.Concat((value ?? string.Empty).Select(character => Path.GetInvalidFileNameChars().Contains(character) || "<>:\"/\\|?*".Contains(character) ? '_' : character));
        if (name.Length > 140) name = name[..140];
        return string.IsNullOrWhiteSpace(name.Trim('.', ' ')) ? "文案" : name.Trim().TrimEnd('.', ' ');
    }

    private static string FindUniqueTextPath(string directory, string baseName)
    {
        string path = Path.Combine(directory, baseName + ".txt");
        for (int index = 2; File.Exists(path); index++) path = Path.Combine(directory, baseName + " (" + index.ToString(CultureInfo.InvariantCulture) + ").txt");
        return path;
    }

    private static void OpenContainingFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        try { Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"") { UseShellExecute = true }); }
        catch (Exception) { }
    }

    private async Task ShowDemoResultAsync()
    {
        string thumbnailUrl = string.Empty;
        string? demoThumbnail = Environment.GetEnvironmentVariable("MEDIATOOLS_PARSER_DEMO_THUMBNAIL");
        if (global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(demoThumbnail ?? string.Empty)
            && File.Exists(demoThumbnail))
            thumbnailUrl = new Uri(Path.GetFullPath(demoThumbnail)).AbsoluteUri;
        var entry = new ParserHistoryEntry
        {
            OriginalLink = "https://example.com/local-demo",
            CreatedAt = DateTimeOffset.Now,
            Source = "本地模拟",
            Title = "模拟素材解析结果（用于一屏布局验收）",
            Status = "解析完成（模拟）",
            Summary = "3 项素材 · 视频 1 · 图片 2",
            DownloadStatus = "待下载",
            Text = "这是本地模拟文案，用于检查复制、保存与结果展示入口。",
            MediaItems = new List<ParserMediaItem>
            {
                new() { GroupKey = "videos:demo-video", Name = "stodownload", Type = "视频", Quality = "1080p", Bitrate = "6 Mbps", Format = "mp4", Size = "38 MB", Url = "https://example.com/demo/video-1080.mp4", ThumbnailUrl = thumbnailUrl },
                new() { GroupKey = "videos:demo-video", Name = "stodownload", Type = "视频", Quality = "720p", Bitrate = "3 Mbps", Format = "mp4", Size = "21 MB", Url = "https://example.com/demo/video-720.mp4", ThumbnailUrl = thumbnailUrl },
                new() { GroupKey = "images:demo-image-1", Name = "stodownload", Type = "图片", Quality = "原图", Format = "png", Size = "2.1 MB", Url = "https://example.com/demo/image.png", ThumbnailUrl = thumbnailUrl },
                new() { GroupKey = "images:demo-image-missing", Name = "无封面示例图", Type = "图片", Quality = "高清", Format = "jpg", Size = "1.4 MB", Url = string.Empty, ThumbnailUrl = string.Empty }
            }
        };
        _localData.History.Insert(0, entry);
        _history.Insert(0, entry);
        _currentEntry = entry;
        _results.Clear();
        foreach (ParserMediaItem item in entry.MediaItems) _results.Add(item);
        DisplayResult(entry, "模拟扩展字段：网站新字段可容错展示，不影响已识别素材。");
        ApplyDownloadMode(entry);
        SetFilter(_activeFilter);
        CurrentSummary.Text = "本地模拟数据 · 未连接真实账号";
        SimulationBadge.Visibility = Visibility.Visible;
        await SaveStateAsync();
    }

    private void ShowFeedback(string message, InfoBarSeverity severity)
    {
        ParserFeedback.Message = message;
        ParserFeedback.Severity = severity;
        ParserFeedback.Title = severity switch
        {
            InfoBarSeverity.Error => "解析失败",
            InfoBarSeverity.Success => "操作成功",
            _ => "提示"
        };
        ParserFeedback.IsOpen = true;
    }

    private void ShowAccountFeedback(string message, InfoBarSeverity severity)
    {
        AccountFeedback.Message = message;
        AccountFeedback.Severity = severity;
        AccountFeedback.Title = severity == InfoBarSeverity.Success ? "账号已保存" : "账号管理失败";
        AccountFeedback.IsOpen = true;
    }

    private sealed record QueuedLink(string Link, string Key);
    private sealed record ProgressBinding(ParserMediaItem Item, PropertyChangedEventHandler Handler);
    private sealed record CancelBinding(ParserMediaItem Item, PropertyChangedEventHandler Handler);
    private sealed record ErrorBinding(ParserMediaItem Item, PropertyChangedEventHandler Handler);
}

public sealed class ParserResultGroup : INotifyPropertyChanged
{
    private ParserMediaItem _selectedVariant;
    private bool _isSelected;
    private string _thumbnailStatus;
    private bool _thumbnailFailureLogged;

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
            string? explicitThumb = Variants.FirstOrDefault(item => !string.IsNullOrWhiteSpace(item.ThumbnailUrl))?.ThumbnailUrl;
            if (!string.IsNullOrWhiteSpace(explicitThumb)) return explicitThumb;
            if (string.Equals(Type, "图片", StringComparison.Ordinal))
                return Variants.FirstOrDefault(item => !string.IsNullOrWhiteSpace(item.Url))?.Url ?? string.Empty;
            return string.Empty;
        }
    }

    public string VariantCountLabel => Variants.Count > 1 ? $"{Variants.Count} 档画质" : "单档";
    public string QualityHint => Variants.Count > 1 ? "默认最高画质，点击切换清晰度" : "接口仅提供此一档清晰度";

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
            OnPropertyChanged(nameof(SelectedVariant));
            OnPropertyChanged(nameof(Name));
            OnPropertyChanged(nameof(Type));
            OnPropertyChanged(nameof(ThumbnailUrl));
        }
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
    {
        EntryId = entryId;
        DisplayName = string.IsNullOrWhiteSpace(displayName) ? preferred.Name : displayName;
        Variants = new ObservableCollection<ParserMediaItem>(variants);
        if (Variants.Count == 0) throw new ArgumentException("素材分组至少需要一个清晰度选项。", nameof(variants));
        _selectedVariant = preferred;
        _isSelected = Variants.Any(item => item.IsSelected);
        _thumbnailStatus = string.IsNullOrWhiteSpace(ThumbnailUrl) ? "接口未提供封面" : "加载封面中…";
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
