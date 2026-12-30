#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core;
using MediaTools.Core.Platform;
using MediaTools.Modules.Lut;
using MediaTools.Services.Lut;
using MediaTools.WinUI.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.Windows.Storage.Pickers;
using global::Windows.ApplicationModel.DataTransfer;
using global::Windows.Storage;

namespace MediaTools.WinUI.Pages
{
    public sealed partial class LutSplitPage : Page, IStudioShellAction, IStudioShellAware
    {
        private IStudioShellHost? _shell;
        private IStudioShellHost? Shell => _shell ?? StudioShell.Current;
        void IStudioShellAware.SetShellHost(IStudioShellHost? host) => _shell = host;
        bool IStudioShellAction.TryInvokeShellAction(string actionId)
        {
            if (actionId != StudioShellActions.ToggleSlog3Base) return false;
            ToggleSlog3BaseFromShell();
            return true;
        }
        private double _videoFps = 25;
        private int _videoWidth;
        private int _videoHeight;
        private long VideoStepMilliseconds => (long)Math.Ceiling(1000 / _videoFps);
        // 扩展名表只留一份：服务层 LutDropClassifier（拖放、选择器、测试共用同一张表）。
        private static readonly string[] ImageExtensions = LutDropClassifier.ImageExtensions;
        private static readonly string[] VideoExtensions = LutDropClassifier.VideoExtensions;
        private readonly SettingsService _settings;
        private readonly DispatcherTimer _previewTimer;
        private CancellationToken Shutdown { get; set; }
        private CancellationTokenSource? _lutLoad;
        private CancellationTokenSource? _operation;
        private CancellationTokenSource? _previewOperation;
        private CancellationTokenSource? _previewDebounce;
        private CancellationTokenSource? _playbackOperation;
        private CancellationTokenSource? _probeOperation;
        private ToolStatus? _ffmpeg;
        private bool _ready;
        private bool _active;
        private bool _selecting;
        private bool _lutReady;
        private int _lutVersion;
        private long _navigationVersion;
        private bool _loadingLut;
        private bool _previewPending;
        // 预览失败文案：状态栏唯一写者 UpdatePreviewVisibility() 读它，失败后状态条不会闪一下就消失。
        private string _previewFailure = string.Empty;
        private bool _videoReady;
        private bool _videoHasAudio;
        private bool _playing;
        private LutAudioPreview? _audioPreview;
        private MpvSoftwarePlayer? _mpvPlayer;
        private Task _activePlaybackTask = Task.CompletedTask;
        private LutBufferPool? _playbackPool;
        private bool _updatingPosition;
        private bool _scrubbingPosition;
        private bool _resumePlaybackAfterScrub;
        private bool _backendFlyoutOpen;
        private long _previewVersion;
        private long _referenceVersion;
        private long _positionMilliseconds;
        private long _durationMilliseconds;
        private string _inputPath = string.Empty;
        private string _imagePath = string.Empty;
        private string _videoPath = string.Empty;
        private string _previewBackend = "mpv";
        private bool _mpvPrewarmed;
        private bool _previewBackendStatusError;
        private int _exportDecimalPlaces = 9;
        private bool _syncingExportOptions;

        private bool IsLocked => Shutdown.IsCancellationRequested || _selecting || _loadingLut || _operation is not null;
        private bool IsBuiltInSlog3Active => BuiltInLuts.IsBuiltInCubePath(_inputPath, BuiltInLutDirectory());
        private bool HasReference => _imagePath.Length > 0 || _videoPath.Length > 0;
        private ToggleButton SelectedModeButton => OriginalModeButton.IsChecked == true ? OriginalModeButton
            : LightModeButton.IsChecked == true ? LightModeButton : RebuildModeButton.IsChecked == true ? RebuildModeButton : ColorModeButton;
        private string Mode => SelectedModeButton.Tag as string ?? "color";

        public LutSplitPage()
        {
            StartupTrace.Run("Lut.InitializeComponent", InitializeComponent);
            UiErrorBlackBox.Attach(this, "分离 LUT");
            LutVersionBadgeText.Text = StudioVersionLabel.Compact(StudioUpdateCoordinator.CurrentVersion);
            HeaderActions.VerticalAlignment = VerticalAlignment.Center;
            ComparisonPanel.CornerRadius = new CornerRadius(8);
            _settings = ((App)Application.Current).Settings;
            NavigationCacheMode = NavigationCacheMode.Required;
            _previewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
            _previewTimer.Tick += OnPreviewTick;
            _ready = true;
            ActualThemeChanged += (_, _) =>
            {
                UpdateSlog3BaseVisual();
                ApplyPreviewBackendStatusBrush();
            };
            StartupTrace.Run("Lut.ConfigureStudioInteractions", ConfigureStudioInteractions);
            StartupTrace.Run("Lut.UpdateParameterText", UpdateParameterText);
            StartupTrace.Run("Lut.UpdateControls", UpdateControls);
        }

