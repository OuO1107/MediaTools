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
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.Windows.Storage.Pickers;
using global::Windows.ApplicationModel.DataTransfer;
using global::Windows.Media.Core;
using global::Windows.Media.Playback;
using global::Windows.Storage;

namespace MediaTools.WinUI.Pages
{
    public sealed partial class LutSplitPage : Page
    {
        private double _videoFps = 25;
        private long VideoStepMilliseconds => (long)Math.Ceiling(1000 / _videoFps);
        // 扩展名表只留一份：服务层 LutDropClassifier（拖放、选择器、测试共用同一张表）。
        private static readonly string[] ImageExtensions = LutDropClassifier.ImageExtensions;
        private static readonly string[] VideoExtensions = LutDropClassifier.VideoExtensions;
        private readonly SettingsService _settings;
        private readonly DispatcherTimer _previewTimer;
        private readonly DispatcherTimer _playbackTimer;
        private CancellationTokenSource? _operation;
        private CancellationTokenSource? _previewOperation;
        private MediaPlayer? _player;
        private MediaSource? _mediaSource;
        private bool _ready;
        private bool _active;
        private bool _selecting;
        private bool _lutReady;
        private int _lutVersion;
        private bool _loadingLut;
        private bool _previewPending;
        // 预览失败文案：状态栏唯一写者 UpdatePreviewVisibility() 读它，失败后状态条不会闪一下就消失。
        private string _previewFailure = string.Empty;
        private bool _videoReady;
        private bool _playing;
        private bool _updatingPosition;
        private long _previewVersion;
        private long _referenceVersion;
        private byte[]? _videoFrame;
        private long _positionMilliseconds;
        private long _durationMilliseconds;
        private string _inputPath = string.Empty;
        private string _imagePath = string.Empty;
        private string _videoPath = string.Empty;

        private bool IsLocked => _selecting || _loadingLut || _operation is not null;
        private bool HasReference => _imagePath.Length > 0 || _videoPath.Length > 0;
        private ToggleButton SelectedModeButton => OriginalModeButton.IsChecked == true ? OriginalModeButton
            : LightModeButton.IsChecked == true ? LightModeButton : RebuildModeButton.IsChecked == true ? RebuildModeButton : ColorModeButton;
        private string Mode => SelectedModeButton.Tag as string ?? "color";

        public LutSplitPage()
        {
            StartupTrace.Run("Lut.InitializeComponent", InitializeComponent);
            UiErrorBlackBox.Attach(this, "分离 LUT");
            HeaderActions.VerticalAlignment = VerticalAlignment.Bottom;
            foreach (var action in HeaderActions.Children)
                if (action is Button button) { button.Height = button.MinHeight = 27; button.Padding = new Thickness(10, 0, 10, 0); button.FontSize = 12; button.CornerRadius = new CornerRadius(8); }
            if (HeaderGrid.Children[0] is StackPanel copy && copy.Children[0] is TextBlock label) label.CharacterSpacing = 120;
            ComparisonPanel.CornerRadius = new CornerRadius(9);
            _settings = ((App)Application.Current).Settings;
            NavigationCacheMode = NavigationCacheMode.Required;
            _previewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
            _previewTimer.Tick += OnPreviewTick;
            _playbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
            _playbackTimer.Tick += OnPlaybackTick;
            _ready = true;
            StartupTrace.Run("Lut.ConfigureStudioInteractions", ConfigureStudioInteractions);
            StartupTrace.Run("Lut.UpdateParameterText", UpdateParameterText);
            StartupTrace.Run("Lut.UpdateControls", UpdateControls);
        }

