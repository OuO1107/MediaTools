#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.WinUI.Ingest;
using MediaTools.WinUI.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.Windows.Storage.Pickers;
using global::Windows.ApplicationModel.DataTransfer;
using global::Windows.Storage;
using global::Windows.System;

namespace MediaTools.WinUI.Pages
{
    public sealed partial class IngestPage : Page, IStudioShellAware
    {
        private IStudioShellHost? _shell;
        private IStudioShellHost? Shell => _shell ?? StudioShell.Current;
        void IStudioShellAware.SetShellHost(IStudioShellHost? host) => _shell = host;
        private CardIngestService _service;
        private CardIngestService? _nextService;
        private string _destinationRoot = string.Empty;
        private string _destinationTemplate = IngestPathTemplate.DefaultTemplate;
        private readonly IngestTaskCoordinator _tasks = IngestTaskCoordinator.Shared;
        private readonly SettingsService _settings;
        private readonly DispatcherTimer _timer;
        private readonly IngestProgressBuffer _progress = new();
        private StudioTaskHandle? _shellTask;

        private void ReportShellProgress(IngestProgress progress)
        {
            lock (_speedGate)
            {
                if (progress.BatchTotalBytes > 0)
                {
                    // 小文件并发拷贝下各文件回调可能交错，直接使用服务原子累加的 BatchCopiedBytes 防重复计速。
                    if (progress.BatchCopiedBytes > _reportedBytes) _reportedBytes = progress.BatchCopiedBytes;
                }
                else
                {
                    string key = progress.Phase + ":" + progress.RelativePath + ":" + progress.Index;
                    long prev = _reportedByFile.TryGetValue(key, out long existing) ? existing : 0;
                    if (progress.BytesCopied > prev)
                    {
                        _reportedBytes += progress.BytesCopied - prev;
                        _reportedByFile[key] = progress.BytesCopied;
                    }
                }
            }
            _progress.Report(progress);
            double? percent = progress.Total > 0 ? TransferPercent(progress) : null;
            _shellTask?.Report(percent, progress.Phase);
        }
        private CancellationTokenSource? _cancellation;
        private IngestSession? _session;
        private MediaTools.Core.Settings.SorterOptions? _sortOptions;
        private bool _updatingOptions;
        private string _preview = string.Empty;
        private DateTime _previewDate;
        private string? _customDestination;
        private bool _refreshing;
        private bool _opening;
        private bool _selectingDestination;
        private bool _active;
        private bool _backgroundSorting, _verifying;
        private bool _updatingSuffix;
        private bool _previewValid = true;
        private RemovableCard? _testCard;
        private RemovableDeviceWatcher? _deviceWatcher;
        private readonly Stopwatch _copyClock = new();
        private long _lastSpeedBytes;
        private long _lastSpeedTick;
        private double _copySpeedBytesPerSecond;
        private readonly object _speedGate = new();
        private readonly Dictionary<string, long> _reportedByFile = new();
        private long _reportedBytes;
        private double _peakSpeedMbps;
        private double _lastBatchElapsedSeconds;
        private double _lastCopyPeakMbps;
        private long _lastCopyBytes;
        private int _liveCompletedCount;
        private string _liveFilterMode = "all";
        private int _liveSortMode;
        private readonly List<double> _speedSamples = new(64);
        private readonly ObservableCollection<LiveRowItem> _liveFeed = new();
        private bool IsBusy => _cancellation is not null;

        public IngestPage()
        {
            StartupTrace.Mark("IngestPage.ctor.begin");
            StartupTrace.Run("IngestPage.InitializeComponent", InitializeComponent);
            UiErrorBlackBox.Attach(this, "收卡台");
            NavigationCacheMode = NavigationCacheMode.Required;
            PageFeedback.Closed += (_, _) => PageFeedback.Visibility = Visibility.Collapsed;
            ActualThemeChanged += (_, _) =>
            {
                UpdateDiskSpaceBanner();
                if (_session is not null && !IsBusy) ShowResult();
                else StageStateText.Foreground = ResourceBrush(IsBusy ? "StudioAccentBrush" : "StudioTextSecondaryBrush");
            };
            _settings = ((App)Application.Current).Settings;
            string configuredDestination = _settings.Snapshot.Workspace.IngestDestinationRoot;
            _destinationTemplate = IngestPathTemplate.NormalizeTemplate(_settings.Snapshot.Workspace.IngestPathTemplate);
            _destinationRoot = global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
                ? global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(configuredDestination)
                    ? configuredDestination
                    : Path.Combine(global::MediaTools.Core.AppPaths.TestRoot, "CardDestination")
                : configuredDestination;
            _service = StartupTrace.Create("IngestPage.CardIngestService", CreateIngestService);
            StartupTrace.Run("IngestPage.RefreshOptions", RefreshOptions);
            _tasks.Changed += OnSharedTaskChanged;
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            _timer.Tick += OnTick;
            StartupTrace.Run("IngestPage.ShowPreview", () => ShowPreview());
            StartupTrace.Run("IngestPage.UpdateControls", UpdateControls);
            StartupTrace.Mark("IngestPage.ctor.end");
        }

        protected override void OnNavigatedTo(NavigationEventArgs args)
        {
            base.OnNavigatedTo(args);
            _active = true;
            if (!global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
                && _deviceWatcher is null && Shell is { } shell && shell.TryGetWindowHandle(out nint hwnd))
                _deviceWatcher = new RemovableDeviceWatcher(hwnd,
                    () => DispatcherQueue.TryEnqueue(() => { if (_active && !IsBusy) _ = RefreshDrivesAsync(); }));
            string configuredTemplate = IngestPathTemplate.NormalizeTemplate(_settings.Snapshot.Workspace.IngestPathTemplate);
            if (!IsBusy && !_opening && !_tasks.IsMutating
                && (_destinationRoot != _settings.Snapshot.Workspace.IngestDestinationRoot
                    || _destinationTemplate != configuredTemplate))
            {
                _destinationRoot = _settings.Snapshot.Workspace.IngestDestinationRoot;
                _destinationTemplate = configuredTemplate;
                // 新默认只影响下一批；旧批次的续拷/校验继续使用原服务快照。
                _nextService = CreateIngestService();
            }
            if (!IsBusy && !_opening) RefreshOptions();
            _timer.Start();
            if (!IsBusy)
            {
                ShowPreview();
                if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
                {
                    string source = Path.Combine(global::MediaTools.Core.AppPaths.TestRoot, "CardSource");
                    _testCard = new RemovableCard(source, "隔离样本");
                    DriveSelector.ItemsSource = new[] { _testCard };
                    DriveSelector.SelectedItem = _testCard;
                    DrivesText.Text = Directory.Exists(source) ? "已载入测试目录样本。" : "缺少测试目录样本。";
                }
                else _ = RefreshDrivesAsync();
            }
        }

        protected override void OnNavigatedFrom(NavigationEventArgs args)
        {
            _active = false;
            _deviceWatcher?.Dispose(); _deviceWatcher = null;
            _timer.Stop();
            base.OnNavigatedFrom(args);
        }

        private void OnPageSizeChanged(object sender, SizeChangedEventArgs args)
        {
            if (ContentGrid is null || HeaderGrid is null) return;
            double width = args.NewSize.Width;
            bool narrow = width < 760;
            double sidePad = width >= 1080 ? 28 : narrow ? 14 : 20;
            double topPad = 56 + (narrow ? 12 : 14);
            double bottomPad = width >= 1080 ? 22 : narrow ? 20 : 22;
            HeaderGrid.Margin = new Thickness(sidePad, topPad, sidePad, 14);
            PageFeedback.Margin = new Thickness(sidePad, 0, sidePad, 12);
            ContentGrid.Padding = new Thickness(sidePad, 0, sidePad, bottomPad);
            WorkspaceScroll.VerticalScrollBarVisibility = narrow ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
            WorkspaceScroll.VerticalContentAlignment = narrow ? VerticalAlignment.Top : VerticalAlignment.Stretch;
            PrimaryContentRow.Height = narrow ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
            LiveRows.MaxHeight = narrow ? 360 : double.PositiveInfinity;
            SourceColumn.Width = narrow ? new GridLength(1, GridUnitType.Star) : new GridLength(width >= 1080 ? 340 : 268);
            MonitorColumn.Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            Grid.SetRow(MonitorPanel, narrow ? 1 : 0);
            Grid.SetColumn(MonitorPanel, narrow ? 0 : 1);
            HeaderGrid.WrapActions = width < 900;
            bool monitorWrapped = width < 1180;
            Grid.SetRow(ReadOnlyTag, monitorWrapped ? 1 : 0);
            Grid.SetColumn(ReadOnlyTag, monitorWrapped ? 0 : 1);
            ReadOnlyTag.HorizontalAlignment = monitorWrapped ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            RenderSpeedChart();
        }

        private void OnMetricsSizeChanged(object sender, SizeChangedEventArgs args)
        {
            bool wrap = args.NewSize.Width < 740;
            Grid.SetColumn(TransferDetails, wrap ? 0 : 1);
            Grid.SetColumnSpan(TransferDetails, wrap ? 2 : 1);
            Grid.SetRow(TransferDetails, wrap ? 1 : 0);
        }

