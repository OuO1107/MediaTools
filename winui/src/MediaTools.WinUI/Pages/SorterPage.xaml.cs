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
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.Windows.Storage.Pickers;
using global::Windows.ApplicationModel.DataTransfer;
using global::Windows.Storage;

namespace MediaTools.WinUI.Pages
{
    public sealed partial class SorterPage : Page
    {
        private readonly SettingsService _settings;
        private readonly IngestTaskCoordinator _tasks = IngestTaskCoordinator.Shared;
        private int _sharedRevision;
        private readonly DispatcherTimer _progressTimer;
        private CancellationTokenSource? _cancellation;
        private SorterFeedback? _feedback;
        private StudioTaskHandle? _shellTask;

        private void ReportShellProgress(SorterFeedback feedback, SortProgress progress)
        {
            feedback.ReportProgress(progress);
            // 现有后缀整理服务直接提供整批百分比；旧页面的方向识别阶段映射不认识该消息。
            if (progress.Message?.StartsWith("按后缀整理 ", StringComparison.Ordinal) == true)
                _shellTask?.Report(Math.Clamp(progress.Percent, 0, 99), progress.Message);
            else if (feedback.PeekProgress() is { } view)
                _shellTask?.Report(view.IsIndeterminate ? null : view.Percent, view.Message);
        }
        private SorterService? _scanService;
        private string _scanSignature = string.Empty;
        private string _fileReportPath = string.Empty;
        private string _runLogPath = string.Empty;
        private bool _openingReport;
        private string _root;
        private string _manifestPath;
        private bool _manifestUndone;
        private bool _selecting;
        private bool _confirming;
        private bool _isActive;
        private bool _hasProgress;
        private bool _updatingSettings = true;
        private IReadOnlyList<MediaFile> _lastResultFiles = Array.Empty<MediaFile>();
        private SorterViewState _viewState = SorterViewState.Waiting;
        private static readonly int[] SampleCounts = { 3, 5, 8, 10 };

        private bool IsBusy => _cancellation is not null;
        private bool IsLocked => IsBusy || _selecting || _confirming || _openingReport || _tasks.IsMutating;

        public SorterPage()
        {
            InitializeComponent();
            SizeChanged += OnWorkspaceSizeChanged;
            // Frame 清空历史不影响 Required 缓存；离开再进入仍是同一个写者及同一份结果。
            NavigationCacheMode = NavigationCacheMode.Required;
            _settings = ((App)Application.Current).Settings;
            SorterOptions options = _settings.CreateSorterOptions();
            _root = options.LastRoot;
            _manifestPath = options.LastManifestPath;
            _progressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            _progressTimer.Tick += OnProgressTick;
            _tasks.Changed += OnSharedTaskChanged;
            SyncSharedManifest();
            ShowPaths();
            RefreshOptions();
            StatusText.Text = "IDLE";
        }

        private void OnWorkspaceSizeChanged(object sender, SizeChangedEventArgs args)
        {
            bool narrow = args.NewSize.Width < 760;
            SorterWorkspace.Height = narrow ? double.NaN : Math.Clamp(args.NewSize.Height - 190, 500, 680);
            SorterWorkspace.ColumnDefinitions[0].Width = narrow ? new GridLength(1, GridUnitType.Star) : new GridLength(args.NewSize.Width < 1080 ? 268 : 308);
            SorterWorkspace.ColumnDefinitions[1].Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            SorterWorkspace.RowDefinitions.Clear();
            SorterWorkspace.RowDefinitions.Add(new RowDefinition { Height = narrow ? GridLength.Auto : new GridLength(1, GridUnitType.Star) });
            if (narrow) SorterWorkspace.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(ScanResultsPanel, narrow ? 1 : 0);
            Grid.SetColumn(ScanResultsPanel, narrow ? 0 : 1);
            ScanResultsPanel.MinHeight = narrow ? 460 : 0;
            WorkspaceScroll.VerticalScrollBarVisibility = narrow ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
            ((Grid)Content).Padding = narrow ? new Thickness(14, 18, 14, 30) : args.NewSize.Width < 1080 ? new Thickness(22, 24, 22, 36) : new Thickness(38, 30, 38, 44);
        }