        protected override async void OnNavigatedTo(NavigationEventArgs args)
        {
            base.OnNavigatedTo(args);
            _active = true;
            _compare.Enter();
            if (_inputPath.Length == 0 && !global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
            {
                var recent = _settings.Snapshot.Workspace;
                if (File.Exists(recent.LutPath)) await LoadLutAsync(recent.LutPath);
                else if (!string.IsNullOrWhiteSpace(recent.LutPath)) ShowError("上次 LUT 不可用", "文件已移动或磁盘离线，请重新选择 LUT。");
                if (File.Exists(recent.ReferencePath)) await OpenReferenceAsync(recent.ReferencePath);
                else if (!string.IsNullOrWhiteSpace(recent.ReferencePath)) ShowError("上次参考素材不可用", "文件已移动或磁盘离线，请重新选择参考素材。");
            }
            if (_videoPath.Length > 0 && _player is null)
            {
                _selecting = true;
                try { await OpenVideoAsync(); }
                catch (Exception error) { ShowError("视频打开失败", error.Message); }
                finally { _selecting = false; }
            }
            if (_lutReady && HasReference) QueuePreview();
            UpdateControls();
        }

        protected override void OnNavigatedFrom(NavigationEventArgs args)
        {
            LeaveStudioPage();
            base.OnNavigatedFrom(args);
        }

        private void UpdateControls()
        {
            PickLutButton.IsEnabled = !IsLocked && !global::MediaTools.Core.AppPaths.IsTestIsolationEnabled;
            LutDropZone.AllowDrop = PageRoot.AllowDrop = !IsLocked;
            bool testIsolation = global::MediaTools.Core.AppPaths.IsTestIsolationEnabled;
            foreach (ToggleButton button in new[] { ColorModeButton, LightModeButton, OriginalModeButton, RebuildModeButton })
                button.IsEnabled = !IsLocked;
            ColorSlider.IsEnabled = !IsLocked;
            LightSlider.IsEnabled = !IsLocked;
            ProtectSlider.IsEnabled = !IsLocked;
            SlogBox.IsEnabled = !IsLocked;
            ResetButton.IsEnabled = !IsLocked;
            PickImageButton.IsEnabled = !IsLocked && !testIsolation;
            CompareButton.IsEnabled = !IsLocked && HasReference;
            RefreshButton.IsEnabled = !IsLocked && _lutReady && HasReference;
            ExportButton.IsEnabled = !IsLocked && !testIsolation && _lutReady;
            ExportAllButton.IsEnabled = !IsLocked && !testIsolation && _lutReady;
            GoSettingsButton.IsEnabled = !IsLocked;
            PlayPauseButton.IsEnabled = !IsLocked && _videoReady;
            PreviousFrameButton.IsEnabled = !IsLocked && _videoReady;
            NextFrameButton.IsEnabled = !IsLocked && _videoReady;
            PositionSlider.IsEnabled = !IsLocked && _videoReady;
            if (_active && !IsLocked && _previewPending && _previewOperation is null) _previewTimer.Start();
        }

        private async void OnPickLut(object sender, RoutedEventArgs args)
        {
            if (IsLocked || global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) return;
            string? path = await PickFileAsync(new[] { ".cube" });
            if (path is not null && _active) await LoadLutAsync(path);
        }

        private async Task LoadLutAsync(string path)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
                ? !global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(path)
                : false)
            {
                ShowError("LUT 不在测试隔离区", "隔离模式只允许读取本项目 TestRoot 内的测试 LUT。");
                return;
            }
            int version = ++_lutVersion;
            _loadingLut = true;
            UpdateControls();
            PauseVideo();
            InvalidatePreview();
            _inputPath = path;
            LutPathText.Text = Path.GetFileName(path);
            ToolTipService.SetToolTip(LutPathText, path);
            _lutReady = false;
            LutHeaderGridSize.Visibility = Visibility.Collapsed;
            ClearPreview();
            LutInfoText.Text = "正在校验…";
            try
            {
                CubeLut cube = await Task.Run(() => CubeLut.Load(path));
                if (version != _lutVersion || !_active) return;
                _lutReady = true;
                RememberMedia(lut: path);
                _compare.Select("wipe");
                CompareButton.IsChecked = false;
                WipeButton.IsChecked = true;
                ResultButton.IsChecked = false;
                string domain = FormattableString.Invariant($"DOMAIN {cube.DomainMin.X} {cube.DomainMin.Y} {cube.DomainMin.Z} → {cube.DomainMax.X} {cube.DomainMax.Y} {cube.DomainMax.Z}");
                MediaTools.Core.Logging.AppLog.Info("LUT", $"cube解析成功 路径={path} LUT_3D_SIZE={cube.Size} domain={domain}");
                LutInfoText.Text = $"{cube.Size}×{cube.Size}×{cube.Size} · {domain}";
                LutHeaderGridSizeText.Text = $"{cube.Size}³";
                LutHeaderGridSize.Visibility = Visibility.Visible;
                StatusText.Text = "LUT 已加载。";
                QueuePreview();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or FormatException or OverflowException)
            {
                if (version != _lutVersion || !_active) return;
                _lutReady = false;
                LutInfoText.Text = "LUT 未加载";
                MediaTools.Core.Logging.AppLog.Warn("LUT", $"cube解析失败 路径={path} 原因={error.Message}", error);
                ShowError("LUT 解析失败", error.Message);
            }
            finally
            {
                if (version == _lutVersion)
                {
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
            args.DragUIOverride.Caption = IsLocked ? string.Empty : "松手即加载：.cube / 视频 / 图片";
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
                }
                count = items.Count;
                if (paths.Count == 0)
                {
                    ShowError("无法使用拖入内容", "请拖入本地文件（.cube / 视频 / 图片）；文件夹请用左侧「素材整理」。");
                    return;
                }
                plan = LutDropClassifier.Plan(paths);
                if (!plan.Usable)
                {
                    MediaTools.Core.Logging.AppLog.Info("LUT", "拖放已拒绝：不支持的文件类型；" + string.Join(" | ", paths));
                    ShowError("不支持的文件", "只接受 .cube 与常见视频/图片格式。" + Environment.NewLine + LutDropClassifier.Hint);
                    return;
                }
                if (plan.Rejected > 0)
                    MediaTools.Core.Logging.AppLog.Info("LUT", $"拖放已忽略不支持类型 {plan.Rejected} 项");
                if (plan.Ignored > 0 || plan.Rejected > 0)
                    DetailsText.Text = $"拖入 {count} 项：已取 1 个 LUT + {(plan.HasMedia ? "1 个参考素材" : "0 个参考素材")}，"
                        + $"忽略 {plan.Ignored} 个多余文件、跳过 {plan.Rejected} 个不支持的类型。";
            }
            catch (Exception error) { ShowError("读取拖放文件失败", error.Message); }
            finally { _selecting = false; deferral.Complete(); UpdateControls(); }
            if (plan is null || !_active) return;
            try
            {
                if (plan.LutPath is not null) await LoadLutAsync(plan.LutPath);
                if (plan.MediaPath is not null) await OpenReferenceAsync(plan.MediaPath);
            }
            catch (Exception error) { ShowError("加载拖入文件失败", error.Message); }
        }