        private void ShowPreview(CardIngestService? service = null)
        {
            try
            {
                DateTimeOffset now = DateTimeOffset.Now;
                _preview = ResolveDestination(service ?? _nextService ?? _service, now).FinalPath;
                _previewDate = now.Date;
                DestinationText.Text = _preview;
                _previewValid = true;
                string safe = ProjectSuffixPath.Sanitize(ProjectSuffixBox.Text);
                bool changed = safe != ProjectSuffixBox.Text;
                SuffixHintText.Text = changed ? (safe.Length == 0 ? "后缀清理后为空，将使用基础目录。" : "实际后缀：" + safe) : string.Empty;
                SuffixHintText.Visibility = changed ? Visibility.Visible : Visibility.Collapsed;
            }
            catch (ArgumentException error)
            {
                _previewValid = false;
                DestinationText.Text = "目的地暂不可用";
                SuffixHintText.Text = error.Message;
                SuffixHintText.Visibility = Visibility.Visible;
            }
            ResetDestinationButton.Visibility = _customDestination is null ? Visibility.Collapsed : Visibility.Visible;
            UpdateDiskSpaceBanner();
        }

        private void UpdateDiskSpaceBanner()
        {
            if (DiskSpaceBanner is null) return;
            if (!_previewValid || string.IsNullOrWhiteSpace(_preview) || global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
            {
                DiskSpaceBanner.Visibility = Visibility.Collapsed;
                return;
            }
            try
            {
                // 仅查询目标盘符卷剩余空间元数据，绝不枚举或触碰源卡文件系统。
                string? driveRoot = Path.GetPathRoot(Path.GetFullPath(_preview));
                if (string.IsNullOrWhiteSpace(driveRoot))
                {
                    DiskSpaceBanner.Visibility = Visibility.Collapsed;
                    return;
                }
                var drive = new DriveInfo(driveRoot);
                if (!drive.IsReady)
                {
                    DiskSpaceBanner.Visibility = Visibility.Visible;
                    DiskSpaceDot.Fill = ResourceBrush("StudioWarningBrush");
                    DiskSpaceBanner.Background = ResourceBrush("StudioWarningSubtleBrush");
                    DiskSpaceBanner.BorderBrush = ResourceBrush("StudioWarningBorderBrush");
                    DiskSpaceText.Text = $"目标盘 {driveRoot} 未就绪，请检查硬盘连接";
                    DiskSpaceText.Foreground = ResourceBrush("StudioWarningBrush");
                    return;
                }
                long freeBytes = drive.AvailableFreeSpace;
                long cardUsed = DriveSelector.SelectedItem is RemovableCard card && card.Capacity > 0
                    ? Math.Max(0, card.Capacity - card.Available) : 0;
                double freeGiB = freeBytes / 1073741824.0;
                double cardUsedGiB = cardUsed / 1073741824.0;

                DiskSpaceBanner.Visibility = Visibility.Visible;
                if (cardUsed > 0 && freeBytes < cardUsed)
                {
                    double deficitGiB = (cardUsed - freeBytes) / 1073741824.0;
                    DiskSpaceDot.Fill = ResourceBrush("StudioErrorBrush");
                    DiskSpaceBanner.Background = ResourceBrush("StudioWarningSubtleBrush");
                    DiskSpaceBanner.BorderBrush = ResourceBrush("StudioErrorBrush");
                    DiskSpaceText.Foreground = ResourceBrush("StudioErrorBrush");
                    DiskSpaceText.Text = $"目标盘 {driveRoot} 仅剩 {freeGiB:0.##} GiB，不足以拷入 {cardUsedGiB:0.##} GiB（还差 {deficitGiB:0.##} GiB）";
                }
                else if (cardUsed > 0 && freeBytes < (long)(cardUsed * 1.15))
                {
                    DiskSpaceDot.Fill = ResourceBrush("StudioWarningBrush");
                    DiskSpaceBanner.Background = ResourceBrush("StudioWarningSubtleBrush");
                    DiskSpaceBanner.BorderBrush = ResourceBrush("StudioWarningBorderBrush");
                    DiskSpaceText.Foreground = ResourceBrush("StudioWarningBrush");
                    DiskSpaceText.Text = $"目标盘 {driveRoot} 剩余 {freeGiB:0.##} GiB · 较紧张（源卡已用 {cardUsedGiB:0.##} GiB）";
                }
                else
                {
                    DiskSpaceDot.Fill = ResourceBrush("StudioSuccessBrush");
                    DiskSpaceBanner.Background = ResourceBrush("StudioSurfaceInsetBrush");
                    DiskSpaceBanner.BorderBrush = ResourceBrush("StudioBorderBrush");
                    DiskSpaceText.Foreground = ResourceBrush("StudioTextSecondaryBrush");
                    DiskSpaceText.Text = cardUsed > 0
                        ? $"目标盘 {driveRoot} 剩余 {freeGiB:0.##} GiB · 源卡已用 {cardUsedGiB:0.##} GiB · 空间充裕"
                        : $"目标盘 {driveRoot} 剩余 {freeGiB:0.##} GiB";
                }
            }
            catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException)
            {
                DiskSpaceBanner.Visibility = Visibility.Collapsed;
            }
        }

        private void OnProjectSuffixChanged(object sender, TextChangedEventArgs args)
        {
            if (_updatingSuffix || _service is null || IsBusy) return;
            ShowPreview();
            UpdateControls();
        }

        private void OnProjectSuffixLostFocus(object sender, RoutedEventArgs args)
        {
            if (IsBusy) return;
            ProjectSuffixBox.Text = ProjectSuffixPath.Sanitize(ProjectSuffixBox.Text);
        }

        private CardIngestService CreateIngestService() => new CardIngestService(
            destinationRoot: global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
                ? global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(_destinationRoot)
                    ? _destinationRoot
                    : Path.Combine(global::MediaTools.Core.AppPaths.TestRoot, "CardDestination")
                : string.IsNullOrWhiteSpace(_destinationRoot) ? null : _destinationRoot,
            now: null,
            readSourceIdentity: global::MediaTools.Core.AppPaths.IsTestIsolationEnabled ? _ => "ISOLATED-TEST-CARD" : null,
            dataDirectory: _settings.FilePath is null ? null : Path.GetDirectoryName(_settings.FilePath),
            destinationTemplate: _destinationTemplate);

        private IngestDestination ResolveDestination(CardIngestService service, DateTimeOffset now)
        {
            string suffix = ProjectSuffixBox.Text;
            if (_customDestination is not null)
                return ProjectSuffixPath.Resolve(service.GetDestination(now), _customDestination, suffix);
            string finalPath = service.GetDestination(now, suffix);
            string safe = ProjectSuffixPath.Sanitize(suffix);
            return new IngestDestination(finalPath, safe.Length > 0 ? finalPath : null);
        }

        private void ApplyPickedDestination(string folderPath)
        {
            string persistentRoot = ProjectSuffixPath.ExtractPersistentRoot(folderPath, out string? oneOffDestination);
            bool testIsolation = global::MediaTools.Core.AppPaths.IsTestIsolationEnabled;
            bool canPersist = _settings.CanSave
                && !string.IsNullOrWhiteSpace(persistentRoot)
                && (!testIsolation || global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(persistentRoot));
            if (canPersist)
            {
                try
                {
                    var candidate = _settings.Snapshot;
                    candidate.Workspace.IngestDestinationRoot = persistentRoot;
                    _settings.Save(candidate);
                    _destinationRoot = persistentRoot;
                    _customDestination = oneOffDestination;
                    _nextService = CreateIngestService();
                    ShowPreview();
                    Shell?.ShowToast(oneOffDestination is null
                        ? "已记住默认收卡根目录：" + persistentRoot
                        : "已设为本次目的地并记住默认根目录：" + persistentRoot, ToastSeverity.Success);
                    return;
                }
                catch (Exception error)
                {
                    ShowError("记住收卡根目录失败", error.Message + " 本次仍使用所选目的地。");
                }
            }
            _customDestination = Path.GetFullPath(folderPath);
            ShowPreview();
        }

        private async void OnPickDestination(object sender, RoutedEventArgs args)
        {
            if (IsBusy || _opening || _selectingDestination) return;
            _selectingDestination = true;
            UpdateControls();
            try
            {
                var picker = new FolderPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
                var folder = await picker.PickSingleFolderAsync();
                if (folder is not null)
                    ApplyPickedDestination(folder.Path);
            }
            catch (Exception error) { ShowError("选择目的地失败", error.Message); }
            finally { _selectingDestination = false; UpdateControls(); }
        }

        private void OnResetDestination(object sender, RoutedEventArgs args)
        {
            if (IsBusy || _opening || _selectingDestination) return;
            _customDestination = null;
            ShowPreview();
            UpdateControls();
        }

