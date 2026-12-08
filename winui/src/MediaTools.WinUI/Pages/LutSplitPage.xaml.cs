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
using MediaTools.Modules.Scripting;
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
        private static readonly string[] ImageExtensions =
            { ".jpg", ".jpeg", ".png", ".bmp", ".tif", ".tiff", ".webp" };
        private static readonly string[] VideoExtensions =
            { ".mp4", ".mov", ".mkv", ".avi", ".m4v", ".webm", ".mts", ".m2ts" };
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
        private bool _previewPending;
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

        private bool IsLocked => _selecting || _operation is not null;
        private bool HasReference => _imagePath.Length > 0 || _videoPath.Length > 0;
        private ToggleButton SelectedModeButton => OriginalModeButton.IsChecked == true ? OriginalModeButton
            : LightModeButton.IsChecked == true ? LightModeButton : RebuildModeButton.IsChecked == true ? RebuildModeButton : ColorModeButton;
        private string Mode => SelectedModeButton.Tag as string ?? "color";

        public LutSplitPage()
        {
            StartupTrace.Run("Lut.InitializeComponent", InitializeComponent);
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
            PickLutButton.IsEnabled = !IsLocked;
            LutDropZone.AllowDrop = !IsLocked;
            foreach (ToggleButton button in new[] { ColorModeButton, LightModeButton, OriginalModeButton, RebuildModeButton })
                button.IsEnabled = !IsLocked;
            ColorSlider.IsEnabled = !IsLocked;
            LightSlider.IsEnabled = !IsLocked;
            ProtectSlider.IsEnabled = !IsLocked;
            SlogBox.IsEnabled = !IsLocked;
            ResetButton.IsEnabled = !IsLocked;
            PickImageButton.IsEnabled = !IsLocked;
            CompareButton.IsEnabled = HasReference;
            RefreshButton.IsEnabled = !IsLocked && _lutReady && HasReference;
            ExportButton.IsEnabled = !IsLocked && _lutReady;
            ExportAllButton.IsEnabled = !IsLocked && _lutReady;
            GoSettingsButton.IsEnabled = !IsLocked;
            PlayPauseButton.IsEnabled = !IsLocked && _videoReady;
            PreviousFrameButton.IsEnabled = !IsLocked && _videoReady;
            NextFrameButton.IsEnabled = !IsLocked && _videoReady;
            PositionSlider.IsEnabled = !IsLocked && _videoReady;
            if (_active && !IsLocked && _previewPending && _previewOperation is null) _previewTimer.Start();
        }

        private async void OnPickLut(object sender, RoutedEventArgs args)
        {
            if (IsLocked) return;
            string? path = await PickFileAsync(new[] { ".cube" });
            if (path is not null && _active) await LoadLutAsync(path);
        }

        private async Task LoadLutAsync(string path)
        {
            PauseVideo();
            InvalidatePreview();
            _inputPath = path;
            LutPathText.Text = Path.GetFileName(path);
            ToolTipService.SetToolTip(LutPathText, path);
            _lutReady = false;
            LutHeaderGridSize.Visibility = Visibility.Collapsed;
            ClearPreview();
            LutInfoText.Text = "正在校验…";
            await RunOperationAsync(Capture("inspect"), async result =>
            {
                _lutReady = true;
                _compare.Select("wipe");
                CompareButton.IsChecked = false;
                WipeButton.IsChecked = true;
                ResultButton.IsChecked = false;
                string domain=await Task.Run(()=>Stage4CubeMetadata.Domain(path));
                if (!_active) return;
                LutInfoText.Text = $"{result.Size}×{result.Size}×{result.Size} · {domain}";
                LutHeaderGridSizeText.Text = $"{result.Size}³";
                LutHeaderGridSize.Visibility = Visibility.Visible;
                QueuePreview();
            });
            if (!_lutReady) LutInfoText.Text = "LUT 未加载";
        }

        private void OnLutDragOver(object sender, DragEventArgs args)
        {
            args.AcceptedOperation = !IsLocked && args.DataView.Contains(StandardDataFormats.StorageItems)
                ? DataPackageOperation.Copy : DataPackageOperation.None;
            args.Handled = true;
        }

        private async void OnLutDrop(object sender, DragEventArgs args)
        {
            args.Handled = true;
            if (IsLocked) return;
            var deferral = args.GetDeferral();
            string? path = null;
            _selecting = true;
            UpdateControls();
            try
            {
                if (!args.DataView.Contains(StandardDataFormats.StorageItems)) return;
                var items = await args.DataView.GetStorageItemsAsync();
                if (items.Count == 1 && items[0] is StorageFile file
                    && string.Equals(Path.GetExtension(file.Path), ".cube", StringComparison.OrdinalIgnoreCase)) path = file.Path;
                else ShowError("无法加载 LUT", "请拖入一个 .cube 文件。");
            }
            catch (Exception error) { ShowError("读取拖放文件失败", error.Message); }
            finally { _selecting = false; deferral.Complete(); UpdateControls(); }
            if (path is not null && _active) await LoadLutAsync(path);
        }

        private async void OnPickImage(object sender, RoutedEventArgs args)
        {
            if (IsLocked) return;
            var extensions = new List<string>(ImageExtensions);
            extensions.AddRange(VideoExtensions);
            string? path = await PickFileAsync(extensions);
            if (path is null || !_active) return;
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
            string extension = Path.GetExtension(path).ToLowerInvariant();
            bool video = Array.IndexOf(VideoExtensions, extension) >= 0;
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
            }
            catch (Exception error) { ShowError("参考素材打开失败", error.Message); }
            finally { _selecting = false; UpdateControls(); }
            if (_active) QueuePreview();
            UpdatePreviewVisibility();
        }

        private async Task<string?> PickFileAsync(IEnumerable<string> extensions)
        {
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
            PreviewStateText.Text = _previewPending ? "更新中…" : string.Empty;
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
            long version = _previewVersion;
            long referenceVersion = _referenceVersion;
            long position = _positionMilliseconds;
            string video = _videoPath;
            string directory = Path.Combine(Path.GetTempPath(), "MediaTools.WinUI", "LutPreview", Guid.NewGuid().ToString("N"));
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
                    await Task.Run(() =>
                    {
                        if (cached is null) ExtractVideoFrame(ffmpeg, video, position, frame, () => source.IsCancellationRequested);
                        else { Directory.CreateDirectory(directory); File.WriteAllBytes(frame, cached); }
                    });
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
                        PreviewStateText.Text = FormatTime(position);
                        UpdatePreviewVisibility();
                        return;
                    }
                }
                if (!Current()) return;
                ToolStatus python = LutSplitService.LocatePython(_settings.Snapshot.Tools);
                LutSplitResult result = await Task.Run(() => new LutSplitService().Run(request, python,
                    isCancelled: () => source.IsCancellationRequested));
                if (!Current()) return;
                if (!result.Success)
                {
                    DetailsText.Text = result.Details.Length > 0 ? result.Details : result.Message;
                    if (!result.Cancelled) ShowError("预览失败", result.Message);
                    PreviewStateText.Text = "预览失败";
                    return;
                }
                BitmapImage original = await ReadBitmapAsync(Path.Combine(directory, "original.png"));
                BitmapImage preview = await ReadBitmapAsync(Path.Combine(directory, "preview.png"));
                if (!Current()) return;
                OriginalImage.Source = original;
                ResultImage.Source = preview;
                RenderMsText.Text = $"实时预览 · {previewClock.ElapsedMilliseconds}ms";
                PreviewStateText.Text = version != _previewVersion ? "更新中…"
                    : video.Length > 0 ? FormatTime(position) : string.Empty;
                UpdatePreviewVisibility();
            }
            catch (Exception error)
            {
                if (Current()) { ShowError("预览失败", error.Message); PreviewStateText.Text = "预览失败"; }
            }
            finally
            {
                CleanupPreview(directory);
                _previewOperation = null;
                UpdateControls();
            }
        }

        private static void ExtractVideoFrame(ToolStatus ffmpeg, string video, long position, string output, Func<bool> cancelled)
        {
            if (!ffmpeg.Found) throw new InvalidOperationException("未找到 FFmpeg，请在工具设置中检查路径。");
            if (cancelled()) return;
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            string arguments = "-hide_banner -loglevel error -nostdin -n -ss "
                + (position / 1000.0).ToString("0.000", CultureInfo.InvariantCulture)
                + " -i " + LutSplitService.QuoteArgument(video)
                + " -frames:v 1 -vf " + LutSplitService.QuoteArgument("scale='min(900,iw)':-2")
                + " -threads 1 " + LutSplitService.QuoteArgument(output);
            var lines = new Queue<string>();
            object gate = new object();
            void Log(string line) { lock (gate) { lines.Enqueue(line); while (lines.Count > 12) lines.Dequeue(); } }
            RunningProcess process = ExternalProcessRunner.RunStreaming(ffmpeg.Path, arguments, null, Log, Log);
            var timer = Stopwatch.StartNew();
            while (!process.HasExited)
            {
                if (cancelled() || timer.Elapsed > TimeSpan.FromSeconds(30))
                {
                    process.Kill();
                    var stopping = Stopwatch.StartNew();
                    while (!process.HasExited && stopping.Elapsed < TimeSpan.FromSeconds(3)) Thread.Sleep(25);
                    if (!process.HasExited) throw new IOException("FFmpeg 未确认退出，请先检查进程再重试。");
                    process.WaitForExit();
                    if (cancelled()) return;
                    throw new TimeoutException("视频取帧超过 30 秒，请重试或更换视频。");
                }
                Thread.Sleep(25);
            }
            process.WaitForExit();
            if (cancelled()) return;
            if (process.ExitCode != 0 || !File.Exists(output) || new FileInfo(output).Length == 0)
            {
                string details;
                lock (gate) details = string.Join(Environment.NewLine, lines);
                throw new IOException("视频当前帧提取失败。" + Environment.NewLine + details);
            }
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

        private long MaximumPosition => Math.Max(0, _durationMilliseconds - VideoStepMilliseconds);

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

        private void OnCompareChanged(object sender, RoutedEventArgs args)
        {
            if (_ready) UpdatePreviewVisibility();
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
            ResultEmptyText.Text = !HasReference ? "选择参考图片或视频" : !_lutReady && !original ? "选择 LUT" : "正在更新预览…";
            CompareButton.Content = _videoPath.Length > 0 ? "当前帧原图" : "原图";
            if (_playing) PreviewStateText.Text = "原片播放";
            UpdateWipe();
        }

        private async void OnExport(object sender, RoutedEventArgs args) => await ExportAsync(all: false);
        private async void OnExportAll(object sender, RoutedEventArgs args) => await ExportAsync(all: true);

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
            StatusText.Text = request.Action == "inspect" ? "正在加载 LUT…" : "正在导出 LUT…";
            DetailsText.Text = string.Empty;
            UpdateControls();
            try
            {
                using var shellTask = MainWindow.ActiveShell?.Tasks.Begin("lut", request.Action == "inspect" ? "加载 LUT" : "导出 LUT");
                ToolStatus python = LutSplitService.LocatePython(_settings.Snapshot.Tools);
                var progress = new Progress<PythonProgress>(value =>
                {
                    shellTask?.Report(value.Percent, value.Message);
                    if (!_active || _operation != source || source.IsCancellationRequested) return;
                    OperationProgress.IsIndeterminate = false;
                    OperationProgress.Value = value.Percent;
                    StatusText.Text = value.Message;
                });
                LutSplitResult result = await Task.Run(() => new LutSplitService().Run(request, python,
                    value => ((IProgress<PythonProgress>)progress).Report(value), () => source.IsCancellationRequested));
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
            PageFeedback.Title = title;
            PageFeedback.Message = message;
            PageFeedback.Severity = InfoBarSeverity.Error;
            PageFeedback.IsOpen = true;
        }
    }
}