        private async void OnPickImage(object sender, RoutedEventArgs args)
        {
            if (IsLocked || global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) return;
            var extensions = new List<string>(ImageExtensions);
            extensions.AddRange(VideoExtensions);
            string? path = await PickFileAsync(extensions);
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
            if (!_active) return;
            InvalidatePreview();
            CloseVideo();
            ClearPreview();
            _positionMilliseconds = 0;
            _durationMilliseconds = 0;
            _imagePath = string.Empty;
            _videoPath = string.Empty;
            ReferenceNameText.Text = Path.GetFileName(path);
            ToolTipService.SetToolTip(ReferenceNameText, path);
            CompareButton.IsChecked = !_lutReady;
            _compare.Select(_lutReady ? "wipe" : "original");
            WipeButton.IsChecked = _lutReady;
            ResultButton.IsChecked = false;
            TimeText.Text = string.Empty;
            bool video = LutDropClassifier.IsVideo(path);
            VideoTransport.Visibility = video ? Visibility.Visible : Visibility.Collapsed;
            TimeToolbar.Visibility = VideoTransport.Visibility;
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
                    BitmapImage original = await ReadBitmapAsync(path);
                    if (_active) OriginalImage.Source = original;
                }
                RememberMedia(reference: path);
            }
            catch (Exception error) { ShowError("参考素材打开失败", error.Message); }
            finally { _selecting = false; UpdateControls(); }
            if (_active) QueuePreview();
            UpdatePreviewVisibility();
        }

        private void RememberMedia(string? lut = null, string? reference = null)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled || !_settings.CanSave) return;
            var saved = _settings.Snapshot;
            if (lut is not null) saved.Workspace.LutPath = lut;
            if (reference is not null) saved.Workspace.ReferencePath = reference;
            try { _settings.Save(saved); }
            catch (Exception error) { ShowError("上次路径未保存", error.Message); }
        }

        private async Task<string?> PickFileAsync(IEnumerable<string> extensions)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) return null;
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

        private LutSplitRequest Capture(string action, string output = "", string? mode = null) =>
            new LutSplitRequest(action, _inputPath, output, mode ?? Mode,
                (int)Math.Round(ColorSlider.Value), (int)Math.Round(LightSlider.Value),
                (int)Math.Round(ProtectSlider.Value), SlogBox.IsOn,
                action == "preview" ? _imagePath : string.Empty);

        private void OnParameterChanged(object sender, RangeBaseValueChangedEventArgs args) => ParametersChanged();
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
        }

        private void OnSlogChanged(object sender, RoutedEventArgs args) => ParametersChanged();

        private void ParametersChanged()
        {
            if (!_ready) return;
            PauseVideo(queuePreview: false);
            UpdateParameterText();
            QueuePreview();
        }

        private void UpdateParameterText()
        {
            ColorValueText.Text = $"{ColorSlider.Value:0}%";
            LightValueText.Text = $"{LightSlider.Value:0}%";
            ProtectValueText.Text = $"{ProtectSlider.Value:0}%";
            PreviewModeText.Text = SelectedModeButton.Content as string ?? "当前模式";
            EffectPillText.Text = $"{PreviewModeText.Text} · C{ColorSlider.Value:0} L{LightSlider.Value:0} P{ProtectSlider.Value:0}";
            PreviewModeFoot.Text="MODE: " + EffectPillText.Text + (SlogBox.IsOn ? " · S-Log" : "");
            UpdateModeBrushes();
        }

        private void QueuePreview()
        {
            _previewVersion++;
            _previewPending = HasReference && (_videoPath.Length == 0 ? _lutReady : _videoReady);
            _previewFailure = string.Empty;
            // 状态栏文案只由 UpdatePreviewVisibility() 写，这里不再预写一次「更新中…」。
            UpdatePreviewVisibility();
            // 不重启节拍、不清空上一张效果；持续拖动也会处理快照，滑杆不被后台预览锁住。
            if (_active && !IsLocked && _previewPending && _previewOperation is null) _previewTimer.Start();
        }

        private void InvalidatePreview()
        {
            _previewVersion++;
            _referenceVersion++;
            _videoFrame = null;
            _previewPending = false;
            _previewOperation?.Cancel();
            _previewTimer.Stop();
        }

        private void OnReset(object sender, RoutedEventArgs args)
        {
            if (IsLocked) return;
            _ready = false;
            SelectMode(OriginalModeButton);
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
            if (_active && !IsLocked && _previewPending) await PreviewAsync();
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
            long referenceVersion = _referenceVersion;
            long position = _positionMilliseconds;
            long duration = _durationMilliseconds;
            string video = _videoPath;
            string previewRoot = global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
                ? Path.Combine(global::MediaTools.Core.AppPaths.TestRoot, "Temp", "MediaTools.WinUI", "LutPreview")
                : Path.Combine(Path.GetTempPath(), "MediaTools.WinUI", "LutPreview");
            string directory = Path.Combine(previewRoot, Guid.NewGuid().ToString("N"));
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
                && (!global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(previewRoot)
                    || !global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(directory)))
            {
                ShowError("预览目录不安全", "临时预览只能写入 TestRoot。");
                return;
            }
            using var source = new CancellationTokenSource();
            var previewClock = Stopwatch.StartNew();
            _previewOperation = source;
            LutSplitRequest request = Capture("preview", directory);
            bool applyLut = _lutReady;
            // 同一参考帧允许显示处理中间的参数快照；引用/模式已切换的结果一律丢弃。
            bool Current() => _active && !source.IsCancellationRequested
                && referenceVersion == _referenceVersion && request.Mode == Mode;
            try
            {
                using var shellTask = MainWindow.ActiveShell?.Tasks.Begin("lut", "LUT 预览");
                if (video.Length > 0)
                {
                    ToolStatus ffmpeg = ToolLocator.LocateFfmpeg(_settings.Snapshot.Tools, probeVersion: false);
                    string frame = Path.Combine(directory, "frame.png");
                    byte[]? cached = _videoFrame;
                    var extractionLog = new List<string>();
                    await Task.Run(() =>
                    {
                        if (cached is null) ExtractVideoFrame(ffmpeg, video, position, duration, frame, () => source.IsCancellationRequested, line =>
                        {
                            extractionLog.Add(line);
                            MediaTools.Core.Logging.AppLog.Info("LUT抽帧", line);
                        });
                        else { Directory.CreateDirectory(directory); File.WriteAllBytes(frame, cached); }
                    });
                    if (extractionLog.Count > 0 && _active)
                    {
                        string existing = DetailsText.Text == "暂无处理日志。" ? string.Empty : DetailsText.Text;
                        DetailsText.Text = existing + (existing.Length > 0 ? "\n" : string.Empty) + string.Join("\n", extractionLog);
                    }
                    if (!Current()) return;
                    byte[] frameBytes = cached ?? await File.ReadAllBytesAsync(frame, source.Token);
                    if (!Current()) return;
                    _videoFrame = frameBytes;
                    request = request with { ImagePath = frame };
                    if (!applyLut)
                    {
                        BitmapImage currentFrame = await ReadBitmapAsync(frame);
                        if (!Current()) return;
                        OriginalImage.Source = currentFrame;
                        ResultImage.Source = null;
                        UpdatePreviewVisibility();
                        return;
                    }
                }
                if (!Current()) return;
                var rendered = await RenderGpuAsync(request);
                if (!Current()) return;
                OriginalImage.Source = rendered.Original;
                ResultImage.Source = rendered.Preview;
                RenderMsText.Text = $"{rendered.Backend} · {previewClock.ElapsedMilliseconds}ms";
                ToolTipService.SetToolTip(RenderMsText, _gpuPreview?.LastFallbackReason ?? rendered.Backend);
                UpdatePreviewVisibility();
            }
            catch (Exception error)
            {
                if (Current()) { ShowError("预览失败", error.Message); _previewFailure = "预览失败"; }
            }
            finally
            {
                CleanupPreview(directory);
                _previewOperation = null;
                UpdateControls();
                // 必须重算一次状态栏：否则 processing 永远停在 true，界面一直显示「更新中…」。
                UpdatePreviewVisibility();
            }
        }

        /// <summary>
        /// #5 根治第二层：交给服务层的「安全时间戳 + 六级容错」阶梯。
        /// 旧实现把 -ss 放在 -i 前一次性输入定位且零容错，长视频尾 GOP 一坏就整帧失败并抛 NAL 报错。
        /// </summary>
        private static void ExtractVideoFrame(ToolStatus ffmpeg, string video, long position, long duration,
            string output, Func<bool> cancelled, Action<string> log)
        {
            if (!ffmpeg.Found)
            {
                string message = "抽帧失败：未找到 FFmpeg，请在工具设置中检查路径。";
                log(message);
                throw new InvalidOperationException("未找到 FFmpeg，请在工具设置中检查路径。");
            }
            if (cancelled()) return;
            log($"抽帧开始：路径={video} 目标={position}ms 时长={duration}ms");
            bool ok = LutFrameExtraction.TryExtract(ffmpeg.Path, video, position, duration, output,
                LutFrameExtraction.DefaultMaxWidth, out string error, log, cancelled);
            if (ok) return;
            if (cancelled()) return;
            log("抽帧最终失败：" + error);
            throw new IOException(error);
        }

        private void CleanupPreview(string directory)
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
                DetailsText.Text += "\n临时预览清理失败：" + directory + "\n" + error.Message;
                if (_active)
                {
                    PageFeedback.Title = "临时预览未清理";
                    PageFeedback.Message = "处理日志中保留了位置。";
                    PageFeedback.Severity = InfoBarSeverity.Warning;
                    PageFeedback.IsOpen = true;
                }
            }
        }

        private static async Task<BitmapImage> ReadBitmapAsync(string path)
        {
            StorageFile file = await StorageFile.GetFileFromPathAsync(path);
            using var stream = await file.OpenReadAsync();
            var bitmap = new BitmapImage { DecodePixelWidth = 900 };
            await bitmap.SetSourceAsync(stream);
            return bitmap;
        }

        private async Task OpenVideoAsync()
        {
            string path = _videoPath;
            long referenceVersion = _referenceVersion;
            StorageFile file = await StorageFile.GetFileFromPathAsync(path);
            if (!_active || path != _videoPath || referenceVersion != _referenceVersion) return;
            var properties = await file.Properties.RetrievePropertiesAsync(new[] { "System.Video.FrameRate" });
            if (!_active || path != _videoPath || referenceVersion != _referenceVersion) return;
            var videoProperties = await file.Properties.GetVideoPropertiesAsync();
            var encoding = await file.Properties.RetrievePropertiesAsync(new[] { "System.Video.Compression" });
            if (!_active || path != _videoPath || referenceVersion != _referenceVersion) return;
            string codec = encoding.TryGetValue("System.Video.Compression", out object? compression) && compression is not null
                ? compression.ToString() ?? "系统未提供" : "系统未提供";
            MediaTools.Core.Logging.AppLog.Info("LUT", $"视频探测 来源=Windows.Storage 路径={path} 宽={videoProperties.Width} 高={videoProperties.Height} 编码={codec} 时长毫秒={videoProperties.Duration.TotalMilliseconds:0.###}");
            _videoFps = properties.TryGetValue("System.Video.FrameRate", out object? rate) && rate is uint frameRate && frameRate > 0 ? frameRate / 1000.0 : 25;
            _player = new MediaPlayer { AutoPlay = false };
            _player.CommandManager.IsEnabled = false;
            _player.MediaOpened += OnVideoOpened;
            _player.MediaEnded += OnVideoEnded;
            _player.MediaFailed += OnVideoFailed;
            _mediaSource = MediaSource.CreateFromStorageFile(file);
            VideoPlayer.SetMediaPlayer(_player);
            _player.Source = _mediaSource;
        }

        private void OnVideoOpened(MediaPlayer sender, object args) => DispatcherQueue.TryEnqueue(() =>
        {
            if (!_active || sender != _player) return;
            InvalidatePreview();
            _durationMilliseconds = Math.Max(0, (long)sender.PlaybackSession.NaturalDuration.TotalMilliseconds);
            _videoReady = true;
            _positionMilliseconds = Math.Clamp(_positionMilliseconds, 0, MaximumPosition);
            sender.PlaybackSession.Position = TimeSpan.FromMilliseconds(_positionMilliseconds);
            _updatingPosition = true;
            PositionSlider.Maximum = Math.Max(1, MaximumPosition);
            PositionSlider.Value = _positionMilliseconds;
            _updatingPosition = false;
            UpdateTimeText();
            UpdateControls();
            QueuePreview();
        });

        private void OnVideoEnded(MediaPlayer sender, object args) => DispatcherQueue.TryEnqueue(() =>
        {
            if (!_active || sender != _player) return;
            PauseVideo();
            _positionMilliseconds = MaximumPosition;
            SetPosition(_positionMilliseconds);
        });

        private void OnVideoFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args) => DispatcherQueue.TryEnqueue(() =>
        {
            if (!_active || sender != _player) return;
            PauseVideo();
            _videoReady = false;
            UpdateControls();
            ShowError("视频播放失败", args.ErrorMessage + " 请检查系统解码支持或更换视频。");
        });

        // #5 根治第一层：位置绝不夹到「时长 − 1 帧」（那是文件最后一帧，长视频尾部常是没闭合的坏 GOP）。
        // 至少留 3 帧或 500ms，抽帧侧再按 LutFrameExtraction.ClampToSafe 二次夹紧。
        private long MaximumPosition => Math.Max(0,
            _durationMilliseconds - Math.Max(3 * VideoStepMilliseconds, LutFrameExtraction.TailMarginMilliseconds));

        private void OnPlayPause(object sender, RoutedEventArgs args)
        {
            if (IsLocked || !_videoReady || _player is null) return;
            try
            {
                if (_playing) PauseVideo();
                else
                {
                    InvalidatePreview();
                    if (_positionMilliseconds >= MaximumPosition) _player.PlaybackSession.Position = TimeSpan.Zero;
                    _playing = true;
                    PlayPauseIcon.Symbol = Symbol.Pause;
                    AutomationProperties.SetName(PlayPauseButton, "暂停参考视频并更新效果");
                    _player.Play();
                    _playbackTimer.Start();
                    UpdatePreviewVisibility();
                }
            }
            catch (Exception error) { PauseVideo(); ShowError("视频播放失败", error.Message); }
        }

        private void PauseVideo(bool queuePreview = true)
        {
            if (!_playing || _player is null) return;
            _player.Pause();
            _positionMilliseconds = Math.Clamp((long)_player.PlaybackSession.Position.TotalMilliseconds, 0, MaximumPosition);
            _playing = false;
            _playbackTimer.Stop();
            PlayPauseIcon.Symbol = Symbol.Play;
            AutomationProperties.SetName(PlayPauseButton, "播放参考视频");
            SyncPosition();
            InvalidatePreview();
            if (queuePreview) QueuePreview();
            else UpdatePreviewVisibility();
        }

        private void OnPlaybackTick(object? sender, object args)
        {
            if (!_active || !_playing || _player is null) return;
            _positionMilliseconds = Math.Clamp((long)_player.PlaybackSession.Position.TotalMilliseconds, 0, MaximumPosition);
            SyncPosition();
        }

        private void SyncPosition()
        {
            _updatingPosition = true;
            PositionSlider.Value = _positionMilliseconds;
            _updatingPosition = false;
            UpdateTimeText();
        }

        private void UpdateTimeText() => TimeText.Text = $"{FormatTime(_positionMilliseconds)} / {FormatTime(_durationMilliseconds)}";
        private static string FormatTime(long milliseconds) => TimeSpan.FromMilliseconds(milliseconds).ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture);

        private void OnPositionChanged(object sender, RangeBaseValueChangedEventArgs args)
        {
            if (!_ready || _updatingPosition || IsLocked || !_videoReady) return;
            SetPosition((long)Math.Round(args.NewValue));
        }

        private void OnPreviousFrame(object sender, RoutedEventArgs args) => StepVideo(-1);
        private void OnNextFrame(object sender, RoutedEventArgs args) => StepVideo(1);

        private void StepVideo(int direction)
        {
            if (IsLocked || !_videoReady || _player is null) return;
            PauseVideo(queuePreview: false);
            SetPosition(Stage4Interaction.FramePosition(_positionMilliseconds, direction, _videoFps, _durationMilliseconds));
        }

        private void SetPosition(long milliseconds)
        {
            if (IsLocked || !_videoReady || _player is null) return;
            try
            {
                PauseVideo(queuePreview: false);
                InvalidatePreview();
                _positionMilliseconds = Math.Clamp(milliseconds, 0, MaximumPosition);
                _player.PlaybackSession.Position = TimeSpan.FromMilliseconds(_positionMilliseconds);
                SyncPosition();
                QueuePreview();
            }
            catch (Exception error) { ShowError("视频定位失败", error.Message); }
        }

        private void CloseVideo()
        {
            _playbackTimer.Stop();
            if (_player is not null)
            {
                if (_playing) _positionMilliseconds = Math.Clamp((long)_player.PlaybackSession.Position.TotalMilliseconds, 0, MaximumPosition);
                _player.MediaOpened -= OnVideoOpened;
                _player.MediaEnded -= OnVideoEnded;
                _player.MediaFailed -= OnVideoFailed;
                VideoPlayer.SetMediaPlayer(null);
                _player.Dispose();
                _player = null;
            }
            _mediaSource?.Dispose();
            _mediaSource = null;
            _videoReady = false;
            _playing = false;
            PlayPauseIcon.Symbol = Symbol.Play;
            AutomationProperties.SetName(PlayPauseButton, "播放参考视频");
        }

        private void UpdatePreviewVisibility()
        {
            if (CompareButton.IsChecked == true && _compare.Mode != "original") _compare.Select("original");
            bool original = _compare.VisibleMode == "original";
            VideoPlayer.Visibility = _playing ? Visibility.Visible : Visibility.Collapsed;
            OriginalImage.Visibility = !_playing && (original || _compare.VisibleMode == "wipe") ? Visibility.Visible : Visibility.Collapsed;
            ResultImage.Visibility = !_playing && !original ? Visibility.Visible : Visibility.Collapsed;
            ResultEmptyText.Visibility = _playing || (original ? OriginalImage.Source : ResultImage.Source) is not null
                ? Visibility.Collapsed : Visibility.Visible;
            bool processing = _previewPending || _previewOperation is not null;
            ResultEmptyText.Text = !HasReference ? "选择参考图片或视频"
                : processing ? "正在更新预览…"
                : _previewFailure.Length > 0 ? "预览失败，请查看上方提示"
                : !_lutReady && !original ? "选择 LUT"
                : "暂无预览，请重新选择参考素材";
            CompareButton.Content = _videoPath.Length > 0 ? "当前帧原图" : "原图";
            // 状态栏文案的唯一写者：渲染中「更新中…」、播放中「原片播放」、失败「预览失败」，其余留空。
            // 页面上任何地方都不许再直接写 PreviewStateText，否则会与这里互相覆盖（「更新中…」常驻的根因）。
            PreviewStateText.Text = processing ? "更新中…" : _playing ? "原片播放"
                : _previewFailure.Length > 0 ? _previewFailure : string.Empty;
            PreviewStatusBar.Visibility = processing || _playing || _previewFailure.Length > 0
                ? Visibility.Visible : Visibility.Collapsed;
            UpdateWipe();
        }

        private async void OnExport(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
            {
                if (!_lutReady || !global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(_inputPath)) return;
                string output = Path.Combine(global::MediaTools.Core.AppPaths.TestRoot, "LutOutput",
                    LutSplitService.SuggestedFileName(_inputPath, Mode, (int)Math.Round(ColorSlider.Value),
                        (int)Math.Round(LightSlider.Value), (int)Math.Round(ProtectSlider.Value)));
                await RunOperationAsync(Capture("export", output), result =>
                {
                    StatusText.Text = result.Message;
                    DetailsText.Text += "\n" + string.Join("\n", result.Outputs);
                    return Task.CompletedTask;
                });
                return;
            }
            await ExportAsync(all: false);
        }
        private async void OnExportAll(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) return;
            await ExportAsync(all: true);
        }

        private async Task ExportAsync(bool all)
        {
            if (IsLocked || !_lutReady) return;
            PauseVideo();
            _previewTimer.Stop();
            _selecting = true;
            UpdateControls();
            string? output = null;
            try
            {
                if (all)
                {
                    var picker = new FolderPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
                    output = (await picker.PickSingleFolderAsync())?.Path;
                }
                else
                {
                    LutSplitRequest suggestion = Capture("export");
                    var picker = new FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
                    {
                        SuggestedFileName = LutSplitService.SuggestedFileName(suggestion.InputPath, suggestion.Mode,
                            suggestion.ColorStrength, suggestion.LightStrength, suggestion.Protect),
                        DefaultFileExtension = ".cube"
                    };
                    picker.FileTypeChoices.Add("Cube LUT", new List<string> { ".cube" });
                    output = (await picker.PickSaveFileAsync())?.Path;
                }
            }
            catch (Exception error) { ShowError("选择导出位置失败", error.Message); }
            finally { _selecting = false; UpdateControls(); }
            if (output is null || !_active) return;
            await RunOperationAsync(Capture("export", output, all ? "all" : Mode), result =>
            {
                StatusText.Text = result.Message;
                DetailsText.Text += "\n" + string.Join("\n", result.Outputs);
                return Task.CompletedTask;
            });
        }

        private async Task RunOperationAsync(LutSplitRequest request, Func<LutSplitResult, Task> onSuccess)
        {
            if (IsLocked || !_active) return;
            InvalidatePreview();
            using var source = new CancellationTokenSource();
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
                using var shellTask = MainWindow.ActiveShell?.Tasks.Begin("lut", request.Action == "inspect" ? "加载 LUT" : "导出 LUT");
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
                if (source.IsCancellationRequested)
                {
                    StatusText.Text = "已请求取消，请核对目标目录。";
                    DetailsText.Text += "\n导出可能已留下产物；未回滚或删除导出文件。";
                    return;
                }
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
            if (Frame.Navigate(typeof(SettingsPage), "tools")) Frame.BackStack.Clear();
            else ShowError("无法打开设置", "请从侧栏打开设置的外部工具组。");
        }

        private void ClearPreview()
        {
            OriginalImage.Source = null;
            ResultImage.Source = null;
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