        private void OnPageDragOver(object sender, DragEventArgs args)
        {
            args.Handled = true;
            args.AcceptedOperation = !IsBusy && !_opening && !_selectingDestination
                && args.DataView.Contains(StandardDataFormats.StorageItems)
                ? DataPackageOperation.Copy : DataPackageOperation.None;
            if (args.AcceptedOperation == DataPackageOperation.Copy)
            {
                args.DragUIOverride.Caption = "设为拷入目的地";
                args.DragUIOverride.IsCaptionVisible = true;
            }
        }

        private async void OnPageDrop(object sender, DragEventArgs args)
        {
            args.Handled = true;
            args.AcceptedOperation = DataPackageOperation.None;
            if (IsBusy || _opening || _selectingDestination) return;
            if (!args.DataView.Contains(StandardDataFormats.StorageItems))
            {
                ShowError("未选择拷入目的地", "请一次拖入一个本地文件夹，不接受文件或文本；来源卡仍从上方选择。");
                return;
            }
            var deferral = args.GetDeferral();
            _selectingDestination = true;
            UpdateControls();
            try
            {
                var items = await args.DataView.GetStorageItemsAsync();
                if (items.Count != 1 || items[0] is not StorageFolder folder || string.IsNullOrWhiteSpace(folder.Path))
                {
                    ShowError("未选择拷入目的地", "请一次拖入一个有本地路径的文件夹，不接受单个文件或多个目录。");
                    return;
                }
                // 与“更改”入口共用同一持久化口径；不枚举来源卡、不自动开始收卡。
                ApplyPickedDestination(folder.Path);
                HideFeedback();
                args.AcceptedOperation = DataPackageOperation.Copy;
            }
            catch (Exception error)
            {
                ShowError("读取拖放目的地失败", $"{error.Message}（0x{error.HResult:X8}）。请改用“选择文件夹”。");
            }
            finally
            {
                _selectingDestination = false;
                deferral.Complete();
                UpdateControls();
            }
        }

        private void OnOpenAfterChanged(object sender, RoutedEventArgs args)
        {
            if (_settings is null || _updatingOptions) return;
            bool saved = _settings.Snapshot.IngestOpenOutputFolder;
            if (IsBusy || _opening || _selectingDestination || !_settings.CanSave)
            {
                OpenAfterBox.IsOn = saved;
                if (!_settings.CanSave)
                    ShowError("无法保存完成后打开选项", _settings.LoadError ?? "设置不可写，请在设置页检查。原选项未改变。");
                return;
            }
            try
            {
                var candidate = _settings.Snapshot;
                candidate.IngestOpenOutputFolder = global::MediaTools.Core.AppPaths.IsTestIsolationEnabled ? false : OpenAfterBox.IsOn;
                _settings.SaveDeferred(candidate);
            }
            catch (Exception error)
            {
                OpenAfterBox.IsOn = saved;
                ShowError("无法保存完成后打开选项", error.Message + " 原选项未改变。");
            }
        }

        private void RefreshOptions()
        {
            _updatingOptions = true;
            try
            {
                var saved = _settings.Snapshot;
                OpenAfterBox.IsOn = !global::MediaTools.Core.AppPaths.IsTestIsolationEnabled && saved.IngestOpenOutputFolder;
                CopyXmlBox.IsOn = saved.IngestCopyXml;
                CopyAndSortToggle.IsOn = saved.IngestCopyAndSort;
            }
            finally { _updatingOptions = false; }
        }

        private void OnIngestOptionChanged(object sender, RoutedEventArgs args)
        {
            if (_settings is null || _updatingOptions) return;
            if (IsBusy || !_settings.CanSave) { RefreshOptions(); return; }
            try
            {
                var candidate = _settings.Snapshot;
                candidate.IngestCopyXml = CopyXmlBox.IsOn;
                candidate.IngestCopyAndSort = CopyAndSortToggle.IsOn;
                _settings.SaveDeferred(candidate);
            }
            catch (Exception error)
            {
                RefreshOptions();
                ShowError("收卡选项未保存", error.Message + " 已恢复上次设置。");
            }
        }

