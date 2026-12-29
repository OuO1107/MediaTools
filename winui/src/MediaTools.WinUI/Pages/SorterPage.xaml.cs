#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core;
using MediaTools.Core.Platform;
using MediaTools.Core.Settings;
using MediaTools.Modules.Sorter;
using MediaTools.WinUI.Settings;
using MediaTools.WinUI.Ingest;
using MediaTools.WinUI.Win2D;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.Windows.Storage.Pickers;
using global::Windows.ApplicationModel.DataTransfer;
using global::Windows.Storage;

namespace MediaTools.WinUI.Pages
{
    public sealed partial class SorterPage : Page, IStudioShellAware
    {
        private IStudioShellHost? _shell;
        private IStudioShellHost? Shell => _shell ?? StudioShell.Current;
        void IStudioShellAware.SetShellHost(IStudioShellHost? host) => _shell = host;
        private readonly SettingsService _settings;
        private readonly IngestTaskCoordinator _tasks = IngestTaskCoordinator.Shared;
        private int _sharedRevision;
        private readonly DispatcherTimer _progressTimer;
        private CancellationTokenSource? _cancellation;
        private SorterFeedback? _feedback;
        private StudioTaskHandle? _shellTask;

        private void ReportShellProgress(SorterFeedback feedback, SortProgress progress)
        {
            // 后台只投递进度快照；顶栏胶囊与页内文字同一 250ms 节拍刷新，避免逐文件改写。
            feedback.ReportProgress(progress);
        }
        private SorterService? _scanService;
        private string _scanSignature = string.Empty;
        private IReadOnlyList<MediaFile> _scanPreview = Array.Empty<MediaFile>();
        private string _markdownReportPath = string.Empty;
        private string _jsonReportPath = string.Empty;
        private string _previousJsonReportPath = string.Empty;
        private string _previousMarkdownReportPath = string.Empty;
        private string _previousReportRoot = string.Empty;
        private string _currentReportRoot = string.Empty;
        private bool _openingReport;
        private string _root;
        private string _migratedRoot = string.Empty;
        private IReadOnlyCollection<string>? _selectedFiles;
        private string _manifestPath;
        private bool _manifestUndone;
        private bool _canUndo;
        private string _undoReason = string.Empty;
        private int _manifestCheck;
        private bool _selecting;
        private bool _confirming;
        private bool _isActive;
        private bool _hasProgress;
        private bool _updatingSettings = true;
        private IReadOnlyList<MediaFile> _lastResultFiles = Array.Empty<MediaFile>();
        private int _viewMode = 1;
        private int? _activeCategoryFilter;
        private int _groupSortMode;
        private SorterViewState _viewState = SorterViewState.Waiting;
        private int[] _liveCounts = new int[5];
        private bool _preferCopyStageFlight;

        /// <summary>拖放落点的时刻。随后的 600ms 内抑制 Tapped 打开系统选文件夹对话框。</summary>
        private long _lastDropTimestamp;
        private const int DropSuppressMilliseconds = 600;
        private bool DropSuppressedRecently => _lastDropTimestamp != 0
            && Stopwatch.GetElapsedTime(_lastDropTimestamp).TotalMilliseconds < DropSuppressMilliseconds;

        private bool IsBusy => _cancellation is not null;
        private bool IsLocked => IsBusy || _selecting || _confirming || _openingReport || _tasks.IsMutating;

