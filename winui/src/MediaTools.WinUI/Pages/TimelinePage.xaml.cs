#nullable enable

using System;
using System.Diagnostics;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core.Platform;
using MediaTools.Core.Settings;
using MediaTools.Modules.Resolve;
using MediaTools.Services.Resolve;
using MediaTools.WinUI.Settings;
using MediaTools.WinUI.Win2D;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.Windows.Storage.Pickers;
using global::Windows.ApplicationModel.DataTransfer;
using global::Windows.Storage;

namespace MediaTools.WinUI.Pages
{
    public sealed partial class TimelinePage : Page, IStudioShellAware
    {
        private IStudioShellHost? _shell;
        private IStudioShellHost? Shell => _shell ?? StudioShell.Current;
        void IStudioShellAware.SetShellHost(IStudioShellHost? host) => _shell = host;
        private readonly SettingsService _settings;
        private readonly DispatcherTimer _progressTimer;
        private CancellationTokenSource? _cancellation;
        private TimelineFeedback? _feedback;
        private StudioTaskHandle? _shellTask;
        private readonly TimelineDraftCache _draftCache = new();
        private bool _scanning;
        private bool _converting;
        private bool _verifyingBeforeConvert;
        private bool _selecting;
        private bool _opening;
        private bool _isActive;
        private bool _loadingSettings = true;
        private string _resultOutput = string.Empty;
        private string? _pendingDraft;
        private List<string>? _pendingRoots;
        private List<string> _activeRoots = new();
        private string _activeCacheRoot = string.Empty;
        private long _scanVersion;
        private bool _canvasResourcesSubscribed;

        private long _operationVersion;
        private CancellationToken Shutdown => Shell?.Tasks.Shutdown ?? CancellationToken.None;
        private bool IsBusy => _cancellation is not null;
        // 后台缓存刷新不挡搜索/选择/筛选/排序/转换，只有无缓存首次扫描（_scanning）或转换前单稿校验才锁操作。
        private bool IsLocked => IsBusy || _scanning || _selecting || _opening || _verifyingBeforeConvert || Shutdown.IsCancellationRequested;

        public TimelinePage()
        {
            InitializeComponent();
            UiErrorBlackBox.Attach(this, "时间线转换");
            _settings = ((App)Application.Current).Settings;
            var saved = _settings.Snapshot;
            TimecodeBox.SelectedIndex = saved.Resolve.TimecodeMode == 1 ? 1 : 0;
            OpenAfterBox.IsOn = !global::MediaTools.Core.AppPaths.IsTestIsolationEnabled && saved.Resolve.OpenOutputAfterConvert;
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
                ToolTipService.SetToolTip(OpenAfterBox, "隔离模式不自动打开输出目录");
            OutputPathBox.Text = global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
                ? Path.Combine(global::MediaTools.Core.AppPaths.TestRoot, "TimelineOutput")
                : saved.Resolve.OutputDirectory ?? string.Empty;
            _loadingSettings = false;
            TimecodeBox.SelectionChanged += OnTimecodeChanged;
            OpenAfterBox.Toggled += OnOpenAfterToggled;
            TimelineBoard.ForceSoftwareRenderer = CanvasAcceleration.ForceSoftwareRenderer;
            TimelinePlayhead.ForceSoftwareRenderer = CanvasAcceleration.ForceSoftwareRenderer;
            NavigationCacheMode = NavigationCacheMode.Required;
            DraftList.ItemsSource = _visibleDrafts;
            _progressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            _progressTimer.Tick += OnProgressTick;
            UpdateControls();
        }

        protected override void OnNavigatedTo(NavigationEventArgs args)
        {
            base.OnNavigatedTo(args);
            _isActive = true;
            if (!_canvasResourcesSubscribed)
            {
                AccentResources.ResourcesChanged += OnCanvasResourcesChanged;
                _canvasResourcesSubscribed = true;
            }
            if (!IsLocked)
            {
                if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
                {
                    RootPathBox.Text = Path.Combine(global::MediaTools.Core.AppPaths.TestRoot, "Drafts");
                    _pendingDraft = RootPathBox.Text;
                }
                else if (args.Parameter is string path && !string.IsNullOrWhiteSpace(path)) _pendingDraft = path;
                else if (string.IsNullOrWhiteSpace(RootPathBox.Text))
                {
                    string savedRoot = _settings.Snapshot.Workspace.DraftRoot;
                    string defaultRoot = DraftDiscoveryService.DefaultJianyingDraftRoot();
                    var roots = TimelinePageSupport.ResolveInitialDraftRoots(savedRoot, defaultRoot);
                    if (roots.Count > 0)
                    {
                        RootPathBox.Text = roots[0];
                        _pendingRoots = roots;
                        if (!string.IsNullOrWhiteSpace(savedRoot)
                            && !string.Equals(TimelineDraftCache.NormalizeRoot(savedRoot), TimelineDraftCache.NormalizeRoot(roots[0]), StringComparison.OrdinalIgnoreCase))
                            ShowPageError("上次草稿目录不可用", "已自动扫描默认剪映草稿目录；其他路径设置已保留。");
                    }
                    else
                    {
                        RootPathBox.Text = defaultRoot;
                        DraftsEmptyText.Text = "未找到剪映默认草稿目录，请点击右上角「选择目录」手动选择草稿文件夹。";
                        DraftsEmptyText.Visibility = Visibility.Visible;
                    }
                }
            }
            if (IsBusy) _progressTimer.Start();
            UpdateControls();
        }