        protected override void OnNavigatedTo(NavigationEventArgs args)
        {
            base.OnNavigatedTo(args);
            _isActive = true;
            if (!IsBusy) SyncSharedManifest();
            if (args.Parameter is string ingestRoot && !string.IsNullOrWhiteSpace(ingestRoot))
            {
                if (IsLocked)
                {
                    ShowPageError("未切换收卡目录", "整理页正在执行、选目录或确认撤销；当前目标未改变，请结束后回收卡台再点去整理。");
                }
                else SelectRoot(ingestRoot);
            }
            if (IsBusy && _hasProgress) _progressTimer.Start();
            // 整理中仍展示本次启动快照；其他页修改的设置只供下一次任务使用。
            if (!IsBusy) RefreshOptions();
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
            _root = _tasks.RecentRoot;
            _manifestPath = _tasks.RecentManifest;
            _manifestUndone = _tasks.RecentUndone;
            ManifestLabel.Text = _manifestUndone ? "此清单已撤销" : "最近一批整理清单（含收卡后台整理，可撤销）";
            ShowPaths();
        }

        private void RefreshOptions()
        {
            _updatingSettings = true;
            try
            {
                var saved = _settings.Snapshot;
                ModeSelector.SelectedIndex = saved.Sorter.OrientationMode;
                GroupSelector.SelectedIndex = saved.Sorter.GroupMode;
                WorkersInput.Value = saved.Sorter.Workers;
                SamplesSelector.SelectedIndex = Array.IndexOf(SampleCounts, saved.Sorter.AccurateSamples);
                SamplesSelector.IsEnabled = saved.Sorter.OrientationMode == 1;
                DeleteOriginalsToggle.IsOn = saved.Sorter.DeleteOriginalsAfterVerify;
                OpenOutputCheck.IsOn = saved.SorterOpenOutputFolder;
                FixRotationToggle.IsOn = saved.Sorter.FixWrongRotation && saved.Sorter.OrientationMode == 1;
            }
            finally { _updatingSettings = false; }
            ValidateScan();
            if (!_settings.CanSave)
                ShowPageError("设置不可用", _settings.LoadError ?? "无法保存设置。请在设置页检查，修复后重启。整理未启动。");
            UpdateControls();
        }

        private void OnOptionSelectionChanged(object sender, SelectionChangedEventArgs args) => SaveOptions();
        private void OnOptionToggled(object sender, RoutedEventArgs args) => SaveOptions();
        private void OnOpenOutputChanged(object sender, RoutedEventArgs args) => SaveOptions();

        private void OnAdvancedToggle(object sender, RoutedEventArgs args)
        {
            AdvancedBody.Visibility = AdvancedExpander.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }

        private void OnVisualizationTapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs args)
        {
            if (_lastResultFiles.Count == 0 && !IsLocked) OnPickFolder(sender, new RoutedEventArgs());
        }

        private void OnFixRotationToggled(object sender, RoutedEventArgs args)
        {
            if (_updatingSettings) return;
            if (ModeSelector.SelectedIndex != 1 && FixRotationToggle.IsOn)
            {
                _updatingSettings = true;
                FixRotationToggle.IsOn = false;
                _updatingSettings = false;
                ShowPageError("仅准确模式可用", "无损修正错误旋转标签需要准确模式的画面识别。当前整理不会改写旋转矩阵。");
                return;
            }
            SaveOptions();
        }

        private void OnViewModeChanged(object sender, SelectionChangedEventArgs args)
        {
            VisualizationHostText.Text = ViewModeSelector.SelectedIndex == 1
                ? "按文件夹查看：Win2D 素材块将按目标目录分组呈现。"
                : "全部查看：Win2D 素材块将按五类连续呈现。";
            if (_lastResultFiles.Count > 0)
            {
                if (ViewModeSelector.SelectedIndex == 1)
                    VisualizationHost.SetGroups(_lastResultFiles);
                else
                    VisualizationHost.SetItems(_lastResultFiles.Select(file => file.Review || file.Category == MediaOrientation.Review
                        ? MediaOrientation.Review
                        : file.IsVideo ? file.Category : MediaOrientation.Image));
            }
        }

        private void OnWorkersChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
        {
            if (_updatingSettings || IsLocked || !_settings.CanSave) return;
            if (!double.IsFinite(args.NewValue) || args.NewValue != Math.Truncate(args.NewValue))
            {
                RefreshOptions();
                ShowPageError("设置未保存", "并发数量须为1–32的整数，已恢复上次设置。");
                return;
            }
            SaveOptions();
        }