        private void OnSharedTaskChanged()
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_session is not null && !IsBusy) ShowResult();
                UpdateControls();
            });
        }

        private async Task RefreshDrivesAsync()
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) return;
            if (IsBusy || _refreshing || _opening || _selectingDestination) return;
            _refreshing = true;
            DrivesText.Text = "正在查询可移动盘…";
            UpdateControls();
            string? selected = (DriveSelector.SelectedItem as RemovableCard)?.Root;
            try
            {
                var cards = await Task.Run(CardIngestService.GetRemovableDrives);
                DrivesText.Text = cards.Count == 0 ? "未发现就绪的可移动盘。" : $"已发现 {cards.Count} 张存储卡。";
                DriveSelector.ItemsSource = cards;
                StudioAutomationIds.Hook(DriveSelector, "IngestDrive",
                    item => (item as RemovableCard)?.Root, item => (item as RemovableCard)?.DisplayName);
                DriveSelector.SelectedItem = cards.FirstOrDefault(card => card.Root == selected) ?? cards.FirstOrDefault();
            }
            catch (Exception error)
            {
                DrivesText.Text = "无法查询可移动盘。";
                ShowError("无法查询盘符", error.Message);
            }
            finally { _refreshing = false; UpdateControls(); }
        }

        private async void OnRefreshDrives(object sender, RoutedEventArgs args) => await RefreshDrivesAsync();

        private void OnDriveChanged(object sender, SelectionChangedEventArgs args)
        {
            UpdateControls();
            UpdateDiskSpaceBanner();
            if (DriveSelector.SelectedItem is not RemovableCard card) return;
            DrivesText.Text = card.SpaceText + "\n文件数：点击开始收卡后统计。";
        }
        private void OnResultDirectoryChanged(object sender, SelectionChangedEventArgs args) => UpdateControls();

        private void UpdateControls()
        {
            if (StartButton is null || _settings is null) return;
            bool testIsolation = global::MediaTools.Core.AppPaths.IsTestIsolationEnabled;
            bool available = !IsBusy && !_opening && !_selectingDestination;
            StartButton.IsEnabled = available && !_refreshing && _settings.CanSave && !_tasks.IsMutating
                && _previewValid && DriveSelector.SelectedItem is RemovableCard card
                && (!testIsolation || _testCard is not null && card == _testCard
                    && global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(card.Root));
            if (testIsolation)
                AutomationProperties.SetName(StartButton, "复制隔离目录样本");
            if (StartButton.IsEnabled) AutomationProperties.SetName(StartButton, testIsolation ? "复制隔离目录样本" : "开始收卡");
            CopyXmlBox.IsEnabled = available && _settings.CanSave;
            CopyAndSortToggle.IsEnabled = available && _settings.CanSave;
            if (!IsBusy && _tasks.IsMutating && !_backgroundSorting)
            {
                string active = _tasks.ActiveTaskName;
                CompletionTitleText.Text = active.Length == 0 ? "后台任务占用中" : active + "进行中";
                FooterMessageText.Text = active == "素材整理" ? "素材整理进行中，完成后可收卡。"
                    : active == "素材整理撤销" ? "素材整理撤销进行中，完成后可收卡。"
                    : "后台任务正在执行，完成后可开始收卡。";
                StageStateText.Text = HeaderStateText.Text = "任务互斥中";
                FooterPercentText.Text = "—";
                SpeedText.Text = string.Empty;
            }
            else if (!IsBusy)
            {
                bool completed = _session is not null && IngestResultPresentation.IsSuccessful(_session);
                StageStateText.Text = HeaderStateText.Text = _session is null ? "就绪"
                    : completed ? "已完成" : _session.Cancelled ? "已取消" : "未完成";
                FooterMessageText.Text = _session is null ? "选择来源卡后开始拷入，拷贝期间请保持连接。"
                    : completed ? "本批完成，可打开目的地" : "请核对未完成项，已拷入文件保留";
                if (_session is not null) FooterPercentText.Text = $"{IngestResultPresentation.RetainedCopyPercent(_session):0}%";
            }
            StartButton.Visibility = IsBusy ? Visibility.Collapsed : Visibility.Visible;
            DriveSelector.IsEnabled = testIsolation && _testCard is not null
                ? available && !_refreshing : available && !_refreshing && !testIsolation;
            RefreshButton.IsEnabled = available && !_refreshing && !testIsolation;
            PickDestinationButton.IsEnabled = ResetDestinationButton.IsEnabled = available && !testIsolation;
            ProjectSuffixBox.IsEnabled = available;
            OpenAfterBox.IsEnabled = available && _settings.CanSave && !testIsolation;
            CancelButton.Visibility = IsBusy ? Visibility.Visible : Visibility.Collapsed;
            CancelButton.IsEnabled = IsBusy && !_cancellation!.IsCancellationRequested;
            ResultsList.IsEnabled = available;
            // 后台整理时允许打开实际文件夹。
            bool canOpen = (!IsBusy || _backgroundSorting) && !_opening && !_selectingDestination;
            ResultDirectorySelector.IsEnabled = canOpen && !testIsolation;
            OpenFolderButton.IsEnabled = canOpen && !testIsolation && ResultDirectorySelector.SelectedItem is string;
            if (CopyPathButton is not null) CopyPathButton.IsEnabled = canOpen && ResultDirectorySelector.SelectedItem is string;
            LoadManifestButton.IsEnabled = available && _settings.FilePath is not null && !_tasks.IsMutating;
            bool canContinueSorting = _session is not null && IngestResultPresentation.CanContinueSorting(_session);
            ContinueVerificationButton.Content = "继续整理";
            ContinueVerificationButton.Visibility = canContinueSorting && !IsBusy ? Visibility.Visible : Visibility.Collapsed;
            ContinueVerificationButton.IsEnabled = available && !_tasks.IsMutating && canContinueSorting;
            bool verifiable = _session is { ReadOnly: false, AllCopied: true, LocationError.Length: 0, SortProjectionError.Length: 0 };
            VerifyButton.Visibility = verifiable ? Visibility.Visible : Visibility.Collapsed;
            VerifyButton.IsEnabled = verifiable && available && !_tasks.IsMutating;
            VerifyButton.Content = _session?.CanContinueVerification == true ? "重新校验全批" : _session?.AllVerified == true ? "重新校验" : "校验 SHA-256";
            CancelButtonText.Text = _verifying ? "取消校验" : _backgroundSorting ? "停止后台任务" : "取消拷贝";
            GoSorterButton.IsEnabled = canOpen && !testIsolation && _session?.CopyFinished == true
                && ResultDirectorySelector.SelectedItem is string;
            SourceSafetyText.Visibility = IsBusy || (_session is not null && !IngestResultPresentation.IsSuccessful(_session))
                ? Visibility.Visible : Visibility.Collapsed;
            SourceSafetyText.Text = IsBusy ? "复制与整理结束前请保持原卡连接。" : "仍有未完成事项，请保留原卡。";
            VerificationStatusText.Visibility = string.IsNullOrWhiteSpace(VerificationStatusText.Text) ? Visibility.Collapsed : Visibility.Visible;
        }

        private async void OnStart(object sender, RoutedEventArgs args)
        {
            bool testIsolation = global::MediaTools.Core.AppPaths.IsTestIsolationEnabled;
            if (testIsolation && (_testCard is null || DriveSelector.SelectedItem is not RemovableCard selected
                || selected != _testCard || !global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(selected.Root)))
            {
                ShowError("测试样本不可用", "收卡测试只使用本项目 TestRoot/CardSource 中的文件。");
                return;
            }
            if (IsBusy || _refreshing || _opening || _selectingDestination || !_settings.CanSave || !_previewValid
                || _tasks.IsMutating || DriveSelector.SelectedItem is not RemovableCard card) return;
            string configuredTemplate = IngestPathTemplate.NormalizeTemplate(_settings.Snapshot.Workspace.IngestPathTemplate);
            if (_destinationRoot != _settings.Snapshot.Workspace.IngestDestinationRoot
                || _destinationTemplate != configuredTemplate)
            {
                _destinationRoot = _settings.Snapshot.Workspace.IngestDestinationRoot;
                _destinationTemplate = configuredTemplate;
                _nextService = CreateIngestService();
            }
            IngestDestination target;
            try
            {
                target = ResolveDestination(_nextService ?? _service, DateTimeOffset.Now);
            }
            catch (ArgumentException error)
            {
                ShowPreview();
                ShowError("目的地暂不可用", error.Message);
                UpdateControls();
                return;
            }
            string? explicitDestination = target.ExplicitDestination;
            string destination = target.FinalPath;
            if (_customDestination is null && destination != _preview)
            {
                ShowPreview();
                ShowError("日期已变化", "已显示新的当天目的地；请核对后再点一次开始收卡。尚未枚举卡内文件。");
                return;
            }
            // 加后缀会使用服务既有自定义入口；仍保留自动模式的缺根拒绝，不补建默认素材根目录。
            if (!testIsolation && _customDestination is null && !Directory.Exists(string.IsNullOrWhiteSpace(_destinationRoot)
                ? CardIngestService.DefaultDestinationRoot : _destinationRoot))
            {
                ShowError("目的地根目录不可用", "请先连接目的盘并检查素材根目录，或更改为可用目的地。尚未枚举卡内文件。");
                return;
            }
            if (_nextService is not null) { _service = _nextService; _nextService = null; }
            bool openAfter = OpenAfterBox.IsOn;
            BeginOperation("正在准备；随后枚举卡内全部文件…", copying: true);
            DrivesText.Text = card.SpaceText + "\n正在准备本批文件清单…";
            _sortOptions = _settings.CreateSorterOptions();
            _session = null;
            CompletionPanel.Visibility = Visibility.Collapsed;
            ResultsList.Visibility = Visibility.Collapsed;
            EmptyResultsText.Text = "正在读取本批文件清单…";
            EmptyResultsText.Visibility = Visibility.Visible;
            try
            {
                var options = new IngestOptions(CopyXmlBox.IsOn, CopyAndSortToggle.IsOn);
                await _tasks.MutateAsync(async () =>
                {
                    _session = await _service.StartAsync(card.Root, destination, ReportShellProgress, _cancellation!.Token, explicitDestination, options);
                    await CompleteCopyAsync(openAfter);
                    return true;
                }, _cancellation!.Token, "收卡拷贝与整理");
            }
            catch (OperationCanceledException error)
            {
                StatusText.Text = "已取消收卡。";
                MediaTools.Core.Logging.AppLog.Warn("收卡", "收卡台：调用者主动取消收卡", error);
            }
            catch (Exception error)
            {
                MediaTools.Core.Logging.AppLog.Error("收卡", "收卡台：收卡调用失败 类型=" + error.GetType().FullName, error);
                ShowError("收卡调用失败", error.Message + " 请保留源卡，核对目的地和收卡清单。");
            }
            finally { EndOperation(); }
        }

        private async void OnRetry(object sender, RoutedEventArgs args)
        {
            if (IsBusy || _opening || _selectingDestination || _session is null || _session.ReadOnly || sender is not Button button
                || button.Tag is not IngestFileRow row || !row.File.CanRetry) return;
            string destination = _session.ExplicitDestination ?? _service.GetDestination(DateTimeOffset.Now);
            bool destinationChanged = destination != _preview;
            _customDestination = _session.ExplicitDestination;
            // 历史批次已记下完整后缀路径；恢复时不能再次追加当前输入的后缀。
            _updatingSuffix = true;
            try { ProjectSuffixBox.Text = string.Empty; }
            finally { _updatingSuffix = false; }
            ShowPreview(_service);
            if (destinationChanged)
            {
                if (_session.ExplicitDestination is null)
                    ShowError("日期已变化", "重拷将使用上方新的当天目的地；请核对后再点此项重拷。");
                else
                    ShowError("重拷目的地已还原", "此项重拷使用原批次的自定义目的地；已在上方显示，请核对后再点此项重拷。");
                return;
            }
            bool openAfter = OpenAfterBox.IsOn;
            BeginOperation("正在逐项补拷；同路径目标不覆盖…", copying: true);
            try
            {
                await _tasks.MutateAsync(async () =>
                {
                    await _service.RetryAsync(_session, row.File, ReportShellProgress, _cancellation!.Token);
                    await CompleteCopyAsync(openAfter);
                    return true;
                }, _cancellation!.Token, "收卡补拷与整理");
            }
            catch (OperationCanceledException error)
            {
                StatusText.Text = "已取消补拷。";
                MediaTools.Core.Logging.AppLog.Warn("收卡", "收卡台：调用者主动取消补拷", error);
            }
            catch (Exception error)
            {
                MediaTools.Core.Logging.AppLog.Error("收卡", "收卡台：重拷失败 类型=" + error.GetType().FullName, error);
                ShowError("重拷失败", error.Message);
            }
            finally { EndOperation(); }
        }

        private async Task CompleteCopyAsync(bool openAfter)
        {
            _copyClock.Stop();
            _lastBatchElapsedSeconds = _copyClock.Elapsed.TotalSeconds;
            _lastCopyPeakMbps = _peakSpeedMbps;
            _lastCopyBytes = _session?.Files.Where(file => file.IsCopied).Sum(file => file.SourceSize) ?? 0;
            // 取消批次中已发布的文件也参与后续手动整理/撤销的位置对账。
            if (_session is not null) _tasks.Register(_service, _session);
            ShowResult();
            bool cancelled = _cancellation!.IsCancellationRequested;
            if (_session is null || cancelled || _session.ManifestError.Length > 0 || _session.LocationError.Length > 0) return;
            if (_session.Files.Any(file => file.State == IngestState.Corrupt))
            {
                ShowResult();
                await AutoOpenCopiedDirectoriesAsync(openAfter);
                return;
            }
            // 从首次读取到位置落账共用退出和用户取消令牌。
            _backgroundSorting = true;
            StageStateText.Text = _session.Options.CopyAndSort ? "整理中" : "正在完成";
            VerificationSummaryText.Text = _session.Options.CopyAndSort ? "按后缀整理中" : "未启用自动整理";
            VerificationStatusText.Text = _session.Options.CopyAndSort ? "照片和视频按后缀整理；可切页或打开文件夹。本批不提供撤销。" : "正在保存本批拷贝结果。";
            _progress.Take();
            OperationProgress.Visibility = Visibility.Collapsed;
            VerificationProgress.Visibility = Visibility.Visible;
            VerificationProgress.Value = 0;
            VerificationProgress.IsIndeterminate = true;
            UpdateControls();
            Task sorting = CompleteBackgroundAsync(underLease: true);
            try { await AutoOpenCopiedDirectoriesAsync(openAfter); }
            finally { await sorting; ShowResult(); }
        }

        private async Task CompleteBackgroundAsync(bool underLease = false)
        {
            if (_session is null) return;
            var processor = new IngestBatchProcessor(_service, _tasks);
            var options = _sortOptions ?? _settings.CreateSorterOptions();
            try
            {
                if (underLease) await processor.CompleteUnderLeaseAsync(_session, options, ReportShellProgress, _cancellation!.Token, _settings);
                else await processor.CompleteAsync(_session, options, ReportShellProgress, _cancellation!.Token, _settings);
            }
            catch (OperationCanceledException error)
            {
                _session.Cancelled = true;
                MediaTools.Core.Logging.AppLog.Warn("收卡", "收卡台：调用者主动取消整理", error);
            }
            catch (Exception error)
            {
                MediaTools.Core.Logging.AppLog.Error("收卡", "收卡台：整理未完成 类型=" + error.GetType().FullName, error);
                ShowError("整理未完成", error.Message);
            }
        }

        private async Task AutoOpenCopiedDirectoriesAsync(bool openAfter)
        {
            // 自动打开只看文件拷入结果。
            if (!openAfter || _session?.AllCopied != true || _session.Files.Any(IngestResultPresentation.HasProblem)) return;
            // 跨日收卡可能有多个实际目的地，不用当前日期预览或来源卡路径代替。
            string[] directories = _session.Directories.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            _opening = true;
            UpdateControls();
            try
            {
                foreach (string directory in directories) await OpenDirectoryAsync(directory);
            }
            finally { _opening = false; UpdateControls(); }
        }

        private async void OnContinueVerification(object sender, RoutedEventArgs args)
        {
            if (IsBusy || _opening || _selectingDestination || _session is null
                || !IngestResultPresentation.CanContinueSorting(_session)) return;
            BeginOperation("正在继续本轮后缀整理；已拷入文件可打开使用。");
            _backgroundSorting = true;
            StageStateText.Text = "整理中";
            VerificationSummaryText.Text = "按后缀整理中";
            VerificationStatusText.Text = "正在按后缀继续整理本轮文件。";
            OperationProgress.Visibility = Visibility.Collapsed;
            VerificationProgress.Visibility = Visibility.Visible;
            VerificationProgress.Value = 0;
            VerificationProgress.IsIndeterminate = true;
            UpdateControls();
            try
            {
                if (IngestResultPresentation.CanContinueSorting(_session)) await CompleteBackgroundAsync();
                else await _service.PersistAsync(_session);
                ShowResult();
            }
            catch (OperationCanceledException error)
            {
                if (_session is not null) _session.Cancelled = true;
                StatusText.Text = "已取消整理。";
                MediaTools.Core.Logging.AppLog.Warn("收卡", "收卡台：调用者主动取消继续整理", error);
            }
            catch (Exception error)
            {
                MediaTools.Core.Logging.AppLog.Error("收卡", "收卡台：继续整理未完成 类型=" + error.GetType().FullName, error);
                ShowError("整理未完成", error.Message);
            }
            finally { EndOperation(); }
        }

        private async void OnVerify(object sender, RoutedEventArgs args)
        {
            if (IsBusy || _opening || _selectingDestination || _tasks.IsMutating || _session is not { AllCopied: true, ReadOnly: false } session) return;
            _verifying = true;
            BeginOperation("正在校验原卡与最终副本，请保持原卡连接。");
            CompletionPanel.Visibility = Visibility.Collapsed;
            try
            {
                var token = _cancellation!.Token;
                await Task.Run(() => _tasks.VerifyAsync(_service, session, ReportShellProgress, token));
            }
            catch (OperationCanceledException error)
            {
                StatusText.Text = "校验已中断，下次会重新校验全批文件。";
                MediaTools.Core.Logging.AppLog.Warn("收卡", "收卡台：调用者主动取消校验", error);
            }
            catch (Exception error)
            {
                MediaTools.Core.Logging.AppLog.Error("收卡", "收卡台：校验未完成 类型=" + error.GetType().FullName, error);
                ShowError("校验未完成", error.Message);
            }
            finally { _verifying = false; EndOperation(); }
        }

        private async void OnLoadManifest(object sender, RoutedEventArgs args)
        {
            if (IsBusy || _opening || _selectingDestination || _tasks.IsMutating) return;
            _selectingDestination = true;
            UpdateControls();
            try
            {
                IngestSession? loaded = await _service.LoadLatestAsync();
                if (loaded is null)
                {
                    ShowError("暂无上次收卡记录", "应用数据目录中还没有收卡记录；素材目录不会生成收卡清单。");
                    return;
                }
                _session = loaded;
                _lastBatchElapsedSeconds = _lastCopyPeakMbps = 0;
                _lastCopyBytes = 0;
                _copySpeedBytesPerSecond = 0;
                _sortOptions = _settings.CreateSorterOptions();
                _tasks.Register(_service, loaded);
                IdleResultsPanel.Visibility = Visibility.Collapsed;
                ShowResult();
            }
            catch (Exception error) { ShowError("读取上次收卡结果失败", error.Message + " 记账数据保存在应用数据目录，素材未改动。"); }
            finally { _selectingDestination = false; UpdateControls(); }
        }

        private void BeginOperation(string message, bool copying = false)
        {
            _shellTask = Shell?.Tasks.Begin("ingest", "收卡台");
            _progress.Clear();
            _liveFeed.Clear();
            _liveCompletedCount = 0;
            if (CompletionDetailsExpander is not null) CompletionDetailsExpander.IsExpanded = false;
            if (copying) _lastBatchElapsedSeconds = _lastCopyPeakMbps = 0;
            LiveRows.ItemsSource = _liveFeed;
            ResultsPanel.Visibility = Visibility.Collapsed;
            ResultsList.ItemsSource = null;
            IdleResultsPanel.Visibility = Visibility.Collapsed;
            LiveFeedContainer.Visibility = Visibility.Visible;
            if (LiveFilterBar is not null) LiveFilterBar.Visibility = Visibility.Collapsed;
            if (LiveSortBox is not null) LiveSortBox.Visibility = Visibility.Collapsed;
            LiveFeedTitle.Text = _verifying ? "实时校验记录" : "实时传输清单";
            LiveFeedCountText.Text = "等待首批完成…";
            _speedSamples.Clear();
            _peakSpeedMbps = 0;
            SpeedPeakText.Text = "峰值 0.0 MB/s · 平均 0.0 MB/s";
            RenderSpeedChart();
            ActiveTransferPanel.Visibility = Visibility.Visible;
            BytesMetricGroup.Visibility = Visibility.Collapsed;
            BytesMetricLabel.Text = _verifying ? "校验体量" : "已拷体量";
            EtaMetricGroup.Visibility = _verifying ? Visibility.Collapsed : Visibility.Visible;
            BytesProgressText.Text = string.Empty;
            CopiedCountText.Text = VerifiedCountText.Text = "000";
            VerifiedMetric.Visibility = _verifying ? Visibility.Visible : Visibility.Collapsed;
            EtaText.Text = "--:--";
            ActivePhasePill.Text = _verifying ? "校验中" : "准备中";
            ActiveFileNameText.Text = message;
            ActiveFilePathText.Text = string.Empty;
            ActiveFileBytesText.Text = string.Empty;
            CurrentFileProgress.Value = 0;
            CurrentFileProgress.IsIndeterminate = true;
            _cancellation = CancellationTokenSource.CreateLinkedTokenSource(_shellTask?.Shutdown ?? CancellationToken.None);
            HideFeedback();
            StatusText.Text = message;
            StatusText.Visibility = Visibility.Collapsed;
            StageStateText.Text = HeaderStateText.Text = _verifying ? "校验中" : "准备中";
            FooterMessageText.Text = _verifying ? "读取原卡与副本，比较 SHA-256" : "正在枚举本批文件，源卡保持连接";
            FooterPercentText.Text = "0%";
            _copyClock.Restart();
            _lastSpeedBytes = 0;
            _lastSpeedTick = Stopwatch.GetTimestamp();
            _copySpeedBytesPerSecond = 0;
            lock (_speedGate) { _reportedBytes = 0; _reportedByFile.Clear(); }
            SpeedText.Text = "0.0 MB/s";
            StageStateText.Foreground = ResourceBrush("StudioAccentBrush");
            CopyCounterLabel.Text = "当前文件";
            // 新批次／补拷不能沿用上一轮的「校验通过」提示。
            VerificationStatusText.Text = string.Empty;
            VerificationProgress.Visibility = Visibility.Collapsed;
            OperationProgress.Value = 0;
            OperationProgress.IsIndeterminate = true;
            OperationProgress.Visibility = Visibility.Visible;
            if (_active) _timer.Start();
            UpdateControls();
        }

        private void EndOperation()
        {
            _copyClock.Stop();
            _shellTask?.Dispose(); _shellTask = null;
            if (!_active) _timer.Stop();
            _cancellation?.Dispose();
            _cancellation = null;
            _backgroundSorting = false;
            _progress.Clear();
            ActiveTransferPanel.Visibility = Visibility.Collapsed;
            EtaMetricGroup.Visibility = Visibility.Collapsed;
            OperationProgress.Visibility = Visibility.Collapsed;
            VerificationProgress.Visibility = Visibility.Collapsed;
            if (_session is not null) ShowResult();
            else
            {
                StageStateText.Text = "未完成";
                StageStateText.Foreground = ResourceBrush("StudioWarningBrush");
            }
            UpdateControls();
        }

        private void OnTick(object? sender, object args)
        {
            if (!IsBusy)
            {
                if (!_opening && !_selectingDestination && _previewDate != DateTimeOffset.Now.Date)
                {
                    ShowPreview();
                    UpdateControls();
                }
                return;
            }
            foreach (IngestProgress done in _progress.DrainCompleted())
            {
                if (_verifying && _liveCompletedCount == 0 && _liveFeed.Count > 0) _liveFeed.Clear();
                _liveCompletedCount = done.Index;
                if (_verifying) SetText(VerifiedCountText, done.VerifiedCount.ToString("D3"));
                _liveFeed.Insert(0, new LiveRowItem(
                    _liveCompletedCount.ToString("D3"),
                    done.RelativePath,
                    FormatBytes(done.FileSize ?? done.TotalBytes),
                    string.IsNullOrEmpty(done.FileState) ? "已拷入" : done.FileState));
                while (_liveFeed.Count > 120) _liveFeed.RemoveAt(_liveFeed.Count - 1);
                SetText(LiveFeedCountText, $"{(_verifying ? "已处理" : "已落盘")} {_liveCompletedCount:N0} / {done.Total:N0}");
            }
            IngestProgress? progress = _progress.Take();
            if (progress is null || _cancellation!.IsCancellationRequested) return;
            if (_verifying && _liveCompletedCount == 0 && !progress.FileCompleted && progress.FileSize is long size)
            {
                // 首个文件可能很大，完成前也显示当前项。首个结果到达时由真实终态替换。
                if (_liveFeed.Count == 0)
                    _liveFeed.Add(new LiveRowItem(progress.Index.ToString("D3"), progress.RelativePath, FormatBytes(size), "校验中"));
                SetText(LiveFeedCountText, $"已处理 0 / {progress.Total:N0}");
            }
            UpdateTransferRate(progress);
            bool sorting = _backgroundSorting && _session?.Options.CopyAndSort == true;
            var bar = _backgroundSorting ? VerificationProgress : OperationProgress;
            bar.IsIndeterminate = progress.Total == 0;
            if (progress.Total > 0) bar.Value = TransferPercent(progress);
            string stage = sorting ? "整理中" : _backgroundSorting ? "正在完成" : progress.Total == 0 ? "枚举中" : "拷贝中";
            SetText(StageStateText, stage);
            SetText(HeaderStateText, stage);
            SetText(FooterMessageText, sorting ? "正在按后缀整理本批文件" : _backgroundSorting ? "正在保存拷贝结果" : "正在高速拷贝，源卡保持连接");
            string message = progress.Total == 0 ? progress.Phase : sorting
                ? $"{Math.Clamp(progress.Index - 1, 0, 100)}% · {progress.Phase}\n{progress.RelativePath}"
                : $"第 {progress.Index}／共 {progress.Total} 个 · {progress.Phase}\n{progress.RelativePath}";

            SetText(ActivePhasePill, _verifying ? "校验中" : sorting ? "整理中" : progress.Total == 0 ? "枚举中" : progress.Phase);
            if (sorting)
            {
                SetText(ActiveFileNameText, progress.Phase);
                SetText(ActiveFilePathText, string.IsNullOrEmpty(progress.RelativePath) ? progress.Directory : progress.RelativePath);
            }
            else
            {
                string fileName = string.IsNullOrEmpty(progress.RelativePath) ? progress.Phase : Path.GetFileName(progress.RelativePath);
                string relDir = string.IsNullOrEmpty(progress.RelativePath) ? progress.Directory : (Path.GetDirectoryName(progress.RelativePath) ?? string.Empty);
                SetText(ActiveFileNameText, fileName);
                SetText(ActiveFilePathText, string.IsNullOrEmpty(relDir) ? progress.Directory : relDir);
            }
            if (progress.TotalBytes > 0)
            {
                CurrentFileProgress.IsIndeterminate = false;
                CurrentFileProgress.Value = Math.Clamp(100.0 * progress.BytesCopied / progress.TotalBytes, 0, 100);
                SetText(ActiveFileBytesText, $"{FormatBytes(progress.BytesCopied)} / {FormatBytes(progress.TotalBytes)}");
            }
            else
            {
                CurrentFileProgress.IsIndeterminate = progress.Total == 0;
                CurrentFileProgress.Value = 0;
                SetText(ActiveFileBytesText, string.Empty);
            }

            if (_verifying)
            {
                SetText(StageStateText, "校验中");
                SetText(HeaderStateText, "校验中");
                SetText(FooterMessageText, "读取原卡与副本，比较 SHA-256");
                SetText(StatusText, message);
                SetText(CopyCounterLabel, "已处理");
                SetText(CopiedCountText, progress.Total > 0 ? $"{_liveCompletedCount:D3} / {progress.Total}" : "000");
            }
            else if (_backgroundSorting)
            {
                SetText(StageStateText, "整理中");
                SetText(VerificationStatusText, message);
                if (_session is not null)
                {
                    SetText(SortSummaryText, _session.SortStatus);
                    SetText(VerificationSummaryText, "仅按后缀分类，不读取媒体方向。");
                }
            }
            else
            {
                SetText(StatusText, message);
                SetText(CopiedCountText, progress.Total > 0 ? $"{Math.Max(0, progress.Index):D3} / {progress.Total}" : Math.Max(0, progress.Index).ToString("D3"));
                if (progress.Total > 0 && DriveSelector.SelectedItem is RemovableCard card)
                    SetText(DrivesText, card.SpaceText + $"\n本批文件数：{progress.Total:N0} 个（不含已跳过项）");
            }
        }

        private static void SetText(TextBlock target, string value)
        {
            if (!string.Equals(target.Text, value, StringComparison.Ordinal)) target.Text = value;
        }
        private void UpdateTransferRate(IngestProgress progress)
        {
            long now = Stopwatch.GetTimestamp();
            long bytes;
            lock (_speedGate) bytes = _reportedBytes;
            if (_lastSpeedTick == 0)
            {
                _lastSpeedTick = now;
                _lastSpeedBytes = bytes;
            }
            double elapsed = (now - _lastSpeedTick) / (double)Stopwatch.Frequency;
            if (elapsed >= .12)
            {
                double sample = (bytes - _lastSpeedBytes) / elapsed;
                _copySpeedBytesPerSecond = _copySpeedBytesPerSecond == 0 ? sample : _copySpeedBytesPerSecond * .45 + sample * .55;
                _lastSpeedBytes = bytes;
                _lastSpeedTick = now;
                double mbps = Math.Max(0, _copySpeedBytesPerSecond / 1048576.0);
                if (mbps > _peakSpeedMbps) _peakSpeedMbps = mbps;
                _speedSamples.Add(mbps);
                if (_speedSamples.Count > 60) _speedSamples.RemoveAt(0);
                double avgMbps = _copyClock.Elapsed.TotalSeconds > 0.25 ? (bytes / 1048576.0) / _copyClock.Elapsed.TotalSeconds : mbps;
                SetText(SpeedPeakText, $"峰值 {_peakSpeedMbps:0.0} MB/s · 平均 {avgMbps:0.0} MB/s");
                RenderSpeedChart();
            }
            double percent = TransferPercent(progress);
            SetText(FooterPercentText, $"{percent:0}%");
            SetText(SpeedText, $"{_copySpeedBytesPerSecond / 1048576.0:0.0} MB/s");
            if (progress.BatchTotalBytes > 0)
            {
                BytesMetricGroup.Visibility = Visibility.Visible;
                EtaMetricGroup.Visibility = Visibility.Visible;
                SetText(BytesProgressText, $"{FormatGigabytes(progress.BatchCopiedBytes)} / {FormatGigabytes(progress.BatchTotalBytes)}");
                long remaining = Math.Max(0, progress.BatchTotalBytes - progress.BatchCopiedBytes);
                if (_copySpeedBytesPerSecond > 1024 * 64 && remaining > 0)
                {
                    var eta = TimeSpan.FromSeconds(Math.Min(35999, remaining / _copySpeedBytesPerSecond));
                    SetText(EtaText, eta.TotalHours >= 1 ? eta.ToString(@"h\:mm\:ss") : eta.ToString(@"mm\:ss"));
                }
                else SetText(EtaText, remaining == 0 ? "00:00" : "--:--");
            }
        }

        private void OnSpeedChartSizeChanged(object sender, SizeChangedEventArgs args) => RenderSpeedChart();

        private void RenderSpeedChart()
        {
            if (SpeedChartCanvas is null) return;
            double w = SpeedChartCanvas.ActualWidth;
            double h = SpeedChartCanvas.ActualHeight;
            if (w <= 4 || h <= 4) return;
            ChartGuideTop.X1 = 0; ChartGuideTop.X2 = w; ChartGuideTop.Y1 = 8; ChartGuideTop.Y2 = 8;
            ChartGuideMid.X1 = 0; ChartGuideMid.X2 = w; ChartGuideMid.Y1 = h * 0.52; ChartGuideMid.Y2 = h * 0.52;
            var linePoints = new PointCollection();
            var areaPoints = new PointCollection();
            if (_speedSamples.Count >= 2)
            {
                double max = Math.Max(20.0, _peakSpeedMbps * 1.15);
                double stepX = w / Math.Max(1, _speedSamples.Count - 1);
                areaPoints.Add(new global::Windows.Foundation.Point(0, h));
                for (int i = 0; i < _speedSamples.Count; i++)
                {
                    double x = i * stepX;
                    double ratio = Math.Clamp(_speedSamples[i] / max, 0, 1);
                    double y = h - 4 - ratio * (h - 12);
                    var pt = new global::Windows.Foundation.Point(x, y);
                    linePoints.Add(pt);
                    areaPoints.Add(pt);
                }
                areaPoints.Add(new global::Windows.Foundation.Point((_speedSamples.Count - 1) * stepX, h));
            }
            SpeedLinePolyline.Points = linePoints;
            SpeedAreaPolygon.Points = areaPoints;
        }

        private static string FormatBytes(long bytes) => bytes switch
        {
            >= 1073741824 => $"{bytes / 1073741824.0:0.00} GB",
            >= 1048576 => $"{bytes / 1048576.0:0.0} MB",
            >= 1024 => $"{bytes / 1024.0:0.#} KB",
            _ => $"{bytes} B"
        };

        private static string FormatGigabytes(long bytes) => FormatBytes(bytes);

        private double TransferPercent(IngestProgress progress)
        {
            if (progress.TerminalPercent is double terminal) return terminal;
            if (_backgroundSorting) return progress.Total > 0 ? Math.Clamp(progress.Index - 1, 0, 100) : 0;
            return progress.BatchTotalBytes > 0
                ? Math.Clamp(100.0 * progress.BatchCopiedBytes / progress.BatchTotalBytes, 0, 100)
                : progress.Total > 0 ? Math.Clamp(100.0 * (progress.Index - 1 + (progress.TotalBytes > 0
                    ? (double)progress.BytesCopied / progress.TotalBytes : 0)) / progress.Total, 0, 100) : 0;
        }

        private void OnCancel(object sender, RoutedEventArgs args)
        {
            _cancellation?.Cancel();
            if (_verifying) StatusText.Text = "正在停止校验，已拷入文件保留。";
            else if (_backgroundSorting) VerificationStatusText.Text = "正在停止整理并保存结果，已拷入文件保留。";
            else StatusText.Text = "正在取消拷贝并清理临时文件、保存清单；已拷贝项保留，源卡不改动。";
            UpdateControls();
        }

        private void OnLiveFilterClick(object sender, RoutedEventArgs args)
        {
            if (IsBusy || sender is not Microsoft.UI.Xaml.Controls.Primitives.ToggleButton { Tag: string mode }) return;
            _liveFilterMode = mode;
            LiveFilterAllButton.IsChecked = mode == "all";
            LiveFilterProblemButton.IsChecked = mode == "problem";
            RefreshSessionRows();
        }

        private void OnLiveSortChanged(object sender, SelectionChangedEventArgs args)
        {
            if (IsBusy || LiveSortBox is null || LiveSortBox.SelectedIndex < 0) return;
            _liveSortMode = LiveSortBox.SelectedIndex;
            RefreshSessionRows();
        }

        private void RefreshSessionRows()
        {
            if (_session is null || IsBusy) return;
            var allFiles = _session.Files.Where(file => !file.IsDirectory).ToList();
            int problemCount = allFiles.Count(IngestResultPresentation.HasProblem);
            if (LiveFilterProblemButton is not null)
                LiveFilterProblemButton.Content = problemCount > 0 ? $"仅异常 ({problemCount})" : "仅异常";
            IEnumerable<IngestFile> view = _liveFilterMode == "problem"
                ? allFiles.Where(IngestResultPresentation.HasProblem)
                : allFiles;
            view = _liveSortMode switch
            {
                1 => view.OrderByDescending(f => f.SourceSize).ThenBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase),
                2 => view.OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase),
                3 => view.OrderByDescending(IngestResultPresentation.HasProblem).ThenBy(f => f.State).ThenBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase),
                _ => view
            };
            var rows = view.Select((file, index) => new LiveRowItem(
                (index + 1).ToString("D3"),
                file.RelativePath,
                FormatBytes(file.SourceSize),
                file.ResultText)).ToArray();
            LiveRows.ItemsSource = rows;
            LiveFeedContainer.Visibility = allFiles.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (LiveFilterBar is not null) LiveFilterBar.Visibility = allFiles.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (LiveSortBox is not null) LiveSortBox.Visibility = allFiles.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            LiveFeedTitle.Text = "本批文件明细";
            LiveFeedCountText.Text = _liveFilterMode == "problem"
                ? $"异常 {rows.Length:N0} / 共 {allFiles.Count:N0} 个"
                : $"共 {allFiles.Count:N0} 个 · {FormatBytes(allFiles.Sum(f => f.SourceSize))}";
            IdleResultsPanel.Visibility = allFiles.Count > 0 || IsBusy ? Visibility.Collapsed : Visibility.Visible;
        }

        private void ShowResult()
        {
            if (_session is null) return;
            IngestSession session = _session;
            RefreshSessionRows();
            long totalCopiedBytes = session.Files.Where(file => file.IsCopied).Sum(file => file.SourceSize);
            long totalAllBytes = session.Files.Where(file => !file.IsDirectory).Sum(file => file.SourceSize);
            BytesMetricLabel.Text = "已拷体量";
            BytesMetricGroup.Visibility = totalAllBytes > 0 ? Visibility.Visible : Visibility.Collapsed;
            BytesProgressText.Text = $"{FormatGigabytes(totalCopiedBytes)} / {FormatGigabytes(totalAllBytes)}";
            var badFiles = session.Files.Where(IngestResultPresentation.HasProblem)
                .Select(file => new IngestFileRow(file, !session.ReadOnly && session.LocationError.Length == 0 && session.SortProjectionError.Length == 0)).ToList();
            ResultsList.ItemsSource = badFiles;
            StudioAutomationIds.Hook(ResultsList, "IngestRetry", item => (item as IngestFileRow)?.RelativePath,
                item => (item as IngestFileRow)?.RelativePath);
            ResultsPanel.Visibility = !IsBusy && badFiles.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            ResultsList.Visibility = badFiles.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyResultsText.Visibility = Visibility.Collapsed;
            int copied = session.Files.Count(file => file.IsCopied);
            VerifiedMetric.Visibility = session.VerificationState == IngestVerificationState.NotStarted ? Visibility.Collapsed : Visibility.Visible;
            VerifiedCountText.Text = session.Files.Count(file => file.State == IngestState.Verified).ToString("D3");
            CopyCounterLabel.Text = "已拷入";
            CopiedCountText.Text = copied.ToString("D3");
            int totalFiles = session.Files.Count(file => !file.IsDirectory);
            DrivesText.Text = (DriveSelector.SelectedItem is RemovableCard card && card.Root == session.SourceRoot
                ? card.SpaceText : "本批来源：" + session.SourceRoot)
                + (session.EnumerationComplete ? $"\n本批文件数：{totalFiles:N0} 个（不含已跳过项）"
                    : $"\n本批已列出 {totalFiles:N0} 个文件，枚举未完成。");
            int bad = session.Files.Count(file => file.State == IngestState.Corrupt);
            int failedCopy = session.Files.Count(file => file.State is IngestState.Failed or IngestState.Unsupported or IngestState.Conflict or IngestState.Cancelled or IngestState.Missing);
            bool successful = IngestResultPresentation.IsSuccessful(session);
            string perfNote = string.Empty;
            if (!IsBusy && _lastBatchElapsedSeconds > 0.05 && _lastCopyBytes > 0)
            {
                double avgMbps = (_lastCopyBytes / 1048576.0) / _lastBatchElapsedSeconds;
                double peakMbps = Math.Max(avgMbps, _lastCopyPeakMbps);
                var elapsedSpan = TimeSpan.FromSeconds(_lastBatchElapsedSeconds);
                string elapsedText = elapsedSpan.TotalHours >= 1 ? elapsedSpan.ToString(@"h\:mm\:ss") : elapsedSpan.ToString(@"mm\:ss");
                perfNote = $"\n性能实测：耗时 {elapsedText} · 均速 {avgMbps:0.0} MB/s · 峰值 {peakMbps:0.0} MB/s";
            }
            CopySummaryText.Text = $"拷贝：{(session.AllCopied && bad == 0 ? "完成" : session.CopyFinished ? "已结束，存在未完成项" : "未完成")}（{copied}／{totalFiles} 个文件，共 {FormatBytes(totalCopiedBytes)}）"
                + perfNote
                + (!session.EnumerationComplete ? "\n枚举不完整，文件数不是卡内全部数量。" : string.Empty)
                + (failedCopy > 0 ? $"\n未拷入／需人工处理 {failedCopy} 项；同名文件不覆盖。" : string.Empty)
                + (bad > 0 ? $"\n校验异常 {bad} 项；可逐项备份坏副本、重拷并复验，请保留原卡。" : string.Empty);
            SortSummaryText.Text = session.SortStatus;
            VerificationSummaryText.Text = session.AllVerified ? "SHA-256 校验通过。"
                : bad > 0 || session.VerificationState == IngestVerificationState.Failed ? "校验失败，保留原卡。"
                : session.VerificationState == IngestVerificationState.Incomplete ? "校验未完成。" : "未进行 SHA-256 校验。";
            VerificationStatusText.Text = session.VerificationError;
            ManifestText.Text = session.SkippedSummary;
            string? selected = ResultDirectorySelector.SelectedItem as string;
                ResultDirectorySelector.ItemsSource = session.Directories.ToArray();
                foreach (var directory in session.Directories)
                    if (ResultDirectorySelector.ContainerFromItem(directory) is ComboBoxItem container)
                        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(container,
                            StudioAutomationIds.ForPath("IngestResultDirectory", directory));
                ResultDirectorySelector.SelectedItem = IngestResultPresentation.ActualDestination(session, selected);

            bool enteringCompletion = CompletionPanel.Visibility != Visibility.Visible;
            CompletionPanel.Visibility = IsBusy ? Visibility.Collapsed : Visibility.Visible;
            if (enteringCompletion) StudioMotion.Reveal(CompletionPanel, 0, 350);
            CompletionTitleText.Text = successful ? "收卡完成" : session.Cancelled ? "收卡已取消，已拷入文件保留"
                : badFiles.Count > 0 ? $"存在 {badFiles.Count} 个未完成项目"
                : IngestResultPresentation.CanContinueSorting(session) ? "拷贝已结束，整理尚未完成" : "收卡仍有未完成事项";
            bool displayedSuccessful = successful;
            CompletionIcon.Glyph = displayedSuccessful ? "\uE73E" : "\uE7BA";
            var resultBrush = ResourceBrush(displayedSuccessful ? "StudioSuccessBrush" : "StudioWarningBrush");
            CompletionIcon.Foreground = CompletionTitleText.Foreground = resultBrush;
            // 标签只在真实 Passed 时显示 VERIFIED；当前服务一般会返回 Skipped。
            HeaderStateText.Text = StageStateText.Text = IsBusy ? (_backgroundSorting ? "整理中" : "拷贝中")
                : displayedSuccessful ? "已完成" : session.Cancelled ? "已取消" : "未完成";
            FooterMessageText.Text = IsBusy ? (_backgroundSorting ? "正在按后缀整理本批文件" : "正在拷贝，源卡保持连接")
                : displayedSuccessful ? "本批完成，可打开目的地" : "请核对未完成项，已拷入文件保留";
            if (!IsBusy)
            {
                double percent = IngestResultPresentation.RetainedCopyPercent(session);
                FooterPercentText.Text = $"{percent:0}%";
                OperationProgress.Value = percent;
                double displaySpeed = _lastBatchElapsedSeconds > 0 && _lastCopyBytes > 0
                    ? (_lastCopyBytes / 1048576.0) / _lastBatchElapsedSeconds : 0;
                SpeedText.Text = $"{displaySpeed:0.0} MB/s · {FooterPercentText.Text}";
            }
            StageStateText.Foreground = resultBrush;
            StatusText.Visibility = Visibility.Visible;
            StatusText.Text = successful ? session.AllVerified ? "拷贝完成，SHA-256 校验通过。" : "拷贝完成，未进行 SHA-256 校验。" : "请核对下方结果，保留原卡。";
            string error = session.Error + session.LocationError + (session.ManifestError.Length > 0 ? "\n" + session.ManifestError : string.Empty)
                + (session.SortProjectionError.Length > 0 ? "\n整理结果：" + session.SortProjectionError : string.Empty)
                + (session.VerificationError.Length > 0 ? "\n历史校验：" + session.VerificationError : string.Empty);
            if (!string.IsNullOrWhiteSpace(error)) ShowError("收卡存在未完成事项", error);
            else HideFeedback();
        }

        private async void OnCopyDestinationPath(object sender, RoutedEventArgs args)
        {
            if ((IsBusy && !_backgroundSorting) || _opening || _selectingDestination
                || ResultDirectorySelector.SelectedItem is not string directory || string.IsNullOrWhiteSpace(directory)) return;
            try
            {
                var data = new DataPackage();
                data.SetText(directory);
                if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
                {
                    if (!global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(directory)) return;
                    string text = await data.GetView().GetTextAsync();
                    string target = Path.Combine(global::MediaTools.Core.AppPaths.TestRoot, $"ingest-clipboard-{Guid.NewGuid():N}.txt");
                    await File.WriteAllTextAsync(target, text);
                    Shell?.ShowToast("目的地路径已写入隔离目录，系统剪贴板未改动");
                    return;
                }
                Clipboard.SetContent(data);
                Shell?.ShowToast("已复制收卡目的地路径");
            }
            catch (Exception error) { ShowError("复制路径失败", error.Message); }
        }

        private async void OnOpenFolder(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) return;
            if ((IsBusy && !_backgroundSorting) || _opening || _selectingDestination
                || ResultDirectorySelector.SelectedItem is not string directory) return;
            await OpenDirectoryAsync(directory);
        }

        private async Task OpenDirectoryAsync(string directory, bool prepareDestination = false)
        {
            string? sourceRoot = (DriveSelector.SelectedItem as RemovableCard)?.Root;
            bool isCustom = _customDestination is not null;
            // 自动打开多目录时由外层持锁；单个目录收尾不能提前启用按钮。
            bool alreadyOpening = _opening;
            _opening = true;
            UpdateControls();
            try
            {
                if (prepareDestination)
                    directory = await Task.Run(() => (_nextService ?? _service).PrepareDestinationDirectory(directory, isCustom, sourceRoot));
                StorageFolder folder = await StorageFolder.GetFolderFromPathAsync(directory);
                if (!await Launcher.LaunchFolderAsync(folder)) ShowError("打开文件夹失败", "系统未打开资源管理器。请复制文件夹路径手动打开：" + directory);
            }
            catch (Exception error) { ShowError("打开文件夹失败", error.Message + "\n" + directory); }
            finally { _opening = alreadyOpening; UpdateControls(); }
        }

        private void OnGoSorter(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) return;
            if ((IsBusy && !_backgroundSorting) || _opening || _selectingDestination || _session?.CopyFinished != true
                || IngestResultPresentation.ActualDestination(_session, ResultDirectorySelector.SelectedItem as string) is not string directory) return;
            try
            {
                // 参数交给缓存整理页更新当前 _root；不是仅写 LastRoot 设置。
                if (Shell?.NavigateTo("sorter", directory) != true) ShowError("无法去整理", "导航失败，当前目标未切换。");
            }
            catch (Exception error) { ShowError("无法去整理", error.Message); }
        }

        private Brush ResourceBrush(string key) => StudioMotion.Brush(this, key);

        private void ShowError(string title, string message)
        {
            PageFeedback.Title = title;
            PageFeedback.Message = message;
            PageFeedback.Visibility = Visibility.Visible;
            PageFeedback.IsOpen = true;
        }

        private void HideFeedback()
        {
            PageFeedback.IsOpen = false;
            PageFeedback.Visibility = Visibility.Collapsed;
        }
    }

    public sealed record LiveRowItem(string Index, string Name, string Size, string State);

    public sealed class IngestFileRow
    {
        internal IngestFile File { get; }
        private readonly bool _allowRetry;
        internal IngestFileRow(IngestFile file, bool allowRetry) { File = file; _allowRetry = allowRetry; }
        public string RelativePath => File.RelativePath;
        public string AutomationId => global::MediaTools.WinUI.Pages.StudioAutomationIds.ForStableKey("IngestRetry", File.RelativePath.Replace('\\', '/').ToUpperInvariant());
        public string Destination => File.Destination;
        public string ResultText => File.ResultText;
        public string FailureText => File.State == IngestState.Corrupt
            ? _allowRetry && File.RepairablePaths.Contains(File.Destination) ? "重拷前将备份原副本，请保留原卡。" : "无法确认副本归属，请人工核对。"
            : File.SortError.Length > 0 ? "整理未完成：" + File.SortError
            : File.Error.Length > 0 ? File.ResultText + "：" + File.Error : File.ResultText;
        public Visibility FailureVisibility => IngestResultPresentation.HasProblem(File) ? Visibility.Visible : Visibility.Collapsed;
        public Visibility RetryVisibility => _allowRetry && File.CanRetry && (File.State != IngestState.Corrupt || File.RepairablePaths.Contains(File.Destination)) ? Visibility.Visible : Visibility.Collapsed;
    }
}