        protected override void OnNavigatedFrom(NavigationEventArgs args)
        {
            _isActive = false;
            if (_canvasResourcesSubscribed)
            {
                AccentResources.ResourcesChanged -= OnCanvasResourcesChanged;
                _canvasResourcesSubscribed = false;
            }
            _waveformOperation?.Cancel();
            _progressTimer.Stop();
            ResetClipSweep();
            base.OnNavigatedFrom(args);
        }

        private void OnCanvasResourcesChanged(object? sender, EventArgs args)
        {
            TimelineBoard.ForceSoftwareRenderer = CanvasAcceleration.ForceSoftwareRenderer;
            TimelinePlayhead.ForceSoftwareRenderer = CanvasAcceleration.ForceSoftwareRenderer;
            TimelineBoard.Invalidate();
            TimelinePlayhead.Invalidate();
        }

        private void UpdateControls()
        {
            bool testIsolation = global::MediaTools.Core.AppPaths.IsTestIsolationEnabled;
            RootPathBox.IsEnabled = !IsLocked && !testIsolation;
            PickRootButton.IsEnabled = !IsLocked && !testIsolation;
            ScanButton.IsEnabled = !IsLocked && (!testIsolation || global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(RootPathBox.Text));
            DraftList.IsEnabled = !IsLocked;
            DraftSearch.IsEnabled = !IsLocked;
            if (DraftSortBox is not null) DraftSortBox.IsEnabled = !IsLocked;
            if (FilterAllButton is not null) FilterAllButton.IsEnabled = FilterReadyButton.IsEnabled = FilterFlagsButton.IsEnabled = !IsLocked;
            if (ExpandTracksButton is not null) ExpandTracksButton.IsEnabled = !IsLocked;
            TimecodeBox.IsEnabled = !IsLocked;
            OutputPathBox.IsEnabled = !IsLocked && !testIsolation;
            PickOutputButton.IsEnabled = !IsLocked && !testIsolation;
            OpenAfterBox.IsEnabled = !IsLocked && !testIsolation;
            ConvertButton.IsEnabled = !IsLocked && DraftList.SelectedItem is DraftEntry draft
                && (!testIsolation || CanConvertTestDraft(draft));
            CancelButton.Visibility = _converting ? Visibility.Visible : Visibility.Collapsed;
            CancelButton.IsEnabled = _converting && IsBusy && !_cancellation!.IsCancellationRequested;
            bool hasOutput = !string.IsNullOrWhiteSpace(_resultOutput);
            OpenOutputButton.IsEnabled = !testIsolation && !IsLocked && hasOutput;
            OpenOutputButton.Visibility = hasOutput ? Visibility.Visible : Visibility.Collapsed;
            DoneOpenOutputButton.IsEnabled = OpenOutputButton.IsEnabled;
            if (_isActive && _pendingRoots is { Count: > 0 } initialRoots && !IsLocked)
            {
                _pendingRoots = null;
                RootPathBox.Text = initialRoots[0];
                _ = DiscoverRootsAsync(initialRoots, refresh: false, persistRoot: false);
            }
            else if (_isActive && _pendingDraft is string path && !IsLocked)
            {
                _pendingDraft = null; RootPathBox.Text = path; _ = DiscoverAsync(path);
            }
        }

        // 只放行已成功预览的隔离草稿。点击后服务会重新读取原件并逐项检查媒体引用。
        private bool CanConvertTestDraft(DraftEntry draft) =>
            draft is Stage4DraftDisplay display && !display.HasError
            && global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(RootPathBox.Text)
            && global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(draft.JsonPath)
            && global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(OutputPathBox.Text);

        private async void OnPickRoot(object sender, RoutedEventArgs args)
        {
            if (IsLocked || global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) return;
            string? path = await PickFolderAsync();
            if (path is not null)
            {
                RootPathBox.Text = path;
                await DiscoverAsync(path);
            }
        }

        private async void OnPickOutput(object sender, RoutedEventArgs args)
        {
            if (IsLocked || global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) return;
            string? path = await PickFolderAsync();
            if (path is not null) OutputPathBox.Text = path;
        }

        private async Task<string?> PickFolderAsync()
        {
            _selecting = true;
            UpdateControls();
            try
            {
                var picker = new FolderPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
                var folder = await picker.PickSingleFolderAsync();
                return folder?.Path;
            }
            catch (Exception error)
            {
                ShowPageError("选择目录失败", error.Message);
                return null;
            }
            finally
            {
                _selecting = false;
                UpdateControls();
            }
        }

        private void OnPageDragOver(object sender, DragEventArgs args)
        {
            args.AcceptedOperation = !IsLocked && args.DataView.Contains(StandardDataFormats.StorageItems)
                ? DataPackageOperation.Copy : DataPackageOperation.None;
            args.Handled = true;
        }