        private void SaveOptions()
        {
            if (_updatingSettings || IsLocked || !_settings.CanSave) return;
            if (ModeSelector.SelectedIndex < 0 || GroupSelector.SelectedIndex < 0 || SamplesSelector.SelectedIndex < 0) return;
            if (!double.IsFinite(WorkersInput.Value) || WorkersInput.Value != Math.Truncate(WorkersInput.Value)
                || WorkersInput.Value < 1 || WorkersInput.Value > 32)
            {
                RefreshOptions();
                ShowPageError("设置未保存", "并发数量须为1–32的整数，已恢复上次设置。");
                return;
            }
            var candidate = _settings.Snapshot;
            candidate.Sorter.OrientationMode = ModeSelector.SelectedIndex;
            candidate.Sorter.GroupMode = GroupSelector.SelectedIndex;
            candidate.Sorter.Workers = (int)WorkersInput.Value;
            candidate.Sorter.AccurateSamples = SampleCounts[SamplesSelector.SelectedIndex];
            candidate.Sorter.DeleteOriginalsAfterVerify = DeleteOriginalsToggle.IsOn;
            candidate.Sorter.FixWrongRotation = FixRotationToggle.IsOn && candidate.Sorter.OrientationMode == 1;
            candidate.SorterOpenOutputFolder = OpenOutputCheck.IsOn;
            // 选项保存也补写页面最新索引，修复此前最近记录保存失败后的断档。
            candidate.Sorter.LastRoot = _root;
            candidate.Sorter.LastManifestPath = _manifestUndone ? string.Empty : _manifestPath;
            try
            {
                _settings.Save(candidate);
                ValidateScan();
                SamplesSelector.IsEnabled = candidate.Sorter.OrientationMode == 1;
                UpdateControls();
                PageFeedback.IsOpen = false;
            }
            catch (Exception error)
            {
                RefreshOptions();
                ShowPageError("设置未保存", error.Message + " 已恢复上次设置。");
            }
        }

        private void ShowPaths()
        {
            RootPathText.Text = string.IsNullOrWhiteSpace(_root) ? "尚未选择目录" : _root;
            ManifestPathText.Text = string.IsNullOrWhiteSpace(_manifestPath) ? "暂无清单" : _manifestPath;
        }

