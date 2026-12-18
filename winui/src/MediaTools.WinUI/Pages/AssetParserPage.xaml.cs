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
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Markup;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using MediaTools.Services.AssetParser;

namespace MediaTools.WinUI.Pages;

public sealed partial class AssetParserPage : Page
{
    private readonly ObservableCollection<ParserMediaItem> _results = new();
    private readonly ObservableCollection<ParserHistoryEntry> _history = new();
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
    private bool _batchDownloadPending;

    public AssetParserPage()
    {
        InitializeComponent();
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
        ResultsList.ItemsSource = _results;
        HistoryList.ItemsSource = _history;
        ResultsList.ItemTemplate = (DataTemplate)XamlReader.Load("<DataTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"><Border Padding=\"10\" Margin=\"0,3\" Background=\"{ThemeResource StudioSurfaceInsetBrush}\" CornerRadius=\"8\"><StackPanel Spacing=\"3\"><TextBlock Text=\"{Binding Name}\" FontWeight=\"SemiBold\"/><TextBlock Text=\"{Binding Type}\" FontSize=\"12\"/><TextBlock Text=\"{Binding Quality}\" FontSize=\"12\"/><TextBlock Text=\"{Binding DownloadStatusDisplay}\" FontSize=\"12\"/></StackPanel></Border></DataTemplate>");
        HistoryList.ItemTemplate = (DataTemplate)Resources["ParserHistoryItemTemplate"];
        _apiClient = new MediaParserApiClient(_authStore);
        _downloadManager = new ParserDownloadManager();
        _downloadManager.Changed += OnDownloadChanged;
        _persistTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _persistTimer.Tick += async (_, _) => { _persistTimer.Stop(); await SaveStateAsync(); };
        Loaded += OnPageLoaded;
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs args)
    {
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
            foreach (ParserHistoryEntry entry in _localData.History.OrderByDescending(item => item.CreatedAt)) _history.Add(entry);
            DownloadPathBox.Text = _localData.Options.DownloadDirectory;
            OpenFolderCheckBox.IsChecked = _localData.Options.OpenFolderAfterDownload;
            SelectMode(_localData.Options.DownloadMode);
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
            else await TestScreenshotCapture.CaptureAsync("assetparser");
        }
        catch (Exception)
        {
            ShowFeedback("本地解析历史读取失败。", InfoBarSeverity.Warning);
        }
    }

    private void RestorePendingDownloads()
    {
        foreach (ParserHistoryEntry entry in _localData.History)
        {
            foreach (ParserMediaItem item in entry.MediaItems)
            {
                if (item.DownloadStatus is not (ParserDownloadStatus.Queued or ParserDownloadStatus.Downloading or ParserDownloadStatus.Paused)) continue;
                if (item.DownloadStatus != ParserDownloadStatus.Paused)
                {
                    item.DownloadStatus = ParserDownloadStatus.Queued;
                    item.ErrorMessage = string.Empty;
                }
                if (!_results.Contains(item)) _results.Add(item);
                if (item.DownloadStatus == ParserDownloadStatus.Queued)
                    _downloadManager.Enqueue(CreateDownloadRequest(entry, item));
                if (_currentEntry is null)
                {
                    _currentEntry = entry;
                    CurrentTitle.Text = entry.Title;
                    CurrentSummary.Text = "已恢复未完成下载";
                    CurrentResultPanel.Visibility = Visibility.Visible;
                }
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
            _currentEntry = null;
            CurrentResultPanel.Visibility = Visibility.Collapsed;
            _batchDownloadPending = false;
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
        if (GetMode() == "batch") _batchDownloadPending = true;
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
                    entry.Title = string.IsNullOrWhiteSpace(result.Title) ? GetLinkDisplayName(queued.Link) : result.Title;
                    entry.Text = result.Text;
                    entry.MediaItems = result.MediaItems;
                    entry.Status = result.IsEmpty ? "结果为空" : "解析完成";
                    entry.Summary = result.IsEmpty ? "结果为空，网站没有返回可用素材或文案。" : result.Summary;
                    _localData.History.Insert(0, entry);
                    _history.Insert(0, entry);
                    _currentEntry = entry;
                    foreach (ParserMediaItem item in result.MediaItems) _results.Add(item);
                    DisplayResult(entry, result.AdditionalInfo);
                    ApplyDownloadMode(entry);
                    await SaveStateAsync();
                }
                catch (ParserAuthenticationException error)
                {
                    AddFailedHistory(entry, "登录失败", error.Message);
                }
                catch (ParserApiException error)
                {
                    AddFailedHistory(entry, "解析失败", error.Message);
                }
                catch (HttpRequestException)
                {
                    AddFailedHistory(entry, "网络异常", "网络异常，请检查连接后点击重新解析。");
                }
                catch (OperationCanceledException)
                {
                    AddFailedHistory(entry, "解析失败", "请求超时或已取消，请稍后重试。");
                }
                catch (Exception)
                {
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
        else if (_batchDownloadPending)
        {
            _batchDownloadPending = false;
            await DownloadSelectedAsync();
        }
    }

    private void AddFailedHistory(ParserHistoryEntry entry, string status, string message)
    {
        entry.Title = GetLinkDisplayName(entry.OriginalLink);
        entry.Status = status;
        entry.Summary = message;
        entry.DownloadStatus = "未下载";
        _localData.History.Insert(0, entry);
        _history.Insert(0, entry);
        UpdateHistorySummary();
        ShowFeedback(message, InfoBarSeverity.Error);
        _ = SaveStateAsync();
    }

    private void ApplyDownloadMode(ParserHistoryEntry entry)
    {
        if (entry.MediaItems.Count == 0)
        {
            UpdateHistorySummary();
            return;
        }

        string mode = GetMode();
        if (mode == "automatic")
        {
            foreach (ParserMediaItem item in SelectAutomaticItems(entry.MediaItems)) item.IsSelected = true;
            QueueDownloads(entry, entry.MediaItems.Where(item => item.IsSelected).ToArray());
        }
        else if (mode == "batch")
        {
            foreach (ParserMediaItem item in entry.MediaItems) item.IsSelected = true;
        }
        UpdateHistorySummary();
    }

    private static IEnumerable<ParserMediaItem> SelectAutomaticItems(IReadOnlyList<ParserMediaItem> items)
    {
        foreach (ParserMediaItem image in items.Where(item => item.Type == "图片")) yield return image;
        foreach (IGrouping<string, ParserMediaItem> group in items.Where(item => item.Type == "视频").GroupBy(item => item.GroupKey))
        {
            ParserMediaItem? best = group.OrderByDescending(GetQualityScore).FirstOrDefault();
            if (best is not null) yield return best;
        }
        foreach (ParserMediaItem item in items.Where(item => item.Type != "图片" && item.Type != "视频")) yield return item;
    }

    private static int GetQualityScore(ParserMediaItem item)
    {
        Match match = Regex.Match(item.Quality, @"(?<number>\d+(?:\.\d+)?)\s*(?<unit>[KkPp]?)");
        if (!match.Success) return 0;
        if (!double.TryParse(match.Groups["number"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)) return 0;
        string unit = match.Groups["unit"].Value;
        if (unit.Equals("K", StringComparison.OrdinalIgnoreCase)) value *= 1000;
        return (int)Math.Min(int.MaxValue, Math.Round(value));
    }

    private void DisplayResult(ParserHistoryEntry entry, string additionalInfo)
    {
        CurrentResultPanel.Visibility = Visibility.Visible;
        CurrentTitle.Text = entry.Title;
        CurrentSummary.Text = entry.Summary;
        CaptionText.Text = entry.Text;
        CaptionPanel.Visibility = string.IsNullOrWhiteSpace(entry.Text) ? Visibility.Collapsed : Visibility.Visible;
        CopyTextButton.IsEnabled = !string.IsNullOrWhiteSpace(entry.Text);
        SaveTextButton.IsEnabled = !string.IsNullOrWhiteSpace(entry.Text);
        ExtraInfoText.Text = additionalInfo;
        ExtraInfoPanel.Visibility = string.IsNullOrWhiteSpace(additionalInfo) ? Visibility.Collapsed : Visibility.Visible;
        EmptyResults.Visibility = entry.MediaItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ResultsList.Visibility = entry.MediaItems.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        UpdateHistorySummary();
    }

    private async Task DownloadSelectedAsync()
    {
        ParserMediaItem[] selected = _results.Where(item => item.IsSelected).ToArray();
        if (selected.Length == 0)
        {
            MainWindow.ActiveShell?.ShowToast("先勾选要下载的素材");
            return;
        }
        foreach (IGrouping<ParserHistoryEntry?, ParserMediaItem> group in selected.GroupBy(FindEntry))
        {
            if (group.Key is not null) QueueDownloads(group.Key, group);
        }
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
        => new()
        {
            EntryId = entry.Id,
            ItemId = item.Id,
            Url = item.Url,
            Title = entry.Title,
            ItemName = item.Name,
            Type = item.Type,
            Format = item.Format,
            DownloadDirectory = _localData.Options.DownloadDirectory
        };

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

    private void OnPauseDownload(object sender, RoutedEventArgs args)
    {
        if (GetItem(sender) is ParserMediaItem item && FindEntry(item) is ParserHistoryEntry entry)
            _downloadManager.Pause(entry.Id, item.Id);
    }

    private void OnResumeDownload(object sender, RoutedEventArgs args)
    {
        if (GetItem(sender) is ParserMediaItem item && FindEntry(item) is ParserHistoryEntry entry)
        {
            item.DownloadStatus = ParserDownloadStatus.Queued;
            item.ErrorMessage = string.Empty;
            _downloadManager.Enqueue(CreateDownloadRequest(entry, item));
        }
    }

    private void OnCancelDownload(object sender, RoutedEventArgs args)
    {
        if (GetItem(sender) is ParserMediaItem item && FindEntry(item) is ParserHistoryEntry entry)
            _downloadManager.Cancel(CreateDownloadRequest(entry, item));
    }

    private static ParserMediaItem? GetItem(object sender) => (sender as FrameworkElement)?.DataContext as ParserMediaItem;

    private ParserHistoryEntry? FindEntry(ParserMediaItem item)
        => _localData.History.FirstOrDefault(entry => entry.MediaItems.Contains(item));

    private void OnClearInput(object sender, RoutedEventArgs args) => LinksBox.Text = string.Empty;

    private void OnDownloadModeChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_initialized || GetModeItem() is not ComboBoxItem item || item.Tag is not string mode) return;
        _localData.Options.DownloadMode = mode;
        if (mode == "batch" && (_queueRunning || _pendingLinks.Count > 0)) _batchDownloadPending = true;
        ScheduleSave();
    }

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
        DownloadPathBox.Text = folder.Path;
        await SaveStateAsync();
    }

    private void OnDownloadSelected(object sender, RoutedEventArgs args) => _ = DownloadSelectedAsync();

    private async void OnManageParserAccount(object sender, RoutedEventArgs args) => await ManageAccountAsync();

    private async Task ManageAccountAsync()
    {
        try
        {
            bool saved = await ParserAccountDialog.ShowAsync(XamlRoot, ActualTheme, _authStore, _apiClient);
            if (saved) ShowFeedback("账号已保存在本机，后续解析会自动登录。", InfoBarSeverity.Success);
        }
        catch (Exception error)
        {
            ShowFeedback("账号管理失败：" + error.Message, InfoBarSeverity.Error);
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
        foreach (ParserMediaItem media in entry.MediaItems) media.IsSelected = true;
        if (!_results.Any(item => entry.MediaItems.Contains(item)))
        {
            _results.Clear();
            foreach (ParserMediaItem media in entry.MediaItems) _results.Add(media);
            _currentEntry = entry;
            DisplayResult(entry, string.Empty);
        }
        QueueDownloads(entry, entry.MediaItems);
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
            _currentEntry = _localData.History.FirstOrDefault(record => record.MediaItems.Any(_results.Contains));
            if (_currentEntry is null)
                CurrentResultPanel.Visibility = Visibility.Collapsed;
            else
                DisplayResult(_currentEntry, string.Empty);
        }
        else
        {
            EmptyResults.Visibility = _results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ResultsList.Visibility = _results.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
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
        if (sender is not Image image || image.DataContext is not ParserMediaItem item
            || !Uri.TryCreate(item.ThumbnailUrl, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) return;
        try { image.Source = new BitmapImage(uri); }
        catch (Exception) { image.Visibility = Visibility.Collapsed; }
    }

    private void OnThumbnailFailed(object sender, ExceptionRoutedEventArgs args)
    {
        if (sender is Image image) image.Visibility = Visibility.Collapsed;
    }

    private void OnItemProgressLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is not ProgressBar bar || bar.DataContext is not ParserMediaItem item) return;
        DetachProgressBinding(bar);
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

    private void OnItemProgressUnloaded(object sender, RoutedEventArgs args)
    {
        if (sender is ProgressBar bar) DetachProgressBinding(bar);
    }

    private static void DetachProgressBinding(ProgressBar bar)
    {
        if (bar.Tag is ProgressBinding binding)
        {
            binding.Item.PropertyChanged -= binding.Handler;
            bar.Tag = null;
        }
    }

    private void UpdateQueueStatus(string? current)
    {
        QueueProgress.IsActive = _queueRunning || _pendingLinks.Count > 0;
        if (_queueRunning)
            QueueStatus.Text = _pendingLinks.Count == 0 ? "正在解析：" + current : $"正在解析，队列中还有 {_pendingLinks.Count} 条";
        else if (_pendingLinks.Count > 0) QueueStatus.Text = $"排队中：{_pendingLinks.Count} 条";
        else QueueStatus.Text = "准备就绪";
    }

    private void UpdateHistorySummary()
    {
        HistoryCount.Text = _history.Count == 0 ? string.Empty : $"{_history.Count} 条记录";
        EmptyHistory.Visibility = _history.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        HistoryList.Visibility = _history.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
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
                global::MediaTools.Core.Logging.AppLog.Warn("AssetParser", "Roaming 历史目录不可写，已切换本机备用目录：" + _localStore.HistoryPath, fallbackError);
                _localStore.ClearFallbackError();
                ShowFeedback("历史已保存到本机备用目录。", InfoBarSeverity.Warning);
            }
        }
        catch (Exception error)
        {
            global::MediaTools.Core.Logging.AppLog.Error("AssetParser", "解析历史保存失败，路径：" + _localStore.HistoryPath, error);
            string detail = error is UnauthorizedAccessException
                ? "本机解析数据目录没有写入权限。"
                : error is IOException ? "本机解析数据写入失败，请检查磁盘空间或文件占用。"
                : "本机解析数据写入失败。";
            ShowFeedback(detail + $"（0x{error.HResult:X8}）", InfoBarSeverity.Warning);
        }
    }

    private ParserLocalData CreateSnapshot()
    {
        var snapshot = new ParserLocalData
        {
            Options = new ParserAppOptions
            {
                DownloadDirectory = _localData.Options.DownloadDirectory,
                DownloadMode = _localData.Options.DownloadMode,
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
                    Format = item.Format,
                    Size = item.Size,
                    IsSelected = item.IsSelected,
                    DownloadStatus = item.DownloadStatus,
                    Progress = item.Progress,
                    LocalPath = item.LocalPath,
                    ErrorMessage = item.ErrorMessage
                });
            snapshot.History.Add(copy);
        }
        return snapshot;
    }

    private void SelectMode(string mode)
    {
        for (int index = 0; index < DownloadModeBox.Items.Count; index++)
        {
            if (DownloadModeBox.Items[index] is ComboBoxItem item && string.Equals(item.Tag as string, mode, StringComparison.Ordinal))
            {
                DownloadModeBox.SelectedIndex = index;
                return;
            }
        }
        DownloadModeBox.SelectedIndex = 0;
        _localData.Options.DownloadMode = "automatic";
    }

    private string GetMode() => (GetModeItem()?.Tag as string) ?? "automatic";

    private ComboBoxItem? GetModeItem() => DownloadModeBox.SelectedItem as ComboBoxItem;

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
        var entry = new ParserHistoryEntry
        {
            OriginalLink = "https://example.com/local-demo",
            CreatedAt = DateTimeOffset.Now,
            Source = "本地模拟",
            Title = "模拟素材解析结果",
            Status = "解析完成（模拟）",
            Summary = "本地模拟数据，仅用于界面验收；未连接真实账号。",
            DownloadStatus = "待下载",
            Text = "这是本地模拟文案，用于检查复制、保存与结果展示入口。",
            MediaItems = new List<ParserMediaItem>
            {
                new() { GroupKey = "videos:0", Name = "模拟视频示例", Type = "视频", Quality = "1080p（模拟）", Format = "mp4（模拟）", Size = "38 MB（模拟）", Url = "https://example.com/demo/video.mp4", IsSelected = true, DownloadStatus = ParserDownloadStatus.Downloading, Progress = 42 },
                new() { GroupKey = "images:0", Name = "模拟图片示例", Type = "图片", Format = "PNG（模拟）", Size = "2.1 MB（模拟）", Url = "https://example.com/demo/image.png" }
            }
        };
        _localData.History.Insert(0, entry);
        _history.Insert(0, entry);
        _currentEntry = entry;
        _results.Clear();
        foreach (ParserMediaItem item in entry.MediaItems) _results.Add(item);
        DisplayResult(entry, "模拟扩展字段：网站新字段可容错展示，不影响已识别素材。\n来源：本地模拟，不代表真实解析结果。");
        CurrentSummary.Text = entry.Summary;
        SimulationBadge.Visibility = Visibility.Visible;
        await SaveStateAsync();
    }

    private void ShowFeedback(string message, InfoBarSeverity severity)
    {
        ParserFeedback.Message = message;
        ParserFeedback.Severity = severity;
        ParserFeedback.IsOpen = true;
    }

    private sealed record QueuedLink(string Link, string Key);
    private sealed record ProgressBinding(ParserMediaItem Item, PropertyChangedEventHandler Handler);
}