        private async void OnPageDrop(object sender, DragEventArgs args)
        {
            args.Handled = true;
            if (IsLocked) return;
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
            {
                ShowPageError("隔离模式未接收外部草稿", "请使用本项目测试根中的预置草稿；未读取拖入内容。");
                return;
            }
            if (!args.DataView.Contains(StandardDataFormats.StorageItems))
            {
                ShowPageError("未发现草稿", "请拖入一个目录或 draft_content.json / draft_info.json 文件，不接受文本。");
                return;
            }
            var deferral = args.GetDeferral();
            string? path = null;
            _selecting = true;
            UpdateControls();
            try
            {
                var items = await args.DataView.GetStorageItemsAsync();
                if (items.Count != 1 || !(items[0] is StorageFolder
                    || items[0] is StorageFile file && DraftDiscoveryService.IsDraftFileName(file.Name))
                    || string.IsNullOrWhiteSpace(items[0].Path))
                    ShowPageError("未发现草稿", "请一次拖入一个本地目录或 draft_content.json / draft_info.json 文件。");
                else path = items[0].Path;
            }
            catch (Exception error)
            {
                ShowPageError("读取拖放路径失败", error.Message);
            }
            finally
            {
                _selecting = false;
                deferral.Complete();
                UpdateControls();
            }
            if (path is not null)
            {
                RootPathBox.Text = path;
                // 拖放只发现，绝不调用 OnConvert 或转换服务。
                await DiscoverAsync(path);
            }
        }

        private async void OnScan(object sender, RoutedEventArgs args)
        {
            // 显式点「扫描」= 用户要求重新发现，绕过结果缓存；若根目录未手动改动，保留多根组合原地刷新。
            if (IsLocked) return;
            string currentInput = TimelineDraftCache.NormalizeRoot(RootPathBox.Text);
            if (_activeRoots.Count > 1
                && string.Equals(currentInput, TimelineDraftCache.NormalizeRoot(_activeRoots[0]), StringComparison.OrdinalIgnoreCase))
            {
                await DiscoverRootsAsync(_activeRoots.ToArray(), refresh: true, persistRoot: false);
                return;
            }
            await DiscoverAsync(RootPathBox.Text, true);
        }

        /// <summary>
        /// 发现草稿。refresh=false 时走发现服务的结果缓存：切页/切草稿/重复拖入同一目录
        /// 不再整盘重走 757 个草稿（日志里曾连续 9 次打印同一份扫描统计）。
        /// </summary>
        private Task DiscoverAsync(string path, bool refresh = false) =>
            DiscoverRootsAsync(string.IsNullOrWhiteSpace(path) ? Array.Empty<string>() : new[] { path }, refresh, persistRoot: true);