        private static void CancelAndClear(ref CancellationTokenSource? slot)
        {
            CancellationTokenSource? cts = slot;
            slot = null;
            if (cts is null) return;
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        protected override async void OnNavigatedTo(NavigationEventArgs args)
        {
            base.OnNavigatedTo(args);
            try
            {
            Shutdown = Shell?.Tasks.Shutdown ?? CancellationToken.None;
            if (Shutdown.IsCancellationRequested) return;
            _active = true;
            PrewarmMpvRuntime();
            _compare.Enter();

            long navigation = ++_navigationVersion;
            if (!_settings.Snapshot.GpuAccelerationEnabled && _frameRenderer is { } previous)
            {
                _frameRenderer = null;
                await previous.DisposeAsync();
                if (!_active || navigation != _navigationVersion || Shutdown.IsCancellationRequested) return;
            }
            bool restoreReference = _videoPath.Length > 0 && !_videoReady;
            if (_inputPath.Length == 0 && !HasReference)
            {
                var recent = _settings.Snapshot.Workspace;
                bool Allowed(string path) => !AppPaths.IsTestIsolationEnabled || AppPaths.IsPathWithinTestRoot(path);
                if (!string.IsNullOrWhiteSpace(recent.LutFolder) && Allowed(recent.LutFolder) && Directory.Exists(recent.LutFolder))
                {
                    _lutLibraryFolder = recent.LutFolder;
                    if (!await RefreshSiblingCubesAsync(string.Empty)) return;
                }
                if (Allowed(recent.LutPath) && File.Exists(recent.LutPath))
                {
                    await LoadLutAsync(recent.LutPath);
                    // 坏 LUT 需要马上允许重选，不能再用参考视频探测锁住选择器或盖掉错误。
                    if (!_lutReady) return;
                }
                else if (!string.IsNullOrWhiteSpace(recent.LutPath)) ShowError("上次 LUT 不可用", "文件已移动或磁盘离线，请重新选择 LUT。");
                if (!_active || navigation != _navigationVersion || Shutdown.IsCancellationRequested) return;
                if (Allowed(recent.ReferencePath) && File.Exists(recent.ReferencePath)) await OpenReferenceAsync(recent.ReferencePath);
                else if (!string.IsNullOrWhiteSpace(recent.ReferencePath)) ShowError("上次参考素材不可用", "文件已移动或磁盘离线，请重新选择参考素材。");
            }
            else if (_inputPath.Length > 0 && !_lutReady)
            {
                // 离页已归还色表。重入时重读同一路径，保留当前显示模式。
                await LoadLutAsync(_inputPath, restoring: true);
                if (!_active || navigation != _navigationVersion || Shutdown.IsCancellationRequested) return;
            }
            if (restoreReference && (!_selecting || _probeOperation?.IsCancellationRequested == true))
            {
                _selecting = true;
                try { await OpenVideoAsync(); }
                catch (OperationCanceledException) { return; }
                catch (Exception error) { ShowError("视频打开失败", error.Message); }
                finally { if (navigation == _navigationVersion) _selecting = false; }
            }
            if (_active && HasReference) QueuePreview();
            UpdateControls();
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (Exception error)
            {
                MediaTools.Core.Logging.AppLog.Error("LUT", "进入分离 LUT 页异常", error);
                UiErrorBlackBox.Record("分离 LUT", error, "OnNavigatedTo");
                if (_active) ShowError("页面加载失败", error.Message);
            }
        }

        protected override void OnNavigatedFrom(NavigationEventArgs args)
        {
            LeaveStudioPage();
            base.OnNavigatedFrom(args);
        }

        private void SetPreviewBackendStatus(string text, bool isError)
        {
            _previewBackendStatusError = isError;
            if (PreviewBackendStatusText is null) return;
            PreviewBackendStatusText.Text = text;
            ApplyPreviewBackendStatusBrush();
        }

        private void ApplyPreviewBackendStatusBrush()
        {
            if (PreviewBackendStatusText is null) return;
            PreviewBackendStatusText.Foreground = StudioMotion.Brush(
                PreviewBackendStatusText,
                _previewBackendStatusError ? "StudioErrorBrush" : "StudioTextTertiaryBrush");
        }

        private void PrewarmMpvRuntime()
        {
            if (_mpvPrewarmed) return;
            _mpvPrewarmed = true;
            string? path = ToolPathSettings.ResolveMpvPath(_settings.Snapshot);
            bool ready = MpvRuntimeProbe.TryLoad(path, out string reason);
            SetPreviewBackendStatus(
                ready ? "MPV 已预热 · 同进程" : "MPV 不可用 · 将自动回退 FFmpeg",
                isError: !ready);
            SyncPreviewBackendUi();
            MediaTools.Core.Logging.AppLog.Info("LUT.MPV", $"预热：ready={ready} path={path ?? "<none>"} reason={reason}");
        }

        private void SyncPreviewBackendUi()
        {
            if (PreviewBackendBox is null) return;
            bool isMpv = string.Equals(_previewBackend, "mpv", StringComparison.OrdinalIgnoreCase);
            PreviewBackendBox.Content = isMpv ? "MPV（同进程）" : "FFmpeg";
            if (PreviewBackendMpvItem is not null) PreviewBackendMpvItem.IsChecked = isMpv;
            if (PreviewBackendFfmpegItem is not null) PreviewBackendFfmpegItem.IsChecked = !isMpv;
        }

        private void OnPreviewBackendFlyoutOpened(object sender, object args) => _backendFlyoutOpen = true;
        private void OnPreviewBackendFlyoutClosed(object sender, object args) => _backendFlyoutOpen = false;

        private async void OnPreviewBackendMenuClick(object sender, RoutedEventArgs args)
        {
            if (_settings is null || PreviewBackendBox is null) return;
            if (sender is not FrameworkElement { Tag: string tag }) return;
            bool wasPlaying = _playing;
            if (string.Equals(_previewBackend, tag, StringComparison.OrdinalIgnoreCase))
            {
                SyncPreviewBackendUi();
                return;
            }
            if (wasPlaying) PauseVideo(queuePreview: false, keepMpvAlive: tag == "mpv");
            _previewBackend = tag;
            if (_previewBackend == "mpv")
            {
                if (!await MediaToolPrompt.EnsureAsync(XamlRoot, _settings, "mpv"))
                    _previewBackend = "ffmpeg";
                bool ready = MpvRuntimeProbe.TryLoad(ToolPathSettings.ResolveMpvPath(_settings.Snapshot), out string reason);
                bool mpvActive = ready && _previewBackend == "mpv";
                SetPreviewBackendStatus(
                    mpvActive ? "MPV 已加载 · 同进程" : "MPV 不可用 · 已回退 FFmpeg",
                    isError: !mpvActive);
                if (!ready) _previewBackend = "ffmpeg";
            }
            else
            {
                DisposeMpvPlayer();
                bool ffmpegReady = await MediaToolPrompt.EnsureAsync(XamlRoot, _settings, "ffmpeg");
                SetPreviewBackendStatus(
                    ffmpegReady ? "FFmpeg · 外部解码进程" : "未下载 ffmpeg · 请前往设置下载",
                    isError: !ffmpegReady);
            }
            SyncPreviewBackendUi();
            if (_active && HasReference)
            {
                if (wasPlaying && _videoReady) StartPlayback(restartFromBeginningAtEnd: false);
                else QueuePreview();
            }
        }

        private void UpdateControls()
        {
            string mode = Mode;

            bool colorActive = mode is "color" or "rebuild";
            bool lightActive = mode is "light" or "rebuild";
            bool protectActive = mode is "color" or "light" or "rebuild";
            bool slogActive = mode is "color" or "rebuild";

            PickLutButton.IsEnabled = !IsLocked;
            PickLutFolderButton.IsEnabled = !IsLocked && !AppPaths.IsTestIsolationEnabled;
            // 浮层方向键盲刷预览期间保持触发钮启用，避免 WinUI 禁用宿主按钮时自动收起 Flyout。
            LutSwitcherButton.IsEnabled = _flyoutOpen || !IsLocked;
            PrevCubeButton.IsEnabled = NextCubeButton.IsEnabled = !IsLocked && _siblingCubes.Count >= 2;
            Slog3BaseToggle.IsEnabled = !IsLocked && !IsBuiltInSlog3Active;
            UpdateSlog3BaseVisual();
            LutDropZone.AllowDrop = PageRoot.AllowDrop = !IsLocked;
            foreach (ToggleButton button in new[] { ColorModeButton, LightModeButton, OriginalModeButton, RebuildModeButton })
                button.IsEnabled = !IsLocked;
            ColorSlider.IsEnabled = !IsLocked && colorActive;
            LightSlider.IsEnabled = !IsLocked && lightActive;
            ProtectSlider.IsEnabled = !IsLocked && protectActive;
            SlogBox.IsEnabled = !IsLocked && slogActive;
            ResetButton.IsEnabled = !IsLocked;
            PickImageButton.IsEnabled = !IsLocked;
            ZoomToggleButton.IsEnabled = !IsLocked && HasReference;
            SideBySideButton.IsEnabled = !IsLocked && HasReference;
            HoldOriginalButton.IsEnabled = !IsLocked && HasReference;
            CompareButton.IsEnabled = !IsLocked && HasReference;
            RefreshButton.IsEnabled = !IsLocked && (_lutReady || _slog3BaseEnabled) && HasReference;
            ExportSizeBox.IsEnabled = ExportCustomSizeBox.IsEnabled = ExportInterpolationBox.IsEnabled = !IsLocked;
            ExportPrecision6Button.IsEnabled = ExportPrecision9Button.IsEnabled = ExportPrecision15Button.IsEnabled = !IsLocked;
            bool exportSpecValid = TryBuildExportOptions(out _, out _);
            ExportButton.IsEnabled = ExportAllButton.IsEnabled = !IsLocked && _lutReady && exportSpecValid;
            GoSettingsButton.IsEnabled = !IsLocked;
            PlayPauseButton.IsEnabled = !IsLocked && _videoReady;
            PreviousFrameButton.IsEnabled = !IsLocked && _videoReady;
            NextFrameButton.IsEnabled = !IsLocked && _videoReady;
            PositionSlider.IsEnabled = !IsLocked && _videoReady;
            UpdateChannelStates();
            if (_active && !IsLocked && _previewPending && _previewOperation is null
                && _previewDebounce is null && !_previewTimer.IsEnabled) _previewTimer.Start();
        }

        private async void OnPickLut(object sender, RoutedEventArgs args)
        {
            if (IsLocked) return;
            string? path = await PickFileAsync(new[] { ".cube" }, _settings.Snapshot.Workspace.LutPath);
            if (path is not null && _active) await LoadLutAsync(path);
        }

        private async Task LoadLutAsync(string path, bool restoring = false, bool fromFlyoutPreview = false,
            (ToggleButton Mode, bool Slog3)? audition = null)
        {
            if (AppPaths.IsTestIsolationEnabled && !AppPaths.IsPathWithinTestRoot(path))
            {
                ShowError("LUT 不在测试隔离区", "隔离模式只允许读取本项目 TestRoot 内的测试 LUT。");
                return;
            }
            if (!_active || Shutdown.IsCancellationRequested) return;
            int version = ++_lutVersion;
            using var source = CancellationTokenSource.CreateLinkedTokenSource(Shutdown);
            CancelAndClear(ref _lutLoad);
            _lutLoad = source;
            _loadingLut = true;
            UpdateControls();
            PauseVideo();
            InvalidatePreview();
            PageFeedback.IsOpen = false;
            DetailsText.Text = StatusText.Text = string.Empty;
            _inputPath = path;
            bool isBuiltIn = BuiltInLuts.IsBuiltInCubePath(path, BuiltInLutDirectory());
            bool disabledPreSlog3 = false;
            if (isBuiltIn && _slog3BaseEnabled)
            {
                _slog3BaseEnabled = false;
                disabledPreSlog3 = true;
            }
            bool switchedToOriginal = false;
            if (isBuiltIn && !restoring && Mode == "color")
            {
                // 内置 Sony S-Log3 官方还原 LUT 核心是 Rec.709 影调曲线，若停留在「只保留颜色」会剥离明暗曲线导致画面依然发灰。
                foreach (ToggleButton button in new[] { ColorModeButton, LightModeButton, OriginalModeButton, RebuildModeButton })
                    button.IsChecked = button == OriginalModeButton;
                switchedToOriginal = true;
            }
            if (!restoring && !fromFlyoutPreview)
            {
                if (switchedToOriginal && disabledPreSlog3)
                    Shell?.ShowToast("已切至「原始效果」完整还原 S-Log3，并自动锁定前置还原防止双重叠加");
                else if (switchedToOriginal)
                    Shell?.ShowToast("已切至「原始效果」以完整呈现 S-Log3 影调与色彩还原");
                else if (disabledPreSlog3)
                    Shell?.ShowToast("已载入内置 S-Log3 还原 LUT，自动锁定前置还原防止双重叠加");
            }
            LutPathText.Text = BuiltInLuts.FormatDisplayName(path, BuiltInLutDirectory());
            ToolTipService.SetToolTip(LutPathText, path);
            UpdateSlog3BaseVisual();
            _lutReady = false;
            _cachedCube = null;
            LutHeaderGridSize.Visibility = Visibility.Collapsed;
            if (!fromFlyoutPreview) ClearPreview();
            LutInfoText.Text = "正在校验…";
            try
            {
                using var shellTask = Shell?.Tasks.Begin("lut", "校验 LUT", showInTitleBar: false);
                CubeLut cube = await Task.Run(() => CubeLut.Load(path, source.Token), source.Token);
                source.Token.ThrowIfCancellationRequested();
                if (version != _lutVersion || !_active) return;
                _cachedCube = cube;
                _lutReady = true;
                CacheLutGridSize(path, cube.Size);
                if (audition is { } previous)
                {
                    SelectMode(previous.Mode);
                    _slog3BaseEnabled = previous.Slog3 && !isBuiltIn;
                    UpdateSlog3BaseVisual();
                }
                if (!restoring)
                {
                    if (!fromFlyoutPreview) RememberMedia(lut: path);
                    if (_compare.Mode == "original") _compare.Select("wipe");
                    SyncCompareButtons();
                }
                string domain = FormattableString.Invariant($"DOMAIN {cube.DomainMin.X} {cube.DomainMin.Y} {cube.DomainMin.Z} → {cube.DomainMax.X} {cube.DomainMax.Y} {cube.DomainMax.Z}");
                MediaTools.Core.Logging.AppLog.Info("LUT", $"cube解析成功 路径={path} LUT_3D_SIZE={cube.Size} domain={domain}");
                LutInfoText.Text = $"{cube.Size}×{cube.Size}×{cube.Size} · {domain}";
                LutHeaderGridSizeText.Text = $"{cube.Size}³";
                LutHeaderGridSize.Visibility = Visibility.Visible;
                StatusText.Text = isBuiltIn ? "内置 Sony 官方还原 LUT 已加载。" : "LUT 已加载。";
                if (fromFlyoutPreview) UpdateLutHeaderIndexOnly(path);
                else if (!await RefreshSiblingCubesAsync(path)) return;
                UpdateParameterText();
                QueuePreview();
            }
            catch (OperationCanceledException) when (source.IsCancellationRequested || Shutdown.IsCancellationRequested) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
                or ArgumentException or FormatException or OverflowException or InvalidOperationException or NotSupportedException)
            {
                if (version != _lutVersion || !_active || source.IsCancellationRequested) return;
                _lutReady = false;
                _inputPath = string.Empty;
                _cachedCube = null;
                _compare.Select("original");
                SyncCompareButtons();
                StatusText.Text = "LUT 解析失败，请重新选择。";
                UpdateParameterText();
                if (HasReference) QueuePreview();
                LutInfoText.Text = "LUT 未加载";
                MediaTools.Core.Logging.AppLog.Warn("LUT", $"cube解析失败 路径={path} 原因={error.Message}", error);
                ShowError("LUT 解析失败", error.Message);
            }
            finally
            {
                if (ReferenceEquals(_lutLoad, source))
                {
                    _lutLoad = null;
                    _loadingLut = false;
                    UpdateControls();
                }
            }
        }

        // ——— #4 拖放：整页、预览区、LUT 卡片三个靶子共用同一套分派逻辑 ———

        /// <summary>拖放悬停：必须就地 Handled，否则会冒泡到 MainWindow.ShellRoot 弹「请拖入一个文件夹」。</summary>
        private void OnPageDragOver(object sender, DragEventArgs args)
        {
            args.Handled = true;
            bool accept = !IsLocked && args.DataView.Contains(StandardDataFormats.StorageItems);
            args.AcceptedOperation = accept ? DataPackageOperation.Copy : DataPackageOperation.None;
            args.DragUIOverride.Caption = IsLocked ? string.Empty : "松手即加载：.cube / LUT 文件夹 / 视频 / 图片";
            args.DragUIOverride.IsCaptionVisible = !IsLocked;
            HighlightDropTarget(accept);
        }

        private void OnViewportDragOver(object sender, DragEventArgs args) => OnPageDragOver(sender, args);

        private void OnLutDragOver(object sender, DragEventArgs args) => OnPageDragOver(sender, args);

        private void OnPageDragLeave(object sender, DragEventArgs args)
        {
            args.Handled = true;
            HighlightDropTarget(false);
        }

        /// <summary>LUT 卡片命中拖放时也走同一套分派（旧实现只认单个 .cube，拖视频会报错）。</summary>
        private void OnLutDrop(object sender, DragEventArgs args) => OnPageDrop(sender, args);

        private void HighlightDropTarget(bool active)
        {
            if (!_ready) return;
            if (active)
            {
                LutDropZone.BorderBrush = StudioMotion.Brush(LutDropZone, "StudioAccentBrush");
                LutDropZone.BorderThickness = new Thickness(2);
            }
            else
            {
                // 清掉本地值，让 XAML 里的 ThemeResource 继续跟随主题切换。
                LutDropZone.ClearValue(Border.BorderBrushProperty);
                LutDropZone.ClearValue(Border.BorderThicknessProperty);
            }
        }

        /// <summary>一次拖入 .cube / 视频 / 图片：先装 LUT 再装参考素材，其余文件计数忽略而不报错。</summary>
        private async void OnPageDrop(object sender, DragEventArgs args)
        {
            args.Handled = true;   // 关键：就地吃掉，绝不让壳层接管
            HighlightDropTarget(false);
            if (IsLocked) return;
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled && !args.DataView.Contains(StandardDataFormats.StorageItems))
            {
                ShowError("只接受本机隔离样本", "请从 TestRoot 拖入离线 LUT 和参考图样本。");
                return;
            }
            if (!args.DataView.Contains(StandardDataFormats.StorageItems))
            {
                if (args.DataView.Contains(StandardDataFormats.Bitmap))
                    ShowError("请先存成本地文件", "从浏览器直接拖入的图片数据无法读取，请先把图片另存为本地文件再拖进来。");
                return;
            }
            var deferral = args.GetDeferral();
            LutDropPlan? plan = null;
            string? droppedFolder = null;
            int count = 0;
            _selecting = true;
            UpdateControls();
            try
            {
                var items = await args.DataView.GetStorageItemsAsync();
                var paths = new List<string>();
                foreach (var item in items)
                {
                    MediaTools.Core.Logging.AppLog.Info("LUT", $"拖放接收 路径={item.Path} 类型={(item is StorageFile ? Path.GetExtension(item.Path) : "文件夹")} 总数={items.Count}");
                    if (item is StorageFile file && file.Path.Length > 0) paths.Add(file.Path);
                    else if (item is StorageFolder folder && droppedFolder is null && folder.Path.Length > 0) droppedFolder = folder.Path;
                }
                count = items.Count;
                if (paths.Count == 0 && droppedFolder is null)
                {
                    ShowError("无法使用拖入内容", "请拖入本地 .cube 文件、LUT 文件夹或参考视频/图片。");
                    return;
                }
                if (paths.Count > 0)
                {
                    plan = LutDropClassifier.Plan(paths);
                    if (!plan.Usable && droppedFolder is null)
                    {
                        MediaTools.Core.Logging.AppLog.Info("LUT", "拖放已拒绝：不支持的文件类型；" + string.Join(" | ", paths));
                        ShowError("不支持的文件", "只接受 .cube、LUT 文件夹与常见视频/图片格式。" + Environment.NewLine + LutDropClassifier.Hint);
                        return;
                    }
                    if (plan.Rejected > 0)
                        MediaTools.Core.Logging.AppLog.Info("LUT", $"拖放已忽略不支持类型 {plan.Rejected} 项");
                    if (plan.Ignored > 0 || plan.Rejected > 0)
                        DetailsText.Text = $"拖入 {count} 项：已取 1 个 LUT + {(plan.HasMedia ? "1 个参考素材" : "0 个参考素材")}，"
                            + $"忽略 {plan.Ignored} 个多余文件、跳过 {plan.Rejected} 个不支持的类型。";
                }
            }
            catch (Exception error) { ShowError("读取拖放文件失败", error.Message); }
            finally { _selecting = false; deferral.Complete(); UpdateControls(); }
            if ((plan is null && droppedFolder is null) || !_active) return;
            try
            {
                if (droppedFolder is not null)
                    await ImportLutFolderAsync(droppedFolder, loadFirst: plan?.LutPath is null);
                if (plan?.LutPath is not null)
                {
                    await LoadLutAsync(plan.LutPath);
                    if (!_lutReady) return;
                }
                if (plan?.MediaPath is not null) await OpenReferenceAsync(plan.MediaPath);
            }
            catch (Exception error) { ShowError("加载拖入文件失败", error.Message); }
        }

