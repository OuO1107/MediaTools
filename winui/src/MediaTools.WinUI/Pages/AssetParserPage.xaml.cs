#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using Windows.System;
using MediaTools.Services.AssetParser;

namespace MediaTools.WinUI.Pages;

public sealed partial class AssetParserPage : Page, IStudioShellAware
{
    private IStudioShellHost? _shell;
    private IStudioShellHost? Shell => _shell ?? StudioShell.Current;
    void IStudioShellAware.SetShellHost(IStudioShellHost? host) => _shell = host;

    private const string ModeManual = "manual";
    private const string ModeAutomatic = "automatic";

    private readonly AssetParserQueueCoordinator _coordinator = new();
    private readonly ObservableCollection<ParserMediaItem> _results = new();
    private readonly ObservableCollection<ParserHistoryEntry> _history = new();
    private readonly List<ParserResultGroup> _allResultGroups = new();
    private readonly ObservableCollection<ParserResultGroup> _visibleResultGroups = new();
    private readonly HashSet<string> _pendingOpenEntries = new(StringComparer.OrdinalIgnoreCase);
    private readonly DpapiParserAuthStore _authStore = new();
    private readonly ParserLocalStore _localStore = new();
    private readonly MediaParserApiClient _apiClient;
    private readonly ParseVideoCliClient _parseVideoClient;
    private readonly ParserDownloadManager _downloadManager;
    private readonly ParserThumbnailCache _thumbnailCache = new();
    private readonly List<WeakReference<Image>> _liveHistoryImages = new();
    private readonly DispatcherTimer _persistTimer;
    private ParserLocalData _localData = new();
    private ParserHistoryEntry? _currentEntry;
    private bool _initialized;
    private bool _syncingAutoTargetChecks;
    private bool _hasVisibleResults;
    private string _activeFilter = "全部";
    private string _downloadMode = ModeManual;
    private string _parseSource = ParserSource.Default;
    private CancellationTokenSource? _parseCancellation;
    private long _parseGeneration;

    public AssetParserPage()
    {
        InitializeComponent();
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
        ResultsList.ItemsSource = _visibleResultGroups;
        InlineHistoryList.ItemsSource = _history;

        _apiClient = new MediaParserApiClient(_authStore);
        _parseVideoClient = new ParseVideoCliClient(ResolveParseVideoExecutable);
        _downloadManager = new ParserDownloadManager();
        _downloadManager.Changed += OnDownloadChanged;
        ParserThumbnailCache.CacheCleared += OnThumbnailCacheCleared;
        _persistTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _persistTimer.Tick += async (_, _) => { _persistTimer.Stop(); await SaveStateAsync(); };

        SetFilter("全部");
        UpdateParseSourceUi(notify: false);
        UpdateDownloadModeUi(notify: false);
        UpdateSelectionSummary();
        UpdateHistorySummary();
        SetEmptyResults("粘贴链接或分享文本后解析");
        SyncFeedbackHostVisibility();

        ActualThemeChanged += (_, _) =>
        {
            SetFilter(_activeFilter);
            UpdateParseSourceUi(notify: false);
            UpdateDownloadModeUi(notify: false);
        };
        SizeChanged += OnPageSizeChanged;
        CurrentResultPanel.SizeChanged += (_, _) => UpdateResultPanelMaxHeight();
        Loaded += OnPageLoaded;
    }

    private static string? ResolveParseVideoExecutable()
    {
        var settings = (Application.Current as App)?.Settings.Snapshot;
        string? configured = settings is not null ? MediaToolStatus.ReadConfiguredPath(settings, "parse-video") : null;
        return global::MediaTools.Services.MediaDependencies.FindTool("parse-video", configured);
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs args)
    {
        double width = args.NewSize.Width;
        double narrowBreakpoint = Application.Current.Resources.TryGetValue("StudioPageNarrowBreakpoint", out object? bp) && bp is double d ? d : 760d;
        string paddingKey = width < narrowBreakpoint ? "StudioPagePaddingNarrow" : "StudioPagePaddingWide";
        if (Application.Current.Resources.TryGetValue(paddingKey, out object? pad) && pad is Thickness thickness)
            RootGrid.Padding = thickness;
        UpdateResultPanelMaxHeight(args.NewSize.Height);
    }

    private void UpdateResultPanelMaxHeight(double pageHeight = 0)
    {
        if (CurrentResultPanel is null || ResultsScrollViewer is null) return;
        // 结果面板本身按内容自适应高度，只给内部滚动区设上限；空态不再强行限制高度。
        CurrentResultPanel.MaxHeight = double.PositiveInfinity;
        if (!_hasVisibleResults)
        {
            ResultsScrollViewer.MaxHeight = double.PositiveInfinity;
            return;
        }
        // 出结果后结果区与历史区并排，各有界内滚；结果区独占左侧整列高度，由页头+输入区之外的固定预算算出，不依赖子面板实际高度避免布局环。
        double totalHeight = pageHeight > 0 ? pageHeight : ActualHeight;
        if (totalHeight <= 0)
        {
            ResultsScrollViewer.MaxHeight = 360;
            return;
        }
        double topBottomPadding = RootGrid.Padding.Top + RootGrid.Padding.Bottom;
        double headerH = HeaderGrid.ActualHeight > 0 ? HeaderGrid.ActualHeight + 8 : 48;
        double inputH = InputConfigCard.Visibility == Visibility.Visible
            ? (InputConfigCard.ActualHeight > 0 ? InputConfigCard.ActualHeight + 12 : (_downloadMode == ModeAutomatic ? 196 : 156))
            : 0;
        double feedbackH = FeedbackHost.Visibility == Visibility.Visible && FeedbackHost.ActualHeight > 0 ? FeedbackHost.ActualHeight + 12 : 0;
        double bodyHeight = Math.Max(120, totalHeight - topBottomPadding - headerH - inputH - feedbackH);
        double panelChrome = CurrentResultPanel.Padding.Top + CurrentResultPanel.Padding.Bottom;
        panelChrome += CurrentResultPanel.Margin.Top + CurrentResultPanel.Margin.Bottom;
        panelChrome += VisibleRowHeight(ResultHeaderBar, 42);
        panelChrome += VisibleRowHeight(ResultFilterBar, 32);
        panelChrome += VisibleRowHeight(CaptionPanel, 36);
        panelChrome += VisibleRowHeight(ExtraInfoPanel, 24);
        ResultsScrollViewer.MaxHeight = Math.Max(120, bodyHeight - panelChrome);
    }

    private static double VisibleRowHeight(FrameworkElement element, double fallback)
    {
        if (element.Visibility != Visibility.Visible) return 0;
        double measured = element.ActualHeight > 0 ? element.ActualHeight : fallback;
        return measured + element.Margin.Top + element.Margin.Bottom;
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs args)
    {
        SetFilter(_activeFilter);
        UpdateParseSourceUi(notify: false);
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
                _localData.Options.DownloadDirectory = ParserLocalStore.GetDefaultDownloadDirectory();

            _downloadMode = NormalizeDownloadMode(_localData.Options.DownloadMode);
            _localData.Options.DownloadMode = _downloadMode;
            _parseSource = ParserSource.Normalize(_localData.Options.ParseSource);
            _localData.Options.ParseSource = _parseSource;
            UpdateParseSourceUi(notify: false);
            UpdateDownloadModeUi(notify: false);

            foreach (ParserHistoryEntry entry in _localData.History.OrderByDescending(item => item.CreatedAt))
            {
                foreach (ParserMediaItem item in entry.MediaItems) item.IsSelected = false;
                entry.HasDisplayThumbnail = !string.IsNullOrWhiteSpace(entry.ThumbnailCacheFile)
                    && _thumbnailCache.ResolveCachedFilePath(entry.ThumbnailCacheFile) is not null;
                _history.Add(entry);
            }
            SetDownloadPathText(_localData.Options.DownloadDirectory);
            OpenFolderCheckBox.IsChecked = _localData.Options.OpenFolderAfterDownload;
            SyncAutoDownloadChecksFromOptions();
            UpdateDownloadModeUi(notify: false);
            UpdateHistorySummary();
            RestorePendingDownloads();
            if (!global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) await FillFromClipboardAsync();

            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
                && string.Equals(Environment.GetEnvironmentVariable("MEDIATOOLS_PARSER_DEMO"), "1", StringComparison.Ordinal))
                await ShowDemoResultAsync();
            await SaveStateAsync();

