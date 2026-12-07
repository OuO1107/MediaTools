#nullable enable

using System;
using System.IO;
using System.Linq;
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
    public sealed partial class IngestPage : Page
    {
        private CardIngestService _service;
        private CardIngestService? _nextService;
        private string _destinationRoot = string.Empty;
        private readonly IngestTaskCoordinator _tasks = IngestTaskCoordinator.Shared;
        private readonly SettingsService _settings;
        private readonly DispatcherTimer _timer;
        private readonly IngestProgressBuffer _progress = new();
        private StudioTaskHandle? _shellTask;

        private void ReportShellProgress(IngestProgress progress)
        {
            _progress.Report(progress);
            double fraction = progress.TotalBytes > 0 ? Math.Clamp((double)progress.BytesCopied / progress.TotalBytes, 0, 1) : 0;
            double? percent = progress.Total > 0 ? progress.Phase.Contains("整理", StringComparison.Ordinal)
                ? Math.Clamp(progress.Index - 1, 0, 100) : 100.0 * (progress.Index - 1 + fraction) / progress.Total : null;
            _shellTask?.Report(percent, progress.Phase);
        }
        private CancellationTokenSource? _cancellation;
        private IngestSession? _session;
        private MediaTools.Core.Settings.SorterOptions? _sortOptions;
        private bool _updatingOptions;
        private string _preview = string.Empty;
        private string? _customDestination;
        private bool _refreshing;
        private bool _opening;
        private bool _selectingDestination;
        private bool _active;
        private bool _backgroundSorting;
        private bool IsBusy => _cancellation is not null;

        public IngestPage()
        {
            StartupTrace.Mark("IngestPage.ctor.begin");
            StartupTrace.Run("IngestPage.InitializeComponent", InitializeComponent);
            NavigationCacheMode = NavigationCacheMode.Required;
            Loaded += (_, _) => RefreshCopyOnlyLabels(this);
            _settings = ((App)Application.Current).Settings;
            _destinationRoot = _settings.Snapshot.Workspace.IngestDestinationRoot;
            _service = StartupTrace.Create("IngestPage.CardIngestService", CreateIngestService);
            StartupTrace.Run("IngestPage.RefreshOptions", RefreshOptions);
            _tasks.Changed += OnSharedTaskChanged;
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            _timer.Tick += OnTick;
            StartupTrace.Run("IngestPage.ShowPreview", ShowPreview);
            StartupTrace.Run("IngestPage.UpdateControls", UpdateControls);
            StartupTrace.Mark("IngestPage.ctor.end");
        }

        protected override void OnNavigatedTo(NavigationEventArgs args)
        {
            base.OnNavigatedTo(args);
            _active = true;
            if (!IsBusy && !_opening && !_tasks.IsMutating && _destinationRoot != _settings.Snapshot.Workspace.IngestDestinationRoot)
            {
                _destinationRoot = _settings.Snapshot.Workspace.IngestDestinationRoot;
                // 新默认只影响下一批；旧批次的续拷/校验继续使用原服务快照。
                _nextService = CreateIngestService();
            }
            if (!IsBusy && !_opening) RefreshOptions();
            if (IsBusy) _timer.Start();
            else { ShowPreview(); _ = RefreshDrivesAsync(); }
        }

        protected override void OnNavigatedFrom(NavigationEventArgs args)
        {
            _active = false;
            _timer.Stop();
            base.OnNavigatedFrom(args);
        }

        private void ShowPreview()
        {
            _preview = _customDestination ?? (_nextService ?? _service).GetDestination(DateTimeOffset.Now);
            DestinationText.Text = _preview;
            ResetDestinationButton.Visibility = _customDestination is null ? Visibility.Collapsed : Visibility.Visible;
        }

        private CardIngestService CreateIngestService() => new CardIngestService(
            destinationRoot: string.IsNullOrWhiteSpace(_destinationRoot) ? null : _destinationRoot,
            dataDirectory: _settings.FilePath is null ? null : Path.GetDirectoryName(_settings.FilePath));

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
                {
                    _customDestination = Path.GetFullPath(folder.Path);
                    ShowPreview();
                }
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
                // 只与“选择文件夹”同步目的地；不枚举来源卡、不自动开始收卡。
                _customDestination = Path.GetFullPath(folder.Path);
                ShowPreview();
                PageFeedback.IsOpen = false;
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
            bool saved = _settings.Snapshot.IngestOpenOutputFolder;
            if (IsBusy || _opening || _selectingDestination || !_settings.CanSave)
            {
                OpenAfterBox.IsChecked = saved;
                if (!_settings.CanSave)
                    ShowError("无法保存完成后打开选项", _settings.LoadError ?? "设置不可写，请在设置页检查。原选项未改变。");
                return;
            }
            try
            {
                var candidate = _settings.Snapshot;
                candidate.IngestOpenOutputFolder = OpenAfterBox.IsChecked == true;
                _settings.Save(candidate);
            }
            catch (Exception error)
            {
                OpenAfterBox.IsChecked = saved;
                ShowError("无法保存完成后打开选项", error.Message + " 原选项未改变。");
            }
        }

        private void RefreshOptions()
        {
            _updatingOptions = true;
            try
            {
                var saved = _settings.Snapshot;
                OpenAfterBox.IsChecked = saved.IngestOpenOutputFolder;
                CopyXmlBox.IsChecked = saved.IngestCopyXml;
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
                candidate.IngestCopyXml = CopyXmlBox.IsChecked == true;
                candidate.IngestCopyAndSort = CopyAndSortToggle.IsOn;
                _settings.Save(candidate);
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
            if (IsBusy || _refreshing || _opening || _selectingDestination) return;
            _refreshing = true;
            DrivesText.Text = "正在查询可移动盘…";
            UpdateControls();
            string? selected = (DriveSelector.SelectedItem as RemovableCard)?.Root;
            try
            {
                var cards = await Task.Run(CardIngestService.GetRemovableDrives);
                DriveSelector.ItemsSource = cards;
                DriveSelector.SelectedItem = cards.FirstOrDefault(card => card.Root == selected) ?? cards.FirstOrDefault();
                DrivesText.Text = cards.Count == 0 ? "未发现就绪的可移动盘。" : string.Empty;
            }
            catch (Exception error)
            {
                DrivesText.Text = "无法查询可移动盘。";
                ShowError("无法查询盘符", error.Message);
            }
            finally { _refreshing = false; UpdateControls(); }
        }

        private async void OnRefreshDrives(object sender, RoutedEventArgs args) => await RefreshDrivesAsync();
        private void OnDriveChanged(object sender, SelectionChangedEventArgs args) => UpdateControls();
        private void OnResultDirectoryChanged(object sender, SelectionChangedEventArgs args) => UpdateControls();

        private void UpdateControls()
        {
            if (StartButton is null || _settings is null) return;
            bool available = !IsBusy && !_opening && !_selectingDestination;
            StartButton.IsEnabled = available && !_refreshing && _settings.CanSave && !_tasks.IsMutating
                && DriveSelector.SelectedItem is RemovableCard;
            CopyXmlBox.IsEnabled = CopyAndSortToggle.IsEnabled = available && _settings.CanSave;
            StartButton.Visibility = IsBusy ? Visibility.Collapsed : Visibility.Visible;
            DriveSelector.IsEnabled = RefreshButton.IsEnabled = available && !_refreshing;
            PickDestinationButton.IsEnabled = ResetDestinationButton.IsEnabled = OpenDestinationButton.IsEnabled = available;
            OpenAfterBox.IsEnabled = available && _settings.CanSave;
            CancelButton.Visibility = IsBusy ? Visibility.Visible : Visibility.Collapsed;
            CancelButton.IsEnabled = IsBusy && !_cancellation!.IsCancellationRequested;
            ResultsList.IsEnabled = available;
            // 后台整理时允许打开实际文件夹。
            bool canOpen = (!IsBusy || _backgroundSorting) && !_opening && !_selectingDestination;
            ResultDirectorySelector.IsEnabled = canOpen;
            OpenFolderButton.IsEnabled = canOpen && ResultDirectorySelector.SelectedItem is string;
            LoadManifestButton.IsEnabled = available && _settings.FilePath is not null && !_tasks.IsMutating;
            bool canContinueSorting = _session?.Options.CopyAndSort == true
                && _session.Files.Any(file => file.IsCopied && !file.SortHandled);
            ContinueVerificationButton.Visibility = canContinueSorting ? Visibility.Visible : Visibility.Collapsed;
            ContinueVerificationButton.IsEnabled = available && !_tasks.IsMutating && canContinueSorting;
            CancelButtonText.Text = _backgroundSorting ? "停止后台任务" : "取消拷贝";
            GoSorterButton.IsEnabled = canOpen && _session?.CopyFinished == true
                && ResultDirectorySelector.SelectedItem is string;
        }

        private async void OnStart(object sender, RoutedEventArgs args)
        {
            if (IsBusy || _refreshing || _opening || _selectingDestination || !_settings.CanSave
                || _tasks.IsMutating || DriveSelector.SelectedItem is not RemovableCard card) return;
            if (_destinationRoot != _settings.Snapshot.Workspace.IngestDestinationRoot)
            {
                _destinationRoot = _settings.Snapshot.Workspace.IngestDestinationRoot;
                _nextService = CreateIngestService();
            }
            string? explicitDestination = _customDestination;
            string destination = explicitDestination ?? (_nextService ?? _service).GetDestination(DateTimeOffset.Now);
            if (explicitDestination is null && destination != _preview)
            {
                ShowPreview();
                ShowError("日期已变化", "已显示新的当天目的地；请核对后再点一次开始收卡。尚未枚举卡内文件。");
                return;
            }
            if (_nextService is not null) { _service = _nextService; _nextService = null; }
            bool openAfter = OpenAfterBox.IsChecked == true;
            BeginOperation("正在准备；随后枚举卡内全部文件…");
            _sortOptions = _settings.CreateSorterOptions();
            _session = null;
            ResultsList.ItemsSource = null;
            CompletionPanel.Visibility = Visibility.Collapsed;
            IdleResultsPanel.Visibility = Visibility.Collapsed;
            ResultsPanel.Visibility = Visibility.Visible;
            ResultsList.Visibility = Visibility.Collapsed;
            EmptyResultsText.Text = "正在读取本批文件清单…";
            EmptyResultsText.Visibility = Visibility.Visible;
            try
            {
                var options = new IngestOptions(CopyXmlBox.IsChecked == true, CopyAndSortToggle.IsOn);
                _session = await _tasks.MutateAsync(() => _service.StartAsync(card.Root, destination,
                    ReportShellProgress, _cancellation!.Token, explicitDestination, options), _cancellation!.Token);
                await CompleteCopyAsync(openAfter);
            }
            catch (Exception error)
            {
                EmptyResultsText.Text = "未取得本批文件清单。";
                StatusText.Text = "收卡调用失败。";
                ShowError("收卡调用失败", error.Message + " 请保留源卡，核对目的地。此次未取得完整结果。");
            }
            finally { EndOperation(); }
        }

        private async void OnRetry(object sender, RoutedEventArgs args)
        {
            if (IsBusy || _opening || _selectingDestination || _session is null || sender is not Button button
                || button.Tag is not IngestFileRow row || !row.File.CanRetry) return;
            string destination = _session.ExplicitDestination ?? _service.GetDestination(DateTimeOffset.Now);
            bool destinationChanged = destination != _preview;
            _customDestination = _session.ExplicitDestination;
            ShowPreview();
            if (destinationChanged)
            {
                if (_session.ExplicitDestination is null)
                    ShowError("日期已变化", "重拷将使用上方新的当天目的地；请核对后再点此项重拷。");
                else
                    ShowError("重拷目的地已还原", "此项重拷使用原批次的自定义目的地；已在上方显示，请核对后再点此项重拷。");
                return;
            }
            bool openAfter = OpenAfterBox.IsChecked == true;
            BeginOperation("正在逐项补拷；同路径目标不覆盖…");
            try
            {
                await _tasks.MutateAsync(async () =>
                {
                    await _service.RetryAsync(_session, row.File, ReportShellProgress, _cancellation!.Token);
                    return true;
                }, _cancellation!.Token);
                await CompleteCopyAsync(openAfter);
            }
            catch (Exception error) { ShowError("重拷失败", error.Message); }
            finally { EndOperation(); }
        }

        private async Task CompleteCopyAsync(bool openAfter)
        {
            // 取消批次中已发布的文件也参与后续手动整理/撤销的位置对账。
            if (_session is not null) _tasks.Register(_service, _session);
            ShowResult();
            bool cancelled = _cancellation!.IsCancellationRequested;
            if (_session is null || cancelled) return;
            if (!_session.Options.CopyAndSort)
            {
                await AutoOpenCopiedDirectoriesAsync(openAfter);
                return;
            }
            // 拷贝结束即可打开；后台只处理本轮后缀整理。
            _cancellation.Dispose();
            _cancellation = new CancellationTokenSource();
            _backgroundSorting = true;
            VerificationSummaryText.Text = "按后缀整理中";
            VerificationStatusText.Text = "照片和视频按后缀整理；可切页或打开文件夹。本批不提供撤销。";
            _progress.Take();
            OperationProgress.Visibility = Visibility.Collapsed;
            VerificationProgress.Visibility = Visibility.Visible;
            VerificationProgress.Value = 0;
            VerificationProgress.IsIndeterminate = true;
            UpdateControls();
            Task sorting = CompleteBackgroundAsync();
            try { await AutoOpenCopiedDirectoriesAsync(openAfter); }
            finally { await sorting; ShowResult(); }
        }

        private async Task CompleteBackgroundAsync()
        {
            if (_session is null) return;
            try
            {
                await new IngestBatchProcessor(_service, _tasks).CompleteAsync(_session,
                    _sortOptions ?? _settings.CreateSorterOptions(), ReportShellProgress, _cancellation!.Token, _settings);
            }
            catch (Exception error)
            {
                _session.VerificationState = IngestVerificationState.Skipped;
                _session.SortStatus = error is OperationCanceledException
                    ? "整理已停止；已拷入文件保留，可继续整理。" : "整理未完成：" + error.Message;
                await _service.PersistAsync(_session);
            }
        }

        private async Task AutoOpenCopiedDirectoriesAsync(bool openAfter)
        {
            // 自动打开只看文件拷入结果。
            if (!openAfter || _session?.AllCopied != true) return;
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
            if (IsBusy || _opening || _selectingDestination || _session is null) return;
            BeginOperation("正在继续本轮后缀整理；已拷入文件可打开使用。");
            _backgroundSorting = true;
            VerificationSummaryText.Text = "按后缀整理中";
            VerificationStatusText.Text = "正在按后缀继续整理本轮文件。";
            OperationProgress.Visibility = Visibility.Collapsed;
            VerificationProgress.Visibility = Visibility.Visible;
            VerificationProgress.Value = 0;
            VerificationProgress.IsIndeterminate = true;
            UpdateControls();
            try { await CompleteBackgroundAsync(); ShowResult(); }
            catch (Exception error) { ShowError("整理未完成", error.Message); }
            finally { EndOperation(); }
        }

        private async void OnLoadManifest(object sender, RoutedEventArgs args)
        {
            if (IsBusy || _opening || _selectingDestination) return;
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
                _sortOptions = _settings.CreateSorterOptions();
                _tasks.Register(_service, loaded);
                IdleResultsPanel.Visibility = Visibility.Collapsed;
                ShowResult();
            }
            catch (Exception error) { ShowError("读取上次收卡结果失败", error.Message + " 记账数据保存在应用数据目录，素材未改动。"); }
            finally { _selectingDestination = false; UpdateControls(); }
        }

        private void BeginOperation(string message)
        {
            _shellTask = MainWindow.ActiveShell?.Tasks.Begin("ingest", "收卡台");
            _progress.Take();
            _cancellation = new CancellationTokenSource();
            PageFeedback.IsOpen = false;
            StatusText.Text = message;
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
            _shellTask?.Dispose(); _shellTask = null;
            _timer.Stop();
            _cancellation?.Dispose();
            _cancellation = null;
            _backgroundSorting = false;
            _progress.Take();
            OperationProgress.Visibility = Visibility.Collapsed;
            VerificationProgress.Visibility = Visibility.Collapsed;
            UpdateControls();
        }

        private void OnTick(object? sender, object args)
        {
            if (!IsBusy)
            {
                // 只算日期字符串；不会接触源卡目录或文件。
                return;
            }
            IngestProgress? progress = _progress.Take();
            if (progress is null || _cancellation!.IsCancellationRequested) return;
            double fraction = progress.TotalBytes > 0 ? Math.Clamp((double)progress.BytesCopied / progress.TotalBytes, 0, 1) : 0;
            bool sorting = progress.Phase.Contains("整理", StringComparison.Ordinal);
            var bar = _backgroundSorting ? VerificationProgress : OperationProgress;
            bar.IsIndeterminate = progress.Total == 0;
            if (progress.Total > 0) bar.Value = sorting ? Math.Clamp(progress.Index - 1, 0, 100)
                : 100.0 * (progress.Index - 1 + fraction) / progress.Total;
            string message = progress.Total == 0 ? progress.Phase : sorting
                ? $"{Math.Clamp(progress.Index - 1, 0, 100)}% · {progress.Phase}\n{progress.RelativePath}"
                : $"第 {progress.Index}／共 {progress.Total} 个 · {progress.Phase}\n{progress.RelativePath}";
            if (_backgroundSorting)
            {
                VerificationStatusText.Text = "整理进行中：" + message;
                if (_session is not null)
                {
                    SortSummaryText.Text = _session.SortStatus;
                    VerificationSummaryText.Text = "按后缀整理中；未进行校验";
                }
            }
            else { StatusText.Text = message; DestinationText.Text = progress.Directory; }
        }

        private void OnCancel(object sender, RoutedEventArgs args)
        {
            _cancellation?.Cancel();
            if (_backgroundSorting) VerificationStatusText.Text = "正在停止整理并保存结果；已拷入文件保留。";
            else StatusText.Text = "正在取消拷贝并清理临时文件、保存清单；已拷贝项保留，源卡不改动。";
            UpdateControls();
        }

        private void ShowResult()
        {
            if (_session is null) return;
            IngestSession session = _session;
            var badFiles = session.Files.Where(file => !file.IsCopied || file.State == IngestState.Corrupt
                || file.Error.Length > 0 || file.SortError.Length > 0)
                .Select(file => new IngestFileRow(file)).ToList();
            ResultsList.ItemsSource = badFiles;
            ResultsPanel.Visibility = badFiles.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            ResultsList.Visibility = badFiles.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyResultsText.Visibility = Visibility.Collapsed;
            int copied = session.Files.Count(file => file.IsCopied);
            int totalFiles = session.Files.Count(file => !file.IsDirectory);
            int bad = session.Files.Count(file => file.State == IngestState.Corrupt);
            int failedCopy = session.Files.Count(file => file.State is IngestState.Failed or IngestState.Unsupported or IngestState.Conflict or IngestState.Cancelled);
            CopySummaryText.Text = $"拷贝：{(session.AllCopied ? "完成" : session.CopyFinished ? "已结束，存在未拷入项" : "未完成")}（{copied}／{totalFiles} 个文件，共 {session.Files.Where(file => file.IsCopied).Sum(file => file.SourceSize):N0} 字节）"
                + (!session.EnumerationComplete ? "\n枚举不完整，文件数不是卡内全部数量。" : string.Empty)
                + (failedCopy > 0 ? $"\n未拷入／需人工处理 {failedCopy} 项；同名文件不覆盖。" : string.Empty);
            SortSummaryText.Text = session.SortStatus;
            VerificationSummaryText.Text = "未进行校验；拷贝完成即可使用。";
            VerificationStatusText.Text = "照片和视频仅按后缀分类；本轮新批次不提供撤销。";
            ManifestText.Text = session.SkippedSummary;
            string? selected = ResultDirectorySelector.SelectedItem as string;
            ResultDirectorySelector.ItemsSource = session.Directories.ToArray();
            ResultDirectorySelector.SelectedItem = session.Directories.Contains(selected ?? string.Empty)
                ? selected : session.Directories.LastOrDefault();
            CompletionPanel.Visibility = Visibility.Visible;
            StatusText.Text = session.AllCopied
                ? "拷贝完成，文件现在可用；可切页或打开文件夹。"
                : "拷贝未全部完成，请核对逐文件结果和清单；失败项可逐个补拷。";
            string error = session.Error + (session.ManifestError.Length > 0 ? "\n" + session.ManifestError : string.Empty)
                + (session.SortProjectionError.Length > 0 ? "\n整理结果：" + session.SortProjectionError : string.Empty);
            if (!string.IsNullOrWhiteSpace(error)) ShowError("收卡存在未完成事项", error);
        }

        private async void OnOpenDestination(object sender, RoutedEventArgs args)
        {
            if (IsBusy || _opening || _selectingDestination) return;
            await OpenDirectoryAsync(DestinationText.Text, prepareDestination: true);
        }

        private async void OnOpenFolder(object sender, RoutedEventArgs args)
        {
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
                    directory = await Task.Run(() => _service.PrepareDestinationDirectory(directory, isCustom, sourceRoot));
                StorageFolder folder = await StorageFolder.GetFolderFromPathAsync(directory);
                if (!await Launcher.LaunchFolderAsync(folder)) ShowError("打开文件夹失败", "系统未打开资源管理器。请复制文件夹路径手动打开：" + directory);
            }
            catch (Exception error) { ShowError("打开文件夹失败", error.Message + "\n" + directory); }
            finally { _opening = alreadyOpening; UpdateControls(); }
        }

        private void OnGoSorter(object sender, RoutedEventArgs args)
        {
            if ((IsBusy && !_backgroundSorting) || _opening || _selectingDestination || _session?.CopyFinished != true
                || ResultDirectorySelector.SelectedItem is not string directory) return;
            try
            {
                // 参数交给缓存整理页更新当前 _root；不是仅写 LastRoot 设置。
                if (!Frame.Navigate(typeof(SorterPage), directory)) ShowError("无法去整理", "导航失败，当前目标未切换。");
            }
            catch (Exception error) { ShowError("无法去整理", error.Message); }
        }

        // 在允许修改的页面代码内更新既有静态提示，避免保留已停用的校验/撤销承诺。
        private static void RefreshCopyOnlyLabels(DependencyObject element)
        {
            if (element is TextBlock text)
            {
                if (text.Text.StartsWith("原名平铺拷入，同名不覆盖；", StringComparison.Ordinal))
                    text.Text = "原名平铺拷入，同名不覆盖；缩略图 JPG 和系统文件自动跳过。拷完即可打开或离页；启用整理时，照片和视频只按后缀归类。本批不进行校验、不提供撤销。";
                else if (text.Text == "校验坏文件") text.Text = "未完成项目";
                else if (text.Text == "继续校验") text.Text = "继续整理";
            }
            if (element is FrameworkElement named)
            {
                if (named.Name == "StartButton") AutomationProperties.SetName(named, "开始拷入本轮文件；拷完按选项按后缀整理");
                else if (named.Name == "VerificationProgress") AutomationProperties.SetName(named, "后台后缀整理进度");
                else if (named.Name == "ContinueVerificationButton") AutomationProperties.SetName(named, "继续本轮后缀整理");
                else if (named.Name == "ResultsList") AutomationProperties.SetName(named, "未完成文件与逐项补拷操作");
            }
            for (int index = 0; index < VisualTreeHelper.GetChildrenCount(element); index++)
                RefreshCopyOnlyLabels(VisualTreeHelper.GetChild(element, index));
        }

        private void ShowError(string title, string message)
        {
            PageFeedback.Title = title;
            PageFeedback.Message = message;
            PageFeedback.IsOpen = true;
        }
    }

    public sealed class IngestFileRow
    {
        internal IngestFile File { get; }
        internal IngestFileRow(IngestFile file) { File = file; }
        public string RelativePath => File.RelativePath;
        public string Destination => File.Destination;
        public string ResultText => File.ResultText;
        public string FailureText => File.ResultText + "：" + (File.SortError.Length > 0 ? File.SortError : File.Error);
        public Visibility FailureVisibility => File.Error.Length > 0 || File.SortError.Length > 0 || !File.IsCopied
            ? Visibility.Visible : Visibility.Collapsed;
        public Visibility RetryVisibility => File.CanRetry ? Visibility.Visible : Visibility.Collapsed;
    }
}