        private void ShowState(SorterViewState state)
        {
            _viewState = state;
            RunningStateText.Text = state switch
            {
                SorterViewState.Completed => "整理完成",
                SorterViewState.Failed => "整理失败，请核对日志",
                SorterViewState.Stopped => "任务已停止",
                SorterViewState.Undone => "撤销完成",
                _ => string.Empty
            };
            if (state == SorterViewState.Waiting)
                VisualizationHost.SetItems(Array.Empty<MediaOrientation>());
            else if (state is SorterViewState.Running or SorterViewState.Scanning)
                VisualizationHost.SetRunning(true);
            else
                VisualizationHost.SetRunning(false);
            // 事前扫描不清空或替换上一批整理结果与日志。
            ResultSummary.Visibility = state == SorterViewState.Completed ? Visibility.Visible : Visibility.Collapsed;
            ResultText.Visibility = state is SorterViewState.Failed or SorterViewState.Stopped or SorterViewState.Undone ? Visibility.Visible : Visibility.Collapsed;
            EmptyStatePanel.Visibility = state == SorterViewState.Waiting ? Visibility.Visible : Visibility.Collapsed;
            RunningStatePanel.Visibility = state is SorterViewState.Running or SorterViewState.Scanning or SorterViewState.Undoing ? Visibility.Visible : Visibility.Collapsed;
            if (state is SorterViewState.Running or SorterViewState.Undoing or SorterViewState.Waiting)
            {
                SkippedNotice.IsOpen = ReviewNotice.IsOpen = FileProblemsNotice.IsOpen = false;
                DetailsExpander.IsExpanded = false;
            }
            if (state == SorterViewState.Waiting)
            {
                _lastResultFiles = Array.Empty<MediaFile>();
                ResultText.Text = "尚未开始整理。";
                OperationProgress.Visibility = Visibility.Collapsed;
            }
            else if (state == SorterViewState.Running)
            {
                ResultText.Text = "正在处理本批素材，完成后显示结果。";
                RunningStateText.Text = "正在处理本批素材，完成后显示五分类统计。";
                ManifestLabel.Text = "本批清单";
                ManifestPathText.Text = "服务正在创建与写入本批记录。";
            }
            else if (state == SorterViewState.Scanning)
                RunningStateText.Text = "正在扫描目录，只统计不写入文件。";
            else if (state == SorterViewState.Undoing)
            {
                ResultText.Text = "正在核验并撤销，完成后显示结果。";
                RunningStateText.Text = "正在核验清单并安全撤销。";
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
            VisualizationHost.SetItems(result.Files.Select(file => file.Review || file.Category == MediaOrientation.Review
                ? MediaOrientation.Review
                : file.IsVideo ? file.Category : MediaOrientation.Image));
            if (ViewModeSelector.SelectedIndex == 1)
                VisualizationHost.SetGroups(_lastResultFiles);
            SkippedNotice.Message = result.Skipped.ToString("N0") + " 个文件；本次未复制。";
            SkippedNotice.IsOpen = result.Skipped > 0;
            ReviewNotice.Message = result.Review.ToString("N0") + " 个文件，原件保留，请人工核对。";
            ReviewNotice.IsOpen = result.Review > 0;
            bool problems = SorterPageSupport.DescribeFileProblems(result.Files).Length > 0;
            bool reportMissing = SorterPageSupport.ReportWarning(result).Length > 0;
            FileProblemsNotice.Message = reportMissing
                ? "报告未生成；请展开服务日志与报告查看原因，并保留清单。"
                : "文件含异常提示；请展开服务日志与报告核对。";
            FileProblemsNotice.IsOpen = problems || reportMissing || (_feedback?.FirstProblem.Length ?? 0) > 0;
            int[] counts = SorterPageSupport.GetCategoryCounts(result.Files);
            CategoryShareBar.SetCounts(counts);
            ReportsPanel.Visibility = Visibility.Visible;
            var labels = new[] { HorizontalLegend, VerticalLegend, SquareLegend, ImageLegend };
            for (int index = 0; index < labels.Length; index++)
                labels[index].Text = counts[index].ToString("D3");
            ReviewLegend.Text = counts[4].ToString("D3");
            CategoriesText.Text = "识别 " + counts.Sum() + " 项 · 待确认 " + counts[4] + " · 非复制成功计数";
        }

        private void UpdateControls()
        {
            PickFolderButton.IsEnabled = !IsLocked;
            ScanButton.IsEnabled = !IsLocked && _settings.CanSave && !string.IsNullOrWhiteSpace(_root);
            StartButton.IsEnabled = !IsLocked && _settings.CanSave && !string.IsNullOrWhiteSpace(_root);
            UndoButton.IsEnabled = !IsLocked && !_manifestUndone && !string.IsNullOrWhiteSpace(_manifestPath);
            bool canCancel = IsBusy && _viewState is SorterViewState.Scanning or SorterViewState.Running or SorterViewState.Undoing;
            CancelButton.Visibility = canCancel ? Visibility.Visible : Visibility.Collapsed;
            CancelButton.IsEnabled = canCancel && !_cancellation!.IsCancellationRequested;
            ModeSelector.IsEnabled = !IsLocked && _settings.CanSave;
            GroupSelector.IsEnabled = !IsLocked && _settings.CanSave;
            AdvancedExpander.IsEnabled = !IsLocked && _settings.CanSave;
            FixRotationToggle.IsEnabled = !IsLocked && _settings.CanSave && ModeSelector.SelectedIndex == 1;
            OpenOutputCheck.IsEnabled = !IsLocked && _settings.CanSave;
            OpenCsvReportButton.IsEnabled = !IsLocked && !string.IsNullOrWhiteSpace(_fileReportPath);
            OpenRunLogButton.IsEnabled = !IsLocked && !string.IsNullOrWhiteSpace(_runLogPath);
            UndoButton.Visibility = !IsLocked && !_manifestUndone && !string.IsNullOrWhiteSpace(_manifestPath)
                ? Visibility.Visible : Visibility.Collapsed;
        }

        private async void OnPickFolder(object sender, RoutedEventArgs args)
        {
            if (IsLocked) return;
            _selecting = true;
            UpdateControls();
            try
            {
                // 使用钉死 SDK 自带的桌面 FolderPicker，显式绑定本页所属窗口。
                var picker = new FolderPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
                var folder = await picker.PickSingleFolderAsync();
                if (folder is not null) SelectRoot(folder.Path);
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
        }

        private void OnPageDragOver(object sender, DragEventArgs args)
        {
            args.AcceptedOperation = !IsLocked && args.DataView.Contains(StandardDataFormats.StorageItems)
                ? DataPackageOperation.Copy : DataPackageOperation.None;
            SetEmptyDropHighlight(args.AcceptedOperation != DataPackageOperation.None);
            // 包括忙时和非法载荷，页面都不把拖放冒泡成外壳的“仅验证”成功回执。
            args.Handled = true;
        }

        private async void OnPageDrop(object sender, DragEventArgs args)
        {
            args.Handled = true;
            SetEmptyDropHighlight(false);
            if (IsLocked) return;
            if (!args.DataView.Contains(StandardDataFormats.StorageItems))
            {
                ShowPageError("未选择目录", "请一次拖入一个文件夹，不接受文件或文本。");
                return;
            }
            var deferral = args.GetDeferral();
            _selecting = true;
            UpdateControls();
            try
            {
                var items = await args.DataView.GetStorageItemsAsync();
                if (items.Count != 1 || items[0] is not StorageFolder folder || string.IsNullOrWhiteSpace(folder.Path))
                {
                    ShowPageError("未选择目录", "请一次拖入一个本地文件夹，不接受单个文件或多个目录。");
                    return;
                }
                SelectRoot(folder.Path);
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
        }

        private void OnVisualizationPointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args)
            => SetEmptyDropHighlight(true);

        private void OnVisualizationPointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args)
            => SetEmptyDropHighlight(false);

        private void OnPageDragLeave(object sender, DragEventArgs args) => SetEmptyDropHighlight(false);

        private void SetEmptyDropHighlight(bool active)
        {
            bool show = active && VisualizationHost.IsEmpty;
            var accent = (Microsoft.UI.Xaml.Media.SolidColorBrush)StudioMotion.Brush(EmptyDropHighlight, "StudioAccentBrush");
            EmptyDropHighlight.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(accent.Color) { Opacity = .04 };
            EmptyDropHighlight.BorderBrush = StudioMotion.Brush(EmptyDropHighlight, "StudioAccentBrush");
            StudioMotion.DoubleTo(EmptyDropHighlight, "Opacity", show ? 1 : 0, 250);
        }

        private void SelectRoot(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                ShowPageError("未选择目录", "所选项目没有本地路径，请选择本地文件夹。");
                return;
            }
            if (!string.Equals(_root, path, StringComparison.OrdinalIgnoreCase))
                InvalidateScan("目标目录已改变，需重新扫描；也可直接开始整理。");
            _root = path;
            ShowState(SorterViewState.Waiting);
            ShowPaths();
            PageFeedback.IsOpen = false;
            PersistRecentPaths();
            RefreshOptions();
            StatusText.Text = "目录已就绪。";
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
            _scanService?.ClearSessionCache();
            _scanService = null;
            _scanSignature = string.Empty;
            ScanGroups.ItemsSource = null;
            if (hadScan) ScanStateText.Text = message;
        }