        private async Task DiscoverRootsAsync(IReadOnlyList<string> rawRoots, bool refresh, bool persistRoot)
        {
            if (IsLocked) return;
            var fullRoots = new List<string>();
            var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in rawRoots)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string candidate;
                try { candidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw.Trim())); }
                catch (Exception error)
                {
                    ShowPageError("草稿发现失败", error.Message);
                    return;
                }
                if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
                    && !global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(candidate))
                {
                    ShowPageError("草稿目录不在测试隔离区", "隔离模式只允许读取本项目 TestRoot 内的测试草稿。");
                    return;
                }
                if (seenRoots.Add(candidate)) fullRoots.Add(candidate);
            }
            if (fullRoots.Count == 0)
            {
                ShowPageError("草稿发现失败", "请先选择或输入草稿目录。");
                return;
            }

            string primaryRoot = fullRoots[0];
            string normalizedRoot = TimelineDraftCache.NormalizeRootsKey(fullRoots);
            _activeRoots = new List<string>(fullRoots);
            long scanVersion = ++_scanVersion;
            var shutdown = Shutdown;
            IReadOnlyList<TimelineDraftCacheEntry> cachedEntries;
            try
            {
                // 持久化缓存的磁盘读取和 JSON 反序列化放到后台；进页先完成首帧，不堵 UI。
                cachedEntries = await Task.Run(() => _draftCache.LoadForRoot(normalizedRoot), shutdown);
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
            {
                return;
            }
            if (shutdown.IsCancellationRequested || scanVersion != _scanVersion) return;
            bool sameRootDisplayed = _drafts.Count > 0
                && string.Equals(_activeCacheRoot, normalizedRoot, StringComparison.OrdinalIgnoreCase);

            // 若当前内存尚未加载该目录组合，先尝试直接读本地持久化缓存（毫秒级渲染，不显示等待态）。
            // 缓存摘要项可能尚未读磁盘：若缓存键是复合键或单根，也用 NormalizedRootsKey 一致匹配。
            if (!sameRootDisplayed && cachedEntries.Count > 0)
            {
                _activeCacheRoot = normalizedRoot;
                _drafts = cachedEntries.Select(entry => (DraftEntry)Stage4DraftDisplay.CreateFromCache(entry)).ToList();
                DraftSearch.PlaceholderText = $"搜索 {_drafts.Count} 个草稿";
                string remembered = _settings.Snapshot.Workspace.LastSelectedDraft;
                ApplyDraftFilterAndSort(preferSelectedPath: _drafts.Count == 1 ? _drafts[0].JsonPath : remembered);
                sameRootDisplayed = true;
            }

            bool hasCacheView = sameRootDisplayed && _drafts.Count > 0;

            if (hasCacheView)
            {
                // 有缓存：列表保持完全可搜/可选/可转换，仅在列表头显示小字「正在更新…」。
                if (DraftRefreshText is not null) DraftRefreshText.Visibility = Visibility.Visible;
                UpdateControls();
            }
            else
            {
                // 无缓存（首装/缓存被清/新目录）：显示「正在发现草稿…」等待态。
                _scanning = true;
                ResetDraftResult();
                _activeCacheRoot = normalizedRoot;
                _drafts = new();
                _visibleDrafts.Clear();
                DraftList.Visibility = Visibility.Collapsed;
                DraftsEmptyText.Text = "正在发现草稿…";
                DraftsEmptyText.Visibility = Visibility.Visible;
                StatusText.Text = "正在发现草稿…";
                OperationProgress.IsIndeterminate = true;
                OperationProgress.Visibility = Visibility.Visible;
                if (DraftRefreshText is not null) DraftRefreshText.Visibility = Visibility.Collapsed;
                UpdateControls();
            }

            try
            {
                var cacheSnapshot = new Dictionary<string, TimelineDraftCacheEntry>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in cachedEntries)
                    if (!string.IsNullOrWhiteSpace(entry.JsonPath))
                        cacheSnapshot[entry.JsonPath] = entry;
                // 内存已有更新/完整解析的条目优先覆盖磁盘旧快照，避免回退旧错或丢明细统计。
                foreach (var mem in _drafts.OfType<Stage4DraftDisplay>())
                    if (mem.FileLength >= 0 && (!cacheSnapshot.ContainsKey(mem.JsonPath) || !mem.IsFromCache))
                        cacheSnapshot[mem.JsonPath] = mem.ToCacheEntry();

                var result = await Task.Run(() =>
                {
                    using IDisposable decryptBatch = Stage4DraftReader.BeginDecryptBatch();
                    var discovery = new DraftDiscoveryService();
                    var seenDrafts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var seenProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var freshList = new List<Stage4DraftDisplay>();
                    var cacheList = new List<TimelineDraftCacheEntry>();
                    int reused = 0, reparsed = 0;

                    foreach (string rootDir in fullRoots)
                    {
                        if (!Directory.Exists(rootDir) && !(File.Exists(rootDir)
                            && DraftDiscoveryService.IsDraftFileName(rootDir)))
                        {
                            if (fullRoots.Count == 1)
                                throw new ArgumentException("路径不存在，或不是目录／draft_content.json／draft_info.json 文件。");
                            continue;
                        }
                        var discovered = discovery.Scan(rootDir, refresh);
                        foreach (var project in discovered)
                        {
                            if (!string.IsNullOrWhiteSpace(project.Path)) seenProjects.Add(project.Path);
                            foreach (var draft in project.Drafts)
                            {
                                shutdown.ThrowIfCancellationRequested();
                                if (!seenDrafts.Add(draft.JsonPath)) continue;
                                bool statOk = TimelineDraftCache.TryStat(draft.JsonPath, out long fileLen, out long lastWriteTicks);
                                Stage4DraftDisplay display;
                                if (statOk && cacheSnapshot.TryGetValue(draft.JsonPath, out var cached)
                                    && TimelineDraftCache.MatchesFile(cached, fileLen, lastWriteTicks)
                                    && (cached.ContentComplete || cached.HasError)
                                    && !(refresh && cached.HasError))
                                {
                                    // mtime + size 未变：直接复用缓存摘要，不重读草稿、不重调解密 DLL。
                                    string? thumb = global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
                                        ? null
                                        : (!string.IsNullOrEmpty(cached.ThumbnailPath) && File.Exists(cached.ThumbnailPath)
                                            ? cached.ThumbnailPath
                                            : Stage4DraftDisplay.FindCover(draft));
                                    display = Stage4DraftDisplay.CreateFromCache(cached with
                                    {
                                        Title = draft.Title,
                                        ProjectPath = draft.ProjectPath,
                                        ParentTimelinePath = draft.ParentTimelinePath,
                                        OutputDirectory = draft.OutputDirectory,
                                        Subtitle = draft.Subtitle,
                                        IsSubTimeline = draft.IsSubTimeline,
                                        Modified = draft.Modified,
                                        ThumbnailPath = thumb
                                    });
                                    reused++;
                                }
                                else
                                {
                                    try { display = Stage4DraftDisplay.Create(draft); }
                                    catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
                                    {
                                        display = Stage4DraftDisplay.CreateFallback(draft, error.Message);
                                    }
                                    reparsed++;
                                }
                                freshList.Add(display);
                                cacheList.Add(display.ToCacheEntry());
                            }
                        }
                    }

                    _draftCache.SaveForRoot(normalizedRoot, cacheList);
                    return (primaryRoot, projectCount: seenProjects.Count, freshList, reused, reparsed);
                }, shutdown);

                if (shutdown.IsCancellationRequested || scanVersion != _scanVersion) return;

                HomePageSupport.SetActiveDraftRoot(result.primaryRoot);
                var saved = _settings.Snapshot;
                if (persistRoot)
                {
                    saved.Workspace.DraftRoot = result.primaryRoot;
                    if (_settings.CanSave) _settings.SaveDeferred(saved);
                }

                string? selectedPath = (DraftList.SelectedItem as DraftEntry)?.JsonPath;
                var selectedBefore = DraftList.SelectedItem as Stage4DraftDisplay;
                long prevLen = selectedBefore?.FileLength ?? -1;
                long prevTicks = selectedBefore?.LastWriteTimeUtcTicks ?? 0;
                bool prevHasError = selectedBefore?.HasError ?? false;
                string prevError = selectedBefore?.ErrorMessage ?? string.Empty;

                // 原地合并：新增出现、改动刷新、删除消失，不整页闪烁重排。
                ReconcileDraftsInPlace(result.freshList);
                DraftSearch.PlaceholderText = $"搜索 {_drafts.Count} 个草稿";
                string rememberedPath = saved.Workspace.LastSelectedDraft;
                ApplyDraftFilterAndSort(preferSelectedPath: selectedPath ?? (_drafts.Count == 1 ? _drafts[0].JsonPath : rememberedPath));
                if (_drafts.Count == 0)
                    DraftsEmptyText.Text = "未找到剪映草稿，请点击右上角「选择目录」手动选择草稿文件夹。";

                if (!hasCacheView || (!IsBusy && !string.IsNullOrEmpty(StatusText.Text) && StatusText.Text.StartsWith("发现 ", StringComparison.Ordinal)))
                    StatusText.Text = $"发现 {result.projectCount} 个工程、{_drafts.Count} 条时间线。";
                else if (hasCacheView && !IsBusy)
                    StatusText.Text = $"已更新：{_drafts.Count} 条（复用缓存 {result.reused}，重扫 {result.reparsed}）。";

                // 当前选中草稿的文件元数据或可读状态变化时刷新右侧时间线预览，未变不打断用户。
                if (hasCacheView && DraftList.SelectedItem is Stage4DraftDisplay selectedAfter
                    && !string.IsNullOrEmpty(selectedPath)
                    && string.Equals(selectedAfter.JsonPath, selectedPath, StringComparison.OrdinalIgnoreCase)
                    && (selectedAfter.FileLength != prevLen || selectedAfter.LastWriteTimeUtcTicks != prevTicks
                        || selectedAfter.HasError != prevHasError
                        || !string.Equals(selectedAfter.ErrorMessage, prevError, StringComparison.Ordinal)))
                {
                    _ = LoadSelectedTimelineAsync();
                }
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (!hasCacheView)
                {
                    DraftsEmptyText.Text = "发现失败，请检查路径后重试。";
                    StatusText.Text = "发现失败，未启动转换。";
                }
                ShowPageError("草稿发现失败", error.Message);
            }
            finally
            {
                if (scanVersion == _scanVersion)
                {
                    _scanning = false;
                    OperationProgress.Visibility = Visibility.Collapsed;
                    if (DraftRefreshText is not null) DraftRefreshText.Visibility = Visibility.Collapsed;
                    ShowSelectedDraft();
                    UpdateControls();
                }
            }
        }

        private void ResetDraftResult()
        {
            _operationVersion++;
            _resultOutput = string.Empty;
            _feedback = null;
            PageFeedback.IsOpen = ResultFeedback.IsOpen = false;
            PageFeedback.Title = PageFeedback.Message = ResultFeedback.Title = ResultFeedback.Message = string.Empty;
            StatusText.Text = CurrentItemText.Text = ResultOutputText.Text = DetailsText.Text = DonePath.Text = string.Empty;
            ResultText.Text = string.Empty;
            ResultText.Visibility = CurrentItemText.Visibility = Visibility.Collapsed;
            DetailsExpander.IsExpanded = false;
            DoneCard.Visibility = ResultOutputText.Visibility = Visibility.Collapsed;
            if (!_scanning)
            {
                OperationProgress.Visibility = Visibility.Collapsed;
                OperationProgress.IsIndeterminate = false;
                OperationProgress.Value = 0;
            }
        }

        private void OnDraftSelectionChanged(object sender, SelectionChangedEventArgs args)
        {
            if (_loadingSettings || Shutdown.IsCancellationRequested) return;
            ResetDraftResult();
            if (!global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
                && _settings is not null && _settings.CanSave && DraftList.SelectedItem is DraftEntry selected)
            {
                var saved = _settings.Snapshot;
                saved.Workspace.LastSelectedDraft = selected.JsonPath;
                try { _settings.SaveDeferred(saved); }
                catch (Exception error) { ShowPageError("草稿选择未记住", error.Message); }
            }
            foreach (var draft in _drafts.OfType<Stage4DraftDisplay>()) draft.Select(draft==DraftList.SelectedItem);
            ShowSelectedDraft();
            _ = LoadSelectedTimelineAsync();
            UpdateControls();
        }

        private void OnTimecodeChanged(object sender, SelectionChangedEventArgs args)
        {
            if (_loadingSettings || IsLocked || TimecodeBox.SelectedIndex < 0) return;
            SaveResolveSettings();
        }

        private void OnOpenAfterToggled(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) { OpenAfterBox.IsOn = false; return; }
            if (_loadingSettings || IsLocked) return;
            SaveResolveSettings();
        }

        private void OnOutputPathChanged(object sender, TextChangedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
            {
                string safe = Path.Combine(global::MediaTools.Core.AppPaths.TestRoot, "TimelineOutput");
                if (!string.Equals(OutputPathBox.Text, safe, StringComparison.OrdinalIgnoreCase)) OutputPathBox.Text = safe;
                return;
            }
            // InitializeComponent 期间控件可能尚未全部赋值。
            if (DraftList is not null && OutputPreviewText is not null) ShowSelectedDraft();
            if (!_loadingSettings && !IsLocked) SaveResolveSettings();
        }

        private void SaveResolveSettings()
        {
            if (!_settings.CanSave) return;
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
            {
                var current = _settings.Snapshot;
                current.Resolve.TimecodeMode = TimecodeBox.SelectedIndex == 1 ? 1 : 0;
                current.Resolve.OutputDirectory = Path.Combine(global::MediaTools.Core.AppPaths.TestRoot, "TimelineOutput");
                current.Resolve.OpenOutputAfterConvert = false;
                try { _settings.SaveDeferred(current); }
                catch (Exception error) { ShowPageError("转换设置未保存", error.Message); }
                return;
            }
            var saved = _settings.Snapshot;
            saved.Resolve.TimecodeMode = TimecodeBox.SelectedIndex == 1 ? 1 : 0;
            saved.Resolve.OutputDirectory = OutputPathBox.Text.Trim();
            saved.Resolve.OpenOutputAfterConvert = OpenAfterBox.IsOn;
            try { _settings.SaveDeferred(saved); }
            catch (Exception error) { ShowPageError("转换设置未保存", error.Message); }
        }

        private void ShowSelectedDraft()
        {
            if (DraftList.SelectedItem is DraftEntry draft)
            {
                SelectedDraftText.Text = draft.DisplayTitle + "\n草稿：" + draft.JsonPath;
                OutputPreviewText.Text = _resultOutput.Length > 0 ? "本次输出目录：" + _resultOutput
                    : "将在此目录新建版本：" + TimelinePageSupport.OutputFor(draft, OutputPathBox.Text);
            }
            else
            {
                SelectedDraftText.Text = string.Empty;
                OutputPreviewText.Text = "选中时间线后显示实际输出目录";
            }
        }

        private async void OnConvert(object sender, RoutedEventArgs args)
        {
            if (IsLocked || DraftList.SelectedItem is not DraftEntry draft) return;
            bool testIsolation = global::MediaTools.Core.AppPaths.IsTestIsolationEnabled;
            _verifyingBeforeConvert = true;
            UpdateControls();
            try
            {
                if (!testIsolation && !await MediaToolPrompt.EnsureAsync(XamlRoot, _settings, "ffprobe")) return;
                if (Shutdown.IsCancellationRequested || !ReferenceEquals(DraftList.SelectedItem, draft)) return;
                // 选中草稿准备转换前单独校验该草稿磁盘文件是否为最新（只查 mtime + size）。
                if (draft is Stage4DraftDisplay selectedDisplay)
                {
                    if (!TimelineDraftCache.TryStat(selectedDisplay.JsonPath, out long diskLen, out long diskTicks))
                    {
                        ShowPageError("草稿已不在磁盘上", "找不到所选草稿文件：" + selectedDisplay.JsonPath);
                        return;
                    }
                    if (selectedDisplay.IsFromCache || !selectedDisplay.MatchesDisk(diskLen, diskTicks))
                    {
                        try
                        {
                            var refreshed = await Task.Run(() => Stage4DraftDisplay.Create(selectedDisplay));
                            if (Shutdown.IsCancellationRequested) return;
                            selectedDisplay.ApplyFresh(refreshed);
                            if (_activeCacheRoot.Length > 0)
                            {
                                var snapshot = _drafts.OfType<Stage4DraftDisplay>().Select(d => d.ToCacheEntry()).ToList();
                                _ = Task.Run(() => _draftCache.SaveForRoot(_activeCacheRoot, snapshot));
                            }
                            if (ReferenceEquals(DraftList.SelectedItem, selectedDisplay)) _ = LoadSelectedTimelineAsync();
                            if (selectedDisplay.HasError
                                && !selectedDisplay.ErrorMessage.Contains("仍可使用原转换服务", StringComparison.Ordinal))
                            {
                                ShowPageError("草稿已更新且无法读取", selectedDisplay.ErrorMessage);
                                return;
                            }
                        }
                        catch (Exception error)
                        {
                            ShowPageError("校验草稿失败", error.Message);
                            return;
                        }
                    }
                }
            }
            finally
            {
                _verifyingBeforeConvert = false;
                UpdateControls();
            }
            if (IsLocked || Shutdown.IsCancellationRequested || !ReferenceEquals(DraftList.SelectedItem, draft)) return;
            if (testIsolation && !CanConvertTestDraft(draft))
            {
                ShowPageError("隔离草稿不可转换", "请重新发现 TestRoot 内的明文草稿，并检查隔离输出目录。");
                return;
            }
            if (!Directory.Exists(RootPathBox.Text) && !File.Exists(RootPathBox.Text))
            {
                ShowPageError("草稿根目录不可用", "请重新选择草稿或草稿目录。");
                return;
            }
            SaveResolveSettings();
            // 启动时快照；切页与后续编辑都不能改写运行中的参数或结果路径。
            ResolveOptions options = TimelinePageSupport.CreateOptions(RootPathBox.Text,
                TimecodeBox.SelectedIndex, testIsolation
                    ? Path.Combine(global::MediaTools.Core.AppPaths.TestRoot, "TimelineOutput") : OutputPathBox.Text,
                !testIsolation && OpenAfterBox.IsOn);
            string output = TimelinePageSupport.OutputFor(draft, options.OutputDirectory);
            if (testIsolation && !global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(output))
            {
                ShowPageError("转换输出不在测试隔离区", "测试草稿解析出的输出路径越出 TestRoot，已阻止写入。");
                return;
            }
            ToolOptions tools = _settings.Snapshot.Tools;
            var shutdown = Shutdown;
            if (shutdown.IsCancellationRequested) return;
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
            long operation = ++_operationVersion;
            string jsonPath = draft.JsonPath;
            bool IsCurrent() => operation == _operationVersion && DraftList.SelectedItem is DraftEntry selected
                && string.Equals(jsonPath, selected.JsonPath, StringComparison.OrdinalIgnoreCase);
            var feedback = new TimelineFeedback();
            int cancellationObserved = 0;
            _cancellation = cancellation;
            _converting = true;
            ResetClipSweep(beginConversion: true);
            _feedback = feedback;
            _resultOutput = DonePath.Text = string.Empty;
            ShowSelectedDraft();
            PageFeedback.IsOpen = false;
            ResultFeedback.IsOpen = false;
            ResultText.Text = "正在转换所选时间线，最终结果尚未返回。";
            ResultText.Visibility = Visibility.Visible;
            ResultOutputText.Text = "本次计划输出目录：" + output;
            ResultOutputText.Visibility = Visibility.Visible;
            CurrentItemText.Text = "当前项：" + draft.DisplayTitle + "\n" + draft.JsonPath;
            CurrentItemText.Visibility = Visibility.Visible;
            StatusText.Text = "正在准备转换工具…";
            DetailsText.Text = "等待服务日志…";
            DetailsExpander.IsExpanded = false;
            DoneCard.Visibility = Visibility.Collapsed;
            DraftTag.Text = "CONVERTING";
            _scrubPercent = 0;
            DrawTimeline();
            OperationProgress.Value = 0;
            OperationProgress.IsIndeterminate = true;
            OperationProgress.Visibility = Visibility.Visible;
            if (_isActive) _progressTimer.Start();
            UpdateControls();
            try
            {
                _shellTask = Shell?.Tasks.Begin("timeline", "时间线转换");
                cancellation.Token.ThrowIfCancellationRequested();
                ConvertResult result = await Task.Run(() =>
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (output.IndexOfAny(new[] { '"', '\r', '\n' }) >= 0
                        || draft.JsonPath.IndexOfAny(new[] { '"', '\r', '\n' }) >= 0
                        || !Path.IsPathFullyQualified(output))
                        throw new ArgumentException("输出目录须为完整路径，路径不能含引号或换行。");
                    return new ResolveConversionService().Convert(new ResolveConversionRequest
                        {
                            InputPath = jsonPath,
                            OutputDirectory = output,
                            OutputTypes = options.TimecodeMode == 1 ? "audio_comp" : "audio_df",
                            FfprobePath = testIsolation ? string.Empty : ToolLocator.LocateFfprobe(tools, false).Path
                        },
                        progress => { feedback.ReportProgress(progress); _shellTask?.Report(progress.Percent <= 0 ? null : progress.Percent, progress.Message); }, feedback.Log, () =>
                        {
                            if (!cancellation.IsCancellationRequested) return false;
                            Interlocked.Exchange(ref cancellationObserved, 1);
                            return true;
                        });
                }, cancellation.Token);
                if (!IsCurrent()) return;
                // 服务返回即结束可取消阶段；打开目录期间不能再改写转换状态。
                _converting = false;
                _progressTimer.Stop();
                UpdateControls();
                bool cancelled = !result.Success && cancellationObserved != 0;
                feedback.Log(result.Message);
                ResultText.Text = TimelinePageSupport.DescribeResult(result,
                    cancelled || result.Success && cancellation.IsCancellationRequested, output);
                bool needsAttention = feedback.FirstProblem.Length > 0;
                if (!result.Success)
                {
                    ResultFeedback.Severity = cancelled ? InfoBarSeverity.Warning : InfoBarSeverity.Error;
                    ResultFeedback.Title = cancelled ? "转换已取消，未发布本次结果" : "转换失败，不能视为完成";
                }
                else
                {
                    ResultFeedback.Severity = needsAttention ? InfoBarSeverity.Warning : InfoBarSeverity.Informational;
                    ResultFeedback.Title = needsAttention ? "服务返回成功，但有异常提示" : "服务已完成，请核对 XML 与报告";
                }
                ResultFeedback.Message = result.Success ? (needsAttention ? "输出包含提示，请核对 XML 和报告；详细记录可展开诊断。" : string.Empty)
                    : TimelinePageSupport.DescribeFailure(result.Message);
                ResultFeedback.IsOpen = true;
                StatusText.Text = ResultFeedback.Title;
                DetailsExpander.IsExpanded = false;
                DraftTag.Text = result.Success ? "RESOLVE READY" : cancelled ? "CANCELLED" : "FAILED";
                if (result.Success)
                {
                    _scrubPercent = 100;
                    _resultOutput = result.OutputDirectory;
                    ShowDoneCard(options.TimecodeMode == 1 ? result.Summary.BackupXml : result.Summary.FinalXml);
                    Shell?.ShowToast(needsAttention ? "转换返回成功，请核对异常日志与输出" : "XML 已生成，请在达芬奇：文件 → 导入 → 时间线");
                }
                // 不用成功 Toast 掩盖失败；取消请求即使较晚到达也不自动打开。
                if (result.Success && !cancellation.IsCancellationRequested && options.OpenOutputAfterConvert)
                    await OpenDirectoryAsync(_resultOutput);
            }
            catch (OperationCanceledException)
            {
                if (IsCurrent()) ShowStoppedResult("转换启动前已取消", "尚未调用转换服务；没有开始本次转换。", InfoBarSeverity.Warning);
            }
            catch (Exception error)
            {
                feedback.Log("转换调用失败：" + error.Message);
                if (IsCurrent()) ShowStoppedResult("转换调用失败", error.Message, InfoBarSeverity.Error);
            }
            finally
            {
                _progressTimer.Stop();
                _shellTask?.Dispose(); _shellTask = null;
                if (IsCurrent())
                {
                    DetailsText.Text = feedback.DescribeLog();
                    if (DetailsText.Text.Length == 0) DetailsText.Text = "服务未提供更多日志，请查看上方结果。";
                    ResultOutputText.Text = _resultOutput.Length == 0 ? string.Empty : "本次输出目录：" + _resultOutput;
                    ResultOutputText.Visibility = _resultOutput.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                    ShowSelectedDraft();
                }
                OperationProgress.Visibility = Visibility.Collapsed;
                _feedback = null;
                _converting = false;
                _cancellation = null;
                cancellation.Dispose();
                DrawTimeline();
                UpdateControls();
            }
        }

        private void ShowStoppedResult(string title, string message, InfoBarSeverity severity)
        {
            ResultFeedback.Severity = severity;
            ResultFeedback.Title = title;
            ResultFeedback.Message = message;
            ResultFeedback.IsOpen = true;
            ResultText.Text = message;
            ResultText.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
            StatusText.Text = title;
            DetailsExpander.IsExpanded = false;
            DraftTag.Text = severity == InfoBarSeverity.Warning ? "CANCELLED" : "FAILED";
        }

        private void OnProgressTick(object? sender, object args)
        {
            if (!_converting || !IsBusy || _feedback is null) return;
            DetailsText.Text = _feedback.DescribeLog();
            ConvertProgress? progress = _feedback.TakeProgress();
            if (progress is null || _cancellation!.IsCancellationRequested) return;
            OperationProgress.IsIndeterminate = progress.Percent <= 0;
            OperationProgress.Value = Math.Clamp(progress.Percent, 0, 100);
            _scrubPercent = OperationProgress.Value;
            DrawTimeline();
            string status = "当前阶段：" + progress.Message;
            if (!string.Equals(StatusText.Text, status, StringComparison.Ordinal)) StatusText.Text = status;
        }

        private void OnCancel(object sender, RoutedEventArgs args)
        {
            if (!_converting) return;
            _cancellation?.Cancel();
            StatusText.Text = "已请求取消，正在等待服务确认本次是否已发布。";
            UpdateControls();
        }

        private async void OnOpenOutput(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled || IsLocked || string.IsNullOrWhiteSpace(_resultOutput)) return;
            _opening = true;
            UpdateControls();
            try { await OpenDirectoryAsync(_resultOutput); }
            finally
            {
                _opening = false;
                UpdateControls();
            }
        }

        private async Task OpenDirectoryAsync(string path)
        {
            if (Shutdown.IsCancellationRequested) return;
            try
            {
                await Task.Run(() =>
                {
                    if (!Directory.Exists(path)) throw new DirectoryNotFoundException("本次输出目录尚未创建或已不存在：" + path);
                    var start = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
                    start.ArgumentList.Add(path);
                    using Process? explorer = Process.Start(start);
                    if (explorer is null) throw new InvalidOperationException("Explorer 未启动。");
                });
            }
            catch (Exception error)
            {
                ShowPageError("打开输出目录失败", error.Message + " 转换结果未改变，可复制上方路径手动检查。");
            }
        }

        private void ShowPageError(string title, string message)
        {
            PageFeedback.Title = title;
            PageFeedback.Message = message;
            PageFeedback.IsOpen = true;
        }
    }
}