            string? capturePage = Environment.GetEnvironmentVariable("MEDIATOOLS_UI_CAPTURE_PAGE");
            if (string.Equals(capturePage, "assetparser-history", StringComparison.Ordinal))
            {
                await Task.Delay(350);
                await TestScreenshotCapture.CaptureAsync("assetparser-history");
            }
            else if (string.Equals(capturePage, "assetparser-error", StringComparison.Ordinal))
            {
                ShowFeedback("示例解析失败：网站返回无效链接或需要登录验证。", InfoBarSeverity.Error);
                ShowAccountFeedback("账号已加密保存在本机，后续解析会自动登录。", InfoBarSeverity.Success);
                await Task.Delay(350);
                await TestScreenshotCapture.CaptureAsync("assetparser-error");
            }
            else
            {
                await TestScreenshotCapture.CaptureAsync("assetparser");
            }
        }
        catch (Exception error)
        {
            global::MediaTools.Core.Logging.AppLog.Error("AssetParser", "解析历史读取失败，路径：" + _localStore.HistoryPath, error);
            ShowFeedback(global::MediaTools.Core.AppPaths.FormatStorageError("读取本机解析历史", _localStore.HistoryPath, error), InfoBarSeverity.Warning);
        }
    }

    private static string NormalizeDownloadMode(string? raw)
        => string.Equals(raw, ModeAutomatic, StringComparison.OrdinalIgnoreCase) ? ModeAutomatic : ModeManual;

    private void OnParseSourceButtonClick(object sender, RoutedEventArgs args)
    {
        if (sender is not ToggleButton { Tag: string source }) return;
        string normalized = ParserSource.Normalize(source);
        if (string.Equals(_parseSource, normalized, StringComparison.Ordinal))
        {
            UpdateParseSourceUi(notify: false);
            return;
        }
        _parseSource = normalized;
        _localData.Options.ParseSource = normalized;
        UpdateParseSourceUi(notify: true);
        ScheduleSave();
    }

    private void UpdateParseSourceUi(bool notify)
    {
        bool useParseVideo = string.Equals(_parseSource, ParserSource.ParseVideo, StringComparison.Ordinal);
        if (SourceParseVideoButton is not null) SourceParseVideoButton.IsChecked = useParseVideo;
        if (SourceFlyparseButton is not null) SourceFlyparseButton.IsChecked = !useParseVideo;
        if (SupportedPlatformsLine is not null)
        {
            SupportedPlatformsLine.Text = useParseVideo
                ? AssetParserQueueCoordinator.ParseVideoPlatformsShort
                : AssetParserQueueCoordinator.FlyparsePlatformsShort;
            ToolTipService.SetToolTip(SupportedPlatformsLine, useParseVideo
                ? AssetParserQueueCoordinator.ParseVideoPlatformsTooltip
                : AssetParserQueueCoordinator.FlyparsePlatformsTooltip);
        }
        if (notify)
        {
            Shell?.ShowToast(useParseVideo
                ? "已切换解析源：parse-video（本地免账号，不支持微信视频号）"
                : "已切换解析源：flyparse（需使用自己的账号）");
        }
    }

    private void OnDownloadModeButtonClick(object sender, RoutedEventArgs args)
    {
        if (sender is not ToggleButton { Tag: string mode }) return;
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

    private void SyncAutoDownloadChecksFromOptions()
    {
        _syncingAutoTargetChecks = true;
        try
        {
            if (AutoDownloadAudioCheck is not null) AutoDownloadAudioCheck.IsChecked = _localData.Options.AutoDownloadAudio;
            if (AutoDownloadVideoCheck is not null) AutoDownloadVideoCheck.IsChecked = _localData.Options.AutoDownloadVideo;
            if (AutoDownloadImageCheck is not null) AutoDownloadImageCheck.IsChecked = _localData.Options.AutoDownloadImage;
            if (AutoDownloadTextCheck is not null) AutoDownloadTextCheck.IsChecked = _localData.Options.AutoDownloadText;
        }
        finally
        {
            _syncingAutoTargetChecks = false;
        }
    }

    private void OnAutoDownloadTargetChanged(object sender, RoutedEventArgs args)
    {
        if (!_initialized || _syncingAutoTargetChecks) return;
        _localData.Options.AutoDownloadAudio = AutoDownloadAudioCheck.IsChecked == true;
        _localData.Options.AutoDownloadVideo = AutoDownloadVideoCheck.IsChecked == true;
        _localData.Options.AutoDownloadImage = AutoDownloadImageCheck.IsChecked == true;
        _localData.Options.AutoDownloadText = AutoDownloadTextCheck.IsChecked == true;
        UpdateDownloadModeUi(notify: false);
        _ = SaveStateAsync();
    }

    private void UpdateDownloadModeUi(bool notify)
    {
        bool manual = _downloadMode == ModeManual;
        ModeManualButton.IsChecked = manual;
        ModeAutoButton.IsChecked = !manual;
        if (AutoDownloadTargetsBar is not null)
            AutoDownloadTargetsBar.Visibility = manual ? Visibility.Collapsed : Visibility.Visible;
        UpdateResultPanelMaxHeight();
        if (notify)
        {
            Shell?.ShowToast(manual
                ? "已切换为「先预览」：解析后需手动勾选确认"
                : $"已切换为自动下载：{_localData.Options.FormatAutoTargetsSummary()}");
        }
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
                {
                    _pendingOpenEntries.Add(entry.Id);
                    _downloadManager.Enqueue(AssetParserQueueCoordinator.CreateDownloadRequest(entry, item, _localData.Options.DownloadDirectory));
                }
            }
            if (hasPendingItems && _currentEntry is null)
            {
                _currentEntry = entry;
                _results.Clear();
                foreach (ParserMediaItem item in entry.MediaItems) _results.Add(item);
                BuildResultGroups(entry);
                DisplayResult(entry, string.Empty);
                CurrentSummary.Text = "已恢复未完成下载";
            }
            entry.DownloadStatus = AssetParserQueueCoordinator.SummarizeDownloadStatus(entry.MediaItems);
        }
    }

    private async Task FillFromClipboardAsync()
    {
        try
        {
            DataPackageView clipboard = Clipboard.GetContent();
            if (!clipboard.Contains(StandardDataFormats.Text)) return;
            string text = await clipboard.GetTextAsync();
            string[] links = AssetParserQueueCoordinator.ExtractLinks(text);
            if (links.Length > 0) LinksBox.Text = string.Join(Environment.NewLine, links);
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or InvalidOperationException)
        {
            global::MediaTools.Core.Logging.AppLog.Warn("AssetParser", "自动读取剪贴板链接失败：" + error.Message, error);
        }
    }

    private void OnParseClick(object sender, RoutedEventArgs args)
    {
        AssetParserQueueCoordinator.EnqueueResult result = _coordinator.EnqueueLinks(LinksBox.Text);
        if (!result.HasInput)
        {
            ShowFeedback("请先粘贴链接或分享文本。", InfoBarSeverity.Warning);
            return;
        }
        if (result.NoLinkFound)
        {
            ShowFeedback("没有找到可解析的链接，请粘贴包含 http:// 或 https:// 的分享文本。", InfoBarSeverity.Warning);
            return;
        }
        if (result.DuplicateCount > 0)
            Shell?.ShowToast("该链接正在处理中，请稍候");
        if (result.EnqueuedCount == 0) return;

        if (result.StartingNewBatch)
        {
            _results.Clear();
            _allResultGroups.Clear();
            _visibleResultGroups.Clear();
            _currentEntry = null;
            CurrentTitle.Text = "正在解析…";
            CurrentSummary.Text = string.Empty;
            FallbackBadge.Visibility = Visibility.Collapsed;
            SetEmptyResults("正在获取解析结果…");
            UpdateFilterCounts();
            UpdateSelectionSummary();
        }

        if (result.InvalidCount == 0)
        {
            ParserFeedback.IsOpen = false;
            SyncFeedbackHostVisibility();
        }
        global::MediaTools.Core.Logging.AppLog.Info("AssetParser", $"开始解析 {result.EnqueuedCount} 条链接；当前模式={_downloadMode}。");
        _ = ProcessParseQueueAsync();
    }

    private void OnStopParse(object sender, RoutedEventArgs args)
    {
        _parseGeneration++;
        CancellationTokenSource? stopping = _parseCancellation;
        _parseCancellation = null;
        try { stopping?.Cancel(); } catch (ObjectDisposedException) { }
        _coordinator.CancelPending();
        _coordinator.EndQueue();
        UpdateParseQueueUi();
        ShowFeedback("已停止解析，可以直接输入新链接。", InfoBarSeverity.Informational);
    }

    private async Task ProcessParseQueueAsync()
    {
        if (!_coordinator.BeginQueue()) return;
        long generation = ++_parseGeneration;
        _parseCancellation?.Dispose();
        var parseCancellation = new CancellationTokenSource();
        _parseCancellation = parseCancellation;
        CancellationToken cancellationToken = parseCancellation.Token;
        UpdateParseQueueUi();
        try
        {
            while (_coordinator.TryDequeue() is { } queued)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string selectedSource = _parseSource;
                UpdateQueueStatus(queued.Link);
                var entry = new ParserHistoryEntry
                {
                    OriginalLink = queued.Link,
                    Source = selectedSource,
                    CreatedAt = DateTimeOffset.Now,
                    Status = "解析中",
                    Summary = $"正在使用 {selectedSource} 解析",
                    DownloadStatus = "待下载"
                };
                try
                {
                    // 严格按用户所选解析源执行，不做跨源自动切换。
                    ParserParseResult result = string.Equals(selectedSource, ParserSource.ParseVideo, StringComparison.Ordinal)
                        ? await _parseVideoClient.ParseAsync(queued.Link, cancellationToken)
                        : await _apiClient.ParseAsync(queued.Link, cancellationToken);
                    if (generation != _parseGeneration || cancellationToken.IsCancellationRequested) return;
                    global::MediaTools.Core.Logging.AppLog.Info("AssetParser", $"解析完成，解析源={selectedSource}，素材数={result.MediaItems.Count}，模式={_downloadMode}。");
                    entry.Title = string.IsNullOrWhiteSpace(result.Title) ? AssetParserQueueCoordinator.GetLinkDisplayName(queued.Link) : result.Title;
                    entry.Text = result.Text;
                    entry.MediaItems = result.MediaItems;
                    entry.ThumbnailUrl = ParserThumbnailCache.ResolvePrimaryCoverUrl(entry, global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) ?? string.Empty;
                    entry.Status = result.IsEmpty ? "结果为空" : "解析完成";
                    entry.Summary = result.IsEmpty ? $"结果为空，{selectedSource} 没有返回可用素材或文案。" : result.Summary;
                    _localData.History.Insert(0, entry);
                    _history.Insert(0, entry);
                    _currentEntry = entry;
                    _results.Clear();
                    foreach (ParserMediaItem item in result.MediaItems) _results.Add(item);
                    DisplayResult(entry, result.AdditionalInfo, result.UsedImageFallback, result.FallbackReason);
                    await ApplyDownloadModeAsync(entry);
                    _ = CacheEntryThumbnailAsync(entry);
                    await SaveStateAsync();
                }
                catch (ParserToolMissingException error)
                {
                    if (generation != _parseGeneration) return;
                    LogParseFailure("工具缺失", error);
                    AddFailedHistory(entry, "缺少工具", error.Message);
                    if (XamlRoot is not null && Application.Current is App app)
                        _ = MediaToolPrompt.EnsureAsync(XamlRoot, app.Settings, error.ToolId);
                }
                catch (ParserAuthenticationException error)
                {
                    if (generation != _parseGeneration) return;
                    LogParseFailure("登录", error);
                    AddFailedHistory(entry, "登录失败", error.Message);
                }
                catch (ParserApiException error)
                {
                    if (generation != _parseGeneration) return;
                    LogParseFailure("解析服务", error);
                    AddFailedHistory(entry, "解析失败", error.Message);
                }
                catch (HttpRequestException error)
                {
                    if (generation != _parseGeneration) return;
                    LogParseFailure("网络", error);
                    AddFailedHistory(entry, "网络异常", "网络异常，请检查连接后点击重新解析。");
                }
                catch (OperationCanceledException error)
                {
                    if (generation != _parseGeneration || cancellationToken.IsCancellationRequested) return;
                    LogParseFailure("超时或取消", error);
                    AddFailedHistory(entry, "解析失败", "请求超时或已取消，请稍后重试。");
                }
                catch (Exception error)
                {
                    if (generation != _parseGeneration) return;
                    LogParseFailure("未知", error);
                    AddFailedHistory(entry, "解析失败", "解析暂时失败，请稍后重试。");
                }
                finally
                {
                    if (generation == _parseGeneration)
                    {
                        _coordinator.ReleaseLink(queued.Key);
                        UpdateQueueStatus(null);
                    }
                }
            }
        }
        catch (OperationCanceledException error) when (cancellationToken.IsCancellationRequested)
        {
            global::MediaTools.Core.Logging.AppLog.Info("AssetParser", "解析任务被调用者主动取消（非故障）：" + error.Message);
        }
        finally
        {
            if (generation == _parseGeneration)
            {
                _coordinator.EndQueue();
                if (ReferenceEquals(_parseCancellation, parseCancellation)) _parseCancellation = null;
                UpdateParseQueueUi();
            }
            parseCancellation.Dispose();
        }

        if (generation == _parseGeneration && _coordinator.PendingCount > 0) _ = ProcessParseQueueAsync();
    }

    private void AddFailedHistory(ParserHistoryEntry entry, string status, string message)
    {
        entry.Title = AssetParserQueueCoordinator.GetLinkDisplayName(entry.OriginalLink);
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
        SetEmptyResults("解析失败，修正链接后可重新解析");
        UpdateFilterCounts();
        UpdateSelectionSummary();
        UpdateHistorySummary();
        ShowFeedback(message, InfoBarSeverity.Error);
        _ = SaveStateAsync();
    }

    private async Task ApplyDownloadModeAsync(ParserHistoryEntry entry)
    {
        foreach (ParserMediaItem item in entry.MediaItems) item.IsSelected = false;
        BuildResultGroups(entry);
        if (entry.MediaItems.Count == 0)
            SetEmptyResults("网站没有返回可展示的素材");
        else
            ShowResultsGrid();

        if (_downloadMode == ModeAutomatic)
        {
            ParserMediaItem[] autoTargets = AssetParserQueueCoordinator.SelectAutoDownloadItems(_allResultGroups, _localData.Options);
            bool saveText = AssetParserQueueCoordinator.ShouldAutoSaveText(entry, _localData.Options);

            if (autoTargets.Length > 0)
            {
                global::MediaTools.Core.Logging.AppLog.Info("AssetParser", $"自动下载模式已触发，素材数={autoTargets.Length}，文案={saveText}。");
                QueueDownloads(entry, autoTargets);
            }

            string? savedTextPath = null;
            if (saveText)
                savedTextPath = await TrySaveEntryTextAsync(entry, showToast: false);

            if (autoTargets.Length == 0 && !string.IsNullOrWhiteSpace(savedTextPath))
            {
                entry.DownloadStatus = "文案已保存";
                entry.LocalPath = savedTextPath;
                if (_localData.Options.OpenFolderAfterDownload)
                    OpenContainingFolder(savedTextPath);
            }

            if (autoTargets.Length > 0 && !string.IsNullOrWhiteSpace(savedTextPath))
                Shell?.ShowToast($"已自动加入下载队列（{autoTargets.Length} 项）并保存文案");
            else if (autoTargets.Length > 0)
                Shell?.ShowToast($"已自动加入下载队列（{autoTargets.Length} 项）");
            else if (!string.IsNullOrWhiteSpace(savedTextPath))
                Shell?.ShowToast("已自动保存文案：" + Path.GetFileName(savedTextPath));
            else if (!_localData.Options.HasAnyAutoDownloadTarget)
                Shell?.ShowToast("自动模式未勾选下载内容，仅展示解析结果");
        }
        UpdateSelectionSummary();
        UpdateHistorySummary();
    }

    private void DisplayResult(ParserHistoryEntry entry, string additionalInfo, bool usedImageFallback = false, string fallbackReason = "")
    {
        CurrentTitle.Text = entry.Title;
        CurrentSummary.Text = entry.Summary;
        FallbackBadge.Visibility = usedImageFallback ? Visibility.Visible : Visibility.Collapsed;
        if (usedImageFallback)
        {
            FallbackBadgeText.Text = "已改用图片结果";
            ToolTipService.SetToolTip(FallbackBadge, string.IsNullOrWhiteSpace(fallbackReason) ? "未解析到视频，已自动展示图片结果" : fallbackReason);
        }
        CaptionText.Text = entry.Text;
        CaptionPanel.Visibility = string.IsNullOrWhiteSpace(entry.Text) ? Visibility.Collapsed : Visibility.Visible;
        CopyTextButton.IsEnabled = !string.IsNullOrWhiteSpace(entry.Text);
        SaveTextButton.IsEnabled = !string.IsNullOrWhiteSpace(entry.Text);
        ExtraInfoText.Text = additionalInfo;
        ToolTipService.SetToolTip(ExtraInfoText, additionalInfo);
        ExtraInfoPanel.Visibility = string.IsNullOrWhiteSpace(additionalInfo) ? Visibility.Collapsed : Visibility.Visible;
        if (entry.MediaItems.Count == 0)
            SetEmptyResults("网站没有返回可展示的素材");
        else
            ShowResultsGrid();
        UpdateHistorySummary();
    }

    private void OnNewParseClick(object sender, RoutedEventArgs args)
    {
        _results.Clear();
        _currentEntry = null;
        InputConfigCard.Visibility = Visibility.Visible;
        SetEmptyResults("粘贴链接或分享文本后解析");
        LinksBox.Focus(FocusState.Programmatic);
    }

    private void SetEmptyResults(string message)
    {
        _hasVisibleResults = false;
        InputConfigCard.Visibility = Visibility.Visible;
        EmptyResults.Text = message;
        EmptyResultsPanel.Visibility = Visibility.Visible;
        ResultHeaderBar.Visibility = Visibility.Collapsed;
        ResultFilterBar.Visibility = Visibility.Collapsed;
        CaptionPanel.Visibility = Visibility.Collapsed;
        ExtraInfoPanel.Visibility = Visibility.Collapsed;
        ResultsList.Visibility = Visibility.Collapsed;
        ResultsScrollViewer.Visibility = Visibility.Collapsed;
        CurrentResultPanel.VerticalAlignment = VerticalAlignment.Top;
        UpdateResultPanelMaxHeight();
        UpdatePrimaryActionEmphasis(hasResults: false);
    }

    private void ShowResultsGrid()
    {
        _hasVisibleResults = true;
        // 输入配置区常驻顶部：出结果后不收起、不位移，可直接继续粘贴解析下一条。
        InputConfigCard.Visibility = Visibility.Visible;
        EmptyResultsPanel.Visibility = Visibility.Collapsed;
        ResultHeaderBar.Visibility = Visibility.Visible;
        ResultFilterBar.Visibility = Visibility.Visible;
        ResultsList.Visibility = Visibility.Visible;
        ResultsScrollViewer.Visibility = Visibility.Visible;
        CurrentResultPanel.VerticalAlignment = VerticalAlignment.Top;
        UpdateResultPanelMaxHeight();
        UpdatePrimaryActionEmphasis(hasResults: true);
        ResultsScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
    }

    // 单视图主强调规则：空态主按钮为「解析链接」，出结果后主强调切给「下载已选」。
    private void UpdatePrimaryActionEmphasis(bool hasResults)
    {
        Style? primary = Application.Current.Resources["StudioPrimaryButtonStyle"] as Style;
        Style? cta = Application.Current.Resources["StudioCtaButtonStyle"] as Style;
        Style? secondary = Application.Current.Resources["StudioSecondaryButtonStyle"] as Style;
        if (ParseButton is not null) ParseButton.Style = hasResults ? secondary : primary;
        if (DownloadSelectedButton is not null) DownloadSelectedButton.Style = hasResults ? cta : secondary;
    }

    private async Task DownloadSelectedAsync()
    {
        ParserMediaItem[] selected = _currentEntry?.MediaItems.Where(item => item.IsSelected).ToArray() ?? Array.Empty<ParserMediaItem>();
        if (selected.Length == 0)
        {
            Shell?.ShowToast("先勾选要下载的素材");
            return;
        }
        global::MediaTools.Core.Logging.AppLog.Info("AssetParser", $"用户确认下载已选素材，数量={selected.Length}。");
        QueueDownloads(_currentEntry!, selected);
        await SaveStateAsync();
    }

    private void QueueDownloads(ParserHistoryEntry entry, IEnumerable<ParserMediaItem> items)
    {
        bool queuedAny = false;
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
            if (_downloadManager.Enqueue(AssetParserQueueCoordinator.CreateDownloadRequest(entry, item, _localData.Options.DownloadDirectory)))
                queuedAny = true;
            else
                item.ErrorMessage = "该素材正在下载。";
        }
        if (queuedAny) _pendingOpenEntries.Add(entry.Id);
        entry.DownloadStatus = AssetParserQueueCoordinator.SummarizeDownloadStatus(entry.MediaItems);
        UpdateHistorySummary();
        ScheduleSave();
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
            entry.DownloadStatus = AssetParserQueueCoordinator.SummarizeDownloadStatus(entry.MediaItems);
            UpdateHistorySummary();
            UpdateSelectionSummary();
            if (args.Status == ParserDownloadStatus.Completed && _localData.Options.OpenFolderAfterDownload
                && !entry.MediaItems.Any(media => media.DownloadStatus is ParserDownloadStatus.Queued or ParserDownloadStatus.Downloading)
                && _pendingOpenEntries.Remove(entry.Id))
                OpenContainingFolder(args.LocalPath);
            else if (args.Status is ParserDownloadStatus.Failed or ParserDownloadStatus.Cancelled
                && !entry.MediaItems.Any(media => media.DownloadStatus is ParserDownloadStatus.Queued or ParserDownloadStatus.Downloading))
            {
                string? completedPath = entry.MediaItems.LastOrDefault(media => media.DownloadStatus == ParserDownloadStatus.Completed && !string.IsNullOrWhiteSpace(media.LocalPath))?.LocalPath;
                if (_pendingOpenEntries.Remove(entry.Id) && _localData.Options.OpenFolderAfterDownload && !string.IsNullOrWhiteSpace(completedPath))
                    OpenContainingFolder(completedPath);
            }
            if (args.Status is ParserDownloadStatus.Completed or ParserDownloadStatus.Failed or ParserDownloadStatus.Paused or ParserDownloadStatus.Cancelled)
                _ = SaveStateAsync();
            else
                ScheduleSave();
        });
    }

    private void OnResumeDownload(object sender, RoutedEventArgs args)
    {
        if (GetItem(sender) is ParserMediaItem item && FindEntry(item) is ParserHistoryEntry entry)
        {
            item.DownloadStatus = ParserDownloadStatus.Queued;
            item.ErrorMessage = string.Empty;
            _pendingOpenEntries.Add(entry.Id);
            _downloadManager.Enqueue(AssetParserQueueCoordinator.CreateDownloadRequest(entry, item, _localData.Options.DownloadDirectory));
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
            Shell?.ShowToast("该素材已在下载队列中");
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
        Shell?.ShowToast("素材链接已复制");
    }

    private void OnCancelDownload(object sender, RoutedEventArgs args)
    {
        if (GetItem(sender) is ParserMediaItem item && FindEntry(item) is ParserHistoryEntry entry)
            _downloadManager.Cancel(AssetParserQueueCoordinator.CreateDownloadRequest(entry, item, _localData.Options.DownloadDirectory));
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
        if (sender is ToggleButton { Tag: string filter }) SetFilter(filter);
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
        if (Shell is not { } shell || !shell.TryGetWindowHandle(out nint hwnd)) return;
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.Downloads };
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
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
            ParserAccountManageSupport.Outcome outcome = await ParserAccountManageSupport.ShowAsync(
                XamlRoot, ActualTheme, _authStore, _apiClient);
            if (outcome.Error is Exception error)
            {
                global::MediaTools.Core.Logging.AppLog.Warn("AssetParser", $"账号管理失败，路径：{_authStore.ActivePath}，HRESULT=0x{error.HResult:X8}。", error);
                string detail = error is IOException or UnauthorizedAccessException
                    ? (error is IOException && error.InnerException is AggregateException
                        ? error.Message
                        : global::MediaTools.Core.AppPaths.FormatStorageError("保存账号", _authStore.ActivePath, error))
                    : "账号管理失败，请检查填写内容后重试。";
                ShowAccountFeedback(detail, InfoBarSeverity.Error);
                return;
            }
            if (outcome.Saved)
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

    private void OnCopyText(object sender, RoutedEventArgs args)
    {
        if (_currentEntry is null || string.IsNullOrWhiteSpace(_currentEntry.Text)) return;
        var package = new DataPackage();
        package.SetText(_currentEntry.Text);
        Clipboard.SetContent(package);
        Shell?.ShowToast("文案已复制");
    }

    private async void OnSaveText(object sender, RoutedEventArgs args)
    {
        if (_currentEntry is null || string.IsNullOrWhiteSpace(_currentEntry.Text)) return;
        string? path = await TrySaveEntryTextAsync(_currentEntry, showToast: true);
        if (!string.IsNullOrWhiteSpace(path))
            await OpenSavedTextFileAsync(path);
    }

    private async Task OpenSavedTextFileAsync(string path)
    {
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) return;
        try
        {
            if (!File.Exists(path))
            {
                ShowFeedback("文案已保存，但文件已不存在，无法打开。", InfoBarSeverity.Warning);
                return;
            }
            var file = await global::Windows.Storage.StorageFile.GetFileFromPathAsync(path);
            if (!await Launcher.LaunchFileAsync(file))
                OpenContainingFolder(path);
        }
        catch (Exception error)
        {
            global::MediaTools.Core.Logging.AppLog.Warn("AssetParser", "保存文案后打开文件失败：" + path, error);
            OpenContainingFolder(path);
        }
    }

    private async Task<string?> TrySaveEntryTextAsync(ParserHistoryEntry entry, bool showToast)
    {
        if (string.IsNullOrWhiteSpace(entry.Text)) return null;
        try
        {
            Directory.CreateDirectory(_localData.Options.DownloadDirectory);
            string baseName = AssetParserQueueCoordinator.SanitizeTextFileName(entry.Title);
            string path = AssetParserQueueCoordinator.FindUniqueTextPath(_localData.Options.DownloadDirectory, baseName);
            await File.WriteAllTextAsync(path, entry.Text, new System.Text.UTF8Encoding(false));
            if (showToast) Shell?.ShowToast("文案已保存：" + Path.GetFileName(path));
            return path;
        }
        catch (Exception error)
        {
            global::MediaTools.Core.Logging.AppLog.Error("AssetParser", "保存解析文案失败", error);
            ShowFeedback("文案保存失败，请检查下载目录权限。", InfoBarSeverity.Error);
            return null;
        }
    }

    private void OnReparseHistory(object sender, RoutedEventArgs args)
    {
        if (GetHistoryId(sender) is not string id) return;
        ParserHistoryEntry? entry = _localData.History.FirstOrDefault(record => record.Id == id);
        if (entry is null) return;
        LinksBox.Text = entry.OriginalLink;
        OnParseClick(sender, args);
    }

    private async void OnRedownloadHistory(object sender, RoutedEventArgs args)
    {
        if (GetHistoryId(sender) is not string id) return;
        ParserHistoryEntry? entry = _localData.History.FirstOrDefault(record => record.Id == id);
        if (entry is null || entry.MediaItems.Count == 0)
        {
            Shell?.ShowToast("这条历史记录没有可重新下载的素材");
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
            _downloadManager.Cancel(AssetParserQueueCoordinator.CreateDownloadRequest(entry, item, _localData.Options.DownloadDirectory));
        string deletedThumbFile = entry.ThumbnailCacheFile;
        _localData.History.Remove(entry);
        _history.Remove(entry);
        if (!string.IsNullOrWhiteSpace(deletedThumbFile)
            && !_localData.History.Any(other => string.Equals(other.ThumbnailCacheFile, deletedThumbFile, StringComparison.OrdinalIgnoreCase)))
        {
            _thumbnailCache.TryDeleteCachedFile(deletedThumbFile);
        }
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
                FallbackBadge.Visibility = Visibility.Collapsed;
                SetEmptyResults("粘贴链接或分享文本后解析");
            }
            else
            {
                _results.Clear();
                foreach (ParserMediaItem item in _currentEntry.MediaItems) _results.Add(item);
                BuildResultGroups(_currentEntry);
                DisplayResult(_currentEntry, string.Empty);
            }
        }
        else if (_currentEntry is not null)
        {
            BuildResultGroups(_currentEntry);
        }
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
                entry.HasDisplayThumbnail = !string.IsNullOrWhiteSpace(entry.ThumbnailCacheFile)
                    && _thumbnailCache.ResolveCachedFilePath(entry.ThumbnailCacheFile) is not null;
                _localData.History.Add(entry);
                _history.Add(entry);
            }
            UpdateHistorySummary();
        }
        catch (Exception error)
        {
            global::MediaTools.Core.Logging.AppLog.Error("AssetParser", "刷新解析历史失败", error);
            ShowFeedback("刷新解析历史失败。", InfoBarSeverity.Warning);
        }
    }

    private static string? GetHistoryId(object sender) => (sender as FrameworkElement)?.Tag as string;

    private void OnHistoryThumbnailLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is Image image) _ = LoadHistoryThumbnailAsync(image);
    }

    private void OnHistoryThumbnailDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is Image image) _ = LoadHistoryThumbnailAsync(image);
    }

    private async Task CacheEntryThumbnailAsync(ParserHistoryEntry entry)
    {
        bool allowIsolated = global::MediaTools.Core.AppPaths.IsTestIsolationEnabled;
        string? coverUrl = ParserThumbnailCache.ResolvePrimaryCoverUrl(entry, allowIsolated);
        if (string.IsNullOrWhiteSpace(coverUrl)) return;
        try
        {
            ParserCachedThumbnailInfo? cached = await _thumbnailCache.EnsureCachedAsync(coverUrl, entry.OriginalLink);
            if (cached is null) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                entry.UpdateThumbnailMetadata(coverUrl, cached.Value.FileName, cached.Value.PixelWidth, cached.Value.PixelHeight, hasDisplayThumbnail: true);
                ScheduleSave();
                RefreshLiveHistoryImagesForEntry(entry.Id);
            });
        }
        catch (Exception error)
        {
            global::MediaTools.Core.Logging.AppLog.Warn("AssetParser", "缓存历史缩略图失败：" + error.Message, error);
        }
    }

    private async Task LoadHistoryThumbnailAsync(Image image)
    {
        if (image.DataContext is not ParserHistoryEntry entry)
        {
            image.Source = null;
            image.Visibility = Visibility.Collapsed;
            return;
        }

        string token = entry.Id + "|" + entry.ThumbnailCacheFile;
        image.Tag = token;
        RegisterLiveHistoryImage(image);
        SyncHistoryThumbOverlay(image, entry, hasImage: false);

        string? cachedPath = _thumbnailCache.ResolveCachedFilePath(entry.ThumbnailCacheFile);
        if (cachedPath is null)
        {
            // 仅当从未缓存过缩略图（新记录或旧版升级历史）时按需拉取一次；
            // 若曾记录过文件名但磁盘文件已不存在（用户在设置中一键清理），则保持占位不静默重新塞满缓存。
            bool neverCached = string.IsNullOrWhiteSpace(entry.ThumbnailCacheFile);
            if (neverCached)
            {
                bool allowIsolated = global::MediaTools.Core.AppPaths.IsTestIsolationEnabled;
                string? coverUrl = ParserThumbnailCache.ResolvePrimaryCoverUrl(entry, allowIsolated);
                if (!string.IsNullOrWhiteSpace(coverUrl))
                {
                    ParserCachedThumbnailInfo? fetched = await _thumbnailCache.EnsureCachedAsync(coverUrl, entry.OriginalLink);
                    if (fetched is not null)
                    {
                        entry.UpdateThumbnailMetadata(coverUrl, fetched.Value.FileName, fetched.Value.PixelWidth, fetched.Value.PixelHeight, hasDisplayThumbnail: true);
                        cachedPath = fetched.Value.FullPath;
                        token = entry.Id + "|" + entry.ThumbnailCacheFile;
                        image.Tag = token;
                        ScheduleSave();
                    }
                }
            }
            else
            {
                entry.HasDisplayThumbnail = false;
            }
        }

        if (cachedPath is null)
        {
            image.Source = null;
            image.Visibility = Visibility.Collapsed;
            SyncHistoryThumbOverlay(image, entry, hasImage: false);
            return;
        }

        try
        {
            // 从内存流解码避免 WinUI BitmapImage 长期占用磁盘句柄，确保设置页“一键清理”可彻底删除全部缓存文件。
            byte[] bytes = await File.ReadAllBytesAsync(cachedPath);
            if (!string.Equals(image.Tag as string, token, StringComparison.Ordinal)) return;

            int probedW = entry.ThumbnailPixelWidth;
            int probedH = entry.ThumbnailPixelHeight;
            if ((probedW <= 0 || probedH <= 0)
                && ParserThumbnailCache.TryReadImageDimensions(bytes, out int headerW, out int headerH, out _))
            {
                probedW = headerW;
                probedH = headerH;
            }

            using var memStream = new global::Windows.Storage.Streams.InMemoryRandomAccessStream();
            using (var writer = new global::Windows.Storage.Streams.DataWriter(memStream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                await writer.FlushAsync();
                writer.DetachStream();
            }
            memStream.Seek(0);

            var bitmap = new BitmapImage { DecodePixelWidth = 360 };
            await bitmap.SetSourceAsync(memStream);
            if (!string.Equals(image.Tag as string, token, StringComparison.Ordinal)) return;

            if (probedW <= 0 || probedH <= 0)
            {
                probedW = bitmap.PixelWidth;
                probedH = bitmap.PixelHeight;
            }
            if (probedW > 0 && probedH > 0)
            {
                bool dimsChanged = entry.ThumbnailPixelWidth != probedW || entry.ThumbnailPixelHeight != probedH;
                entry.UpdateThumbnailMetadata(entry.ThumbnailUrl, entry.ThumbnailCacheFile, probedW, probedH, hasDisplayThumbnail: true);
                if (dimsChanged) ScheduleSave();
            }
            else
            {
                entry.HasDisplayThumbnail = true;
            }

            image.Source = bitmap;
            image.Visibility = Visibility.Visible;
            SyncHistoryThumbOverlay(image, entry, hasImage: true);
        }
        catch (Exception error)
        {
            global::MediaTools.Core.Logging.AppLog.Warn("AssetParser", $"历史缩略图解码失败：{error.Message}", error);
            if (!string.Equals(image.Tag as string, token, StringComparison.Ordinal)) return;
            image.Source = null;
            image.Visibility = Visibility.Collapsed;
            entry.HasDisplayThumbnail = false;
            SyncHistoryThumbOverlay(image, entry, hasImage: false);
        }
    }

    private static void SyncHistoryThumbOverlay(Image image, ParserHistoryEntry entry, bool hasImage)
    {
        if (VisualTreeHelper.GetParent(image) is not Grid host) return;
        foreach (UIElement child in host.Children)
        {
            if (child is FontIcon icon && string.Equals(icon.Tag as string, "history-thumb-placeholder", StringComparison.Ordinal))
                icon.Visibility = hasImage ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private void RegisterLiveHistoryImage(Image image)
    {
        for (int i = _liveHistoryImages.Count - 1; i >= 0; i--)
        {
            if (!_liveHistoryImages[i].TryGetTarget(out Image? existing))
            {
                _liveHistoryImages.RemoveAt(i);
                continue;
            }
            if (ReferenceEquals(existing, image)) return;
        }
        _liveHistoryImages.Add(new WeakReference<Image>(image));
    }

    private void RefreshLiveHistoryImagesForEntry(string entryId)
    {
        for (int i = _liveHistoryImages.Count - 1; i >= 0; i--)
        {
            if (!_liveHistoryImages[i].TryGetTarget(out Image? img))
            {
                _liveHistoryImages.RemoveAt(i);
                continue;
            }
            if (img.DataContext is ParserHistoryEntry entry && string.Equals(entry.Id, entryId, StringComparison.Ordinal))
                _ = LoadHistoryThumbnailAsync(img);
        }
    }

    private void OnThumbnailCacheCleared(object? sender, EventArgs args)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            foreach (ParserHistoryEntry entry in _history)
                entry.HasDisplayThumbnail = false;
            for (int i = _liveHistoryImages.Count - 1; i >= 0; i--)
            {
                if (!_liveHistoryImages[i].TryGetTarget(out Image? img))
                {
                    _liveHistoryImages.RemoveAt(i);
                    continue;
                }
                if (img.DataContext is ParserHistoryEntry entry)
                {
                    img.Source = null;
                    img.Visibility = Visibility.Collapsed;
                    SyncHistoryThumbOverlay(img, entry, hasImage: false);
                }
            }
        });
    }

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
        group.ResetThumbnailDimensionsIfUrlChanged(thumbnail);

        if (string.IsNullOrWhiteSpace(thumbnail))
        {
            group.ClearThumbnailDimensions();
            group.ThumbnailStatus = "暂无封面";
            ShowThumbnailPlaceholder(image, group.TypeGlyph, group.ThumbnailStatus);
            if (group.TryMarkThumbnailFailureLogged())
                global::MediaTools.Core.Logging.AppLog.Warn("AssetParser", $"缩略图缺失，资源ID={group.SelectedVariant.Id}。");
            return;
        }
        if (!Uri.TryCreate(thumbnail, UriKind.Absolute, out Uri? uri))
        {
            group.ClearThumbnailDimensions();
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
            group.ClearThumbnailDimensions();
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
            group.ClearThumbnailDimensions();
            group.ThumbnailStatus = "封面加载失败：地址不可用";
            if (group.TryMarkThumbnailFailureLogged())
                global::MediaTools.Core.Logging.AppLog.Warn("AssetParser", $"缩略图加载失败，资源ID={group.SelectedVariant.Id}，HRESULT=0x{error.HResult:X8}。", error);
            ShowThumbnailPlaceholder(image, group.TypeGlyph, group.ThumbnailStatus);
        }
    }

    private void OnThumbnailOpened(object sender, RoutedEventArgs args)
    {
        if (sender is not Image image || image.DataContext is not ParserResultGroup group) return;
        if (!string.Equals(image.Tag as string, group.ThumbnailUrl, StringComparison.Ordinal)) return;
        if (image.Source is BitmapImage bitmap && bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0)
            group.UpdateThumbnailDimensions(group.ThumbnailUrl, bitmap.PixelWidth, bitmap.PixelHeight);
        else
            group.ClearThumbnailDimensions();
        image.Visibility = Visibility.Visible;
        group.ThumbnailStatus = string.Empty;
        ShowThumbnailPlaceholder(image, group.TypeGlyph, string.Empty, collapsed: true);
    }

    private void OnThumbnailFailed(object sender, ExceptionRoutedEventArgs args)
    {
        if (sender is not Image image || image.DataContext is not ParserResultGroup group) return;
        if (!string.Equals(image.Tag as string, group.ThumbnailUrl, StringComparison.Ordinal)) return;
        image.Visibility = Visibility.Collapsed;
        group.ClearThumbnailDimensions();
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
        bool active = _coordinator.IsRunning || _coordinator.PendingCount > 0;
        QueueProgress.IsActive = active;
        QueueProgress.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        QueueStatus.Text = _coordinator.FormatQueueStatus(current);
        if (ParseStopButton is not null)
            ParseStopButton.Visibility = _coordinator.IsRunning ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateParseQueueUi()
    {
        bool active = _coordinator.IsRunning;
        QueueProgress.IsActive = active;
        QueueProgress.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        QueueStatus.Text = _coordinator.FormatQueueStatus(null);
        if (ParseStopButton is not null)
            ParseStopButton.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateHistorySummary()
    {
        string countLabel = _history.Count == 0 ? string.Empty : $"{_history.Count} 条";
        if (InlineHistoryCount is not null) InlineHistoryCount.Text = countLabel;
        if (EmptyInlineHistory is not null) EmptyInlineHistory.Visibility = _history.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (InlineHistoryScroll is not null) InlineHistoryScroll.Visibility = _history.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void BuildResultGroups(ParserHistoryEntry entry)
    {
        _allResultGroups.Clear();
        _allResultGroups.AddRange(AssetParserQueueCoordinator.BuildResultGroups(entry));
        UpdateFilterCounts();
        RefreshVisibleResultGroups();
        UpdateSelectionSummary();
    }

    private void SetFilter(string filter)
    {
        _activeFilter = filter;
        foreach (ToggleButton button in new[] { AllFilterButton, ImageFilterButton, VideoFilterButton, AudioFilterButton })
            button.IsChecked = string.Equals(button.Tag as string, filter, StringComparison.Ordinal);
        RefreshVisibleResultGroups();
    }

    private void UpdateFilterCounts()
    {
        AssetParserQueueCoordinator.FilterCounts counts = AssetParserQueueCoordinator.CountFilters(_allResultGroups);
        AllFilterButton.Content = $"全部 {counts.All}";
        ImageFilterButton.Content = $"图片 {counts.Image}";
        VideoFilterButton.Content = $"视频 {counts.Video}";
        AudioFilterButton.Content = $"音频 {counts.Audio}";
    }

    private void RefreshVisibleResultGroups()
    {
        _visibleResultGroups.Clear();
        foreach (ParserResultGroup group in AssetParserQueueCoordinator.FilterGroups(_allResultGroups, _activeFilter))
            _visibleResultGroups.Add(group);
        ResultsScrollViewer?.ChangeView(null, 0, null, disableAnimation: true);
    }

    private void SelectGroups(Func<ParserResultGroup, bool> predicate)
    {
        foreach (ParserResultGroup group in _allResultGroups) group.IsSelected = predicate(group);
        UpdateSelectionSummary();
    }

    private void UpdateSelectionSummary()
    {
        int selected = _allResultGroups.Count(group => group.IsSelected);
        SelectionSummary.Text = $"已选 {selected} 项";
        DownloadSelectedButton.Content = $"下载已选 ({selected})";
        DownloadSelectedButton.IsEnabled = selected > 0 && _currentEntry is not null;
    }

    private static void LogParseFailure(string category, Exception error)
        => global::MediaTools.Core.Logging.AppLog.Warn("AssetParser",
            $"解析失败，类别={category}，异常={error.GetType().Name}，HRESULT=0x{error.HResult:X8}。", error);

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
            await _localStore.SaveAsync(AssetParserQueueCoordinator.CreateSnapshot(_localData, _downloadMode, _parseSource));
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

    private static void OpenContainingFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            global::MediaTools.Core.Logging.AppLog.Warn("AssetParser", "下载完成但文件路径为空，无法自动打开资源管理器。");
            return;
        }
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (File.Exists(path))
            {
                global::MediaTools.Core.Logging.AppLog.Info("AssetParser", $"下载完成，自动打开资源管理器并定位：{path}");
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = false })?.Dispose();
            }
            else if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                global::MediaTools.Core.Logging.AppLog.Info("AssetParser", $"下载完成，自动打开下载目录：{dir}");
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = false })?.Dispose();
            }
            else
            {
                global::MediaTools.Core.Logging.AppLog.Warn("AssetParser", $"下载完成但目标文件与目录均不存在，跳过打开：{path}");
            }
        }
        catch (Exception error)
        {
            global::MediaTools.Core.Logging.AppLog.Warn("AssetParser", $"自动打开下载目录失败：{path}", error);
        }
    }

    private async Task ShowDemoResultAsync()
    {
        string thumbnailUrl = string.Empty;
        string? demoThumbnail = Environment.GetEnvironmentVariable("MEDIATOOLS_PARSER_DEMO_THUMBNAIL");
        if (global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(demoThumbnail ?? string.Empty)
            && File.Exists(demoThumbnail))
            thumbnailUrl = new Uri(Path.GetFullPath(demoThumbnail)).AbsoluteUri;
        bool simulateFallback = string.Equals(Environment.GetEnvironmentVariable("MEDIATOOLS_PARSER_DEMO_FALLBACK"), "1", StringComparison.Ordinal);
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
        DisplayResult(entry, "模拟扩展字段：网站新字段可容错展示，不影响已识别素材。", usedImageFallback: simulateFallback, fallbackReason: simulateFallback ? "未解析到视频，已自动展示图片结果" : string.Empty);
        await ApplyDownloadModeAsync(entry);
        _ = CacheEntryThumbnailAsync(entry);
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
        SyncFeedbackHostVisibility();
    }

    private void ShowAccountFeedback(string message, InfoBarSeverity severity)
    {
        AccountFeedback.Message = message;
        AccountFeedback.Severity = severity;
        AccountFeedback.Title = severity == InfoBarSeverity.Success ? "账号已保存" : "账号管理失败";
        AccountFeedback.IsOpen = true;
        SyncFeedbackHostVisibility();
    }

    private void OnFeedbackBarClosed(InfoBar sender, InfoBarClosedEventArgs args) => SyncFeedbackHostVisibility();

    private void SyncFeedbackHostVisibility()
    {
        FeedbackHost.Visibility = (ParserFeedback.IsOpen || AccountFeedback.IsOpen)
            ? Visibility.Visible
            : Visibility.Collapsed;
        UpdateResultPanelMaxHeight();
    }

    private static void EnumerateVisual<T>(DependencyObject root, List<T> target) where T : DependencyObject
    {
        if (root is T match) target.Add(match);
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++) EnumerateVisual(VisualTreeHelper.GetChild(root, i), target);
    }

    internal string VerifyParserPersistentInputAndAlignmentForTest()
    {
        UpdateLayout();
        var errors = new List<string>();
        void Check(bool ok, string label) { if (!ok) errors.Add(label); }

        bool inputVisible = InputConfigCard.Visibility == Visibility.Visible && InputConfigCard.ActualHeight > 40d;
        Check(inputVisible, "InputConfigCard 常驻 Visible 且有高度");
        Check(LinksBox.IsEnabled && LinksBox.Visibility == Visibility.Visible, "LinksBox 可交互");
        bool focusOk = LinksBox.Focus(FocusState.Programmatic);
        Check(focusOk && LinksBox.FocusState != FocusState.Unfocused, "LinksBox 可聚焦");
        global::Windows.Foundation.Point inputOrigin = InputConfigCard.TransformToVisual(this).TransformPoint(new global::Windows.Foundation.Point(0, 0));
        global::Windows.Foundation.Point resultOrigin = CurrentResultPanel.TransformToVisual(this).TransformPoint(new global::Windows.Foundation.Point(0, 0));
        global::Windows.Foundation.Rect resultBounds = CurrentResultPanel.TransformToVisual(this).TransformBounds(new global::Windows.Foundation.Rect(0, 0, CurrentResultPanel.ActualWidth, CurrentResultPanel.ActualHeight));
        Check(inputOrigin.Y + InputConfigCard.ActualHeight <= resultOrigin.Y + 1d, "输入区仍在结果区上方未被位移/覆盖");
        Check(CurrentResultPanel.Visibility == Visibility.Visible && CurrentResultPanel.ActualWidth > 40d, "中间结果区可见");
        if (InlineHistoryCard is FrameworkElement historyBesideResults)
        {
            global::Windows.Foundation.Point historyOrigin = historyBesideResults.TransformToVisual(this).TransformPoint(new global::Windows.Foundation.Point(0, 0));
            Check(resultOrigin.X + CurrentResultPanel.ActualWidth <= historyOrigin.X + 1.5d, "结果只在中间区域，历史在右侧");
        }

        string resultDetail = "results=0";
        if (_hasVisibleResults)
        {
            Check(ResultsScrollViewer.Visibility == Visibility.Visible, "有结果时结果滚动区可见");
            Check(EmptyResultsPanel.Visibility == Visibility.Collapsed, "有结果时空态提示折叠");
            Check(ResultsScrollViewer.ActualHeight > 20d && ResultsScrollViewer.ActualHeight < ActualHeight, "解析结果区高度有界并内部滚动");
            if (ResultsList is ItemsControl resultItems && ResultsScrollViewer.Visibility == Visibility.Visible)
            {
                var rows = new List<(double Top, double Bottom)>();
                if (resultItems.ItemsPanelRoot is Panel resultPanel)
                {
                    for (int i = 0; i < resultPanel.Children.Count; i++)
                    {
                        if (resultPanel.Children[i] is not FrameworkElement child || child.ActualHeight <= 0) continue;
                        var b = child.TransformToVisual(ResultsScrollViewer).TransformBounds(new global::Windows.Foundation.Rect(0, 0, child.ActualWidth, child.ActualHeight));
                        rows.Add((b.Top, b.Bottom));
                    }
                }
                if (rows.Count == 0) Check(false, "结果区存在可量测卡片");
                else
                {
                    double firstTop = rows.Min(r => r.Top);
                    var firstRow = rows.Where(r => r.Top <= firstTop + 2d).ToList();
                    double viewport = ResultsScrollViewer.ActualHeight;
                    double maxBottom = firstRow.Max(r => r.Bottom);
                    double minTop = firstRow.Min(r => r.Top);
                    Check(minTop >= -1d && maxBottom <= viewport + 1.5d, "结果首排卡完整落在 ResultsScrollViewer 可视区内不被裁切");
                    resultDetail = $"results total={rows.Count} firstRow={firstRow.Count} top={minTop:0.#} bottom={maxBottom:0.#} viewport={viewport:0.#}";
                }
            }
            else Check(false, "结果列表/滚动区不可见");
        }
        else
        {
            // 空结果是定版空态：输入行常驻，中间只出空态提示，结果列表不占位；不得把 results=0 当成定位失败。
            Check(!_hasVisibleResults && EmptyResultsPanel.Visibility == Visibility.Visible
                && EmptyResults.Visibility == Visibility.Visible && EmptyResults.ActualHeight > 8d,
                "空结果时中间区域显示空态提示");
            Check(ResultsScrollViewer.Visibility == Visibility.Collapsed && ResultsList.Visibility == Visibility.Collapsed,
                "空结果时结果列表不占位");
            var emptyBounds = EmptyResultsPanel.TransformToVisual(this).TransformBounds(
                new global::Windows.Foundation.Rect(0, 0, EmptyResultsPanel.ActualWidth, EmptyResultsPanel.ActualHeight));
            Check(emptyBounds.Top >= resultBounds.Top - 1d && emptyBounds.Bottom <= resultBounds.Bottom + 1.5d
                && emptyBounds.Left >= resultBounds.Left - 1d && emptyBounds.Right <= resultBounds.Right + 1.5d,
                "空态提示落在中间结果区内");
            resultDetail = $"results=0 empty=visible emptyH={EmptyResultsPanel.ActualHeight:0.#}";
        }

        string historyDetail = "history=0";
        double titleXSpread = 0d, buttonXSpread = 0d;
        int historyCount = 0;
        if (InlineHistoryCard is FrameworkElement historyCard)
        {
            var texts = new List<TextBlock>();
            EnumerateVisual(historyCard, texts);
            TextBlock? historyTitle = texts.FirstOrDefault(t => string.Equals(t.Text, "解析历史", StringComparison.Ordinal));
            Check(historyTitle is not null, "找到解析历史标题");
            if (historyTitle is not null)
            {
                var tb = historyTitle.TransformToVisual(historyCard).TransformBounds(new global::Windows.Foundation.Rect(0, 0, historyTitle.ActualWidth, historyTitle.ActualHeight));
                Check(historyTitle.Visibility == Visibility.Visible && historyTitle.ActualHeight >= 10d && tb.Top >= -1d && tb.Bottom <= historyCard.ActualHeight + 1d,
                    "解析历史标题完整可见未被压缩/裁切");
                historyDetail = $"titleY={tb.Top:0.#}..{tb.Bottom:0.#}";
            }
            var titleXs = new List<double>();
            var buttonXs = new List<double>();
            var metaXs = new List<double>();
            if (InlineHistoryList is ItemsControl historyItems)
            {
                if (historyItems.ItemsPanelRoot is Panel historyPanel)
                for (int i = 0; i < historyPanel.Children.Count; i++)
                {
                    if (historyPanel.Children[i] is not FrameworkElement itemRoot || itemRoot.ActualHeight <= 0) continue;
                    historyCount++;
                    var itemTexts = new List<TextBlock>();
                    EnumerateVisual(itemRoot, itemTexts);
                    TextBlock? title = itemTexts.FirstOrDefault(t => Math.Abs(t.FontSize - 12.5) < 0.01 && t.TextWrapping == TextWrapping.Wrap && t.MaxLines == 2);
                    TextBlock? meta = itemTexts.FirstOrDefault(t => t.FontSize <= 11.5 && t.TextTrimming == TextTrimming.CharacterEllipsis && t.MaxLines == 1);
                    var buttons = new List<Button>();
                    EnumerateVisual(itemRoot, buttons);
                    Button? firstButton = buttons.FirstOrDefault();
                    if (title is not null) titleXs.Add(title.TransformToVisual(historyItems).TransformPoint(new global::Windows.Foundation.Point(0, 0)).X);
                    if (meta is not null) metaXs.Add(meta.TransformToVisual(historyItems).TransformPoint(new global::Windows.Foundation.Point(0, 0)).X);
                    if (firstButton is not null) buttonXs.Add(firstButton.TransformToVisual(historyItems).TransformPoint(new global::Windows.Foundation.Point(0, 0)).X);
                }
            }
            Check(historyCount >= 4 && titleXs.Count == historyCount && metaXs.Count == historyCount && buttonXs.Count == historyCount, "历史卡四类条目均可量测标题/元信息/按钮行");
            Check(titleXs.Count > 0 && titleXs.Max() - titleXs.Min() <= 0.6d && metaXs.Count > 0 && metaXs.Max() - metaXs.Min() <= 0.6d && buttonXs.Count > 0 && buttonXs.Max() - buttonXs.Min() <= 0.6d,
                "历史卡标题/元信息/按钮行左边缘全卡对齐同 x");
            if (titleXs.Count > 0 && buttonXs.Count > 0)
            {
                titleXSpread = titleXs.Max() - titleXs.Min();
                buttonXSpread = buttonXs.Max() - buttonXs.Min();
                historyDetail += $" cards={historyCount} titleX=[{string.Join(",", titleXs.Select(x => x.ToString("0.0")))}] metaX=[{string.Join(",", metaXs.Select(x => x.ToString("0.0")))}] buttonX=[{string.Join(",", buttonXs.Select(x => x.ToString("0.0")))}] titleSpread={titleXSpread:0.00} buttonSpread={buttonXSpread:0.00}";
            }
            if (InlineHistoryScroll is ScrollViewer historyScroll && historyScroll.Visibility == Visibility.Visible)
            {
                Check(historyScroll.ActualHeight > 20d && historyScroll.ActualHeight < ActualHeight, "解析历史区高度有界并内部滚动");
                var hb = historyCard.TransformToVisual(this).TransformBounds(new global::Windows.Foundation.Rect(0, 0, historyCard.ActualWidth, historyCard.ActualHeight));
                historyDetail += $" historyScrollH={historyScroll.ActualHeight:0.#} historyCardH={historyCard.ActualHeight:0.#} historyCardY={hb.Top:0.#}..{hb.Bottom:0.#}";
            }
            else Check(false, "InlineHistoryScroll 可见");
        }
        string detail = $"inputVisible={inputVisible} inputTop={inputOrigin.Y:0.#} inputH={InputConfigCard.ActualHeight:0.#} resultTop={resultOrigin.Y:0.#} resultH={CurrentResultPanel.ActualHeight:0.#} resultBottom={resultBounds.Bottom:0.#} linksFocused={focusOk} | {resultDetail} | {historyDetail}";
        return (errors.Count == 0 ? "PASS: " : "FAIL: ") + detail + (errors.Count > 0 ? " | errors=" + string.Join("; ", errors) : "");
    }

    internal async Task SeedUniformHistoryDemoForTestAsync()
    {
        if (!global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
            || _history.Any(e => e.OriginalLink.StartsWith("https://example.invalid/land", StringComparison.Ordinal))) return;
        string cacheDir = _thumbnailCache.CacheDirectory;
        Directory.CreateDirectory(cacheDir);
        string landFile = "demo-land.bmp";
        string portFile = "demo-port.bmp";
        string sqFile = "demo-square.bmp";
        WriteDemoBmp(Path.Combine(cacheDir, landFile), 256, 144, 48, 128, 210);
        WriteDemoBmp(Path.Combine(cacheDir, portFile), 144, 256, 214, 108, 68);
        WriteDemoBmp(Path.Combine(cacheDir, sqFile), 180, 180, 62, 168, 124);

        var samples = new[]
        {
            new ParserHistoryEntry
            {
                OriginalLink = "https://example.invalid/land",
                Source = "parse-video",
                CreatedAt = DateTimeOffset.Now.AddMinutes(-3),
                Title = "横版 16:9 航拍城市夜景延时摄影素材精选（超长标题两行自动截断测试文本）",
                Status = "解析完成",
                DownloadStatus = "已完成",
                ThumbnailCacheFile = landFile,
                ThumbnailPixelWidth = 1920,
                ThumbnailPixelHeight = 1080,
                HasDisplayThumbnail = true,
                MediaItems = new List<ParserMediaItem> { new() { Type = "视频", Name = "city.mp4", Url = "https://example.invalid/city.mp4" } }
            },
            new ParserHistoryEntry
            {
                OriginalLink = "https://example.invalid/port",
                Source = "parse-video",
                CreatedAt = DateTimeOffset.Now.AddMinutes(-12),
                Title = "竖版 9:16 街头人像光影短视频原片",
                Status = "解析完成",
                DownloadStatus = "待下载",
                ThumbnailCacheFile = portFile,
                ThumbnailPixelWidth = 1080,
                ThumbnailPixelHeight = 1920,
                HasDisplayThumbnail = true,
                MediaItems = new List<ParserMediaItem> { new() { Type = "视频", Name = "portrait.mp4", Url = "https://example.invalid/portrait.mp4" } }
            },
            new ParserHistoryEntry
            {
                OriginalLink = "https://example.invalid/sq",
                Source = "flyparse",
                CreatedAt = DateTimeOffset.Now.AddMinutes(-25),
                Title = "方版 1:1 胶片静物摄影九宫格图集",
                Status = "解析完成",
                DownloadStatus = "已完成",
                ThumbnailCacheFile = sqFile,
                ThumbnailPixelWidth = 1080,
                ThumbnailPixelHeight = 1080,
                HasDisplayThumbnail = true,
                MediaItems = new List<ParserMediaItem>
                {
                    new() { Type = "图片", Name = "p1.jpg", Url = "https://example.invalid/p1.jpg" },
                    new() { Type = "图片", Name = "p2.jpg", Url = "https://example.invalid/p2.jpg" }
                }
            },
            new ParserHistoryEntry
            {
                OriginalLink = "https://example.invalid/audio",
                Source = "parse-video",
                CreatedAt = DateTimeOffset.Now.AddHours(-1),
                Title = "纯音频环境声采样无封面条目（紧凑徽章不留大片空白）",
                Status = "解析完成",
                DownloadStatus = "已完成",
                HasDisplayThumbnail = false,
                MediaItems = new List<ParserMediaItem> { new() { Type = "音频", Name = "ambient.mp3", Url = "https://example.invalid/ambient.mp3" } }
            }
        };

        foreach (ParserHistoryEntry entry in samples)
        {
            _localData.History.Add(entry);
            _history.Add(entry);
        }
        UpdateHistorySummary();
        await Task.Delay(120);
    }

    private static void WriteDemoBmp(string path, int width, int height, byte r, byte g, byte b)
    {
        int stride = ((width * 3 + 3) / 4) * 4;
        int imageSize = stride * height;
        int fileSize = 54 + imageSize;
        var bytes = new byte[fileSize];
        bytes[0] = (byte)'B'; bytes[1] = (byte)'M';
        BitConverter.GetBytes(fileSize).CopyTo(bytes, 2);
        BitConverter.GetBytes(54).CopyTo(bytes, 10);
        BitConverter.GetBytes(40).CopyTo(bytes, 14);
        BitConverter.GetBytes(width).CopyTo(bytes, 18);
        BitConverter.GetBytes(height).CopyTo(bytes, 22);
        BitConverter.GetBytes((short)1).CopyTo(bytes, 26);
        BitConverter.GetBytes((short)24).CopyTo(bytes, 28);
        BitConverter.GetBytes(imageSize).CopyTo(bytes, 34);
        for (int y = 0; y < height; y++)
        {
            int row = 54 + y * stride;
            double fy = (double)y / Math.Max(1, height - 1);
            for (int x = 0; x < width; x++)
            {
                double fx = (double)x / Math.Max(1, width - 1);
                bool frame = x < 6 || y < 6 || x >= width - 6 || y >= height - 6;
                int offset = row + x * 3;
                bytes[offset] = frame ? (byte)245 : (byte)Math.Clamp(b + (int)((fx - 0.5) * 44), 20, 240);
                bytes[offset + 1] = frame ? (byte)245 : (byte)Math.Clamp(g + (int)((fy - 0.5) * 44), 20, 240);
                bytes[offset + 2] = frame ? (byte)245 : (byte)Math.Clamp(r + (int)((0.5 - fx) * 44), 20, 240);
            }
        }
        File.WriteAllBytes(path, bytes);
    }

    private sealed record ProgressBinding(ParserMediaItem Item, PropertyChangedEventHandler Handler);
    private sealed record CancelBinding(ParserMediaItem Item, PropertyChangedEventHandler Handler);
    private sealed record ErrorBinding(ParserMediaItem Item, PropertyChangedEventHandler Handler);
}