        private async void OnScan(object sender, RoutedEventArgs args)
        {
            if (IsLocked || !_settings.CanSave || string.IsNullOrWhiteSpace(_root)) return;
            string root = _root;
            SorterOptions options = _settings.CreateSorterOptions();
            // 整理沿用已验的自动定位口径，不借恢复扫描改变原直跑工具选择。
            ToolOptions tools = new ToolOptions();
            SorterViewState priorState = _viewState;
            double priorProgress = OperationProgress.Value;
            bool priorIndeterminate = OperationProgress.IsIndeterminate;
            Visibility priorVisibility = OperationProgress.Visibility;
            InvalidateScan("正在重新扫描…");
            var sorter = new SorterService();
            var feedback = new SorterFeedback(options.OrientationMode == 1);
            try
            {
                string signature = CurrentScanSignature();
                var cancellation = BeginOperation(feedback, "正在扫描，不整理文件…", hasProgress: true, isScan: true);
                ScanResultsPanel.Visibility = Visibility.Visible;
                ScanStateText.Text = "正在扫描…";
                var scan = await Task.Run(() =>
                {
                    ToolStatus python = ToolLocator.LocatePython(tools, probeVersion: false);
                    ToolStatus ffprobe = ToolLocator.LocateFfprobe(tools, probeVersion: false);
                    ScanSummary summary = sorter.Scan(root, options, python, ffprobe, feedback.Log,
                        progress => ReportShellProgress(feedback, progress), () => cancellation.IsCancellationRequested);
                    return (Summary: summary, Groups: SorterPageSupport.BuildScanGroups(summary));
                });
                cancellation.Token.ThrowIfCancellationRequested();
                ScanSummary summary = scan.Summary;
                if (!string.IsNullOrWhiteSpace(summary.Message)) throw new IOException(summary.Message);
                _scanService = sorter;
                _scanSignature = signature;
                ScanGroups.ItemsSource = scan.Groups;
                ScanStateText.Text = $"扫描可复用 · {summary.TotalFiles:N0} 个文件 · {summary.Groups.Count:N0} 个分组 · 需确认 {summary.ReviewCount:N0}";
                StatusText.Text = "扫描完成，未整理文件。";
            }
            catch (OperationCanceledException)
            {
                ScanStateText.Text = "扫描已取消，结果不可复用；可重新扫描或直接整理。";
                StatusText.Text = "扫描已取消，未整理文件。";
            }
            catch (Exception error)
            {
                ScanStateText.Text = "扫描失败，结果不可复用。";
                StatusText.Text = "扫描未完成，未整理文件。";
                ShowPageError("扫描失败", error.Message);
            }
            finally
            {
                ShowState(priorState);
                EndOperation();
                // 扫描忙时跳过的共享通知在此补同步，不能保留过期扫描。
                SyncSharedManifest();
                // EndOperation 已按旧清单刷新过；同步后再按当前清单更新撤销入口。
                UpdateControls();
                OperationProgress.Value = priorProgress;
                OperationProgress.IsIndeterminate = priorIndeterminate;
                OperationProgress.Visibility = priorVisibility;
            }
        }