        private async void OnPickImage(object sender, RoutedEventArgs args)
        {
            if (IsLocked) return;
            var extensions = new List<string>(ImageExtensions);
            extensions.AddRange(VideoExtensions);
            string? path = await PickFileAsync(extensions, _settings.Snapshot.Workspace.ReferencePath);
            if (path is null || !_active) return;
            await OpenReferenceAsync(path);
        }

        /// <summary>参考素材统一入口：选择器与拖放共用一份，避免两条路径行为漂移（#4 的老病根）。</summary>
        private async Task OpenReferenceAsync(string path)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
                && !global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(path))
            {
                ShowError("参考素材不在测试隔离区", "隔离模式只允许读取本项目 TestRoot 内的测试素材。");
                return;
            }
            if (!_active || Shutdown.IsCancellationRequested) return;
            InvalidatePreview();
            CloseVideo();
            ReleaseCachedFrame();
            _playbackPool?.Clear();
            ClearPreview();
            _positionMilliseconds = 0;
            _durationMilliseconds = 0;
            _imagePath = string.Empty;
            _videoPath = string.Empty;
            ReferenceNameText.Text = Path.GetFileName(path);
            ToolTipService.SetToolTip(ReferenceNameText, path);
            if (!_lutReady && !_slog3BaseEnabled) _compare.Select("original");
            else if (_compare.Mode == "original") _compare.Select("wipe");
            SyncCompareButtons();
            TimeText.Text = string.Empty;
            bool video = LutDropClassifier.IsVideo(path);
            VideoTransport.Visibility = video ? Visibility.Visible : Visibility.Collapsed;
            StaticFootHint.Visibility = video ? Visibility.Collapsed : Visibility.Visible;
            long navigation = _navigationVersion;
            _selecting = true;
            UpdateControls();
            try
            {
                if (video)
                {
                    _videoPath = path;
                    _positionMilliseconds = 500;
                    await OpenVideoAsync();
                }
                else
                {
                    _imagePath = path;
                }
                RememberMedia(reference: path);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception error) { ShowError("参考素材打开失败", error.Message); }
            finally { if (navigation == _navigationVersion) { _selecting = false; UpdateControls(); } }
            if (_active) QueuePreview();
            UpdatePreviewVisibility();
        }

        private void RememberMedia(string? lut = null, string? reference = null, string? lutFolder = null)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled || !_settings.CanSave) return;
            var saved = _settings.Snapshot;
            if (lut is not null) saved.Workspace.LutPath = lut;
            if (reference is not null) saved.Workspace.ReferencePath = reference;
            if (lutFolder is not null) saved.Workspace.LutFolder = lutFolder;
            try { _settings.SaveDeferred(saved); }
            catch (Exception error) { ShowError("上次路径未保存", error.Message); }
        }

        private async Task<string?> PickFileAsync(IEnumerable<string> extensions, string samplePath)
        {
            // 只替换系统选择器，解析、预览和导出仍走相同的业务逻辑。
            if (AppPaths.IsTestIsolationEnabled)
            {
                if (AppPaths.IsPathWithinTestRoot(samplePath) && File.Exists(samplePath))
                {
                    foreach (string extension in extensions)
                        if (extension.Equals(Path.GetExtension(samplePath), StringComparison.OrdinalIgnoreCase)) return samplePath;
                }
                ShowError("未找到测试素材", "请检查隔离配置中的文件，或从测试目录拖入素材。");
                return null;
            }
            _selecting = true;
            _previewTimer.Stop();
            PauseVideo();
            UpdateControls();
            try
            {
                var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
                foreach (string extension in extensions) picker.FileTypeFilter.Add(extension);
                var result = await picker.PickSingleFileAsync();
                return result?.Path;
            }
            catch (Exception error) { ShowError("选择文件失败", error.Message); return null; }
            finally { _selecting = false; UpdateControls(); }
        }

        private LutSplitRequest Capture(string action, string output = "", string? mode = null, LutExportOptions? exportOptions = null) =>
            new LutSplitRequest(action, _inputPath, output, mode ?? Mode,
                (int)Math.Round(ColorSlider.Value), (int)Math.Round(LightSlider.Value),
                (int)Math.Round(ProtectSlider.Value), SlogBox.IsOn,
                action == "preview" ? _imagePath : string.Empty,
                ExportOptions: action == "export" ? (exportOptions ?? BuildExportOptionsOrDefault()) : null);

        private LutExportOptions BuildExportOptionsOrDefault() =>
            TryBuildExportOptions(out LutExportOptions options, out _) ? options : LutExportOptions.Default;

        private bool TryBuildExportOptions(out LutExportOptions options, out string error)
        {
            error = string.Empty;
            string sizeTag = (ExportSizeBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? "original";
            int? targetSize = null;
            if (sizeTag == "custom")
            {
                if (!LutResampler.TryParseCustomGridSize(ExportCustomSizeBox?.Text, out int custom, out error))
                {
                    options = LutExportOptions.Default;
                    return false;
                }
                targetSize = custom;
            }
            else if (sizeTag != "original" && int.TryParse(sizeTag, NumberStyles.Integer, CultureInfo.InvariantCulture, out int preset))
            {
                targetSize = preset;
            }

            string interpTag = (ExportInterpolationBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? "tetrahedral";
            LutInterpolationMethod interpolation = interpTag switch
            {
                "trilinear" => LutInterpolationMethod.Trilinear,
                "none" => LutInterpolationMethod.None,
                _ => LutInterpolationMethod.Tetrahedral
            };

            if (interpolation == LutInterpolationMethod.None && targetSize is int ts
                && (_cachedCube is null || ts != _cachedCube.Size))
            {
                error = "选择「不重采样」时输出尺寸需保持原始尺寸。";
                options = LutExportOptions.Default;
                return false;
            }

            options = new LutExportOptions(targetSize, interpolation, _exportDecimalPlaces);
            return true;
        }

        private void OnExportOptionChanged(object sender, SelectionChangedEventArgs args)
        {
            if (!_ready || _syncingExportOptions) return;
            _syncingExportOptions = true;
            try
            {
                string sizeTag = (ExportSizeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "original";
                string interpTag = (ExportInterpolationBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "tetrahedral";
                if (ReferenceEquals(sender, ExportInterpolationBox) && interpTag == "none" && sizeTag != "original")
                {
                    ExportSizeBox.SelectedIndex = 0;
                }
                else if (ReferenceEquals(sender, ExportSizeBox) && sizeTag != "original" && interpTag == "none")
                {
                    ExportInterpolationBox.SelectedIndex = 0;
                }
            }
            finally
            {
                _syncingExportOptions = false;
            }
            UpdateParameterText();
            UpdateControls();
        }

        private void OnExportCustomSizeChanged(object sender, TextChangedEventArgs args)
        {
            if (!_ready || _syncingExportOptions) return;
            UpdateParameterText();
            UpdateControls();
        }

        private void OnExportPrecisionClick(object sender, RoutedEventArgs args)
        {
            if (!_ready || IsLocked || sender is not ToggleButton { Tag: string tag }) return;
            if (!int.TryParse(tag, NumberStyles.Integer, CultureInfo.InvariantCulture, out int places)
                || places is not (6 or 9 or 15))
                return;
            _exportDecimalPlaces = places;
            ExportPrecision6Button.IsChecked = places == 6;
            ExportPrecision9Button.IsChecked = places == 9;
            ExportPrecision15Button.IsChecked = places == 15;
            UpdateParameterText();
        }

        private void UpdateExportSpecUi()
        {
            if (ExportSizeBox is null || ExportSpecSummaryText is null) return;
            string sizeTag = (ExportSizeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "original";
            bool isCustom = sizeTag == "custom";
            if (ExportCustomSizePanel is not null)
                ExportCustomSizePanel.Visibility = isCustom ? Visibility.Visible : Visibility.Collapsed;

            bool valid = TryBuildExportOptions(out LutExportOptions options, out string error);
            if (isCustom && ExportCustomSizeHint is not null)
            {
                if (valid && options.TargetSize is int custom)
                {
                    long points = (long)custom * custom * custom;
                    ExportCustomSizeHint.Text = $"有效范围 2–256，共 {points:N0} 个网格点";
                    ExportCustomSizeHint.Foreground = StudioMotion.Brush(ExportCustomSizeHint, "StudioTextTertiaryBrush");
                }
                else
                {
                    ExportCustomSizeHint.Text = error;
                    ExportCustomSizeHint.Foreground = StudioMotion.Brush(ExportCustomSizeHint, "StudioErrorBrush");
                }
            }

            if (!valid)
            {
                ExportSpecSummaryText.Text = "导出参数无效";
                return;
            }

            int? sourceSize = _cachedCube?.Size;
            int? targetSize = options.TargetSize;
            string sizeSummary = targetSize is int ts
                ? (sourceSize is int ss && ss != ts ? $"{ss}³→{ts}³" : $"{ts}³")
                : (sourceSize is int s ? $"{s}³ 原始" : "原始");
            string methodSummary = LutResampler.FormatInterpolationName(options.Interpolation);
            ExportSpecSummaryText.Text = $"{sizeSummary} · {methodSummary} · {options.DecimalPlaces}位";
        }

        private void OnParameterChanged(object sender, RangeBaseValueChangedEventArgs args)
        {
            if (!_ready || _snappingSlider) return;
            // 颜色/光影滑杆在 100% 基准点附近 ±3% 自动磁吸（按住 Shift 绕过以做精细微调）。
            if (!ShiftHeld && sender is Slider slider && (slider == ColorSlider || slider == LightSlider)
                && Math.Abs(args.NewValue - 100) is > 0 and <= 3
                && Math.Abs(args.NewValue - args.OldValue) > 1.5)
            {
                _snappingSlider = true;
                slider.Value = 100;
                _snappingSlider = false;
            }
            ParametersChanged();
        }
        private void OnModeChanged(object sender, RoutedEventArgs args)
        {
            if (!_ready || IsLocked || sender is not ToggleButton selected) return;
            SelectMode(selected);
            ParametersChanged();
        }

        private void SelectMode(ToggleButton selected)
        {
            foreach (ToggleButton button in new[] { ColorModeButton, LightModeButton, OriginalModeButton, RebuildModeButton })
                button.IsChecked = button == selected;
            UpdateControls();
        }

        private void OnSlogChanged(object sender, RoutedEventArgs args) => ParametersChanged();

        private void ParametersChanged()
        {
            if (!_ready || Shutdown.IsCancellationRequested) return;
            PauseVideo(queuePreview: false);
            CancelAndClear(ref _previewDebounce);
            var debounce = _previewDebounce = CancellationTokenSource.CreateLinkedTokenSource(Shutdown);
            _previewTimer.Stop();
            CancelAndClear(ref _previewOperation);
            UpdateParameterText();
            QueuePreview(defer: true);
            if (_active && _previewPending && !IsLocked)
                _ = DebouncePreviewAsync(debounce);
            else
            {
                if (ReferenceEquals(_previewDebounce, debounce)) _previewDebounce = null;
                debounce.Dispose();
            }
        }

        private async Task DebouncePreviewAsync(CancellationTokenSource debounce)
        {
            try
            {
                await Task.Delay(140, debounce.Token);
                if (!debounce.IsCancellationRequested && ReferenceEquals(_previewDebounce, debounce) && _active && _previewPending && !IsLocked)
                    _previewTimer.Start();
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (ReferenceEquals(_previewDebounce, debounce)) _previewDebounce = null;
                debounce.Dispose();
            }
        }

        private static string ModeTitle(string mode) => mode switch
        {
            "color" => "保留色彩",
            "light" => "保留明暗",
            "rebuild" => "色彩明暗混合",
            "original" => "原始效果",
            _ => "保留色彩"
        };

        private void UpdateParameterText()
        {
            ColorValueText.Text = $"{ColorSlider.Value:0}%";
            LightValueText.Text = $"{LightSlider.Value:0}%";
            ProtectValueText.Text = $"{ProtectSlider.Value:0}%";
            string title = ModeTitle(Mode);
            PreviewModeText.Text = title;
            string summary = !_lutReady && _slog3BaseEnabled
                ? "S-Log3 → Rec.709 官方还原"
                : Mode switch
                {
                    "original" => title,
                    "color" => $"{title} · C{ColorSlider.Value:0}" + (ProtectSlider.Value > 0 ? $" P{ProtectSlider.Value:0}" : ""),
                    "light" => $"{title} · L{LightSlider.Value:0}" + (ProtectSlider.Value > 0 ? $" P{ProtectSlider.Value:0}" : ""),
                    _ => $"{title} · C{ColorSlider.Value:0} L{LightSlider.Value:0}" + (ProtectSlider.Value > 0 ? $" P{ProtectSlider.Value:0}" : "")
                };
            EffectPillText.Text = _slog3BaseEnabled && _lutReady ? summary + " · S-Log3还原" : summary;
            SideEffectPillText.Text = EffectPillText.Text;
            PreviewModeFoot.Text = EffectPillText.Text + (SlogBox.IsOn && Mode is "color" or "rebuild" ? " · S-Log保护" : "");
            UpdateSlog3BaseVisual();
            UpdateExportSpecUi();
            int? previewTargetSize = TryBuildExportOptions(out LutExportOptions previewOpt, out _) ? previewOpt.TargetSize : null;
            ExportFileNamePreview.Text = _lutReady && _inputPath.Length > 0
                ? LutSplitService.SuggestedFileName(_inputPath, Mode, (int)Math.Round(ColorSlider.Value), (int)Math.Round(LightSlider.Value), (int)Math.Round(ProtectSlider.Value), previewTargetSize, _cachedCube?.Size)
                : "加载 .cube 后预览输出文件名";
            UpdateChannelStates();
        }

        private void QueuePreview(bool defer = false)
        {
            _previewVersion++;
            CancelAndClear(ref _previewOperation);
            _previewTimer.Stop();
            _previewPending = _active && !Shutdown.IsCancellationRequested && HasReference && (_videoPath.Length == 0 || _videoReady);
            _previewFailure = string.Empty;
            // 连续拖动时由 ParametersChanged 的 140ms 防抖触发；打开素材、暂停和刷新仍立即排队。
            if (_previewPending && !defer && !IsLocked) _previewTimer.Start();
            UpdatePreviewVisibility();
        }

        private void InvalidatePreview()
        {
            _previewVersion++;
            _referenceVersion++;
            CancelAndClear(ref _previewDebounce);
            _previewPending = false;
            CancelAndClear(ref _previewOperation);
            _previewTimer.Stop();
        }

        private void OnReset(object sender, RoutedEventArgs args)
        {
            if (IsLocked) return;
            // 重置只还原通道滑杆与 S-Log 开关，不偷偷切走用户当前选中的分离模式。
            _ready = false;
            ColorSlider.Value = 100;
            LightSlider.Value = 100;
            ProtectSlider.Value = 0;
            SlogBox.IsOn = false;
            _ready = true;
            ParametersChanged();
        }

        private async void OnPreviewTick(object? sender, object args)
        {
            _previewTimer.Stop();
            if (!_active || IsLocked || !_previewPending) return;
            if (_playing)
            {
                _playbackSettings = CurrentSettings();
                _previewPending = false;
                UpdatePreviewVisibility();
            }
            else if (_previewOperation is null) await PreviewAsync();
        }

        private void OnRefresh(object sender, RoutedEventArgs args)
        {
            if (IsLocked) return;
            PauseVideo(queuePreview: false);
            QueuePreview();
        }

        private async Task PreviewAsync()
        {
            if (IsLocked || _previewOperation is not null || !HasReference || _playing) return;
            _previewPending = false;
            long referenceVersion = _referenceVersion, version = _previewVersion;
            double rasterScale = Viewport.XamlRoot?.RasterizationScale ?? 1;
            double viewportWidthPx = Math.Max(0, Viewport.ActualWidth) * rasterScale;
            double viewportHeightPx = Math.Max(0, Viewport.ActualHeight) * rasterScale;
            using var source = CancellationTokenSource.CreateLinkedTokenSource(Shutdown);
            _previewOperation = source;
            bool Current() => _active && !source.IsCancellationRequested && version == _previewVersion
                && referenceVersion == _referenceVersion && !_playing;
            try
            {
                using var shellTask = Shell?.Tasks.Begin("lut", "LUT 预览", showInTitleBar: false);
                string image = _imagePath, video = _videoPath;
                long position = _positionMilliseconds, duration = _durationMilliseconds;
                var cachedLease = _frameCache.Owner;
                var cachedFrame = cachedLease?.Frame;
                bool fromCache = cachedFrame is not null && cachedFrame.PositionMs == position;
                if (!fromCache)
                {
                    var ffmpeg = _ffmpeg;
                    LutPreviewDimensions videoTarget = LutPreviewSizing.Resolve(_videoWidth, _videoHeight, viewportWidthPx, viewportHeightPx);
                    var decodedFrame = await Task.Run(async () =>
                    {
                        if (video.Length == 0) return await DecodeImageAsync(image, 0, source.Token, viewportWidthPx, viewportHeightPx);
                        if (ffmpeg is null) throw new IOException("未找到 FFmpeg，请在工具设置中检查路径。");
                        string root = AppPaths.IsTestIsolationEnabled ? Path.Combine(AppPaths.TestRoot, "Temp") : Path.GetTempPath();
                        string directory = Path.Combine(root, "MediaTools.WinUI", "LutPreview", Guid.NewGuid().ToString("N"));
                        if (AppPaths.IsTestIsolationEnabled && !AppPaths.IsPathWithinTestRoot(directory))
                            throw new IOException("临时预览只能写入 TestRoot。");
                        string png = Path.Combine(directory, "frame.png");
                        try
                        {
                            ExtractVideoFrame(ffmpeg, video, position, duration, png, videoTarget, () => source.IsCancellationRequested,
                                line => MediaTools.Core.Logging.AppLog.Info("LUT抽帧", line));
                            source.Token.ThrowIfCancellationRequested();
                            return await DecodeImageAsync(png, position, source.Token, viewportWidthPx, viewportHeightPx);
                        }
                        finally { CleanupPreview(directory); }
                    }, source.Token);
                    // 抽帧等待期间可能已取消/离页/切换素材/开始播放：此时 decodedFrame 从未进入任何缓存或池，
                    // 直接丢弃即可；随后建立唯一 delivery，由 PresentFrameAsync 在 finally 恰好闭合一次。
                    if (!Current()) return;
                    var delivery = new LutFrameDelivery(new LutFrameLease(decodedFrame, null));
                    await PresentFrameAsync(delivery, CurrentSettings(), source.Token);
                }
                else if (Current())
                {
                    await PresentCachedFrameAsync(CurrentSettings(), source.Token);
                }
            }
            catch (OperationCanceledException) when (source.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (Current()) { ShowError("预览失败", error.Message); _previewFailure = "预览失败"; }
            }
            finally
            {
                _previewOperation = null;
                if (_active) { UpdateControls(); UpdatePreviewVisibility(); }
            }
        }

        private static void ExtractVideoFrame(ToolStatus ffmpeg, string video, long position, long duration,
            string output, LutPreviewDimensions target, Func<bool> cancelled, Action<string> log)
        {
            if (!ffmpeg.Found)
            {
                string message = "抽帧失败：未找到 FFmpeg，请在工具设置中检查路径。";
                log(message);
                throw new InvalidOperationException("未找到 FFmpeg，请在工具设置中检查路径。");
            }
            if (cancelled()) return;
            log($"抽帧开始：路径={video} 目标={position}ms 时长={duration}ms 输出={target.Width}x{target.Height}");
            bool ok = LutFrameExtraction.TryExtract(ffmpeg.Path, video, position, duration, output,
                Math.Max(target.Width, target.Height), out string error, log, cancelled,
                filter: LutPreviewSizing.BuildFilter(target.Width, target.Height));
            if (ok) return;
            if (cancelled()) return;
            log("抽帧最终失败：" + error);
            throw new IOException(error);
        }

        private static void CleanupPreview(string directory)
        {
            // 只清理本次 GUID 目录的已知文件，不递归删除其它内容。
            try
            {
                foreach (string name in new[] { "frame.png", "original.png", "preview.png" })
                {
                    string path = Path.Combine(directory, name);
                    if (File.Exists(path)) File.Delete(path);
                }
                if (Directory.Exists(directory)) Directory.Delete(directory);
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
            {
                MediaTools.Core.Logging.AppLog.Warn("LUT", "临时预览清理失败：" + directory, error);
            }
        }

        private async Task OpenVideoAsync()
        {
            string path = _videoPath;
            long referenceVersion = _referenceVersion;
            if (!AppPaths.IsTestIsolationEnabled && !await MediaToolPrompt.EnsureAsync(XamlRoot, _settings, "ffmpeg")) return;
            var tools = _settings.Snapshot.Tools;
            using var source = CancellationTokenSource.CreateLinkedTokenSource(Shutdown);
            _probeOperation = source;
            try
            {
                using var shellTask = Shell?.Tasks.Begin("lut", "探测参考视频", showInTitleBar: false);
                var ffmpeg = await Task.Run(() => ToolLocator.LocateFfmpeg(tools, false), source.Token);
                if (!ffmpeg.Found) throw new IOException("未找到 FFmpeg，请在工具设置中检查路径。");
                var info = await LutVideoPreview.ProbeAsync(ffmpeg.Path, path, source.Token);
                source.Token.ThrowIfCancellationRequested();
                if (!_active || referenceVersion != _referenceVersion) return;
                _ffmpeg = ffmpeg;
                _videoFps = info.Fps;
                _videoWidth = info.Width;
                _videoHeight = info.Height;
                _videoHasAudio = info.HasAudio;
                _durationMilliseconds = info.DurationMs;
                MediaTools.Core.Logging.AppLog.Info("LUT.Video",
                    $"探测规格：{_videoWidth}x{_videoHeight} @ {info.Fps.ToString("0.###", CultureInfo.InvariantCulture)} fps，音轨={info.HasAudio}");
                _positionMilliseconds = Math.Clamp(_positionMilliseconds, 0, MaximumPosition);
                _updatingPosition = true;
                PositionSlider.Maximum = Math.Max(1, MaximumPosition);
                SyncPosition();
                _videoReady = true;
            }
            finally { if (_probeOperation == source) _probeOperation = null; }
        }

        private void SetPreviewBackendStatus(string text)
        {
            if (DispatcherQueue.HasThreadAccess)
            {
                if (_active) PreviewBackendStatusText.Text = text;
                return;
            }
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_active) PreviewBackendStatusText.Text = text;
            });
        }

        private void DisposeMpvPlayer()
        {
            MpvSoftwarePlayer? player = Interlocked.Exchange(ref _mpvPlayer, null);
            if (player is null) return;
            Task waitPrevious = _activePlaybackTask;
            _ = Task.Run(async () =>
            {
                try { await waitPrevious.ConfigureAwait(false); } catch { }
                try { await player.DisposeAsync().ConfigureAwait(false); } catch { }
            });
        }

        private async IAsyncEnumerable<LutVideoFrame> PlaySelectedAsync(long start, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token, LutBufferPool pool, Func<long?>? audioClock)
        {
            if (_previewBackend == "mpv")
            {
                string? mpvPath = ToolPathSettings.ResolveMpvPath(_settings.Snapshot);
                if (!MpvRuntimeProbe.TryLoad(mpvPath, out string reason)) throw new InvalidDataException(reason);
                LutPreviewDimensions target = ResolvePreviewDimensions();
                MpvSoftwarePlayer? player = _mpvPlayer;
                bool reused = player is not null && player.Matches(mpvPath!, _videoPath, target.Width, target.Height);
                bool awaitingSeek = false;
                long seekTargetMs = start;
                long preSeekPosMs = 0;
                if (!reused)
                {
                    if (player is not null)
                    {
                        _mpvPlayer = null;
                        try { await player.DisposeAsync().ConfigureAwait(false); } catch { }
                    }
                    MediaTools.Core.Logging.AppLog.Info("LUT.Video",
                        $"MPV 渲染规格：{target.Width}x{target.Height} @ {_videoFps.ToString("0.###", CultureInfo.InvariantCulture)} fps，源={_videoWidth}x{_videoHeight}");
                    player = MpvSoftwarePlayer.Open(mpvPath!, _videoPath, target.Width, target.Height, start, token);
                    _mpvPlayer = player;
                }
                else
                {
                    preSeekPosMs = player!.PositionMs;
                    long tolerance = Math.Max(40, VideoStepMilliseconds * 2);
                    if (player.EofReached || Math.Abs(preSeekPosMs - start) > tolerance)
                    {
                        player.Seek(start, exact: true);
                        awaitingSeek = Math.Abs(preSeekPosMs - start) > 600;
                    }
                    player.Pause(false);
                }

                string lastStatus = $"MPV · hwdec-current={player.HwdecCurrent} · vo={player.VideoOutput}";
                SetPreviewBackendStatus(lastStatus);
                // keep-open 下 mpv 到片尾仍会保持最后一帧；接近片尾时主动收束，让外层按正常播完复位按钮并同步末帧。
                long eofThreshold = _durationMilliseconds - Math.Max(50, VideoStepMilliseconds);
                var seekClock = awaitingSeek ? Stopwatch.StartNew() : null;
                bool failed = false;
                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        if (!player.RenderIfReady(requireUpdate: true, out bool frameReady))
                        {
                            failed = true;
                            throw new InvalidDataException("MPV render_context_render 失败。");
                        }
                        if (!frameReady)
                        {
                            if (player.EofReached && player.HasDeliveredFrame) break;
                            await Task.Run(() => player.WaitForUpdate(15, token), token).ConfigureAwait(false);
                            continue;
                        }
                        string currentStatus = $"MPV · hwdec-current={player.HwdecCurrent} · vo={player.VideoOutput}";
                        if (!string.Equals(lastStatus, currentStatus, StringComparison.Ordinal))
                        {
                            lastStatus = currentStatus;
                            SetPreviewBackendStatus(currentStatus);
                        }
                        long positionMs = player.PositionMs;
                        if (awaitingSeek)
                        {
                            if (Math.Abs(positionMs - seekTargetMs) <= 500 || seekClock!.ElapsedMilliseconds >= 450)
                                awaitingSeek = false;
                            else
                            {
                                await Task.Run(() => player.WaitForUpdate(10, token), token).ConfigureAwait(false);
                                continue;
                            }
                        }
                        byte[] pixels = player.CopyPixels(pool);
                        yield return new LutVideoFrame(pixels, target.Width, target.Height, positionMs);
                        if (positionMs >= eofThreshold || player.EofReached) break;
                    }
                }
                finally
                {
                    if (failed)
                    {
                        if (ReferenceEquals(_mpvPlayer, player)) _mpvPlayer = null;
                        try { await player.DisposeAsync().ConfigureAwait(false); } catch { }
                    }
                    else
                    {
                        // 暂停或播完保留热实例并静音冻结，再次播放时毫秒级续播且不闪黑。
                        player.Pause(true);
                        var dropped = player.GetDropCounts();
                        MediaTools.Core.Logging.AppLog.Info("LUT.MPV",
                            $"mpv 累计掉帧：输出={dropped.VideoOutput?.ToString() ?? "未知"}，解码={dropped.Decoder?.ToString() ?? "未知"}");
                    }
                }
                yield break;
            }
            LutPreviewDimensions ffmpegTarget = ResolvePreviewDimensions();
            MediaTools.Core.Logging.AppLog.Info("LUT.Video",
                $"FFmpeg 渲染规格：{ffmpegTarget.Width}x{ffmpegTarget.Height} @ {_videoFps.ToString("0.###", CultureInfo.InvariantCulture)} fps，源={_videoWidth}x{_videoHeight}");
            await foreach (var frame in LutVideoPreview.PlayAsync(_ffmpeg!.Path, _videoPath, start, token,
                audioClockMs: audioClock, bufferPool: pool, previewWidth: ffmpegTarget.Width,
                previewHeight: ffmpegTarget.Height, previewFps: _videoFps).ConfigureAwait(false)) yield return frame;
        }

        private LutPreviewDimensions ResolvePreviewDimensions()
        {
            double rasterScale = Viewport.XamlRoot?.RasterizationScale ?? 1;
            return LutPreviewSizing.Resolve(_videoWidth, _videoHeight,
                Math.Max(0, Viewport.ActualWidth) * rasterScale,
                Math.Max(0, Viewport.ActualHeight) * rasterScale);
        }

        private long MaximumPosition => Math.Max(0,
            _durationMilliseconds - Math.Max(3 * VideoStepMilliseconds, LutFrameExtraction.TailMarginMilliseconds));

        private void OnPlayPause(object sender, RoutedEventArgs args)
        {
            if (IsLocked || !_videoReady || _ffmpeg is null) return;
            _scrubbingPosition = false;
            _resumePlaybackAfterScrub = false;
            if (_playing) { PauseVideo(); return; }
            StartPlayback(restartFromBeginningAtEnd: true);
        }

        private void StartPlayback(bool restartFromBeginningAtEnd)
        {
            if (IsLocked || !_videoReady || _ffmpeg is null || !_active) return;
            InvalidatePreview();
            CancelAndClear(ref _playbackOperation);
            Task previousPlayback = _activePlaybackTask;
            var playback = CancellationTokenSource.CreateLinkedTokenSource(Shutdown);
            _playbackOperation = playback;
            _playing = true;
            _previewFailure = string.Empty;
            _playbackSettings = CurrentSettings();
            PlayPauseIcon.Symbol = Symbol.Pause;
            AutomationProperties.SetName(PlayPauseButton, "暂停参考视频并更新效果");
            UpdatePreviewVisibility();
            _activePlaybackTask = RunPlaybackLoopAsync(playback, previousPlayback, restartFromBeginningAtEnd);
        }

        private async Task RunPlaybackLoopAsync(CancellationTokenSource playback, Task previousPlayback, bool restartFromBeginningAtEnd)
        {
            var pool = _playbackPool ??= new LutBufferPool();
            LutAudioPreview? audio = null;
            bool loggedNoAudio = false;
            try
            {
                // 严格串行等待上一轮播放循环退出后再复用热 MPV 实例，杜绝暂停/拖动切播竞态。
                try { await previousPlayback; } catch { }
                playback.Token.ThrowIfCancellationRequested();
                if (!_active || playback != _playbackOperation) return;
                using var shellTask = Shell?.Tasks.Begin("lut", "播放参考视频", showInTitleBar: false);
                long start = restartFromBeginningAtEnd && _positionMilliseconds >= MaximumPosition ? 0 : _positionMilliseconds;
                await foreach (var frame in PlaySelectedAsync(start, playback.Token, pool,
                    audioClock: () => audio?.TryGetPositionMs()))
                {
                    // 所有权转移点 1：PlayAsync yield 后 pooled frame 归本循环。立即建立 LutFrameDelivery（初始引用 1）。
                    // 在调用 PresentFrameAsync 之前若取消/抛异常，finally 中 delivery.Complete()
                    // 释放初始引用恰好一次。调用 PresentFrameAsync 后 delivery 所有权整体移交，其内部 finally 恰好 Complete；
                    // 本循环不再触碰该 delivery/帧，因此不会出现 UI 缓存已接管又被调用方提前 Return 的竞态。
                    var frameLease = new LutFrameLease(frame, pool);
                    var delivery = new LutFrameDelivery(frameLease);
                    bool handedOff = false;
                    try
                    {
                        playback.Token.ThrowIfCancellationRequested();
                        bool first = OriginalImage.Source is null || (_lutReady && ResultImage.Source is null);
                        long framePositionMs = frame.PositionMs;
                        // 转移点 2：交给 PresentFrameAsync 独占；此后只用提前保存的时间戳。
                        handedOff = true;
                        await PresentFrameAsync(delivery, _playbackSettings, playback.Token);
                        playback.Token.ThrowIfCancellationRequested();
                        // 首帧交付后才启动音频，避免设备初始化期间声音先行导致视频追赶。
                        if (audio is null && _playing && playback == _playbackOperation && _previewBackend != "mpv")
                        {
                            if (_videoHasAudio)
                            {
                                audio = LutAudioPreview.TryStart(_ffmpeg!.Path, _videoPath, framePositionMs, playback.Token,
                                    message => MediaTools.Core.Logging.AppLog.Warn("LUT.Audio", message));
                                _audioPreview = audio;
                            }
                            else if (!loggedNoAudio)
                            {
                                loggedNoAudio = true;
                                MediaTools.Core.Logging.AppLog.Info("LUT.Audio", $"无音轨，已降级为静音视频时钟：{Path.GetFileName(_videoPath)}");
                            }
                        }
                        _positionMilliseconds = framePositionMs;
                        SyncPosition();
                        if (first) UpdatePreviewVisibility();
                    }
                    finally
                    {
                        if (!handedOff) delivery.Complete();
                    }
                }
            }
            catch (OperationCanceledException) when (playback.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (_active && playback == _playbackOperation && _previewBackend == "mpv")
                {
                    _previewBackend = "ffmpeg";
                    SyncPreviewBackendUi();
                    PreviewBackendStatusText.Text = "MPV 播放失败 · 已自动回退 FFmpeg";
                    MediaTools.Core.Logging.AppLog.Warn("LUT.MPV", "播放失败，自动回退 FFmpeg", error);
                    QueuePreview();
                }
                else if (_active && playback == _playbackOperation) ShowError("视频播放失败", error.Message);
            }
            finally
            {
                if (ReferenceEquals(_audioPreview, audio)) _audioPreview = null;
                audio?.Dispose();
                if (playback == _playbackOperation) PauseVideo();
                playback.Dispose();
                MediaTools.Core.Logging.AppLog.Info("LUT.Ownership", $"playback-end cacheOwner={_cachedFrameLease is not null} cacheLoanCount={_frameCache.LoanCount} cacheReplace={_frameCache.ReplaceCount} cacheClear={_frameCache.ClearCount} rent={pool.RentCount} return={pool.ReturnCount} outstanding={pool.OutstandingCount} cached={pool.CachedCount} duplicate={pool.DuplicateReturnCount}");
            }
        }

        private void PauseVideo(bool queuePreview = true, bool keepMpvAlive = true)
        {
            var audio = Interlocked.Exchange(ref _audioPreview, null);
            if (!_playing)
            {
                audio?.Dispose();
                if (!keepMpvAlive) DisposeMpvPlayer();
                return;
            }
            _playing = false;
            if (keepMpvAlive && _mpvPlayer is { IsDisposed: false } activeMpv)
                activeMpv.Pause(true);
            CancelAndClear(ref _playbackOperation);
            if (!keepMpvAlive) DisposeMpvPlayer();
            audio?.Dispose();
            // 暂停瞬间将位置对齐已渲染缓存帧，避免 PreviewAsync 仅因十余毫秒偏差再额外拉起外部 FFmpeg 抽帧。
            if (_frameCache.Owner?.Frame is { } cached && _videoPath.Length > 0
                && Math.Abs(cached.PositionMs - _positionMilliseconds) <= Math.Max(100, VideoStepMilliseconds * 2))
            {
                _positionMilliseconds = Math.Clamp(cached.PositionMs, 0, MaximumPosition);
                SyncPosition();
            }
            PlayPauseIcon.Symbol = Symbol.Play;
            AutomationProperties.SetName(PlayPauseButton, "播放参考视频");
            if (queuePreview) QueuePreview();
            else UpdatePreviewVisibility();
        }

        private void SyncPosition()
        {
            if (!_scrubbingPosition)
            {
                _updatingPosition = true;
                PositionSlider.Value = _positionMilliseconds;
                _updatingPosition = false;
            }
            UpdateTimeText();
        }

        private void UpdateTimeText() => TimeText.Text = $"{FormatTime(_positionMilliseconds)} / {FormatTime(_durationMilliseconds)}";
        private static string FormatTime(long milliseconds)
        {
            var span = TimeSpan.FromMilliseconds(milliseconds);
            return span.TotalHours >= 1
                ? span.ToString(@"hh\:mm\:ss\.ff", CultureInfo.InvariantCulture)
                : span.ToString(@"mm\:ss\.ff", CultureInfo.InvariantCulture);
        }

        private void BeginPositionScrub()
        {
            if (!_ready || IsLocked || !_videoReady || _scrubbingPosition) return;
            _scrubbingPosition = true;
            _resumePlaybackAfterScrub = _playing;
            if (_playing) PauseVideo(queuePreview: false, keepMpvAlive: true);
        }

        private void OnPositionSliderPointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args)
        {
            BeginPositionScrub();
        }

        private void OnPositionSliderPointerEnded(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args)
        {
            EndPositionScrub();
        }

        private void OnPositionSliderPointerCaptureLost(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args)
        {
            // WinUI Slider 点击轨道并将捕获移交给内部 Thumb 时可能先发一次 PointerCaptureLost；
            // 指针仍处于接触按压态时绝不提前结束拖拽，等真正松手或 DragCompleted 再恢复播放状态。
            if (args.Pointer.IsInContact) return;
            EndPositionScrub();
        }

        private void OnPositionThumbDragStarted(object sender, DragStartedEventArgs args) => BeginPositionScrub();
        private void OnPositionThumbDragCompleted(object sender, DragCompletedEventArgs args) => EndPositionScrub();

        private void EndPositionScrub()
        {
            if (!_scrubbingPosition) return;
            _scrubbingPosition = false;
            bool shouldResume = _resumePlaybackAfterScrub;
            _resumePlaybackAfterScrub = false;
            if (!_active || IsLocked || !_videoReady) return;
            _positionMilliseconds = Math.Clamp((long)Math.Round(PositionSlider.Value), 0, MaximumPosition);
            SyncPosition();
            if (shouldResume) StartPlayback(restartFromBeginningAtEnd: false);
            else QueuePreview();
        }

        private void OnPositionChanged(object sender, RangeBaseValueChangedEventArgs args)
        {
            if (!_ready || _updatingPosition || IsLocked || !_videoReady) return;
            long targetMs = Math.Clamp((long)Math.Round(args.NewValue), 0, MaximumPosition);
            if (_scrubbingPosition)
            {
                _positionMilliseconds = targetMs;
                UpdateTimeText();
                return;
            }
            // 未经过鼠标按住（如点击轨道后迟到变更、键盘操作或 UIA RangeValue 设置）：保留拖动/跳转前的播放状态。
            if (_playing)
            {
                _positionMilliseconds = targetMs;
                UpdateTimeText();
                if (_previewBackend == "mpv" && _mpvPlayer is { IsDisposed: false } activeMpv)
                {
                    activeMpv.Seek(targetMs, exact: true);
                }
                else
                {
                    PauseVideo(queuePreview: false, keepMpvAlive: true);
                    _positionMilliseconds = targetMs;
                    SyncPosition();
                    StartPlayback(restartFromBeginningAtEnd: false);
                }
                return;
            }
            SetPosition(targetMs);
        }

        private void OnPreviousFrame(object sender, RoutedEventArgs args) => StepVideo(-1);
        private void OnNextFrame(object sender, RoutedEventArgs args) => StepVideo(1);

        private void StepVideo(int direction)
        {
            if (IsLocked || !_videoReady) return;
            SetPosition(Stage4Interaction.FramePosition(_positionMilliseconds, direction, _videoFps, _durationMilliseconds));
        }

        private void SetPosition(long milliseconds)
        {
            if (IsLocked || !_videoReady) return;
            PauseVideo(queuePreview: false);
            _positionMilliseconds = Math.Clamp(milliseconds, 0, MaximumPosition);
            SyncPosition();
            QueuePreview();
        }

        private void CloseVideo()
        {
            CancelAndClear(ref _probeOperation);
            _scrubbingPosition = false;
            _resumePlaybackAfterScrub = false;
            PauseVideo(queuePreview: false, keepMpvAlive: false);
            DisposeMpvPlayer();
            _videoReady = false;
            _videoHasAudio = false;
            _ffmpeg = null;
        }

        private void UpdatePreviewVisibility()
        {
            if (CompareButton.IsChecked == true && _compare.Mode != "original") _compare.Select("original");
            bool original = _compare.VisibleMode == "original";
            bool side = _compare.VisibleMode == "side";
            OriginalImage.Visibility = original || _compare.VisibleMode == "wipe" ? Visibility.Visible : Visibility.Collapsed;
            ResultImage.Visibility = !original && !side ? Visibility.Visible : Visibility.Collapsed;
            bool hasFrame = (original ? OriginalImage.Source : ResultImage.Source) is not null;
            EmptyDropCue.Visibility = hasFrame ? Visibility.Collapsed : Visibility.Visible;
            bool processing = _previewPending || _previewOperation is not null;
            ResultEmptyText.Text = !HasReference ? "拖入视频、图片、.cube 或 LUT 文件夹到此区域，或点上方导入"
                : processing ? "正在更新预览…"
                : _previewFailure.Length > 0 ? "预览失败，请查看上方提示"
                : !_lutReady && !_slog3BaseEnabled && !original ? "请选择 .cube、导入目录或开启 S-Log3 还原"
                : "暂无预览，请重新选择参考素材";
            CompareButton.Content = _videoPath.Length > 0 ? "原帧" : "原图";
            PreviewStateText.Text = processing ? "更新中…" : _playing ? "播放中"
                : _previewFailure.Length > 0 ? _previewFailure : string.Empty;
            PreviewStatusBar.Visibility = processing || _playing || _previewFailure.Length > 0
                ? Visibility.Visible : Visibility.Collapsed;
            ApplyZoomMode();
            UpdateWipe();
        }

        private async void OnExport(object sender, RoutedEventArgs args) => await ExportAsync(all: false);
        private async void OnExportAll(object sender, RoutedEventArgs args) => await ExportAsync(all: true);

        private async Task ExportAsync(bool all)
        {
            if (IsLocked || !_lutReady) return;
            if (!TryBuildExportOptions(out LutExportOptions exportOptions, out string specError))
            {
                ShowError("导出规格无效", specError);
                return;
            }
            PauseVideo();
            _previewTimer.Stop();
            _selecting = true;
            UpdateControls();
            string? output = null;
            try
            {
                if (AppPaths.IsTestIsolationEnabled)
                {
                    string folder = Path.Combine(AppPaths.TestRoot, "LutOutput", Guid.NewGuid().ToString("N"));
                    output = all ? folder : Path.Combine(folder, LutSplitService.SuggestedFileName(_inputPath, Mode,
                        (int)Math.Round(ColorSlider.Value), (int)Math.Round(LightSlider.Value), (int)Math.Round(ProtectSlider.Value),
                        exportOptions.TargetSize, _cachedCube?.Size));
                }
                else if (all)
                {
                    var picker = new FolderPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
                    output = (await picker.PickSingleFolderAsync())?.Path;
                }
                else
                {
                    LutSplitRequest suggestion = Capture("export", exportOptions: exportOptions);
                    var picker = new FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
                    {
                        SuggestedFileName = LutSplitService.SuggestedFileName(suggestion.InputPath, suggestion.Mode,
                            suggestion.ColorStrength, suggestion.LightStrength, suggestion.Protect,
                            exportOptions.TargetSize, _cachedCube?.Size),
                        DefaultFileExtension = ".cube"
                    };
                    picker.FileTypeChoices.Add("Cube LUT", new List<string> { ".cube" });
                    output = (await picker.PickSaveFileAsync())?.Path;
                }
            }
            catch (Exception error) { ShowError("选择导出位置失败", error.Message); }
            finally { _selecting = false; UpdateControls(); }
            if (output is null || !_active) return;
            await RunOperationAsync(Capture("export", output, all ? "all" : Mode, exportOptions), result =>
            {
                StatusText.Text = result.Message;
                DetailsText.Text += "\n" + string.Join("\n", result.Outputs);
                _lastExportPath = result.Outputs.Count == 1 ? result.Outputs[0]
                    : (result.Outputs.Count > 0 ? Path.GetDirectoryName(result.Outputs[0]) ?? output : output);
                OpenOutputButton.Visibility = !string.IsNullOrWhiteSpace(_lastExportPath) && !AppPaths.IsTestIsolationEnabled
                    ? Visibility.Visible : Visibility.Collapsed;
                return Task.CompletedTask;
            });
        }

        private async Task RunOperationAsync(LutSplitRequest request, Func<LutSplitResult, Task> onSuccess)
        {
            if (IsLocked || !_active) return;
            InvalidatePreview();
            using var source = CancellationTokenSource.CreateLinkedTokenSource(Shutdown);
            _operation = source;
            PageFeedback.IsOpen = false;
            OperationProgress.IsIndeterminate = true;
            OperationProgress.Visibility = Visibility.Visible;
            CancelButton.Visibility = Visibility.Visible;
            CancelButton.IsEnabled = true;
            StatusText.Text = request.Action == "inspect" ? "正在加载 LUT…" : "正在导出 LUT…";
            DetailsText.Text = string.Empty;
            UpdateControls();
            try
            {
                using var shellTask = Shell?.Tasks.Begin("lut", request.Action == "inspect" ? "加载 LUT" : "导出 LUT");
                IProgress<LutProgress> progress = new Progress<LutProgress>(value =>
                {
                    shellTask?.Report(value.Percent, value.Message);
                    if (!_active || _operation != source || source.IsCancellationRequested) return;
                    OperationProgress.IsIndeterminate = false;
                    OperationProgress.Value = value.Percent;
                    StatusText.Text = value.Message;
                });
                LutSplitResult result = await Task.Run(() => new LutSplitService().Run(request,
                    progress.Report, () => source.IsCancellationRequested));
                if (!_active) return;
                DetailsText.Text = result.Details.Length > 0 ? result.Details : result.Message;
                // 发布中取消会由服务回滚。提交完成后的迟到取消不能把成功改成失败。
                if (!result.Success)
                {
                    StatusText.Text = result.Cancelled ? "已取消处理。" : "处理失败。";
                    if (!result.Cancelled) ShowError("LUT 处理失败", result.Message);
                    return;
                }
                StatusText.Text = result.Message;
                await onSuccess(result);
            }
            catch (Exception error)
            {
                if (_active) { StatusText.Text = "处理失败，请重试。"; ShowError("LUT 处理失败", error.Message); }
            }
            finally
            {
                _operation = null;
                OperationProgress.Visibility = Visibility.Collapsed;
                CancelButton.Visibility = Visibility.Collapsed;
                CancelButton.IsEnabled = false;
                if (_active && _lutReady && HasReference) QueuePreview();
                UpdateControls();
            }
        }

        private void OnCancel(object sender, RoutedEventArgs args)
        {
            _operation?.Cancel();
            StatusText.Text = "正在取消…";
            UpdateControls();
        }

        private void OnGoSettings(object sender, RoutedEventArgs args)
        {
            if (IsLocked) return;
            if (Shell?.NavigateTo("settings", "tools") != true)
                ShowError("无法打开设置", "请从侧栏打开设置的外部工具组。");
        }

        private void ClearPreview()
        {
            OriginalImage.Source = null;
            ResultImage.Source = null;
            OriginalSideImage.Source = null;
            ResultSideImage.Source = null;
            UpdateDeltaScope(Array.Empty<byte>(), null);
            UpdatePreviewVisibility();
        }

        private void ShowError(string title, string message)
        {
            MediaTools.Core.Logging.AppLog.Warn("LUT.UI", title + "：" + message);
            PageFeedback.Title = title;
            PageFeedback.Message = message;
            PageFeedback.Severity = InfoBarSeverity.Error;
            PageFeedback.IsOpen = true;
        }
    }
}