/// <summary>解析结果卡片顶对齐多列流式面板：保留每张卡片各自宽高比尺寸，不强制等宽或等高裁切。</summary>
public sealed class ParserResultWrapPanel : Panel
{
    public static readonly DependencyProperty SpacingProperty = DependencyProperty.Register(
        nameof(Spacing),
        typeof(double),
        typeof(ParserResultWrapPanel),
        new PropertyMetadata(AssetParserCardLayout.DefaultSpacing, OnSpacingChanged));

    public double Spacing
    {
        get => (double)GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    private static void OnSpacingChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
        => ((ParserResultWrapPanel)sender).InvalidateMeasure();

    protected override global::Windows.Foundation.Size MeasureOverride(global::Windows.Foundation.Size availableSize)
    {
        if (Children.Count == 0) return new global::Windows.Foundation.Size(0, 0);
        var sizes = new (double Width, double Height)[Children.Count];
        double childMaxWidth = double.IsFinite(availableSize.Width) && availableSize.Width > 0
            ? availableSize.Width
            : double.PositiveInfinity;
        for (int index = 0; index < Children.Count; index++)
        {
            UIElement child = Children[index];
            child.Measure(new global::Windows.Foundation.Size(childMaxWidth, double.PositiveInfinity));
            sizes[index] = (child.DesiredSize.Width, child.DesiredSize.Height);
        }
        ParserWrapLayout layout = AssetParserCardLayout.LayoutWrap(sizes, availableSize.Width, Spacing);
        return new global::Windows.Foundation.Size(layout.TotalWidth, layout.TotalHeight);
    }

    protected override global::Windows.Foundation.Size ArrangeOverride(global::Windows.Foundation.Size finalSize)
    {
        if (Children.Count == 0) return finalSize;
        var sizes = new (double Width, double Height)[Children.Count];
        for (int index = 0; index < Children.Count; index++)
        {
            global::Windows.Foundation.Size desired = Children[index].DesiredSize;
            sizes[index] = (desired.Width, desired.Height);
        }
        ParserWrapLayout layout = AssetParserCardLayout.LayoutWrap(sizes, finalSize.Width, Spacing);
        for (int index = 0; index < Children.Count; index++)
        {
            ParserWrapRect slot = layout.Slots[index];
            Children[index].Arrange(new global::Windows.Foundation.Rect(slot.X, slot.Y, slot.Width, slot.Height));
        }
        return new global::Windows.Foundation.Size(Math.Max(finalSize.Width, layout.TotalWidth), layout.TotalHeight);
    }
}