        private async void OnStart(object sender, RoutedEventArgs args)
        {
            if (IsLocked || !_settings.CanSave || string.IsNullOrWhiteSpace(_root)) return;
            string root = _root;
            SorterOptions options = _settings.CreateSorterOptions();
            bool openOutput = _settings.Snapshot.SorterOpenOutputFolder;
            ValidateScan();
            // 仅复用同一目标与选项下的扫描会话；Run 仍会重枚举、重验源状态。
            var sorter = _scanService ?? new SorterService();
            bool reusedScan = _scanService is not null;
            _scanService = null;
            _scanSignature = string.Empty;
            ScanGroups.ItemsSource = null;
            ScanStateText.Text = reusedScan ? "将尝试复用事前扫描；实际命中见服务日志，再次整理前可重新扫描。" : "本次直接整理，未复用事前扫描。";
            int revision = _tasks.Revision;
            var feedback = new SorterFeedback(options.OrientationMode == 1, options.DeleteOriginalsAfterVerify);
            using var runReport = new SorterRunReport();
            void Log(string line) { feedback.Log(line); runReport.Log(line); }
            _fileReportPath = _runLogPath = string.Empty;
            CsvReportNameText.Text = "本次逐文件 CSV 尚未生成";
            RunLogNameText.Text = "正在准备运行日志 CSV…";
            string outcome = "整理未返回完整结果。";
            string reportPath = string.Empty;
            string logFolder = string.Empty;
            string resultDetails = string.Empty;
            bool showDetails = false;
            try
            {
                var cancellation = BeginOperation(feedback, "正在准备工具与枚举素材…", hasProgress: true);
                await Task.Run(() =>
                {
                    try { logFolder = AppPaths.LogFolder; runReport.Start(logFolder); }
                    catch (Exception error) { runReport.RecordError("应用日志目录不可用：" + error.Message); }
                    Log("目标目录：" + root);
                    Log(reusedScan ? "将尝试复用事前扫描会话；执行前由服务重新核验文件状态，实际命中见缓存日志。" : "本次直接整理，未复用事前扫描。");
                });
                SortResult result = await _tasks.SortAsync(sorter, root, options, null,
                    progress => ReportShellProgress(feedback, progress), Log, cancellation.Token);
                outcome = result.Message;
                _progressTimer.Stop();
                string fileProblems = SorterPageSupport.DescribeFileProblems(result.Files);
                reportPath = result.ReportPath;
                resultDetails = (result.Success ? string.Empty : "服务返回：" + result.Message + "\n")
                    + fileProblems + "\n" + SorterPageSupport.ReportWarning(result);
                bool cancelled = cancellation.IsCancellationRequested;
                SorterViewState terminal = SorterPageSupport.ResolveResultState(result, cancelled);
                if (terminal == SorterViewState.Completed)
                {
                    ShowState(terminal);
                    ShowResult(result);
                    StatusText.Text = cancelled ? "整理已完成；收到停止请求，本次不自动打开目录。" : "整理完成。";
                    if (openOutput && !cancelled) await OpenDirectoryAsync(root);
                }
                else
                {
                    ShowState(terminal);
                    ResultText.Text = SorterPageSupport.DescribeResult(result);
                    StatusText.Text = cancelled ? "整理已停止，已执行项请核对清单。" : "整理未完成，请核对下方原因。";
                    showDetails = true;
                }
            }
            catch (OperationCanceledException error)
            {
                outcome = "整理已停止：" + error.Message;
                ShowState(SorterViewState.Stopped);
                ResultText.Text = "整理已停止：" + error.Message + "\n目录：" + root
                    + "\n服务未返回完整计数；已完成的文件操作不会自动撤销，请保留清单。";
                StatusText.Text = "整理已停止。";
                showDetails = true;
            }
            catch (Exception error)
            {
                outcome = "整理失败：" + error.Message;
                ShowState(SorterViewState.Failed);
                ResultText.Text = "整理失败：" + error.Message + "\n目录：" + root
                    + "\n服务未返回完整计数；请保留清单和原件，核对后再操作。";
                StatusText.Text = "整理失败，原因见下方。";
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
                        if (!string.IsNullOrWhiteSpace(reportPath))
                        {
                            Log("逐文件报告：" + reportPath);
                            if (logFolder.Length > 0) runReport.PreserveFileReport(reportPath, logFolder);
                        }
                        Log("本次结果：" + outcome);
                        runReport.Dispose();
                    });
                    _fileReportPath = runReport.FileReportPath;
                    _runLogPath = runReport.LogPath;
                    CsvReportNameText.Text = _fileReportPath.Length > 0 ? Path.GetFileName(_fileReportPath) : "本次未生成可留存的逐文件 CSV";
                    RunLogNameText.Text = _runLogPath.Length > 0
                        ? Path.GetFileName(_runLogPath) + (runReport.LogIncomplete ? "（不完整）" : string.Empty) : "运行日志 CSV 未生成";
                    OpenRunLogButton.Content = "运行日志";
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(OpenRunLogButton,
                        runReport.LogIncomplete ? "打开不完整的运行日志 CSV，部分日志未保存" : "打开与本次页面服务日志同源的完整 CSV，包括已省略的历史行");
                    if (runReport.Error.Length > 0)
                    {
                        ShowPageError("CSV 报告未完整保存", runReport.Error);
                        resultDetails += "\n" + runReport.Error;
                        showDetails = true;
                    }
                }
                catch (Exception error)
                {
                    ShowPageError("CSV 报告收尾失败", error.Message);
                    resultDetails += "\nCSV 报告收尾失败：" + error.Message;
                    showDetails = true;
                }
                finally
                {
                    try
                    {
                        // 清单只在此处回收一次，异常也保留索引；不回退到更老批次。
                        if (_tasks.Revision != revision) SyncSharedManifest();
                        else ManifestLabel.Text = _manifestUndone
                            ? "本次未创建清单；下方旧清单已撤销"
                            : "本次未创建清单；下方若有路径，是上次清单";
                        ShowPaths();
                        ShowDetails(feedback, reportPath, showDetails, resultDetails);
                        PersistRecentPaths();
                    }
                    finally
                    {
                        EndOperation();
                    }
                }
            }
        }

        private async void OnUndo(object sender, RoutedEventArgs args)
        {
            if (IsLocked || _manifestUndone || string.IsNullOrWhiteSpace(_manifestPath)) return;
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
                        Text = "仅撤销下面清单对应的一批，不是当前所选目录的全部历史。\n"
                            + "服务会先核验文件与冲突，再恢复原件并清理本批创建的分类副本；不会覆盖同名文件。\n"
                            + "遇到内容变化、未确认动作或失败会停止，请保留清单人工核对。\n\n" + manifest,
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
                    _tasks.Remember(_root, manifest, undone.Success);
                    return undone;
                }, cancellation.Token);
                SyncSharedManifest();
                ShowState(result.Success ? SorterViewState.Undone : SorterViewState.Failed);
                ResultText.Text = SorterPageSupport.DescribeUndo(result.Success, result.RestoredCount, result.Message);
                if (result.Success)
                {
                    _manifestUndone = true;
                    ManifestLabel.Text = "此清单已撤销（保留路径供核对，不再作为可撤销索引）";
                }
                StatusText.Text = result.Success ? "撤销完成。" : "撤销失败或已停止，原因见下方。";
                ShowDetails(feedback, string.Empty, !result.Success);
            }
            catch (Exception error)
            {
                ShowState(SorterViewState.Failed);
                ResultText.Text = "撤销调用失败：" + error.Message
                    + "\n恢复原件数未知；失败/停止批次 1，逐文件失败数未提供。请保留清单人工核对。";
                StatusText.Text = "撤销失败，原因见下方。";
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
            _shellTask = MainWindow.ActiveShell?.Tasks.Begin("sorter", isScan ? "事前扫描" : hasProgress ? "素材整理" : "安全撤销");
            _cancellation = new CancellationTokenSource();
            _feedback = feedback;
            _hasProgress = hasProgress;
            PageFeedback.IsOpen = false;
            ShowState(isScan ? SorterViewState.Scanning : hasProgress ? SorterViewState.Running : SorterViewState.Undoing);
            if (!isScan)
            {
                DetailsText.Text = string.Empty;
                DetailsExpander.IsExpanded = false;
            }
            StatusText.Text = message;
            OperationProgress.Value = 0;
            OperationProgress.IsIndeterminate = true;
            OperationProgress.Visibility = Visibility.Visible;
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
                _hasProgress = false;
                _cancellation?.Dispose();
                _cancellation = null;
            }
            OperationProgress.IsIndeterminate = false;
            OperationProgress.Visibility = _viewState is SorterViewState.Completed or SorterViewState.Failed or SorterViewState.Stopped
                ? Visibility.Visible : Visibility.Collapsed;
            RefreshOptions();
        }

        private void OnProgressTick(object? sender, object args)
        {
            SorterProgressView? progress = _feedback?.TakeProgress();
            if (progress is null || !IsBusy || _cancellation!.IsCancellationRequested
                || _viewState is not (SorterViewState.Running or SorterViewState.Scanning)) return;
            OperationProgress.IsIndeterminate = progress.IsIndeterminate;
            OperationProgress.Value = progress.Percent;
            StatusText.Text = progress.Message;
        }

        private void OnCancel(object sender, RoutedEventArgs args)
        {
            if (_viewState is not (SorterViewState.Scanning or SorterViewState.Running or SorterViewState.Undoing)) return;
            _cancellation?.Cancel();
            StatusText.Text = _viewState == SorterViewState.Scanning ? "正在取消扫描，未整理文件。"
                : "正在请求安全停止，请等待当前文件处理结束；已完成项保留在清单中。";
            UpdateControls();
        }

        private void RememberManifest(string path)
        {
            _manifestPath = path;
            _manifestUndone = false;
            ManifestLabel.Text = "本次整理清单（撤销前由服务核验）";
            ShowPaths();
        }

        private void PersistRecentPaths()
        {
            try
            {
                var candidate = _settings.Snapshot;
                candidate.Sorter.LastRoot = _root;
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
            DetailsText.Text = (string.IsNullOrWhiteSpace(reportPath) ? string.Empty : "服务报告：" + reportPath + "\n\n")
                + resultDetails + "\n" + log;
            DetailsExpander.IsExpanded = expand;
        }

        private async void OnOpenCsvReport(object sender, RoutedEventArgs args) => await OpenReportAsync(_fileReportPath);
        private async void OnOpenRunLog(object sender, RoutedEventArgs args) => await OpenReportAsync(_runLogPath);

        private async Task OpenReportAsync(string path)
        {
            if (IsLocked || string.IsNullOrWhiteSpace(path)) return;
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
            catch (Exception error) { ShowPageError("打开 CSV 报告失败", error.Message + " 路径：" + path); }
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