        public SorterPage()
        {
            InitializeComponent();
            UiErrorBlackBox.Attach(this, "素材整理");
            SizeChanged += OnWorkspaceSizeChanged;
            KeyDown += OnSorterPageKeyDown;
            SorterRoot.AddHandler(UIElement.DragEnterEvent, new DragEventHandler(OnPageDragEnter), true);
            SorterRoot.AddHandler(UIElement.DragOverEvent, new DragEventHandler(OnPageDragOver), true);
            SorterRoot.AddHandler(UIElement.DragLeaveEvent, new DragEventHandler(OnPageDragLeave), true);
            SorterRoot.AddHandler(UIElement.DropEvent, new DragEventHandler(OnPageDrop), true);
            SorterRoot.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnWorkspacePointerPressed), true);
            WorkersInput.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(OnWorkersKeyDown), true);
            VisualizationHost.HoveredFileChanged += OnHoveredFileChanged;
            ViewModeSelector.Loaded += (_, _) => ViewModeSelector.SelectedIndex = _viewMode;
            // Frame 清空历史不影响 Required 缓存；离开再进入仍是同一个写者及同一份结果。
            NavigationCacheMode = NavigationCacheMode.Required;
            _settings = ((App)Application.Current).Settings;
            SorterOptions options = _settings.CreateSorterOptions();
            _root = global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
                ? Path.Combine(global::MediaTools.Core.AppPaths.TestRoot, "SorterInput") : options.LastRoot;
            _manifestPath = global::MediaTools.Core.AppPaths.IsTestIsolationEnabled ? string.Empty : options.LastManifestPath;
            _progressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(45) };
            _progressTimer.Tick += OnProgressTick;
            _tasks.Changed += OnSharedTaskChanged;
            SyncSharedManifest();
            TryMigrateSorterRoot(_root);
            ShowPaths();
            RefreshOptions();
            SetText(StatusText, "就绪");
        }

        private void OnFilterHeaderSizeChanged(object sender, SizeChangedEventArgs args)
        {
            bool stack = args.NewSize.Width < 760;
            Grid.SetColumnSpan(FilterButtons, stack ? 2 : 1);
            Grid.SetColumn(FilterActions, stack ? 0 : 1);
            Grid.SetColumnSpan(FilterActions, stack ? 2 : 1);
            Grid.SetRow(FilterActions, stack ? 1 : 0);
        }

        private void OnPageDragEnter(object sender, DragEventArgs args) => OnPageDragOver(sender, args);

        private void OnPathSizeChanged(object sender, SizeChangedEventArgs args)
        {
            if (sender is not TextBlock text || string.IsNullOrWhiteSpace(text.Text)) return;
            ToolTipService.SetToolTip(text, text.Tag as string ?? text.Text);
        }

        private void SetRootPathDisplay(string path)
        {
            if (RootPathText is null) return;
            string full = path ?? string.Empty;
            RootPathText.Tag = full;
            object? pathTip = full.Length == 0 ? null : full;
            if (!Equals(ToolTipService.GetToolTip(RootPathText), pathTip)) ToolTipService.SetToolTip(RootPathText, pathTip);
            if (full.Length <= 48)
            {
                SetText(RootPathText, full);
                return;
            }
            string tail = Path.GetFileName(Path.TrimEndingDirectorySeparator(full));
            if (string.IsNullOrWhiteSpace(tail)) tail = full.Substring(Math.Max(0, full.Length - 16));
            int headLength = Math.Clamp(48 - tail.Length - 3, 12, 30);
            SetText(RootPathText, full.Substring(0, Math.Min(headLength, full.Length)) + "..." + tail);
        }

        private void OnWorkspaceSizeChanged(object sender, SizeChangedEventArgs args)
        {
            bool narrow = args.NewSize.Width < 760;
            SorterWorkspace.ColumnDefinitions[0].Width = narrow ? new GridLength(1, GridUnitType.Star) : new GridLength(args.NewSize.Width < 1080 ? 268 : 308);
            SorterWorkspace.ColumnDefinitions[1].Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            SorterWorkspace.RowDefinitions[0].Height = narrow ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
            SorterWorkspace.RowSpacing = narrow ? 12 : 0;
            SorterWorkspace.ColumnSpacing = narrow ? 0 : 12;
            Grid.SetRow(VisualizationPanel, narrow ? 1 : 0);
            Grid.SetColumn(VisualizationPanel, narrow ? 0 : 1);
            // 宽/中屏让画布自然撑满剩余视口高度（顶对齐铺开），窄屏上下堆叠时给定舒适高度。
            WorkspaceScroll.VerticalContentAlignment = narrow ? VerticalAlignment.Top : VerticalAlignment.Stretch;
            VisualizationHost.Height = narrow ? 360 : double.NaN;
            VisualizationHost.MinHeight = narrow ? 310 : 320;
            double sidePad = narrow ? 14 : args.NewSize.Width < 1080 ? 20 : 28;
            double topPad = 56 + (narrow ? 12 : 14);
            double bottomPad = narrow ? 24 : args.NewSize.Width < 1080 ? 28 : 22;
            HeaderGrid.Margin = new Thickness(sidePad, topPad, sidePad, 16);
            HeaderGrid.WrapActions = narrow;
            FeedbackScroll.Margin = new Thickness(sidePad, 0, sidePad, 0);
            OperationStatusRow.Margin = new Thickness(sidePad, 0, sidePad, 12);
            // 滚动指示器覆盖视口边缘，右侧始终留出独立空隙。
            SorterWorkspace.Padding = new Thickness(sidePad, 0, Math.Max(18, sidePad), bottomPad);
        }

        protected override void OnNavigatedTo(NavigationEventArgs args)
        {
            base.OnNavigatedTo(args);
            _isActive = true;
            if (!IsBusy) SyncSharedManifest();
            bool shouldAutoScan = false;
            if (args.Parameter is string ingestRoot && !string.IsNullOrWhiteSpace(ingestRoot))
            {
                if (IsLocked)
                {
                    ShowPageError("未切换收卡目录", "整理页正在执行、选目录或确认撤销；当前目标未改变，请结束后回收卡台再点去整理。");
                }
                else
                {
                    shouldAutoScan = SelectRoot(ingestRoot);
                }
            }
            if (IsBusy && _hasProgress) _progressTimer.Start();
            // 整理中仍展示本次启动快照；其他页修改的设置只供下一次任务使用。
            if (!IsBusy) RefreshOptions();
            TryMigrateSorterRoot(_root);
            if (AppPaths.IsTestIsolationEnabled)
            {
                string? capture = Environment.GetEnvironmentVariable("MEDIATOOLS_UI_CAPTURE_PAGE");
                if (capture == "sorter-scan")
                {
                    VisualizationHost.SeedIsolatedVisualPreview(
                        SorterVisualActivity.Scanning, directionMode: true,
                        settled: new[] { 3, 2, 0, 4, 0 }, inFlightDeltas: new int[5],
                        totalPlanned: 36, percent: 0, stageText: "正在扫描目录，只统计不写入文件");
                }
                else if (capture == "sorter-flight")
                {
                    RenderCounts(new[] { 18, 12, 4, 15, 1 }, 50, true);
                    VisualizationHost.SeedIsolatedVisualPreview(
                        SorterVisualActivity.Sorting, directionMode: true,
                        settled: new[] { 12, 8, 3, 11, 1 }, inFlightDeltas: new[] { 6, 4, 1, 4, 0 },
                        totalPlanned: 80, percent: 62, stageText: "并发整理进行中");
                }
            }
            if (shouldAutoScan && !AppPaths.IsTestIsolationEnabled && !IsLocked && _settings.CanSave && !string.IsNullOrWhiteSpace(_root))
                _ = ScanAsync();
        }

        protected override void OnNavigatedFrom(NavigationEventArgs args)
        {
            _isActive = false;
            _progressTimer.Stop();
            base.OnNavigatedFrom(args);
        }

        private void OnSharedTaskChanged()
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!IsBusy) SyncSharedManifest();
                UpdateControls();
            });
        }

        private void SyncSharedManifest()
        {
            if (_sharedRevision == _tasks.Revision) return;
            _sharedRevision = _tasks.Revision;
            InvalidateScan("共用整理记录已变化，需重新扫描；也可直接开始整理。");
            if (!string.Equals(_root, _tasks.RecentRoot, StringComparison.OrdinalIgnoreCase))
            {
                _selectedFiles = null;
                _scanPreview = Array.Empty<MediaFile>();
                ShowState(SorterViewState.Waiting);
            }
            _root = _tasks.RecentRoot;
            _manifestPath = _tasks.RecentManifest;
            _manifestUndone = _tasks.RecentUndone;
            SetText(ManifestLabel, _manifestUndone ? "此清单已撤销" : "最近一批整理清单");
            ShowPaths();
        }

        private void RefreshOptions()
        {
            _updatingSettings = true;
            try
            {
                var saved = _settings.Snapshot;
                if (WorkersInput.Value != saved.Sorter.Workers) WorkersInput.Value = saved.Sorter.Workers;
                int modeIndex = saved.Sorter.SortByOrientation ? saved.Sorter.OrientationMode + 1 : 0;
                if (ModeSelector.SelectedIndex != modeIndex) ModeSelector.SelectedIndex = modeIndex;
                if (GroupSelector.SelectedIndex != saved.Sorter.GroupMode) GroupSelector.SelectedIndex = saved.Sorter.GroupMode;
                SetOn(DeleteOriginalsCheck, !AppPaths.IsTestIsolationEnabled && saved.Sorter.DeleteOriginalsAfterVerify);
                SetOn(OpenOutputCheck, !global::MediaTools.Core.AppPaths.IsTestIsolationEnabled && saved.SorterOpenOutputFolder);
            }
            finally { _updatingSettings = false; }
            ValidateScan();
            if (!_settings.CanSave)
                ShowPageError("设置不可用", _settings.LoadError ?? "无法保存设置。请在设置页检查，修复后重启。整理未启动。");
            UpdateControls();
        }

        private void OnOptionSelectionChanged(object sender, SelectionChangedEventArgs args)
        {
            if (_updatingSettings || IsLocked || !_settings.CanSave || args.AddedItems.Count == 0) return;
            var candidate = _settings.Snapshot;
            if (ReferenceEquals(sender, ModeSelector) && ModeSelector.SelectedIndex is >= 0 and <= 2)
            {
                candidate.Sorter.SortByOrientation = ModeSelector.SelectedIndex > 0;
                candidate.Sorter.OrientationMode = ModeSelector.SelectedIndex == 2 ? 1 : 0;
            }
            else if (ReferenceEquals(sender, GroupSelector) && GroupSelector.SelectedIndex is >= 0 and <= 2)
                candidate.Sorter.GroupMode = GroupSelector.SelectedIndex;
            else return;
            SavePageOptions(candidate, modeChanged: true);
        }

        private void OnOpenOutputChanged(object sender, RoutedEventArgs args)
        {
            if (_updatingSettings || IsLocked || !_settings.CanSave || AppPaths.IsTestIsolationEnabled) return;
            var candidate = _settings.Snapshot;
            candidate.SorterOpenOutputFolder = OpenOutputCheck.IsOn;
            SavePageOptions(candidate);
        }

        private void OnDeleteOriginalsChanged(object sender, RoutedEventArgs args)
        {
            if (_updatingSettings || IsLocked || !_settings.CanSave || AppPaths.IsTestIsolationEnabled) return;
            var candidate = _settings.Snapshot;
            candidate.Sorter.DeleteOriginalsAfterVerify = DeleteOriginalsCheck.IsOn;
            SavePageOptions(candidate);
        }

        private void OnWorkersChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
        {
            if (_updatingSettings || IsLocked || !_settings.CanSave) return;
            if (!double.IsFinite(args.NewValue) || args.NewValue != Math.Truncate(args.NewValue)
                || args.NewValue < 1 || args.NewValue > 32)
            {
                RefreshOptions();
                ShowPageError("设置未保存", "方向识别并发数须为 1–32 的整数，已恢复上次设置。");
                return;
            }
            var candidate = _settings.Snapshot;
            candidate.Sorter.Workers = (int)args.NewValue;
            SavePageOptions(candidate);
        }

        private static bool IsWithin(DependencyObject? element, DependencyObject target)
        {
            for (; element is not null; element = VisualTreeHelper.GetParent(element))
                if (ReferenceEquals(element, target)) return true;
            return false;
        }

        private void OnWorkersKeyDown(object sender, KeyRoutedEventArgs args)
        {
            if (args.Key != global::Windows.System.VirtualKey.Enter) return;
            // NumberBox 先提交当前文本，再把焦点移出编辑框，避免同一个 Enter 误触其它按钮。
            args.Handled = true;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (IsWithin(FocusManager.GetFocusedElement(XamlRoot) as DependencyObject, WorkersInput))
                    AdvancedExpander.Focus(FocusState.Programmatic);
            });
        }

        private void OnWorkspacePointerPressed(object sender, PointerRoutedEventArgs args)
        {
            if (IsWithin(FocusManager.GetFocusedElement(XamlRoot) as DependencyObject, WorkersInput)
                && !IsWithin(args.OriginalSource as DependencyObject, WorkersInput))
                AdvancedExpander.Focus(FocusState.Programmatic);
        }

        private void OnVisualizationTapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs args)
        {
            // 拖放结束后的余波 Tapped 一律吞掉：拖入文件夹后 100% 直接载入目录，绝不弹系统选文件夹对话框。
            if (DropSuppressedRecently)
            {
                args.Handled = true;
                return;
            }
            if (_lastResultFiles.Count == 0 && !IsLocked) OnPickFolder(sender, new RoutedEventArgs());
        }

        private void OnSorterPageKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs args)
        {
            if (!_isActive || IsLocked) return;
            var focused = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
            for (var cur = focused; cur is not null; cur = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(cur))
                if (cur is TextBox or NumberBox or ComboBox or PasswordBox) return;
            if (args.Key == global::Windows.System.VirtualKey.Space && ScanButton.IsEnabled)
            {
                args.Handled = true;
                _ = ScanAsync();
            }
        }

        private void OnCategoryFilterClick(object sender, RoutedEventArgs args)
        {
            if (sender is not Microsoft.UI.Xaml.Controls.Primitives.ToggleButton { Tag: string raw } || !int.TryParse(raw, out int slot)) return;
            _activeCategoryFilter = _activeCategoryFilter == slot ? null : slot;
            SyncCategoryFilterButtons();
            RenderVisualizationFiles();
        }

        private void OnClearCategoryFilter(object sender, RoutedEventArgs args)
        {
            _activeCategoryFilter = null;
            SyncCategoryFilterButtons();
            RenderVisualizationFiles();
        }

        private void SyncCategoryFilterButtons()
        {
            var buttons = new[] { FilterHorizontalButton, VerticalGroup, SquareGroup, FilterImageButton, FilterReviewButton };
            for (int i = 0; i < buttons.Length; i++)
                if (buttons[i] is not null) buttons[i].IsChecked = _activeCategoryFilter == i;
            if (ClearCategoryFilterButton is not null)
                SetVisible(ClearCategoryFilterButton, _activeCategoryFilter.HasValue ? Visibility.Visible : Visibility.Collapsed);
        }

        private void OnGroupSortChanged(object sender, SelectionChangedEventArgs args)
        {
            if (GroupSortBox is null || GroupSortBox.SelectedIndex < 0) return;
            _groupSortMode = GroupSortBox.SelectedIndex;
            RenderVisualizationFiles();
        }

        private void RenderVisualizationFiles()
        {
            if (_lastResultFiles.Count == 0)
            {
                if (HoverInspectorBar is not null) SetVisible(HoverInspectorBar, Visibility.Collapsed);
                return;
            }
            IEnumerable<MediaFile> subset = _activeCategoryFilter is int slot
                ? _lastResultFiles.Where(f => f.CategorySlot == slot)
                : _lastResultFiles;
            if (_viewMode == 0)
            {
                subset = _groupSortMode switch
                {
                    2 => subset.OrderByDescending(f => f.SourceLength),
                    3 => subset.OrderBy(f => Path.GetFileName(f.Path), StringComparer.CurrentCultureIgnoreCase),
                    _ => subset
                };
            }
            MediaFile[] filtered = subset.ToArray();
            if (filtered.Length == 0 && _activeCategoryFilter is int emptySlot)
            {
                string label = CategorySlotLabel(emptySlot);
                VisualizationHost.SetItems(Array.Empty<MediaOrientation>());
                VisualizationHost.SetPlaceholder(CategoryPlaceholder.Results, $"当前批次没有「{label}」素材 · 点击计数或右侧「显示全部」恢复");
            }
            else
            {
                VisualizationHost.SetPlaceholder(CategoryPlaceholder.Results);
                if (_viewMode == 1)
                    VisualizationHost.SetGroups(filtered, sortMode: _groupSortMode);
                else
                    VisualizationHost.SetFlatFiles(filtered);
            }
            if (HoverInspectorBar is not null)
            {
                SetVisible(HoverInspectorBar, Visibility.Visible);
                UpdateIdleInspectorCaption(filtered.Length);
            }
        }

        private string CategorySlotLabel(int slot) => slot switch
        {
            0 => VideoLabel?.Text ?? "横版素材",
            1 => "竖版素材",
            2 => "方版素材",
            3 => "图片/RAW",
            _ => "需处理"
        };

        private void UpdateIdleInspectorCaption(int visibleCount)
        {
            if (HoverInspectorText is null) return;
            HoverInspectorDot.Fill = StudioMotion.Brush(HoverInspectorDot, _activeCategoryFilter.HasValue ? "StudioAccentBrush" : "StudioTextTertiaryBrush");
            SetText(HoverInspectorText, _activeCategoryFilter is int slot
                ? $"已筛选「{CategorySlotLabel(slot)}」· 显示 {visibleCount:N0} / {_lastResultFiles.Count:N0} 项 · 悬停色块查看详情"
                : $"共 {_lastResultFiles.Count:N0} 项 · 悬停色块查看详情");
        }

        private void OnHoveredFileChanged(MediaFile? file)
        {
            if (HoverInspectorText is null) return;
            if (file is null)
            {
                int visibleCount = _activeCategoryFilter is int slot
                    ? _lastResultFiles.Count(f => f.CategorySlot == slot)
                    : _lastResultFiles.Count;
                UpdateIdleInspectorCaption(visibleCount);
                return;
            }
            string name = Path.GetFileName(file.Path);
            string dims = file.DisplayWidth > 0 && file.DisplayHeight > 0 ? $"{file.DisplayWidth}×{file.DisplayHeight}"
                : file.Width > 0 && file.Height > 0 ? $"{file.Width}×{file.Height}" : "";
            string size = file.SourceLength switch
            {
                >= 1073741824 => $"{file.SourceLength / 1073741824.0:0.00} GB",
                >= 1048576 => $"{file.SourceLength / 1048576.0:0.0} MB",
                >= 1024 => $"{file.SourceLength / 1024.0:0.#} KB",
                > 0 => $"{file.SourceLength} B",
                _ => ""
            };
            string cat = CategorySlotLabel(file.CategorySlot);
            string reason = !string.IsNullOrWhiteSpace(file.Error) ? " · 原因：" + file.Error
                : file.Review ? " · 需人工确认方向" : "";
            var parts = new List<string> { name };
            if (dims.Length > 0) parts.Add(dims);
            if (size.Length > 0) parts.Add(size);
            parts.Add(cat);
            SetText(HoverInspectorText, string.Join(" · ", parts) + reason);
            HoverInspectorDot.Fill = StudioMotion.Brush(HoverInspectorDot,
                file.CategorySlot == 4 ? "StudioWarningBrush"
                : file.CategorySlot == 1 ? "StudioAccentBrush"
                : file.CategorySlot == 2 ? "StudioSuccessBrush" : "StudioTextPrimaryBrush");
        }

        private void UpdateSmartEmptyOverlay()
        {
            if (SmartEmptyActionPanel is null) return;
            bool show = _lastResultFiles.Count == 0
                && _viewState == SorterViewState.Waiting
                && !IsLocked
                && !AppPaths.IsTestIsolationEnabled
                && !string.IsNullOrWhiteSpace(_root)
                && Directory.Exists(_root);
            SetVisible(SmartEmptyActionPanel, show ? Visibility.Visible : Visibility.Collapsed);
            if (show)
            {
                string folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(_root));
                if (string.IsNullOrEmpty(folderName)) folderName = _root;
                SetText(SmartEmptyFolderTitle, "当前目录：" + folderName);
                SetText(SmartEmptyFolderPath, _root);
                VisualizationHost.SetPlaceholder(CategoryPlaceholder.Empty, " ");
            }
        }

        private void OnViewModeChanged(object sender, SelectionChangedEventArgs args)
        {
            // 页面卸载时单选框会暂时失去选中项，保留用户最后选择的视图。
            if (ViewModeSelector.SelectedIndex < 0) return;
            _viewMode = ViewModeSelector.SelectedIndex;
            if (_viewMode == 0 && GroupSortBox.SelectedIndex == 1) GroupSortBox.SelectedIndex = 0;
            if (FileCountSortOption.IsEnabled != (_viewMode == 1)) FileCountSortOption.IsEnabled = _viewMode == 1;
            SetVisible(FileCountSortOption, _viewMode == 1 ? Visibility.Visible : Visibility.Collapsed);
            SetText(VisualizationHostText, _viewMode == 1 ? "按目标文件夹分组" : "按素材类别排列");
            RenderVisualizationFiles();
        }

        private void SavePageOptions(WinUiSettings candidate, bool modeChanged = false)
        {
            try
            {
                _settings.Save(candidate);
                ValidateScan();
                if (modeChanged) ShowState(SorterViewState.Waiting);
                UpdateControls();
                PageFeedback.IsOpen = false;
            }
            catch (Exception error)
            {
                RefreshOptions();
                ShowPageError("设置未保存", error.Message + " 已恢复上次设置。");
            }
        }

        private void ShowPaths(bool scheduleCheck = true)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
            {
                _root = Path.Combine(AppPaths.TestRoot, "SorterInput");
                SetText(RootInfoText, "隔离样本 · SorterInput");
                SetVisible(RootInfoText, Visibility.Visible);
                if (!Equals(ToolTipService.GetToolTip(RootInfoText), _root)) ToolTipService.SetToolTip(RootInfoText, _root);
                // 隔离区只接收本会话在固定样本目录生成的批次，服务另核清单索引和逐项路径。
                if (_manifestPath.Length > 0 && (!AppPaths.IsPathWithinTestRoot(_manifestPath)
                    || !SorterService.IsIsolatedInputRoot(_tasks.RecentRoot) || _tasks.RecentManifest != _manifestPath))
                    _manifestPath = string.Empty;
            }
            bool hasRoot = !string.IsNullOrWhiteSpace(_root);
            SetRootPathDisplay(hasRoot ? _root : "尚未选择目录");
            object? rootTip = hasRoot ? _root : null;
            if (!Equals(ToolTipService.GetToolTip(RootPathText), rootTip)) ToolTipService.SetToolTip(RootPathText, rootTip);
            if (!AppPaths.IsTestIsolationEnabled) SetVisible(RootInfoText, Visibility.Collapsed);
            SetText(ManifestPathText, string.IsNullOrWhiteSpace(_manifestPath) ? "暂无清单" : _manifestPath);
            if (scheduleCheck)
            {
                _canUndo = false;
                _undoReason = string.IsNullOrWhiteSpace(_manifestPath) ? string.Empty : "正在核对可撤销状态…";
                int check = ++_manifestCheck;
                if (!_manifestUndone && !string.IsNullOrWhiteSpace(_manifestPath)) _ = CheckUndoAsync(_manifestPath, check);
            }
            UpdateControls();
        }

        private async Task CheckUndoAsync(string path, int check)
        {
            string reason = string.Empty;
            bool available = await Task.Run(() => new SortUndoService().CanUndo(path, out reason));
            if (check != _manifestCheck || path != _manifestPath || _manifestUndone) return;
            _canUndo = available;
            _undoReason = reason;
            SetText(ManifestLabel, available ? "最近一批整理清单（可撤销）" : reason);
            UpdateControls();
        }

        /// <summary>
        /// 五分类计数的唯一渲染入口，图例、占比条、统计行一起更新。
        /// 改造前只有 <see cref="ShowResult"/> 会写这些控件，于是失败/运行/换目录三种状态
        /// 全都停在 XAML 默认的 000 + 空态占位上。
        /// </summary>
        private void RenderCounts(IReadOnlyList<int> counts, int copied, bool running)
        {
            _liveCounts = counts is int[] array ? array : counts.ToArray();
            CategoryShareBar.SetCounts(_liveCounts);
            SetText(HorizontalLegend, _liveCounts[0].ToString("D3"));
            SetText(VerticalLegend, _liveCounts[1].ToString("D3"));
            SetText(SquareLegend, _liveCounts[2].ToString("D3"));
            SetText(ImageLegend, _liveCounts[3].ToString("D3"));
            SetText(ReviewLegend, _liveCounts[4].ToString("D3"));
            SetText(CategoriesText, _liveCounts.Sum() == 0
                ? string.Empty
                : SorterPageSupport.DescribeLiveCounts(_liveCounts, copied, running));
            // 结果到达后必须复位拖放高亮，否则橙色描边会一直挂在画布上。
            SetEmptyDropHighlight(false);
        }

        private static void SetText(TextBlock target, string value)
        {
            if (!string.Equals(target.Text, value, StringComparison.Ordinal)) target.Text = value;
        }

        private static void SetVisible(UIElement target, Visibility value)
        {
            if (target.Visibility != value) target.Visibility = value;
        }

        private static void SetEnabled(Control target, bool value)
        {
            if (target.IsEnabled != value) target.IsEnabled = value;
        }

        private static void SetOn(ToggleSwitch target, bool value)
        {
            if (target.IsOn != value) target.IsOn = value;
        }

        private void ResetCounters()
        {
            RenderCounts(new int[5], 0, false);
            SetText(CategoriesText, string.Empty);
            CategoryShareBar.SetCounts(null);
        }

        private void ShowState(SorterViewState state, bool keepPreview = false)
        {
            _viewState = state;
            SetText(RunningStateText, state switch
            {
                SorterViewState.Failed => "整理失败，请核对日志",
                SorterViewState.Stopped => "任务已停止",
                SorterViewState.Undone => "撤销完成",
                _ => string.Empty
            });
            if (state == SorterViewState.Waiting)
            {
                if (!keepPreview) _scanPreview = Array.Empty<MediaFile>();
                _activeCategoryFilter = null;
                SyncCategoryFilterButtons();
                if (HoverInspectorBar is not null) SetVisible(HoverInspectorBar, Visibility.Collapsed);
                VisualizationHost.SetItems(Array.Empty<MediaOrientation>());
                VisualizationHost.SetPlaceholder(CategoryPlaceholder.Empty);
                // 换目录必须把五项计数、占比条、报告面板一起复位，否则会残留上一批数字。
                ResetCounters();
            }
            else if (state is SorterViewState.Running or SorterViewState.Scanning or SorterViewState.Undoing)
            {
                bool direction = (ModeSelector?.SelectedIndex ?? 0) > 0;
                int workers = _settings.Snapshot.Sorter.Workers;
                SorterVisualActivity activity = state == SorterViewState.Scanning
                    ? SorterVisualActivity.Scanning
                    : state == SorterViewState.Undoing
                        ? SorterVisualActivity.Undoing
                        : SorterVisualActivity.Sorting;
                string detail = state == SorterViewState.Scanning
                    ? "正在扫描目录，只统计不写入文件…"
                    : state == SorterViewState.Undoing
                        ? "正在核验清单并安全撤销…"
                        : "整理完成的素材将按类型实时飞入对应分类区。";
                VisualizationHost.BeginLiveActivity(activity, direction, workers, detail);
            }
            else if (state is SorterViewState.Undone or SorterViewState.Stopped or SorterViewState.Failed)
            {
                VisualizationHost.EndLiveActivity(
                    VisualizationHost.IsEmpty ? CategoryPlaceholder.Empty : CategoryPlaceholder.Results);
            }
            else
            {
                VisualizationHost.SetRunning(false);
                if (!VisualizationHost.IsEmpty) VisualizationHost.SetPlaceholder(CategoryPlaceholder.Results);
            }
            // 顶栏已有完成状态，统计行直接给出本批结果。
            SetVisible(RunningStateText, state is SorterViewState.Completed or SorterViewState.Waiting
                ? Visibility.Collapsed : Visibility.Visible);
            // 历史报告与日志单独保留，不参与当前统计。
            SetVisible(ResultSummary, state == SorterViewState.Completed ? Visibility.Visible : Visibility.Collapsed);
            SetVisible(ResultText, state is SorterViewState.Failed or SorterViewState.Stopped or SorterViewState.Undone ? Visibility.Visible : Visibility.Collapsed);
            SetVisible(EmptyStatePanel, state == SorterViewState.Waiting ? Visibility.Visible : Visibility.Collapsed);
            SetVisible(RunningStatePanel, state is SorterViewState.Running or SorterViewState.Scanning or SorterViewState.Undoing ? Visibility.Visible : Visibility.Collapsed);
            if (state is SorterViewState.Running or SorterViewState.Undoing or SorterViewState.Waiting)
            {
                SkippedNotice.IsOpen = ReviewNotice.IsOpen = FileProblemsNotice.IsOpen = false;
                DetailsExpander.IsExpanded = false;
            }
            if (state == SorterViewState.Waiting)
            {
                _lastResultFiles = Array.Empty<MediaFile>();
                SetText(ResultText, "尚未开始整理。");
                SetVisible(OperationProgress, Visibility.Collapsed);
            }
            else if (state == SorterViewState.Running)
            {
                SetText(ResultText, "正在处理本批素材，完成后显示结果。");
                SetText(RunningStateText, "正在处理本批素材，五项计数实时刷新。");
                SetText(ManifestLabel, "本批清单");
                SetText(ManifestPathText, "服务正在创建与写入本批记录。");
            }
            else if (state == SorterViewState.Scanning)
                SetText(RunningStateText, "正在扫描目录，只统计不写入文件。");
            else if (state == SorterViewState.Undoing)
            {
                SetText(ResultText, "正在核验并撤销，完成后显示结果。");
                SetText(RunningStateText, "正在核验清单并安全撤销。");
            }
            else if (state == SorterViewState.Completed)
            {
                OperationProgress.IsIndeterminate = false;
                OperationProgress.Value = 100;
            }
            UpdateControls();
        }

        private void ShowResult(SortResult result)
        {
            _lastResultFiles = result.Files.ToArray();
            _activeCategoryFilter = null;
            SyncCategoryFilterButtons();
            void RenderSettledResult()
            {
                if (_viewState is SorterViewState.Running or SorterViewState.Scanning or SorterViewState.Undoing) return;
                if (_lastResultFiles.Count == 0)
                {
                    VisualizationHost.SetPlaceholder(CategoryPlaceholder.Results, result.Success
                        ? "请检查所选目录和分类方式。" : "请查看上方提示和本批日志。");
                    VisualizationHost.SetItems(Array.Empty<MediaOrientation>());
                    if (HoverInspectorBar is not null) SetVisible(HoverInspectorBar, Visibility.Collapsed);
                }
                else
                {
                    RenderVisualizationFiles();
                }
                UpdateSmartEmptyOverlay();
            }
            if (VisualizationHost.HasActiveFlights)
                VisualizationHost.CompleteLiveActivity(RenderSettledResult);
            else
                RenderSettledResult();
            SkippedNotice.Message = result.Skipped.ToString("N0") + " 个文件；本次未复制。";
            SkippedNotice.IsOpen = result.Skipped > 0;
            ReviewNotice.Message = result.Review.ToString("N0") + " 个文件，原件保留，请人工核对。";
            ReviewNotice.IsOpen = result.Review > 0;
            // 待确认原因已在该项和报告中保留，不要再弹一条笼统提示。
            bool problems = result.Files.Any(file => !file.Review && !string.IsNullOrWhiteSpace(file.Error));
            bool reportMissing = SorterPageSupport.ReportWarning(result).Length > 0;
            FileProblemsNotice.Message = reportMissing
                ? "报告未生成；请展开服务日志与报告查看原因，并保留清单。"
                : "文件含异常提示；请展开服务日志与报告核对。";
            FileProblemsNotice.IsOpen = problems || reportMissing || (_feedback?.FirstProblem.Length ?? 0) > 0;
            // 关键：即使 result.Success == false（部分失败/模型缺失），也照常渲染真实五项计数与画布。
            RenderCounts(SorterPageSupport.GetCategoryCounts(result.Files), result.Copied, false);
            SetVisible(ReportsPanel, Visibility.Visible);
        }

        private void UpdateControls()
        {
            bool testIsolation = global::MediaTools.Core.AppPaths.IsTestIsolationEnabled;
            if (testIsolation) _root = Path.Combine(AppPaths.TestRoot, "SorterInput");
            SetEnabled(PickFolderButton, !testIsolation && !IsLocked);
            bool canScanOrStart = !IsLocked && _settings.CanSave && !string.IsNullOrWhiteSpace(_root)
                && (!testIsolation || SorterService.IsIsolatedInputRoot(_root));
            SetEnabled(ScanButton, canScanOrStart);
            SetEnabled(StartButton, canScanOrStart);
            if (testIsolation && !string.Equals(AutomationProperties.GetName(StartButton), "整理测试目录样本", StringComparison.Ordinal))
                AutomationProperties.SetName(StartButton, "整理测试目录样本");
            SetEnabled(UndoButton, !IsLocked && !_manifestUndone && _canUndo
                && (!testIsolation || SorterService.IsIsolatedInputRoot(_root) && _tasks.RecentManifest == _manifestPath));
            bool canCancel = IsBusy && _viewState is SorterViewState.Scanning or SorterViewState.Running or SorterViewState.Undoing;
            SetVisible(CancelButton, canCancel ? Visibility.Visible : Visibility.Collapsed);
            SetEnabled(CancelButton, canCancel && !_cancellation!.IsCancellationRequested);
            if (ModeSelector is not null) SetEnabled(ModeSelector, !IsLocked && _settings.CanSave);
            bool direction = (ModeSelector?.SelectedIndex ?? 0) > 0;
            VisualizationHost.SetDirectionMode(direction);
            SetEnabled(DeleteOriginalsCheck, direction && !testIsolation && !IsLocked && _settings.CanSave);
            if (testIsolation) SetOn(DeleteOriginalsCheck, false);
            SetText(VideoLabel, direction ? "横版素材" : "视频");
            Visibility groupVisibility = direction ? Visibility.Visible : Visibility.Collapsed;
            SetVisible(VerticalGroup, groupVisibility);
            SetVisible(SquareGroup, groupVisibility);
            SetText(ModeHint, ModeSelector?.SelectedIndex switch
            {
                1 => "同卷直接移动，拿不准的留在原地。撤销只恢复位置，不校验文件内容。",
                2 => "视频分横、竖、方版，图片按后缀。核验后归档原件，拿不准的留在原地。",
                _ => "图片、RAW 和视频按文件后缀归类"
            });
            SetVisible(MoveHint, direction ? Visibility.Collapsed : Visibility.Visible);
            SetEnabled(ViewModeSelector, !IsLocked && _settings.CanSave);
            if (GroupSortBox is not null) SetEnabled(GroupSortBox, !IsLocked && _settings.CanSave);
            if (FilterHorizontalButton is not null)
            {
                bool filtersEnabled = !IsLocked;
                SetEnabled(FilterHorizontalButton, filtersEnabled);
                SetEnabled(VerticalGroup, filtersEnabled);
                SetEnabled(SquareGroup, filtersEnabled);
                SetEnabled(FilterImageButton, filtersEnabled);
                SetEnabled(FilterReviewButton, filtersEnabled);
            }
            UpdateSmartEmptyOverlay();
            SetEnabled(GroupSelector, !IsLocked && _settings.CanSave);
            SetEnabled(AdvancedExpander, !IsLocked && _settings.CanSave);
            SetEnabled(OpenOutputCheck, !testIsolation && !IsLocked && _settings.CanSave);
            bool currentReport = !string.IsNullOrWhiteSpace(_markdownReportPath)
                && string.Equals(Path.GetFullPath(_root), Path.GetFullPath(_currentReportRoot), StringComparison.OrdinalIgnoreCase);
            bool previousReport = !string.IsNullOrWhiteSpace(_previousMarkdownReportPath)
                && string.Equals(Path.GetFullPath(_root), Path.GetFullPath(_previousReportRoot), StringComparison.OrdinalIgnoreCase);
            SetEnabled(OpenMarkdownReportButton, !testIsolation && !IsLocked && (currentReport || previousReport));
            SetEnabled(OpenJsonReportButton, !testIsolation && !IsLocked
                && (currentReport && !string.IsNullOrWhiteSpace(_jsonReportPath)
                    || previousReport && !string.IsNullOrWhiteSpace(_previousJsonReportPath)));
            SetEnabled(CopyReportsButton, !testIsolation && !IsLocked
                && (currentReport || previousReport)
                && (currentReport && !string.IsNullOrWhiteSpace(_jsonReportPath)
                    || previousReport && !string.IsNullOrWhiteSpace(_previousJsonReportPath)));
            if (_tasks.IsMutating && !IsBusy)
            {
                SetText(StatusText, _tasks.ActiveTaskName switch
                {
                    "收卡拷贝" => "收卡正在拷贝，本次整理已锁定；完成后可继续。",
                    "收卡补拷" => "收卡补拷进行中，本次整理已锁定；完成后可继续。",
                    "收卡后台整理" => "收卡后台整理进行中，本次整理已锁定；完成后可继续。",
                    "素材整理撤销" => "素材整理撤销进行中，请等待完成。",
                    _ => "后台任务进行中，本次整理已锁定；完成后可继续。"
                });
                if (_viewState == SorterViewState.Waiting) SetText(StatusText, _tasks.ActiveTaskName == "收卡后台整理"
                    ? "收卡后台素材整理进行中，本次整理已锁定；完成后可继续。"
                    : StatusText.Text);
            }
            if (testIsolation) SetOn(OpenOutputCheck, false);
            if (UndoButton.Visibility != Visibility.Visible) UndoButton.Visibility = Visibility.Visible;
            if (UndoHintText is not null)
            {
                bool busySorting = IsBusy && _viewState is SorterViewState.Running or SorterViewState.Scanning;
                bool undoing = IsBusy && _viewState == SorterViewState.Undoing;
                string hint = undoing ? "正在按记录撤销本批整理…"
                    : busySorting ? "整理完成后可在这里一键撤销本批移动。"
                    : _manifestUndone ? "最近一批已撤销，无需重复操作。"
                    : string.IsNullOrWhiteSpace(_manifestPath)
                        ? (_viewState is SorterViewState.Completed or SorterViewState.Failed or SorterViewState.Stopped or SorterViewState.Undone
                            ? "本批没有可撤销的整理记录。" : "整理完成后可在这里一键撤销本批移动。")
                    : _canUndo ? "可撤销最近一批整理：把本批移动的文件移回原位，冲突项跳过并报告，不覆盖、不删除。"
                    : (_undoReason.Length > 0 ? _undoReason : "当前没有可撤销的整理批次。");
                SetText(UndoHintText, hint);
                if (!Equals(ToolTipService.GetToolTip(UndoButton), hint)) ToolTipService.SetToolTip(UndoButton, hint);
            }
        }

        private async void OnPickFolder(object sender, RoutedEventArgs args)
        {
            if (IsLocked) return;
            _selecting = true;
            UpdateControls();
            bool picked = false;
            try
            {
                // 使用钉死 SDK 自带的桌面 FolderPicker，显式绑定本页所属窗口。
                var picker = new FolderPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
                var folder = await picker.PickSingleFolderAsync();
                if (folder is not null)
                {
                    picked = SelectRoot(folder.Path);
                }
            }
            catch (Exception error)
            {
                ShowPageError("选择目录失败", error.Message);
            }
            finally
            {
                _selecting = false;
                UpdateControls();
            }
            if (picked && _isActive && !IsLocked && _settings.CanSave)
                await ScanAsync();
        }

        private void OnPageDragOver(object sender, DragEventArgs args)
        {
            bool accepted = !IsLocked && args.DataView.Contains(StandardDataFormats.StorageItems);
            args.AcceptedOperation = accepted ? DataPackageOperation.Copy : DataPackageOperation.None;
            if (accepted)
            {
                args.DragUIOverride.Caption = "松手即载入并自动扫描";
                args.DragUIOverride.IsCaptionVisible = true;
            }
            else if (IsLocked)
            {
                args.DragUIOverride.Caption = "整理页正忙，请稍后再拖入素材";
                args.DragUIOverride.IsCaptionVisible = true;
            }
            SetEmptyDropHighlight(accepted);
            // 包括忙时和非法载荷，页面都不把拖放冒泡成外壳的“仅验证”成功回执。
            args.Handled = true;
        }

        private async void OnPageDrop(object sender, DragEventArgs args)
        {
            // 先记时间戳再处理：拖放结束后 600ms 内的 Tapped 一律视为拖放余波。
            _lastDropTimestamp = Stopwatch.GetTimestamp();
            args.Handled = true;
            SetEmptyDropHighlight(false);
            if (IsLocked)
            {
                MediaTools.Core.Logging.AppLog.Info("素材整理", "拖放已拒绝：整理页正忙，等待当前操作完成");
                ShowPageError("正在处理中", "整理页正在忙，暂时无法载入；请等待当前操作完成后再拖入素材。");
                return;
            }
            if (!args.DataView.Contains(StandardDataFormats.StorageItems))
            {
                MediaTools.Core.Logging.AppLog.Info("素材整理", "拖放已拒绝：不支持的载荷类型");
                ShowPageError("未选择素材", "请拖入一个本地文件夹或同目录的多个素材文件。");
                return;
            }
            var deferral = args.GetDeferral();
            bool filesSelected = false;
            bool folderSelected = false;
            _selecting = true;
            UpdateControls();
            try
            {
                var items = await args.DataView.GetStorageItemsAsync();
                foreach (var item in items)
                    MediaTools.Core.Logging.AppLog.Info("素材整理", $"拖放接收 路径={item.Path} 类型={(item is StorageFolder ? "文件夹" : items.Count > 1 ? "多文件" : "单文件")} 文件数={items.Count}");
                if (items.Count == 1 && items[0] is StorageFolder folder && !string.IsNullOrWhiteSpace(folder.Path))
                {
                    folderSelected = SelectRoot(folder.Path);
                }
                else if (items.Count > 0 && items.All(item => item is StorageFile && !string.IsNullOrWhiteSpace(item.Path)))
                {
                    string[] paths = items.Select(item => Path.GetFullPath(item.Path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    string? parent = Path.GetDirectoryName(paths[0]);
                    if (parent is null || paths.Any(path => !string.Equals(Path.GetDirectoryName(path), parent, StringComparison.OrdinalIgnoreCase)))
                    {
                        MediaTools.Core.Logging.AppLog.Info("素材整理", "拖放已拒绝：文件来自不同目录");
                        ShowPageError("文件来自不同目录", "请一次拖入同一个目录里的素材；未处理任何文件。");
                        return;
                    }
                    string[] supported = paths.Where(SorterService.SupportsExtension).ToArray();
                    foreach (string path in paths.Except(supported, StringComparer.OrdinalIgnoreCase))
                        MediaTools.Core.Logging.AppLog.Info("素材整理", "拖放已忽略不支持文件：" + path);
                    if (supported.Length == 0)
                    {
                        ShowPageError("不支持的文件", "只接受常见视频、图片和 RAW 素材，快捷方式与文本不会处理。");
                        return;
                    }
                    if (!SelectRoot(parent)) return;
                    _selectedFiles = supported;
                    SetRootPathDisplay(parent);
                    SetText(RootInfoText, $"仅拖入的 {supported.Length} 个文件");
                    SetVisible(RootInfoText, Visibility.Visible);
                    MediaTools.Core.Logging.AppLog.Info("素材整理", $"已选择文件：白名单={supported.Length}，等待手动扫描或整理");
                    filesSelected = true;
                }
                else
                {
                    MediaTools.Core.Logging.AppLog.Info("素材整理", "拖放已拒绝：多个目录或混合载荷");
                    ShowPageError("未选择素材", "请拖入一个本地文件夹或同目录的多个素材文件，不混合文件和目录。");
                    return;
                }
            }
            catch (Exception error)
            {
                ShowPageError("读取拖放目录失败", error.Message);
            }
            finally
            {
                _selecting = false;
                deferral.Complete();
                UpdateControls();
            }
            if (filesSelected || folderSelected)
            {
                SetText(StatusText, "正在自动扫描拖入素材…");
                if (_isActive && !IsLocked && _settings.CanSave)
                    await ScanAsync();
            }
        }

        private void OnPageDragLeave(object sender, DragEventArgs args) => SetEmptyDropHighlight(false);

        private bool? _dropHighlightActive;
        private global::Windows.UI.Color _dropHighlightColor;

        private void SetEmptyDropHighlight(bool active)
        {
            // 仅在真实拖放经过时显示投放高亮（有内容时也支持拖入新目录替换）。
            var accent = (Microsoft.UI.Xaml.Media.SolidColorBrush)StudioMotion.Brush(EmptyDropHighlight, "StudioAccentBrush");
            if (_dropHighlightActive == active && _dropHighlightColor == accent.Color) return;
            _dropHighlightActive = active;
            _dropHighlightColor = accent.Color;
            EmptyDropHighlight.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(accent.Color) { Opacity = .08 };
            EmptyDropHighlight.BorderBrush = StudioMotion.Brush(EmptyDropHighlight, "StudioAccentBrush");
            StudioMotion.DoubleTo(EmptyDropHighlight, "Opacity", active ? 1 : 0, 180);
        }

        private void TryMigrateSorterRoot(string root)
        {
            if (string.IsNullOrWhiteSpace(root)) return;
            // 后台整理或收卡改写目录时不迁，也不提前打标，任务结束后再试。
            if (IsBusy || _tasks.IsMutating) return;
            if (string.Equals(_migratedRoot, root, StringComparison.OrdinalIgnoreCase)) return;
            // 根目录暂不可用时不打标，同一路径稍后仍可重试。
            if (!Directory.Exists(root)) return;
            try
            {
                string note = SorterStateMigration.TryMigrate(root);
                _migratedRoot = root;
                if (!string.IsNullOrWhiteSpace(note))
                    MediaTools.Core.Logging.AppLog.Info("素材整理", note);
            }
            catch (Exception error)
            {
                MediaTools.Core.Logging.AppLog.Warn("素材整理",
                    error.GetType().Name + " 旧整理目录迁移未完成，主流程继续。", error);
            }
        }

        private bool SelectRoot(string path)
        {
            if (AppPaths.IsTestIsolationEnabled && !SorterService.IsIsolatedInputRoot(path))
            {
                ShowPageError("目录不在测试隔离区", "隔离模式只允许选择 TestRoot/SorterInput 目录。");
                return false;
            }
            if (string.IsNullOrWhiteSpace(path))
            {
                ShowPageError("未选择目录", "所选项目没有本地路径，请选择本地文件夹。");
                return false;
            }
            if (!string.Equals(_root, path, StringComparison.OrdinalIgnoreCase))
                InvalidateScan("目标目录已改变，需重新扫描；也可直接开始整理。");
            _root = path;
            TryMigrateSorterRoot(_root);
            _selectedFiles = null;
            _scanPreview = Array.Empty<MediaFile>();
            ShowState(SorterViewState.Waiting);
            ShowPaths();
            PageFeedback.IsOpen = false;
            PersistRecentPaths(rememberRoot: true);
            RefreshOptions();
            SetText(StatusText, "目录已就绪。");
            string folderLabel = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
            if (string.IsNullOrEmpty(folderLabel)) folderLabel = path;
            VisualizationHost.SetPlaceholder(CategoryPlaceholder.Empty, $"当前目录：{folderLabel} · 拖入新目录可替换，或点「事前扫描」预览分布");
            return true;
        }

        private string CurrentScanSignature() => SorterPageSupport.CreateScanSignature(_root,
            _settings.CreateSorterOptions(), _settings.Snapshot.SorterOpenOutputFolder, _settings.Snapshot.Tools);

        private void ValidateScan()
        {
            if (_scanService is not null && _scanSignature != CurrentScanSignature())
                InvalidateScan("整理选项已改变，需重新扫描；也可直接开始整理。");
        }

        private void InvalidateScan(string message)
        {
            bool hadScan = _scanService is not null || ScanGroups.ItemsSource is not null;
            _scanService = null;
            _scanSignature = string.Empty;
            ScanGroups.ItemsSource = null;
            if (hadScan) SetText(ScanStateText, message);
        }

        private async void OnScan(object sender, RoutedEventArgs args) => await ScanAsync();

        private async Task ScanAsync()
        {
            if (AppPaths.IsTestIsolationEnabled && !SorterService.IsIsolatedInputRoot(_root))
            {
                ShowPageError("目录不在测试隔离区", "隔离模式只允许扫描 TestRoot/SorterInput 内的独立样本副本。");
                return;
            }
            if (IsLocked || !_settings.CanSave || string.IsNullOrWhiteSpace(_root)) return;
            TryMigrateSorterRoot(_root);
            string root = _root;
            string[]? selectedFiles = _selectedFiles?.ToArray();
            SorterOptions options = _settings.CreateSorterOptions();
            if (!await EnsureSorterToolsAsync(options)) return;
            options = _settings.CreateSorterOptions();
            InvalidateScan("正在重新扫描…");
            _scanPreview = Array.Empty<MediaFile>();
            // 新扫描只保留上次报告供查阅，计数、进度和提示均属于本次扫描。
            ShowState(SorterViewState.Waiting);
            var sorter = new SorterService();
            var feedback = new SorterFeedback();
            try
            {
                string signature = CurrentScanSignature();
                var cancellation = BeginOperation(feedback, "正在扫描，不整理文件…", hasProgress: true, isScan: true);
                SetVisible(ScanResultsPanel, Visibility.Visible);
                SetText(ScanStateText, "正在扫描…");
                var scan = await Task.Run(() =>
                {
                    ScanSummary summary = sorter.Scan(root, options, feedback.Log,
                        progress => ReportShellProgress(feedback, progress), () => cancellation.IsCancellationRequested, selectedFiles);
                    return (Summary: summary, Groups: SorterPageSupport.BuildScanGroups(summary));
                });
                cancellation.Token.ThrowIfCancellationRequested();
                ScanSummary summary = scan.Summary;
                if (!string.IsNullOrWhiteSpace(summary.Message)) throw new IOException(summary.Message);
                _scanService = sorter;
                _scanSignature = signature;
                _scanPreview = summary.Files.ToArray();
                ScanGroups.ItemsSource = scan.Groups;
                StudioAutomationIds.Hook(ScanGroups, "SorterGroup", item => (item as SorterScanGroup)?.Name,
                    item => (item as SorterScanGroup)?.Name);
                SetText(ScanStateText, $"扫描完成 · {summary.TotalFiles:N0} 个文件 · {summary.Groups.Count:N0} 个分组 · 需确认 {summary.ReviewCount:N0}");
                SetText(StatusText, "扫描完成，未整理文件。");
            }
            catch (OperationCanceledException)
            {
                _scanPreview = Array.Empty<MediaFile>();
                SetText(ScanStateText, "扫描已取消，结果不可复用；可重新扫描或直接整理。");
                SetText(StatusText, "扫描已取消，未整理文件。");
            }
            catch (Exception error)
            {
                _scanPreview = Array.Empty<MediaFile>();
                SetText(ScanStateText, "扫描失败，结果不可复用。");
                SetText(StatusText, "扫描未完成，未整理文件。");
                ShowPageError("扫描失败", error.Message);
            }
            finally
            {
                FlushHeldProgress();
                ShowState(SorterViewState.Waiting, keepPreview: true);
                if (_scanPreview.Count > 0)
                {
                    ShowScanPreview(_scanPreview);
                    if (VisualizationHost.HiddenGroupCount > 0)
                        SetText(ScanStateText, ScanStateText.Text + " · 画布仅预览前 96 组，完整分组见下方清单");
                }
                else VisualizationHost.SetPlaceholder(CategoryPlaceholder.Empty, ScanStateText.Text);
                EndOperation();
                // 扫描忙时跳过的共享通知在此补同步，不能保留过期扫描。
                SyncSharedManifest();
                // EndOperation 已按旧清单刷新过；同步后再按当前清单更新撤销入口。
                UpdateControls();
                if (OperationProgress.Value != 0) OperationProgress.Value = 0;
            }
        }

        /// <summary>把事前扫描的分布画到画布与五项图例上（不写入任何文件）。</summary>
        private void ShowScanPreview(IReadOnlyList<MediaFile> files)
        {
            if (files.Count == 0) return;
            _lastResultFiles = files;
            _activeCategoryFilter = null;
            SyncCategoryFilterButtons();
            RenderVisualizationFiles();
            UpdateSmartEmptyOverlay();
            int[] counts = SorterPageSupport.GetCategoryCounts(files);
            RenderCounts(counts, 0, false);
            SetText(CategoriesText, "待处理分布：" + SorterPageSupport.DescribeLiveCounts(counts, 0, false));
        }

        private async void OnStart(object sender, RoutedEventArgs args)
        {
            if (AppPaths.IsTestIsolationEnabled && !SorterService.IsIsolatedInputRoot(_root))
            {
                ShowPageError("整理测试被拦截", "隔离模式只允许整理 TestRoot/SorterInput 内的独立样本副本。");
                return;
            }
            if (IsLocked || !_settings.CanSave || string.IsNullOrWhiteSpace(_root)) return;
            string root = _root;
            SorterOptions options = _settings.CreateSorterOptions();
            if (!await EnsureSorterToolsAsync(options)) return;
            options = _settings.CreateSorterOptions();
            bool openOutput = !AppPaths.IsTestIsolationEnabled && _settings.Snapshot.SorterOpenOutputFolder;
            ValidateScan();
            // 仅复用同一目标与选项下的扫描会话；Run 仍会重枚举、重验源状态。
            var sorter = _scanService ?? new SorterService();
            bool reusedScan = _scanService is not null;
            _preferCopyStageFlight = !options.SortByOrientation || reusedScan;
            _scanService = null;
            _scanSignature = string.Empty;
            ScanGroups.ItemsSource = null;
            SetText(ScanStateText, reusedScan ? "执行前重新核对本批素材。" : "本次直接整理。");
            int revision = _tasks.Revision;
            var feedback = new SorterFeedback();
            void Log(string line) => feedback.Log(line);
            _markdownReportPath = _jsonReportPath = string.Empty;
            SetText(MarkdownReportNameText, "本次整理报告正在生成…");
            SetText(JsonReportNameText, "本次 JSON 报告正在生成…");
            ExtensionSortResult? extensionResult = null;
            string outcome = "整理未返回完整结果。";
            string reportPath = string.Empty;
            string markdownReportPath = string.Empty;
            string resultDetails = string.Empty;
            bool showDetails = false;
            try
            {
                var cancellation = BeginOperation(feedback, "正在准备工具与枚举素材…", hasProgress: true);
                Log("目标目录：" + root);
                Log(SorterPageSupport.DescribeOptions(options));
                SortResult result = await _tasks.SortAsync(sorter, root, options, _selectedFiles,
                    progress => ReportShellProgress(feedback, progress), Log, cancellation.Token);
                _previousMarkdownReportPath = result.MarkdownReportPath;
                _previousJsonReportPath = result.ReportPath;
                _previousReportRoot = root;
                _currentReportRoot = root;
                SetEnabled(OpenMarkdownReportButton, !string.IsNullOrWhiteSpace(_previousMarkdownReportPath));
                extensionResult = result as ExtensionSortResult;
                outcome = result.Message;
                markdownReportPath = result.MarkdownReportPath;
                _progressTimer.Stop();
                FlushHeldProgress();
                // 收尾前最后排空一次剩余增量，确保尾批完成的素材也能完整飞入分类区。
                FlushFeedbackFlights(feedback, emitFlights: true);
                string fileProblems = SorterPageSupport.DescribeFileProblems(result.Files);
                reportPath = result.ReportPath;
                resultDetails = (result.Success ? string.Empty : "服务返回：" + result.Message + "\n")
                    + fileProblems + "\n" + SorterPageSupport.ReportWarning(result);
                bool cancelled = cancellation.IsCancellationRequested;
                SorterViewState terminal = SorterPageSupport.ResolveResultState(result, cancelled);
                ShowState(terminal);
                // 成功/失败/停止都走同一条渲染：真实五项计数 + 画布，绝不留在 000 + 空态。
                ShowResult(result);
                if (terminal == SorterViewState.Completed)
                {
                    SetText(StatusText, cancelled ? "整理已完成；收到停止请求，本次不自动打开目录。" : "整理完成。");
                    if (openOutput && !cancelled) await OpenDirectoryAsync(root);
                }
                else
                {
                    SetText(ResultText, SorterPageSupport.DescribeResult(result));
                    // 准确模式缺模型/缺运行库这类原因直接顶到首屏，不再只让人“核对日志”。
                    string reason = SorterPageSupport.DescribeFailureReason(result, _feedback?.FirstProblem ?? string.Empty);
                    ShowPageError(cancelled ? "整理已停止" : "整理未完成", reason);
                    SetText(StatusText, cancelled ? "整理已停止，已执行项请核对清单。" : "整理未完成，原因见上方。");
                    showDetails = true;
                }
            }
            catch (OperationCanceledException error)
            {
                outcome = "整理已停止：" + error.Message;
                FlushHeldProgress();
                ShowState(SorterViewState.Stopped);
                SetText(ResultText, "整理已停止：" + error.Message + "\n目录：" + root
                    + "\n服务未返回完整计数；已完成的文件操作不会自动撤销，请保留清单。");
                ShowPageError("整理已停止", error.Message);
                SetText(StatusText, "整理已停止。");
                showDetails = true;
            }
            catch (Exception error)
            {
                outcome = "整理失败：" + error.Message;
                FlushHeldProgress();
                ShowState(SorterViewState.Failed);
                SetText(ResultText, "整理失败：" + error.Message + "\n目录：" + root
                    + "\n服务未返回完整计数；请保留清单和原件，核对后再操作。");
                ShowPageError("整理失败", error.Message);
                SetText(StatusText, "整理失败，原因见上方。");
                showDetails = true;
            }
            finally
            {
                try
                {
                    await Task.Run(() =>
                    {
                        // 服务报告已写、清单收尾抛错时也只引用本批确切路径，绝不猜最新文件。
                        if (reportPath.Length == 0) reportPath = sorter.LastReportPath;
                        if (markdownReportPath.Length == 0) markdownReportPath = sorter.LastMarkdownReportPath;
                        if (!string.IsNullOrWhiteSpace(reportPath))
                            Log("逐文件报告：" + reportPath);
                        Log("本次结果：" + outcome);
                    });
                    _markdownReportPath = markdownReportPath;
                    _jsonReportPath = reportPath;
                    SetText(MarkdownReportNameText, _markdownReportPath.Length > 0 ? Path.GetFileName(_markdownReportPath) : "本次未生成 Markdown 整理报告");
                    SetText(JsonReportNameText, _jsonReportPath.Length > 0 ? Path.GetFileName(_jsonReportPath) : "本次未生成 JSON 整理报告");
                    OpenMarkdownReportButton.Content = _markdownReportPath.Length > 0 ? "MD 报告" : "MD 报告未生成";
                    OpenJsonReportButton.Content = _jsonReportPath.Length > 0 ? "JSON 报告" : "JSON 报告未生成";
                }
                catch (Exception error)
                {
                    ShowPageError("报告收尾失败", error.Message);
                    resultDetails += "\n报告收尾失败：" + error.Message;
                    showDetails = true;
                }
                finally
                {
                    try
                    {
                        // 清单只在此处回收一次，异常也保留索引；不回退到更老批次。
                        if (_tasks.Revision != revision) SyncSharedManifest();
                        else SetText(ManifestLabel, _manifestUndone
                            ? "本次未创建清单；下方旧清单已撤销"
                            : "本次未创建清单；下方若有路径，是上次清单");
                        ShowPaths(scheduleCheck: false);
                        if (!_manifestUndone && !string.IsNullOrWhiteSpace(_manifestPath))
                            await CheckUndoAsync(_manifestPath, _manifestCheck);
                        ShowDetails(feedback, reportPath, showDetails, resultDetails);
                        PersistRecentPaths(extensionResult);
                    }
                    finally
                    {
                        EndOperation();
                    }
                }
            }
        }

        private async Task<bool> EnsureSorterToolsAsync(SorterOptions options)
        {
            if (AppPaths.IsTestIsolationEnabled || !options.SortByOrientation) return true;
            if (!await MediaToolPrompt.EnsureAsync(XamlRoot, _settings, "ffprobe")) return false;
            if (options.OrientationMode != 1) return true;
            if (!await MediaToolPrompt.EnsureAsync(XamlRoot, _settings, "ffmpeg")) return false;
            if (!await MediaToolPrompt.EnsureAsync(XamlRoot, _settings, "orientation-model")) return false;
            return await MediaToolPrompt.EnsureAsync(XamlRoot, _settings, "onnx-runtime");
        }

        private async void OnUndo(object sender, RoutedEventArgs args)
        {
            if (AppPaths.IsTestIsolationEnabled && (!SorterService.IsIsolatedInputRoot(_root)
                || !SorterService.IsIsolatedInputRoot(_tasks.RecentRoot) || _tasks.RecentManifest != _manifestPath
                || !AppPaths.IsPathWithinTestRoot(_manifestPath))) return;
            if (IsLocked || !_canUndo || _manifestUndone || string.IsNullOrWhiteSpace(_manifestPath)) return;
            string manifest = _manifestPath;
            int revision = _tasks.Revision;
            bool approved;
            _confirming = true;
            UpdateControls();
            try
            {
                var dialog = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    RequestedTheme = ActualTheme,
                    Title = "撤销这一批整理？",
                    Content = new TextBlock
                    {
                        Text = "仅撤销下面记录对应的一批，不是当前所选目录的全部历史。\n"
                            + "撤销会把本批移动的文件移回原位。原位置已有文件、目标已不存在等冲突项会逐项跳过并报告，不覆盖、不删除冲突文件。\n"
                            + "快速同卷移动只恢复位置，不校验文件内容。编辑过的文件可能按现有内容移回。\n"
                            + "准确模式先核验 SHA-256，再恢复原件并清理本批创建的分类副本；遇到冲突或未确认动作会停止。\n\n" + manifest,
                        TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true
                    },
                    PrimaryButtonText = "确认撤销",
                    CloseButtonText = "保留整理结果",
                    DefaultButton = ContentDialogButton.Close
                };
                approved = await dialog.ShowAsync() == ContentDialogResult.Primary;
            }
            catch (Exception error)
            {
                ShowPageError("无法确认撤销", error.Message);
                return;
            }
            finally
            {
                _confirming = false;
                UpdateControls();
            }
            if (!approved) return;
            // 对话框等待期间另一页可能已经产生新批次，不能把新索引误当成本次确认。
            if (IsLocked || revision != _tasks.Revision || manifest != _manifestPath)
            {
                SyncSharedManifest();
                ShowPageError("撤销未启动", "共用任务或最近批次已经变化，请核对清单后重新确认。");
                return;
            }

            InvalidateScan("撤销会改变文件状态，需重新扫描；也可直接开始整理。");
            var feedback = new SorterFeedback();
            try
            {
                var cancellation = BeginOperation(feedback, "正在核验清单并撤销；服务未提供逐项进度…", hasProgress: false);
                SortUndoResult result = await _tasks.MutateAsync(async () =>
                {
                    // 写租约先取消并等待收卡校验释放读流，再调用原撤销算法。
                    SortUndoResult undone = await Task.Run(() => new SortUndoService().Undo(
                        manifest, feedback.Log, () => cancellation.IsCancellationRequested));
                    _tasks.Remember(_root, manifest, undone.Success && undone.SkippedCount == 0);
                    return undone;
                }, cancellation.Token, "素材整理撤销");
                SyncSharedManifest();
                ShowState(result.Success ? SorterViewState.Undone : SorterViewState.Failed);
                SetText(ResultText, SorterPageSupport.DescribeUndo(result.Success, result.RestoredCount, result.Message, result.SkippedCount));
                if (result.Success && result.SkippedCount == 0)
                {
                    _manifestUndone = true;
                    SetText(ManifestLabel, "此清单已撤销（保留路径供核对，不再作为可撤销索引）");
                    SetText(StatusText, "撤销完成。");
                }
                else if (result.Success)
                {
                    _manifestUndone = false;
                    SetText(ManifestLabel, "本批有 " + result.SkippedCount + " 项已跳过，处理后仍可再次撤销");
                    SetText(StatusText, "撤销完成，已跳过冲突项；详见下方。");
                }
                else
                {
                    _manifestUndone = false;
                    SetText(StatusText, "撤销失败或已停止，原因见下方。");
                }
                ShowDetails(feedback, string.Empty, !result.Success || result.SkippedCount > 0);
            }
            catch (Exception error)
            {
                ShowState(SorterViewState.Failed);
                SetText(ResultText, "撤销调用失败：" + error.Message
                    + "\n恢复原件数未知；失败/停止批次 1，逐文件失败数未提供。请保留清单人工核对。");
                SetText(StatusText, "撤销失败，原因见下方。");
                ShowDetails(feedback, string.Empty, true);
            }
            finally
            {
                try
                {
                    // 用最新快照回写两个索引，不能覆盖用户在设置页刚改的主题或选项。
                    PersistRecentPaths();
                }
                finally
                {
                    EndOperation();
                }
            }
        }

        private CancellationTokenSource BeginOperation(SorterFeedback feedback, string message, bool hasProgress, bool isScan = false)
        {
            _shellTask = Shell?.Tasks.Begin("sorter", isScan ? "事前扫描" : hasProgress ? "素材整理" : "安全撤销");
            _cancellation = CancellationTokenSource.CreateLinkedTokenSource(_shellTask?.Shutdown ?? CancellationToken.None);
            _feedback = feedback;
            _hasProgress = hasProgress;
            _heldProgress = null;
            _lastProgressTextTick = 0;
            // 预留两行状态与统计行高度，避免扫描文案长短交替时带动中部横幅上下跳。
            if (StatusText.MinHeight < 36) StatusText.MinHeight = 36;
            if (CategoriesText.MinHeight < 40) CategoriesText.MinHeight = 40;
            if (OperationStatusRow.MinHeight < 52) OperationStatusRow.MinHeight = 52;
            if (PageFeedback.IsOpen) PageFeedback.IsOpen = false;
            if (!isScan)
            {
                // 新一轮整理必须从 000 起算，绝不把上一批数字当成这一批的进度。
                ResetCounters();
                _lastResultFiles = Array.Empty<MediaFile>();
                VisualizationHost.SetItems(Array.Empty<MediaOrientation>());
            }
            else
            {
                _preferCopyStageFlight = false;
            }
            ShowState(isScan ? SorterViewState.Scanning : hasProgress ? SorterViewState.Running : SorterViewState.Undoing);
            if (!isScan)
            {
                SetText(DetailsText, string.Empty);
                DetailsExpander.IsExpanded = false;
            }
            SetText(StatusText, message);
            if (OperationProgress.Value != 0) OperationProgress.Value = 0;
            if (!OperationProgress.IsIndeterminate) OperationProgress.IsIndeterminate = true;
            SetVisible(OperationProgress, Visibility.Visible);
            if (_isActive && hasProgress) _progressTimer.Start();
            UpdateControls();
            return _cancellation;
        }

        private void EndOperation()
        {
            _shellTask?.Dispose(); _shellTask = null;
            try
            {
                _progressTimer.Stop();
            }
            finally
            {
                _feedback = null;
                _heldProgress = null;
                StatusText.MinHeight = 0;
                CategoriesText.MinHeight = 0;
                OperationStatusRow.MinHeight = 0;
                _hasProgress = false;
                _cancellation?.Dispose();
                _cancellation = null;
            }
            if (OperationProgress.IsIndeterminate) OperationProgress.IsIndeterminate = false;
            SetVisible(OperationProgress, _viewState is SorterViewState.Completed or SorterViewState.Failed or SorterViewState.Stopped
                ? Visibility.Visible : Visibility.Collapsed);
            RefreshOptions();
            TryMigrateSorterRoot(_root);
        }

        private void FlushFeedbackFlights(SorterFeedback feedback, bool emitFlights)
        {
            SorterFlightBatch batch = feedback.TakeFlightBatch(_preferCopyStageFlight);
            int[]? latestCounts = feedback.LatestCounts;
            if (batch.HasDeltas || latestCounts is not null || batch.TotalPlanned > 0)
            {
                VisualizationHost.PushLiveBatch(
                    batch.Deltas,
                    latestCounts,
                    batch.TotalPlanned,
                    batch.Percent,
                    batch.Stage,
                    emitFlights: emitFlights);
            }
        }

        private void OnProgressTick(object? sender, object args)
        {
            long started = UiPerfCounters.Start();
            OnProgressTickCore();
            UiPerfCounters.Stop("progressTick", started);
        }

        // 文字与计数按固定节奏合并刷新；飞入动画仍按原 45ms 节拍投递。
        private const long ProgressTextIntervalMs = 250;
        private SorterProgressView? _heldProgress;
        private long _lastProgressTextTick;

        private void OnProgressTickCore()
        {
            if (!IsBusy || _cancellation!.IsCancellationRequested || _feedback is null
                || _viewState is not (SorterViewState.Running or SorterViewState.Scanning)) return;
            if (_feedback.TakeProgress() is { } latest) _heldProgress = latest;
            long now = Environment.TickCount64;
            SorterProgressView? progress = null;
            if (_heldProgress is not null && (_lastProgressTextTick == 0 || now - _lastProgressTextTick >= ProgressTextIntervalMs))
            {
                progress = _heldProgress;
                _heldProgress = null;
                _lastProgressTextTick = now;
                ApplyProgress(progress);
            }
            // 扫描态采用静谧扫描与实时分区计数；整理态按素材完成类型实时飞入对应分类区（大批量自动降级聚合）。
            bool isSorting = _viewState == SorterViewState.Running;
            FlushFeedbackFlights(_feedback, emitFlights: isSorting);
            ApplyProgressCounts(progress);
        }

        private void ApplyProgress(SorterProgressView progress)
        {
            if (OperationProgress.IsIndeterminate != progress.IsIndeterminate) OperationProgress.IsIndeterminate = progress.IsIndeterminate;
            if (OperationProgress.Value != progress.Percent) OperationProgress.Value = progress.Percent;
            string status = _tasks.IsMutating && _tasks.ActiveTaskName.StartsWith("收卡", StringComparison.Ordinal)
                ? _tasks.ActiveTaskName + "进行中，本次整理已锁定；完成后可继续。" : progress.Message;
            _shellTask?.Report(progress.IsIndeterminate ? null : progress.Percent, progress.Message);
            if (!string.Equals(StatusText.Text, status, StringComparison.Ordinal))
            {
                // 同一轮内保留已出现过的最大行高，避免长短文件名交替时整页上下跳动。
                if (StatusText.ActualHeight > StatusText.MinHeight) StatusText.MinHeight = StatusText.ActualHeight;
                SetText(StatusText, status);
            }
        }

        private void ApplyProgressCounts(SorterProgressView? progress)
        {
            if (progress?.Counts is { } counts && counts.Sum() > 0)
            {
                RenderCounts(counts, progress.Copied, true);
            }
        }

        private void FlushHeldProgress()
        {
            SorterProgressView? progress = _heldProgress;
            _heldProgress = null;
            if (progress is null) return;
            ApplyProgress(progress);
            ApplyProgressCounts(progress);
        }

        private void OnCancel(object sender, RoutedEventArgs args)
        {
            if (_viewState is not (SorterViewState.Scanning or SorterViewState.Running or SorterViewState.Undoing)) return;
            _cancellation?.Cancel();
            SetText(StatusText, _viewState == SorterViewState.Scanning ? "正在取消扫描，未整理文件。"
                : "正在请求安全停止，请等待当前文件处理结束；已完成项保留在清单中。");
            UpdateControls();
        }

        private void PersistRecentPaths(ExtensionSortResult? result = null, bool rememberRoot = false)
        {
            try
            {
                var candidate = _settings.Snapshot;
                // 参考素材若刚被按后缀归档，只沿用本批已完成的移动记录。
                string reference = candidate.Workspace.ReferencePath;
                if (result is not null && reference.Length > 0)
                {
                    var moved = result.Outcomes.FirstOrDefault(item => item.Copied && item.Error.Length == 0
                        && item.Source.Equals(reference, StringComparison.OrdinalIgnoreCase));
                    if (moved is not null && (!AppPaths.IsTestIsolationEnabled || AppPaths.IsPathWithinTestRoot(moved.Target)))
                        candidate.Workspace.ReferencePath = moved.Target;
                }
                if (rememberRoot) candidate.Sorter.LastRoot = _root;
                candidate.Sorter.LastManifestPath = _manifestUndone ? string.Empty : _manifestPath;
                _settings.Save(candidate);
            }
            catch (Exception error)
            {
                ShowPageError("最近记录未保存", error.Message
                    + " 当前页面仍保留目录和清单；请复制清单路径，关闭应用后不能保证找回。原设置未被覆盖。");
            }
        }

        private void ShowDetails(SorterFeedback feedback, string reportPath, bool expand, string resultDetails = "")
        {
            string log = feedback.DescribeLog();
            SetText(DetailsText, (string.IsNullOrWhiteSpace(reportPath) ? string.Empty : "服务报告：" + reportPath + "\n\n")
                + resultDetails + "\n" + log);
            DetailsExpander.IsExpanded = expand;
        }

        private async void OnOpenMarkdownReport(object sender, RoutedEventArgs args)
        {
            string path = !string.IsNullOrWhiteSpace(_markdownReportPath) ? _markdownReportPath : _previousMarkdownReportPath;
            if (!string.IsNullOrWhiteSpace(_previousReportRoot)
                && !string.Equals(Path.GetFullPath(_root), Path.GetFullPath(_previousReportRoot), StringComparison.OrdinalIgnoreCase))
            {
                ShowPageError("无法打开 Markdown 报告", "当前目录与最近一次报告所属目录不同；请先选择原目录或重新整理。");
                return;
            }
            await OpenReportAsync(path, "Markdown");
        }

        private async void OnOpenJsonReport(object sender, RoutedEventArgs args)
        {
            bool currentReport = string.Equals(Path.GetFullPath(_root), Path.GetFullPath(_currentReportRoot), StringComparison.OrdinalIgnoreCase);
            string path = currentReport && !string.IsNullOrWhiteSpace(_jsonReportPath)
                ? _jsonReportPath : _previousJsonReportPath;
            if (!string.IsNullOrWhiteSpace(_previousReportRoot)
                && !string.Equals(Path.GetFullPath(_root), Path.GetFullPath(_previousReportRoot), StringComparison.OrdinalIgnoreCase))
            {
                ShowPageError("无法打开 JSON 报告", "当前目录与最近一次报告所属目录不同；请先选择原目录或重新整理。");
                return;
            }
            await OpenReportAsync(path, "JSON");
        }

        private void OnCopyReports(object sender, RoutedEventArgs args)
        {
            bool currentReport = string.Equals(Path.GetFullPath(_root), Path.GetFullPath(_currentReportRoot), StringComparison.OrdinalIgnoreCase);
            string markdownPath = currentReport && !string.IsNullOrWhiteSpace(_markdownReportPath)
                ? _markdownReportPath : _previousMarkdownReportPath;
            string jsonPath = currentReport && !string.IsNullOrWhiteSpace(_jsonReportPath)
                ? _jsonReportPath : _previousJsonReportPath;
            if (string.IsNullOrWhiteSpace(markdownPath) || string.IsNullOrWhiteSpace(jsonPath)) return;

            if (!File.Exists(markdownPath) || !File.Exists(jsonPath))
            {
                ShowPageError("无法复制报告", "Markdown 或 JSON 报告文件已不存在。");
                return;
            }

            var package = new DataPackage();
            package.SetText("Markdown 整理报告" + Environment.NewLine
                + File.ReadAllText(markdownPath) + Environment.NewLine + Environment.NewLine
                + "JSON 整理报告" + Environment.NewLine + File.ReadAllText(jsonPath));
            Clipboard.SetContent(package);
            SetText(StatusText, "已复制 Markdown 与 JSON 报告内容。");
        }

        private async Task OpenReportAsync(string path, string format)
        {
            if (AppPaths.IsTestIsolationEnabled || IsLocked || string.IsNullOrWhiteSpace(path)) return;
            _openingReport = true;
            UpdateControls();
            try
            {
                await Task.Run(() =>
                {
                    if (!File.Exists(path)) throw new FileNotFoundException("报告文件已不存在。", path);
                    using Process? opened = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                });
            }
            catch (Exception error) { ShowPageError("打开" + format + "报告失败", error.Message + " 路径：" + path); }
            finally { _openingReport = false; UpdateControls(); }
        }

        private async Task OpenDirectoryAsync(string path)
        {
            try
            {
                await Task.Run(() =>
                {
                    if (!Directory.Exists(path)) throw new DirectoryNotFoundException("本次输出目录已不存在：" + path);
                    var start = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
                    start.ArgumentList.Add(path);
                    using Process? explorer = Process.Start(start);
                    if (explorer is null) throw new InvalidOperationException("Explorer 未启动。");
                });
            }
            catch (Exception error)
            {
                ShowPageError("打开输出目录失败", error.Message + " 整理结果未改变，可使用上方目标目录手动检查。");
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
