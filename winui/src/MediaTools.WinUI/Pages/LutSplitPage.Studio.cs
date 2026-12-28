#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using MediaTools.Services.Lut;
using Microsoft.UI.Windowing;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;

namespace MediaTools.WinUI.Pages;

public sealed partial class LutSplitPage
{
    private readonly Stage4CompareState _compare = new();
    private const VirtualKey BackslashKey = (VirtualKey)220;
    private const VirtualKey OpenBracketKey = (VirtualKey)219;
    private const VirtualKey CloseBracketKey = (VirtualKey)221;
    private bool _wipeDragging;
    private bool _zoomOneToOne;
    private bool _snappingSlider;
    private TextBlock? _valueDragging;
    private double _valueOrigin;
    private double _valueStart;
    private bool _valueMoved;
    private bool _editorClosing;
    private readonly List<string> _siblingCubes = new();
    private readonly List<string> _recentCubes = new();
    private readonly List<CubeSwitchItem> _allSwitchItems = new();
    private List<CubeSwitchItem> _visibleSwitchItems = new();
    private string _lutLibraryFolder = string.Empty;
    private string _lutFilterMode = "all";
    private int _lutSortMode;
    private bool _slog3BaseEnabled;
    private bool _flyoutOpen;
    private string _preFlyoutLutPath = string.Empty;
    private string _preFlyoutMode = "color";
    private bool _preFlyoutSlog3Base;
    private bool _flyoutAuditioned;
    private bool _flyoutRevertRequested;
    private System.Threading.CancellationTokenSource? _flyoutAuditionDebounce;
    private string _lastExportPath = string.Empty;
    private double _lastChromaDelta = -1;
    private double _lastLumaDelta = -1;
    private Flyout? _processingLogFlyout;
    private bool _previewFullscreen;
    private bool _fullscreenWasMaximized;

    private sealed record CubeSwitchItem(
        string Path,
        string Name,
        string Tag,
        int GridSize,
        bool IsFavorite,
        bool IsBuiltIn,
        int RecentRank,
        int DefaultOrder)
    {
        public string StarGlyph => IsFavorite ? "\uE735" : "\uE734";
        public double StarOpacity => IsFavorite ? 1.0 : 0.42;
        public string SizeBadge => GridSize >= 2 ? $"{GridSize}³" : "未知";
        public string FullTooltip => GridSize >= 2
            ? $"{Name}（{GridSize}×{GridSize}×{GridSize}）\n{Path}"
            : $"{Name}\n{Path}";
    }

    private readonly record struct CachedCubeGridSize(long Length, long LastWriteUtcTicks, int Size);
    private static readonly ConcurrentDictionary<string, CachedCubeGridSize> LutGridSizeCache = new(StringComparer.OrdinalIgnoreCase);

    private void CacheLutGridSize(string path, int size)
    {
        if (string.IsNullOrWhiteSpace(path) || size < 2) return;
        try
        {
            if (File.Exists(path))
            {
                var info = new FileInfo(path);
                LutGridSizeCache[path] = new CachedCubeGridSize(info.Length, info.LastWriteTimeUtc.Ticks, size);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException) { }
    }

    private static int ResolveCubeGridSize(string path, string builtInDir)
    {
        if (MediaTools.Services.Lut.BuiltInLuts.IsBuiltInCubePath(path, builtInDir))
            return MediaTools.Services.Lut.BuiltInLuts.DefaultGridSize;
        if (string.IsNullOrWhiteSpace(path)) return 0;
        try
        {
            if (!File.Exists(path)) return 0;
            var info = new FileInfo(path);
            if (LutGridSizeCache.TryGetValue(path, out var cached)
                && cached.Length == info.Length
                && cached.LastWriteUtcTicks == info.LastWriteTimeUtc.Ticks)
                return cached.Size;
            int size = MediaTools.Services.Lut.CubeLut.TryReadGridSize(path, out int parsed) ? parsed : 0;
            LutGridSizeCache[path] = new CachedCubeGridSize(info.Length, info.LastWriteTimeUtc.Ticks, size);
            return size;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return 0;
        }
    }

    private static bool ShiftHeld => (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & CoreVirtualKeyStates.Down) != 0;

    private void ConfigureStudioInteractions()
    {
        foreach (var capsule in new[] { ColorValueCapsule, LightValueCapsule, ProtectValueCapsule })
        {
            var local = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            capsule.Background = local;
            capsule.PointerEntered += (_, _) =>
            {
                var color = ((SolidColorBrush)StudioMotion.Brush(capsule, "StudioAccentBrush")).Color;
                color.A = 34;
                StudioMotion.ColorTo(local, color, 140);
            };
            capsule.PointerExited += (_, _) => StudioMotion.ColorTo(local, Microsoft.UI.Colors.Transparent, 140);
        }

        // 屏幕内「按住原图」按钮：与 \ 键共用同一状态机，鼠标按住看原图、松开即恢复。
        HoldOriginalButton.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) =>
        {
            if (!HasReference) return;
            _compare.Hold(true);
            UpdatePreviewVisibility();
        }), true);
        void ReleaseHold()
        {
            if (!_compare.OriginalHeld) return;
            _compare.Hold(false);
            UpdatePreviewVisibility();
        }
        HoldOriginalButton.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => ReleaseHold()), true);
        HoldOriginalButton.PointerCanceled += (_, _) => ReleaseHold();
        HoldOriginalButton.PointerCaptureLost += (_, _) => ReleaseHold();
        HoldOriginalButton.PointerExited += (_, _) => { if (!HoldOriginalButton.IsPressed) ReleaseHold(); };

        // 进度条拖拽全周期使用 handledEventsToo + 内部 Thumb DragStarted/DragCompleted 双重挂钩，
        // 避免 Slider 轨道与 Thumb 之间移交捕获或吞事件导致松手后无法恢复拖动前的播放状态。
        PositionSlider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPositionSliderPointerPressed), true);
        PositionSlider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnPositionSliderPointerEnded), true);
        PositionSlider.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(OnPositionSliderPointerEnded), true);
        PositionSlider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnPositionSliderPointerCaptureLost), true);
        PositionSlider.Loaded += OnPositionSliderLoaded;

        ChromaDeltaTrack.SizeChanged += (_, _) => RefreshDeltaBarWidths();
        LumaDeltaTrack.SizeChanged += (_, _) => RefreshDeltaBarWidths();

        PreviewKeyDown += OnStudioPreviewKeyDown;
        KeyDown += OnStudioKeyDown;
        KeyUp += OnStudioKeyUp;
        AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnStudioPointerReleased), true);
        Unloaded += OnStudioUnloaded;
        LostFocus += (_, _) =>
        {
            if (_compare.OriginalHeld && (InputKeyboardSource.GetKeyStateForCurrentThread(BackslashKey) & CoreVirtualKeyStates.Down) == 0)
            {
                _compare.Hold(false);
                UpdatePreviewVisibility();
            }
        };
    }

    private bool _positionThumbWired;

    private void OnPositionSliderLoaded(object sender, RoutedEventArgs args)
    {
        if (_positionThumbWired) return;
        Thumb? thumb = FindDescendant<Thumb>(PositionSlider);
        if (thumb is null) return;
        _positionThumbWired = true;
        thumb.DragStarted += OnPositionThumbDragStarted;
        thumb.DragCompleted += OnPositionThumbDragCompleted;
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is T nested) return nested;
        }
        return null;
    }

    private void OnStudioUnloaded(object sender, RoutedEventArgs args) => LeaveStudioPage();

    private void LeaveStudioPage()
    {
        try
        {
            bool wasActive = _active;
            if (wasActive) MediaTools.Core.Logging.AppLog.Info("LUT", $"离页释放开始 hasLut={_lutReady} hasFrame={_cachedFrame is not null}");
            SetPreviewFullscreen(false);
            _active = false; _compare.Leave(); _wipeDragging = false; _valueDragging = null;
            _flyoutOpen = false;
            _backendFlyoutOpen = false;
            _scrubbingPosition = false;
            _resumePlaybackAfterScrub = false;
            CancelAndClear(ref _flyoutAuditionDebounce);
            CancelAndClear(ref _previewDebounce);
            _navigationVersion++;
            if (_probeOperation is not null) _selecting = false;
            CancelAndClear(ref _lutLoad);
            _operation?.Cancel(); InvalidatePreview(); CloseVideo();
            ReleaseCachedFrame();
            _playbackPool?.Clear();
            _cachedCube = null;
            _lutReady = false;
            if (_frameRenderer is { } renderer && !Shutdown.IsCancellationRequested)
            {
                // 页面由导航缓存持有。离页归还帧与色表纹理，退出令牌负责销毁共用设备。
                if (Shutdown.CanBeCanceled)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await renderer.ReleaseMediaAsync().ConfigureAwait(false);
                            MediaTools.Core.Logging.AppLog.Info("LUT", "离页释放 GPU 媒体纹理完成");
                        }
                        catch (ObjectDisposedException) { }
                        catch (OperationCanceledException) { }
                        catch (Exception error)
                        {
                            MediaTools.Core.Logging.AppLog.Warn("LUT", "离页释放 GPU 媒体纹理失败", error);
                            UiErrorBlackBox.Record("分离 LUT", error, "ReleaseMediaAsync");
                        }
                    });
                }
                else
                {
                    _frameRenderer = null;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await renderer.DisposeAsync().ConfigureAwait(false);
                        }
                        catch (ObjectDisposedException) { }
                        catch (OperationCanceledException) { }
                        catch (Exception error)
                        {
                            MediaTools.Core.Logging.AppLog.Warn("LUT", "离页销毁 GPU 渲染器失败", error);
                            UiErrorBlackBox.Record("分离 LUT", error, "DisposeAsync");
                        }
                    });
                }
            }
            ResultClipLayer.Clip = null;
            ResultImage.Clip = null;
            OriginalImage.Source = null; ResultImage.Source = null;
            OriginalSideImage.Source = null; ResultSideImage.Source = null;
        }
        catch (Exception error)
        {
            MediaTools.Core.Logging.AppLog.Error("LUT", "离页清理异常", error);
            UiErrorBlackBox.Record("分离 LUT", error, "LeaveStudioPage");
        }
    }

    private bool InputFocused() => StudioInputFocus.IsEditing(FocusManager.GetFocusedElement(XamlRoot) as DependencyObject);

    private void OnStudioPreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Space || !_active || args.Handled || _flyoutOpen || InputFocused()) return;
        if (_backendFlyoutOpen) return;
        args.Handled = true;
        OnPlayPause(sender, args);
    }

    private void OnStudioPointerReleased(object sender, PointerRoutedEventArgs args)
    {
        if (!_active || args.OriginalSource is not DependencyObject source) return;
        ButtonBase? button = FindAncestorButton(source);
        if (button is null) return;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!_active || _flyoutOpen || _backendFlyoutOpen || InputFocused()) return;
            DependencyObject? focused = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
            if (focused is null || (!ReferenceEquals(focused, button) && !IsDescendantOf(focused, button))) return;
            Focus(FocusState.Programmatic);
        });
    }

    private static ButtonBase? FindAncestorButton(DependencyObject source)
    {
        for (DependencyObject? current = source; current is not null; current = VisualTreeHelper.GetParent(current))
            if (current is ButtonBase button) return button;
        return null;
    }

    private static bool IsDescendantOf(DependencyObject candidate, DependencyObject ancestor)
    {
        for (DependencyObject? current = candidate; current is not null; current = VisualTreeHelper.GetParent(current))
            if (ReferenceEquals(current, ancestor)) return true;
        return false;
    }

    private void OnStudioKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (!_active || args.Handled || _flyoutOpen || InputFocused()) return;
        if (_backendFlyoutOpen) return;
        if (args.Key == BackslashKey) { _compare.Hold(true); UpdatePreviewVisibility(); args.Handled = true; }
        else if (args.Key is VirtualKey.Left or VirtualKey.Right) { StepVideo((args.Key == VirtualKey.Left ? -1 : 1) * (ShiftHeld ? 10 : 1)); args.Handled = true; }
        else if (args.Key == VirtualKey.F) { SetPreviewFullscreen(!_previewFullscreen); args.Handled = true; }
        else if (args.Key == VirtualKey.Escape && _previewFullscreen) { SetPreviewFullscreen(false); args.Handled = true; }
        else if (args.Key == VirtualKey.PageUp) { SetPosition(_positionMilliseconds - 5000); args.Handled = true; }
        else if (args.Key == VirtualKey.PageDown) { SetPosition(_positionMilliseconds + 5000); args.Handled = true; }
        else if (args.Key == VirtualKey.Home) { SetPosition(0); args.Handled = true; }
        else if (args.Key == VirtualKey.End) { SetPosition(MaximumPosition); args.Handled = true; }
        else if (args.Key == OpenBracketKey && PrevCubeButton.IsEnabled) { _ = StepSiblingCubeAsync(-1); args.Handled = true; }
        else if (args.Key == CloseBracketKey && NextCubeButton.IsEnabled) { _ = StepSiblingCubeAsync(1); args.Handled = true; }
    }

    private void OnStudioKeyUp(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == BackslashKey) { _compare.Hold(false); UpdatePreviewVisibility(); args.Handled = true; }
    }

    private void OnShowProcessingLog(object sender, RoutedEventArgs args)
    {
        if (_processingLogFlyout is not null)
        {
            _processingLogFlyout.Hide();
            return;
        }
        string text = string.IsNullOrWhiteSpace(DetailsText.Text) ? "暂无处理日志。" : DetailsText.Text;
        var content = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
            FontSize = 12,
            Foreground = StudioMotion.Brush(DetailsButton, "StudioTextPrimaryBrush")
        };
        var scroller = new ScrollViewer
        {
            Content = content,
            MaxWidth = 520,
            MaxHeight = 420,
            Padding = new Thickness(0, 0, 12, 0),
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        var flyout = new Flyout
        {
            Content = scroller,
            Placement = FlyoutPlacementMode.BottomEdgeAlignedRight
        };
        flyout.Closed += (_, _) =>
        {
            if (ReferenceEquals(_processingLogFlyout, flyout)) _processingLogFlyout = null;
        };
        _processingLogFlyout = flyout;
        flyout.ShowAt(DetailsButton);
    }

    private void OnComparisonMode(object sender, RoutedEventArgs args)
    {
        if (!_ready || sender is not ToggleButton button) return;
        _compare.Select((string)button.Tag);
        SyncCompareButtons();
        UpdatePreviewVisibility();
    }

    private void SyncCompareButtons()
    {
        WipeButton.IsChecked = _compare.Mode == "wipe";
        SideBySideButton.IsChecked = _compare.Mode == "side";
        ResultButton.IsChecked = _compare.Mode == "result";
        CompareButton.IsChecked = _compare.Mode == "original";
    }

    private void OnZoomToggle(object sender, RoutedEventArgs args)
    {
        _zoomOneToOne = ZoomToggleButton.IsChecked == true;
        ZoomToggleButton.Content = _zoomOneToOne ? "1:1" : "适应";
        ApplyZoomMode();
        UpdateWipe();
    }

    private void ApplyZoomMode()
    {
        bool zoomed = _zoomOneToOne && _compare.VisibleMode != "side" && _cachedFrame is { Width: > 0, Height: > 0 };
        if (zoomed && _cachedFrame is { } frame)
        {
            ZoomScrollViewer.HorizontalScrollMode = ScrollMode.Auto;
            ZoomScrollViewer.VerticalScrollMode = ScrollMode.Auto;
            ZoomScrollViewer.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            ZoomScrollViewer.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            SingleImageStage.Width = frame.Width;
            SingleImageStage.Height = frame.Height;
            OriginalImage.Stretch = Stretch.None;
            ResultImage.Stretch = Stretch.None;
        }
        else
        {
            ZoomScrollViewer.HorizontalScrollMode = ScrollMode.Disabled;
            ZoomScrollViewer.VerticalScrollMode = ScrollMode.Disabled;
            ZoomScrollViewer.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            ZoomScrollViewer.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            SingleImageStage.Width = double.NaN;
            SingleImageStage.Height = double.NaN;
            OriginalImage.Stretch = Stretch.Uniform;
            ResultImage.Stretch = Stretch.Uniform;
        }
    }

    private void OnStageSizeChanged(object sender, SizeChangedEventArgs args)
    {
        double width = args.NewSize.Width; bool stacked = width<=1080;
        bool narrow = width<=760;
        double sidePad = narrow ? 14 : stacked ? 20 : 28;
        double topPad = 56 + (narrow ? 10 : 12);
        double bottomPad = narrow ? 20 : stacked ? 24 : 20;
        HeaderGrid.Margin = new Thickness(sidePad, topPad, sidePad, 12);
        WorkspaceGrid.Padding = new Thickness(sidePad, 0, sidePad, bottomPad);
        PageFeedback.Margin = new Thickness(sidePad, 8, sidePad, 0);

        // 顶栏断点：窄屏时把 LUT 快切槽自然折到第二行，绝不裁切。
        HeaderGrid.WrapMiddle = narrow;
        LutDropZone.HorizontalAlignment = narrow ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        LutDropZone.MaxWidth = narrow ? double.PositiveInfinity : Math.Max(320, width - 340);

        // 宽屏一屏全高暗房（零外层滚动），中/窄屏堆叠滚动。
        WorkspaceScroll.VerticalScrollBarVisibility = stacked ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        WorkspaceScroll.VerticalContentAlignment = stacked ? VerticalAlignment.Top : VerticalAlignment.Stretch;
        PrimaryRow.Height = stacked ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        ControlsColumn.Width = stacked ? new GridLength(0) : new GridLength(344);
        Grid.SetColumn(ControlsPanel, stacked ? 0 : 1);
        Grid.SetRow(ControlsPanel, stacked ? 1 : 0);
        Viewport.Height = stacked ? Math.Clamp(width * 0.56, 280, 420) : double.NaN;

        // 监视器顶栏窄屏折行
        Grid.SetColumnSpan(ReferenceGroup, narrow ? 3 : 1);
        Grid.SetRow(ComparisonPanel, narrow ? 1 : 0);
        Grid.SetColumn(ComparisonPanel, narrow ? 0 : 1);
        Grid.SetColumnSpan(ComparisonPanel, narrow ? 2 : 1);
        Grid.SetRow(HoldOriginalButton, narrow ? 1 : 0);
        Grid.SetColumn(HoldOriginalButton, 2);

        // 底部播控条：后端状态文本最宽约 600，左侧播控含进度条至少需约 600；页面宽度不足 2100 时
        // 整体折到次行，避免长状态把进度条挤成 0 宽而无法拖动（1920 宽窗口实测会触发）。
        bool wrapFooterTelemetry = width <= 2100;
        FooterBar.RowSpacing = wrapFooterTelemetry ? 4 : 0;
        Grid.SetColumnSpan(VideoTransport, wrapFooterTelemetry ? 2 : 1);
        Grid.SetColumnSpan(StaticFootHint, wrapFooterTelemetry ? 2 : 1);
        Grid.SetRow(FooterTelemetry, wrapFooterTelemetry ? 1 : 0);
        Grid.SetColumn(FooterTelemetry, wrapFooterTelemetry ? 0 : 1);
        Grid.SetColumnSpan(FooterTelemetry, wrapFooterTelemetry ? 2 : 1);
        FooterTelemetry.HorizontalAlignment = wrapFooterTelemetry ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;

        UpdateWipe();
    }

    private void OnViewportSizeChanged(object sender, SizeChangedEventArgs args) => UpdateWipe();

    /// <summary>计算当前参考帧在 Viewport 中的实际渲染矩形，让分屏线和标签严丝合缝贴合画幅而非黑边。</summary>
    private Rect ComputeRenderedImageRect()
    {
        double vw = Viewport.ActualWidth, vh = Viewport.ActualHeight;
        if (vw <= 0 || vh <= 0) return new Rect(0, 0, 0, 0);
        if (_zoomOneToOne || _cachedFrame is not { Width: > 0, Height: > 0 } frame) return new Rect(0, 0, vw, vh);
        double scale = Math.Min(vw / frame.Width, vh / frame.Height);
        double rw = Math.Min(vw, frame.Width * scale);
        double rh = Math.Min(vh, frame.Height * scale);
        return new Rect((vw - rw) / 2.0, (vh - rh) / 2.0, rw, rh);
    }

    private void UpdateWipe()
    {
        if (Viewport is null) return;
        double vw = Viewport.ActualWidth, vh = Viewport.ActualHeight;
        string visible = _compare.VisibleMode;
        bool side = visible == "side";
        bool wipe = visible == "wipe";
        bool hasFrameBitmap = _cachedFrame is { Width: > 0, Height: > 0 } && (OriginalImage.Source is not null || ResultImage.Source is not null);

        ZoomScrollViewer.Visibility = side ? Visibility.Collapsed : Visibility.Visible;
        SideBySideGrid.Visibility = side && HasReference ? Visibility.Visible : Visibility.Collapsed;

        Rect img = ComputeRenderedImageRect();
        // 沉浸式画幅框：适应模式下紧贴实际视频/图像尺寸并应用圆角细边，消除四周黑框割裂感。
        ResultImage.Clip = null;
        double splitX;
        if (_zoomOneToOne && _cachedFrame is { Width: > 0, Height: > 0 } zoomFrame)
        {
            double stageW = SingleImageStage.ActualWidth > 0 ? SingleImageStage.ActualWidth : zoomFrame.Width;
            double stageH = SingleImageStage.ActualHeight > 0 ? SingleImageStage.ActualHeight : zoomFrame.Height;
            SetHostSize(MediaFrameHost, zoomFrame.Width, zoomFrame.Height);
            MediaFrameHost.CornerRadius = new CornerRadius(0);
            MediaFrameRim.Visibility = Visibility.Collapsed;
            double zoomSplit = Math.Round(zoomFrame.Width * _compare.Split / 100.0);
            SetWipeClip(wipe ? new Rect(zoomSplit, 0, Math.Max(0, zoomFrame.Width - zoomSplit), zoomFrame.Height) : null);
            splitX = Math.Round(stageW * _compare.Split / 100.0);
        }
        else if (hasFrameBitmap && img.Width > 1 && img.Height > 1)
        {
            double frameW = Math.Round(img.Width);
            double frameH = Math.Round(img.Height);
            double frameX = Math.Round((vw - frameW) / 2.0);
            double frameY = Math.Round((vh - frameH) / 2.0);
            img = new Rect(frameX, frameY, frameW, frameH);
            SetHostSize(MediaFrameHost, frameW, frameH);
            MediaFrameHost.CornerRadius = new CornerRadius(10);
            MediaFrameRim.CornerRadius = new CornerRadius(10);
            MediaFrameRim.Visibility = Visibility.Visible;
            double localSplit = Math.Round(frameW * _compare.Split / 100.0);
            SetWipeClip(wipe ? new Rect(localSplit, 0, Math.Max(0, frameW - localSplit), frameH) : null);
            splitX = frameX + localSplit;
        }
        else
        {
            SetHostSize(MediaFrameHost, double.NaN, double.NaN);
            MediaFrameRim.Visibility = Visibility.Collapsed;
            double alignedSplitX = Math.Round(img.X + img.Width * _compare.Split / 100.0);
            SetWipeClip(wipe ? new Rect(alignedSplitX, 0, Math.Max(0, vw - alignedSplitX), vh) : null);
            splitX = alignedSplitX;
        }

        // 并排对比模式下左右两张画幅同样紧贴实际比例，不留黑边。
        if (side && _cachedFrame is { Width: > 0, Height: > 0 } sideFrame && vw > 40 && vh > 24)
        {
            double halfW = Math.Max(1, (vw - 33) / 2.0);
            double halfH = Math.Max(1, vh - 12);
            double s = Math.Min(halfW / sideFrame.Width, halfH / sideFrame.Height);
            double sw = Math.Max(1, Math.Round(sideFrame.Width * s));
            double sh = Math.Max(1, Math.Round(sideFrame.Height * s));
            SetHostSize(OriginalSideFrame, sw, sh);
            SetHostSize(ResultSideFrame, sw, sh);
        }
        else
        {
            SetHostSize(OriginalSideFrame, double.NaN, double.NaN);
            SetHostSize(ResultSideFrame, double.NaN, double.NaN);
        }

        WipeOverlay.Visibility = wipe && HasReference && hasFrameBitmap && !_zoomOneToOne ? Visibility.Visible : Visibility.Collapsed;
        double wipeHeight = Math.Max(0, img.Height);
        if (!Equals(WipeLineShadow.Height, wipeHeight)) WipeLineShadow.Height = wipeHeight;
        if (!Equals(WipeLine.Height, wipeHeight)) WipeLine.Height = wipeHeight;
        SetCanvasPoint(WipeLineShadow, splitX - WipeLineShadow.Width / 2.0, img.Y);
        SetCanvasPoint(WipeLine, splitX - WipeLine.Width / 2.0, img.Y);
        SetCanvasPoint(WipeKnob, splitX - 14, img.Y + img.Height / 2.0 - 14);

        // 原图/成片角标贴齐实际画幅边缘，避免在竖屏视频两侧留白区孤悬。
        double leftInset = Math.Clamp(img.X + 10, 10, Math.Max(10, vw - 90));
        double rightInset = Math.Clamp(vw - (img.X + img.Width) + 10, 10, Math.Max(10, vw - 160));
        double topInset = Math.Clamp(img.Y + 10, 10, Math.Max(10, vh - 40));
        SetPillMargin(OriginalPill, new Thickness(leftInset, topInset, 10, 10));
        SetPillMargin(EffectPill, new Thickness(10, topInset, rightInset, 10));

        OriginalPill.Visibility = HasReference && hasFrameBitmap && !side && visible != "result" ? Visibility.Visible : Visibility.Collapsed;
        EffectPill.Visibility = HasReference && hasFrameBitmap && !side && visible != "original" ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void SetHostSize(FrameworkElement host, double width, double height)
    {
        if (!Equals(host.Width, width)) host.Width = width;
        if (!Equals(host.Height, height)) host.Height = height;
    }

    private static void SetPillMargin(FrameworkElement pill, Thickness margin)
    {
        if (pill.Margin != margin) pill.Margin = margin;
    }

    private static void SetCanvasPoint(FrameworkElement element, double left, double top)
    {
        if (!Equals(Canvas.GetLeft(element), left)) Canvas.SetLeft(element, left);
        if (!Equals(Canvas.GetTop(element), top)) Canvas.SetTop(element, top);
    }

    private void SetWipeClip(Rect? rect)
    {
        if (rect is not Rect clip)
        {
            if (ResultClipLayer.Clip is not null) ResultClipLayer.Clip = null;
            return;
        }
        if (ResultClipLayer.Clip is RectangleGeometry geo)
        {
            if (geo.Rect != clip) geo.Rect = clip;
            return;
        }
        ResultClipLayer.Clip = new RectangleGeometry { Rect = clip };
    }

    private void OnWipePressed(object sender, PointerRoutedEventArgs args)
    {
        if (_compare.VisibleMode != "wipe" || _zoomOneToOne) return;
        _wipeDragging = true;
        Viewport.CapturePointer(args.Pointer);
        MoveWipe(args);
    }

    private void OnWipeMoved(object sender, PointerRoutedEventArgs args) { if (_wipeDragging) MoveWipe(args); }
    private void OnWipeReleased(object sender, PointerRoutedEventArgs args) { _wipeDragging = false; Viewport.ReleasePointerCaptures(); }

    private void MoveWipe(PointerRoutedEventArgs args)
    {
        Rect img = ComputeRenderedImageRect();
        double x = args.GetCurrentPoint(Viewport).Position.X;
        double pct = img.Width > 10
            ? Stage4Interaction.Percent(x, img.X + img.Width, img.X)
            : Stage4Interaction.Percent(x, Viewport.ActualWidth);
        _compare.Move(pct);
        UpdateWipe();
        args.Handled = true;
    }

    private void OnViewportDoubleTapped(object sender, DoubleTappedRoutedEventArgs args)
    {
        if (!_active) return;
        SetPreviewFullscreen(!_previewFullscreen);
        args.Handled = true;
    }

    private void SetPreviewFullscreen(bool enabled)
    {
        if (_previewFullscreen == enabled) return;
        AppWindow? appWindow = Shell?.AppWindow;
        if (appWindow is null)
        {
            if (enabled) Shell?.ShowToast("无法进入全屏：窗口宿主尚未就绪");
            return;
        }
        try
        {
            if (enabled)
            {
                _fullscreenWasMaximized = appWindow.Presenter is OverlappedPresenter
                    { State: OverlappedPresenterState.Maximized };
                appWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
                _previewFullscreen = true;
                StartupTrace.Mark("Lut.Fullscreen.enter");
            }
            else
            {
                appWindow.SetPresenter(AppWindowPresenterKind.Default);
                if (_fullscreenWasMaximized && appWindow.Presenter is OverlappedPresenter presenter)
                    presenter.Maximize();
                _previewFullscreen = false;
                StartupTrace.Mark("Lut.Fullscreen.exit");
            }
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or COMException)
        {
            MediaTools.Core.Logging.AppLog.Warn("LUT.Fullscreen", enabled ? "进入全屏失败" : "退出全屏失败", error);
            Shell?.ShowToast((enabled ? "进入全屏失败：" : "退出全屏失败：") + error.Message);
        }
    }

    private Slider ParameterSlider(object tag) => (tag as string) switch { "light" => LightSlider, "protect" => ProtectSlider, _ => ColorSlider };
    private TextBlock ParameterLabel(object tag) => (tag as string) switch { "light" => LightValueText, "protect" => ProtectValueText, _ => ColorValueText };
    private TextBox ParameterEditor(object tag) => (tag as string) switch { "light" => LightEditor, "protect" => ProtectEditor, _ => ColorEditor };

    private void OnSliderWheel(object sender, PointerRoutedEventArgs args)
    {
        if (IsLocked || sender is not Slider slider || !slider.IsEnabled) return;
        slider.Value = Stage4Interaction.Wheel(slider.Value, args.GetCurrentPoint(slider).Properties.MouseWheelDelta, ShiftHeld, slider.Maximum);
        args.Handled = true;
    }

    private void OnValueWheel(object sender, PointerRoutedEventArgs args)
    {
        if (sender is FrameworkElement element) OnSliderWheel(ParameterSlider(element.Tag), args);
    }

    private void OnSliderDoubleTapped(object sender, DoubleTappedRoutedEventArgs args)
    {
        if (IsLocked || sender is not Slider slider || !slider.IsEnabled) return;
        slider.Value = slider == ProtectSlider ? 0 : 100;
        args.Handled = true;
    }

    private void OnSingleReset(object sender, RoutedEventArgs args)
    {
        if (IsLocked || sender is not FrameworkElement { Tag: string tag }) return;
        var slider = ParameterSlider(tag);
        if (!slider.IsEnabled) return;
        slider.Value = slider == ProtectSlider ? 0 : 100;
    }

    private void OnValueDoubleTapped(object sender, DoubleTappedRoutedEventArgs args)
    {
        if (sender is FrameworkElement element)
        {
            CloseEditor(ParameterEditor(element.Tag), false);
            OnSliderDoubleTapped(ParameterSlider(element.Tag), args);
        }
    }

    private void OnValuePressed(object sender, PointerRoutedEventArgs args)
    {
        if (IsLocked || sender is not TextBlock label) return;
        if (!ParameterSlider(label.Tag).IsEnabled) return;
        _valueDragging = label;
        _valueOrigin = args.GetCurrentPoint(this).Position.X;
        _valueStart = ParameterSlider(label.Tag).Value;
        _valueMoved = false;
        label.CapturePointer(args.Pointer);
        args.Handled = true;
    }

    private void OnValueMoved(object sender, PointerRoutedEventArgs args)
    {
        if (_valueDragging is null) return;
        double distance = args.GetCurrentPoint(this).Position.X - _valueOrigin;
        if (Math.Abs(distance) > 3) _valueMoved = true;
        if (_valueMoved)
        {
            var slider = ParameterSlider(_valueDragging.Tag);
            slider.Value = Math.Clamp(Math.Round(_valueStart + distance * (ShiftHeld ? .2 : .8)), 0, slider.Maximum);
        }
        args.Handled = true;
    }

    private void OnValueReleased(object sender, PointerRoutedEventArgs args)
    {
        if (_valueDragging is not TextBlock label) return;
        _valueDragging = null;
        label.ReleasePointerCaptures();
        // 零延迟即时切入数字输入框（砍掉旧版 500ms 迟滞感）。
        if (!_valueMoved && _active && !IsLocked && ParameterSlider(label.Tag).IsEnabled)
            OpenValueEditor(label);
        args.Handled = true;
    }

    private void OpenValueEditor(TextBlock label)
    {
        var editor = ParameterEditor(label.Tag);
        editor.Text = ParameterSlider(label.Tag).Value.ToString("0");
        label.Visibility = Visibility.Collapsed;
        editor.Visibility = Visibility.Visible;
        editor.Focus(FocusState.Programmatic);
        editor.SelectAll();
    }

    private void OnEditorKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (sender is not TextBox editor || args.Key is not (VirtualKey.Enter or VirtualKey.Escape)) return;
        CloseEditor(editor, args.Key == VirtualKey.Enter);
        args.Handled = true;
    }

    private void OnEditorLostFocus(object sender, RoutedEventArgs args)
    {
        if (sender is TextBox editor) CloseEditor(editor, true);
    }

    private void CloseEditor(TextBox editor, bool commit)
    {
        if (_editorClosing || editor.Visibility != Visibility.Visible) return;
        _editorClosing = true;
        var slider = ParameterSlider(editor.Tag);
        if (commit && !IsLocked && Stage4Interaction.TryValue(editor.Text, slider.Maximum, out double value))
            slider.Value = value;
        editor.Visibility = Visibility.Collapsed;
        ParameterLabel(editor.Tag).Visibility = Visibility.Visible;
        _editorClosing = false;
    }

    private void OnVideoWheel(object sender, PointerRoutedEventArgs args)
    {
        StepVideo(Math.Sign(args.GetCurrentPoint(PositionSlider).Properties.MouseWheelDelta) * (ShiftHeld ? 10 : 1));
        args.Handled = true;
    }

    // ─── 模式自解释：非生效通道明确降透明度锁定，用户不再空拖无效滑杆 ───
    private void UpdateChannelStates()
    {
        string mode = Mode;
        bool colorActive = mode is "color" or "rebuild";
        bool lightActive = mode is "light" or "rebuild";
        bool protectActive = mode is "color" or "light" or "rebuild";
        bool slogActive = mode is "color" or "rebuild";

        ColorChannelGroup.Opacity = colorActive ? 1.0 : 0.36;
        LightChannelGroup.Opacity = lightActive ? 1.0 : 0.36;
        ProtectChannelGroup.Opacity = protectActive ? 1.0 : 0.36;
        LowFrequencyPanel.Opacity = slogActive ? 1.0 : 0.36;

        ColorLockHint.Visibility = colorActive ? Visibility.Collapsed : Visibility.Visible;
        ColorLockHint.Text = mode == "light" ? "保留明暗模式不参与" : "原始效果模式不参与";
        LightLockHint.Visibility = lightActive ? Visibility.Collapsed : Visibility.Visible;
        LightLockHint.Text = mode == "color" ? "保留色彩模式不参与" : "原始效果模式不参与";
        ProtectLockHint.Visibility = protectActive ? Visibility.Collapsed : Visibility.Visible;

        ModeHintText.Text = mode switch
        {
            "color" => "保持原片明暗",
            "light" => "保持原片色彩",
            "rebuild" => "分别调节色彩与明暗比例",
            _ => "直接套用原 LUT"
        };

        SlogFormulaHint.Text = mode switch
        {
            "rebuild" => "开启后色彩 85% · 明暗上限 35%",
            "color" => "开启后色彩强度按 85% 收敛",
            _ => "仅在保留色彩 / 色彩明暗混合模式下生效"
        };

        ColorResetButton.Visibility = colorActive && Math.Abs(ColorSlider.Value - 100) >= 1 ? Visibility.Visible : Visibility.Collapsed;
        LightResetButton.Visibility = lightActive && Math.Abs(LightSlider.Value - 100) >= 1 ? Visibility.Visible : Visibility.Collapsed;
        ProtectResetButton.Visibility = protectActive && Math.Abs(ProtectSlider.Value) >= 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ─── LUT 文件夹库、同目录与最近 LUT 快切器 + 内置 S-Log3 还原 ───
    private string BuiltInLutDirectory()
    {
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
            return Path.Combine(global::MediaTools.Core.AppPaths.TestRoot, "BuiltInLuts");
        string? settingsDir = _settings.FilePath is not null ? Path.GetDirectoryName(_settings.FilePath) : null;
        string root = settingsDir ?? global::MediaTools.Core.AppPaths.AppFolder;
        return Path.Combine(root, "BuiltInLuts");
    }

    internal void ToggleSlog3BaseFromShell()
    {
        if (!_ready || IsLocked) return;
        if (IsBuiltInSlog3Active)
        {
            Shell?.ShowToast("当前主 LUT 已是内置 S-Log3 官方还原，无需重复叠加前置还原");
            return;
        }
        Slog3BaseToggle.IsChecked = !_slog3BaseEnabled;
        OnSlog3BaseToggle(Slog3BaseToggle, new RoutedEventArgs());
    }

    private void OnSlog3BaseToggle(object sender, RoutedEventArgs args)
    {
        if (!_ready) return;
        if (IsBuiltInSlog3Active)
        {
            _slog3BaseEnabled = false;
            UpdateSlog3BaseVisual();
            Shell?.ShowToast("当前主 LUT 已是内置 S-Log3 官方还原，无需重复叠加前置还原");
            return;
        }
        _slog3BaseEnabled = Slog3BaseToggle.IsChecked == true;
        UpdateSlog3BaseVisual();
        if (_slog3BaseEnabled && _compare.Mode == "original")
        {
            _compare.Select("wipe");
            SyncCompareButtons();
        }
        UpdateParameterText();
        if (HasReference) QueuePreview();
        UpdatePreviewVisibility();
    }

    private void UpdateSlog3BaseVisual()
    {
        if (Slog3BaseToggle is null || Slog3BaseDot is null) return;
        bool lockedByBuiltIn = IsBuiltInSlog3Active;
        if (lockedByBuiltIn) _slog3BaseEnabled = false;
        Slog3BaseToggle.IsChecked = _slog3BaseEnabled;
        if (Slog3BaseLabel is not null)
            Slog3BaseLabel.Text = lockedByBuiltIn ? "已含 S-Log3" : "S-Log3 还原";
        ToolTipService.SetToolTip(Slog3BaseToggle, lockedByBuiltIn
            ? "当前主 LUT 已内置 Sony S-Log3 官方还原，已自动锁定前置还原以防双重叠加；切换其他风格 LUT 后自动解锁"
            : "内置 Sony S-Log3/S-Gamut3.Cine → Rec.709 官方前置还原：查看灰片时开启，先还原 Rec.709 再叠加当前分离 LUT（不改写导出文件）");
        Slog3BaseDot.Fill = StudioMotion.Brush(Slog3BaseDot,
            lockedByBuiltIn ? "StudioSuccessBrush"
            : _slog3BaseEnabled ? "StudioAccentBrush" : "StudioTextTertiaryBrush");
        string origLabel = !_slog3BaseEnabled ? "原图" : _lutReady ? "S-Log3 还原基线" : "原始 S-Log3";
        if (OriginalPillText is not null) OriginalPillText.Text = origLabel;
        if (SideOriginalPillText is not null) SideOriginalPillText.Text = origLabel;
    }

    private async void OnLoadBuiltInLut(object sender, RoutedEventArgs args)
    {
        _flyoutAuditionDebounce?.Cancel();
        _flyoutRevertRequested = false;
        LutSwitcherFlyout.Hide();
        if (IsLocked || sender is not FrameworkElement { Tag: string id }) return;
        try
        {
            string path = await Task.Run(() => MediaTools.Services.Lut.BuiltInLuts.EnsureCubeFile(id, BuiltInLutDirectory()));
            if (!_active) return;
            await LoadLutAsync(path);
        }
        catch (Exception error)
        {
            ShowError("内置 S-Log3 LUT 加载失败", error.Message);
        }
    }

    private async void OnPickLutFolder(object sender, RoutedEventArgs args) => await PickLutFolderAsync();

    private async void OnPickLutFolderFromFlyout(object sender, RoutedEventArgs args)
    {
        LutSwitcherFlyout.Hide();
        await PickLutFolderAsync();
    }

    private async Task PickLutFolderAsync()
    {
        if (IsLocked || global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) return;
        _selecting = true;
        _previewTimer.Stop();
        PauseVideo();
        UpdateControls();
        string? folderPath = null;
        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
            var folder = await picker.PickSingleFolderAsync();
            folderPath = folder?.Path;
        }
        catch (Exception error)
        {
            ShowError("选择 LUT 文件夹失败", error.Message);
        }
        finally
        {
            _selecting = false;
            UpdateControls();
        }
        if (!string.IsNullOrWhiteSpace(folderPath) && _active)
            await ImportLutFolderAsync(folderPath, loadFirst: true);
    }

    private async Task ImportLutFolderAsync(string folderPath, bool loadFirst)
    {
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled && !global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(folderPath))
        {
            ShowError("目录不在测试隔离区", "隔离模式只允许读取 TestRoot 内的 LUT 目录。");
            return;
        }
        if (!Directory.Exists(folderPath))
        {
            ShowError("LUT 目录不存在", folderPath);
            return;
        }
        _lutLibraryFolder = Path.GetFullPath(folderPath);
        RememberMedia(lutFolder: _lutLibraryFolder);
        if (!await RefreshSiblingCubesAsync(_inputPath)) return;
        if (_siblingCubes.Count == 0)
        {
            ShowError("未找到 .cube 文件", "所选文件夹及其子目录内没有可加载的 .cube LUT。");
            return;
        }
        Shell?.ShowToast($"已导入 LUT 目录 · 共 {_siblingCubes.Count} 个 .cube，可用 [ ] 自由切换");
        if (loadFirst && (_inputPath.Length == 0 || !_siblingCubes.Any(p => string.Equals(p, _inputPath, StringComparison.OrdinalIgnoreCase))))
            await LoadLutAsync(_siblingCubes[0]);
    }

    private async void OnClearLutFolder(object sender, RoutedEventArgs args)
    {
        _lutLibraryFolder = string.Empty;
        RememberMedia(lutFolder: string.Empty);
        await RefreshSiblingCubesAsync(_inputPath);
    }

    private void OnLutSearchChanged(object sender, TextChangedEventArgs args) => ApplyLutSearchFilter();

    private void OnLutFilterClick(object sender, RoutedEventArgs args)
    {
        if (sender is not ToggleButton { Tag: string mode }) return;
        _lutFilterMode = mode;
        LutFilterAllButton.IsChecked = mode == "all";
        LutFilterFavButton.IsChecked = mode == "fav";
        LutFilterBuiltInButton.IsChecked = mode == "builtin";
        ApplyLutSearchFilter();
    }

    private void OnLutSortChanged(object sender, SelectionChangedEventArgs args)
    {
        // 初始化 XAML 时排序框先于列表触发 SelectionChanged。
        if (LutSortBox is null || SiblingLutList is null || LutSortBox.SelectedIndex < 0) return;
        _lutSortMode = LutSortBox.SelectedIndex;
        ApplyLutSearchFilter();
    }

    private void OnToggleFavoriteLut(object sender, RoutedEventArgs args)
    {
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled || !_settings.CanSave) return;
        if (sender is not FrameworkElement { Tag: string path } || string.IsNullOrWhiteSpace(path)) return;
        var saved = _settings.Snapshot;
        int existing = saved.Workspace.FavoriteLuts.FindIndex(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        bool added;
        if (existing >= 0)
        {
            saved.Workspace.FavoriteLuts.RemoveAt(existing);
            added = false;
        }
        else
        {
            saved.Workspace.FavoriteLuts.Insert(0, path);
            added = true;
        }
        try
        {
            _settings.SaveDeferred(saved);
            RebuildSwitchItems(_inputPath, _lutLibraryFolder.Length > 0);
            Shell?.ShowToast(added ? "已收藏 LUT（自动置顶）" : "已取消收藏");
        }
        catch (Exception error)
        {
            ShowError("收藏状态未保存", error.Message);
        }
    }

    private void ApplyLutSearchFilter()
    {
        if (SiblingLutList is null) return;
        string query = LutSearchBox?.Text?.Trim() ?? string.Empty;
        IEnumerable<CubeSwitchItem> items = _allSwitchItems;
        if (_lutFilterMode == "fav") items = items.Where(i => i.IsFavorite);
        else if (_lutFilterMode == "builtin") items = items.Where(i => i.IsBuiltIn);

        if (query.Length > 0)
        {
            items = items.Where(item => item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.Tag.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.SizeBadge.Contains(query, StringComparison.OrdinalIgnoreCase)
                || (item.GridSize >= 2 && item.GridSize.ToString(CultureInfo.InvariantCulture).Contains(query, StringComparison.OrdinalIgnoreCase))
                || Path.GetFileName(item.Path).Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        items = _lutSortMode switch
        {
            1 => items.OrderByDescending(i => i.IsFavorite).ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase),
            2 => items.OrderByDescending(item => item.IsFavorite).ThenBy(item => item.RecentRank).ThenBy(item => item.DefaultOrder),
            _ => items.OrderByDescending(i => i.IsFavorite).ThenBy(i => i.DefaultOrder)
        };

        _visibleSwitchItems = items.ToList();
        SiblingLutList.ItemsSource = _visibleSwitchItems;
        if (LutFlyoutEmptyText is not null)
        {
            LutFlyoutEmptyText.Visibility = _visibleSwitchItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            LutFlyoutEmptyText.Text = _lutFilterMode == "fav" ? "尚未收藏任何 LUT · 点击列表左侧星标即可置顶收藏" : "当前筛选条件下没有 LUT";
        }
        SyncFlyoutSelectionToActive();
    }

    private void SyncFlyoutSelectionToActive()
    {
        if (SiblingLutList is null || _visibleSwitchItems.Count == 0) return;
        int idx = _visibleSwitchItems.FindIndex(item => string.Equals(item.Path, _inputPath, StringComparison.OrdinalIgnoreCase));
        SiblingLutList.SelectedIndex = idx;
        if (idx >= 0) SiblingLutList.ScrollIntoView(_visibleSwitchItems[idx]);
    }

    private async void OnLutFlyoutOpened(object sender, object args)
    {
        _flyoutOpen = true;
        _preFlyoutLutPath = _inputPath;
        _preFlyoutMode = Mode;
        _preFlyoutSlog3Base = _slog3BaseEnabled;
        _flyoutAuditioned = false;
        _flyoutRevertRequested = false;
        LutSearchBox?.Focus(FocusState.Programmatic);
        if (await RefreshSiblingCubesAsync(_inputPath) && _flyoutOpen) SyncFlyoutSelectionToActive();
    }

    private async void OnLutFlyoutClosed(object sender, object args)
    {
        _flyoutOpen = false;
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
            StartupTrace.Mark($"Lut.Switcher.Closed revert={_flyoutRevertRequested} preview={_flyoutAuditioned}");
        _flyoutAuditionDebounce?.Cancel();
        _flyoutAuditionDebounce = null;
        if (_flyoutRevertRequested && _flyoutAuditioned)
        {
            _flyoutRevertRequested = false;
            _flyoutAuditioned = false;
            await RevertFlyoutAuditionAsync();
            return;
        }
        if (_flyoutAuditioned && _active && _inputPath.Length > 0)
            RememberMedia(lut: _inputPath);
        _flyoutAuditioned = false;
        if (_active && _inputPath.Length > 0) await RefreshSiblingCubesAsync(_inputPath);
        UpdateControls();
    }

    private async Task RevertFlyoutAuditionAsync()
    {
        if (!_active || Shutdown.IsCancellationRequested) return;
        ToggleButton targetMode = _preFlyoutMode switch
        {
            "light" => LightModeButton,
            "rebuild" => RebuildModeButton,
            "original" => OriginalModeButton,
            _ => ColorModeButton
        };
        if (!string.IsNullOrWhiteSpace(_preFlyoutLutPath) && File.Exists(_preFlyoutLutPath))
        {
            int restoreVersion = _lutVersion + 1;
            await LoadLutAsync(_preFlyoutLutPath, restoring: true, audition: (targetMode, _preFlyoutSlog3Base));
            if (!_active || !_lutReady || _lutVersion != restoreVersion) return;
        }
        else if (!string.IsNullOrWhiteSpace(_inputPath))
        {
            _inputPath = string.Empty;
            _lutLoad?.Cancel();
            SelectMode(targetMode);
            _slog3BaseEnabled = _preFlyoutSlog3Base;
            UpdateSlog3BaseVisual();
            _lutReady = false;
            _cachedCube = null;
            LutPathText.Text = "未加载 LUT（拖入文件/文件夹或选择）";
            LutInfoText.Text = "未加载 LUT";
            LutHeaderGridSize.Visibility = Visibility.Collapsed;
            UpdateParameterText();
            if (HasReference) QueuePreview();
        }
        if (!await RefreshSiblingCubesAsync(_inputPath)) return;
        UpdateControls();
        Shell?.ShowToast("已按 Esc 还原至预览前 LUT");
    }

    private async Task<string?> ResolveSwitchItemPathAsync(string rawPath)
    {
        if (rawPath.StartsWith("builtin:", StringComparison.OrdinalIgnoreCase))
        {
            string id = rawPath["builtin:".Length..];
            try { return await Task.Run(() => MediaTools.Services.Lut.BuiltInLuts.EnsureCubeFile(id, BuiltInLutDirectory())); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                if (_active) ShowError("内置 LUT 加载失败", error.Message);
                return null;
            }
        }
        return rawPath;
    }

    private async void OnLutFlyoutPreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled && args.Key is VirtualKey.Down or VirtualKey.Up or VirtualKey.Escape or VirtualKey.Enter)
            StartupTrace.Mark($"Lut.Switcher.Key={args.Key} open={_flyoutOpen} handled={args.Handled} sorting={LutSortBox.IsDropDownOpen}");
        if (!_flyoutOpen || args.Handled || LutSortBox.IsDropDownOpen) return;
        if (args.Key == VirtualKey.Escape)
        {
            args.Handled = true;
            _flyoutAuditionDebounce?.Cancel();
            _flyoutRevertRequested = _flyoutAuditioned;
            LutSwitcherFlyout.Hide();
            return;
        }
        // 搜索框和列表共用预览操作，按钮和排序框保留原生键盘行为。
        if (_visibleSwitchItems.Count == 0 || (LutSearchBox.FocusState == FocusState.Unfocused
            && FocusManager.GetFocusedElement(XamlRoot) is not ListViewItem)) return;
        if (args.Key is VirtualKey.Down or VirtualKey.Up)
        {
            args.Handled = true;
            int count = _visibleSwitchItems.Count;
            int current = SiblingLutList.SelectedIndex;
            if (current < 0)
                current = _visibleSwitchItems.FindIndex(item => string.Equals(item.Path, _inputPath, StringComparison.OrdinalIgnoreCase));
            int next = args.Key == VirtualKey.Down
                ? (current < 0 ? 0 : (current + 1) % count)
                : (current <= 0 ? count - 1 : current - 1);
            var item = _visibleSwitchItems[next];
            SiblingLutList.SelectedIndex = next;
            SiblingLutList.ScrollIntoView(item);
            ScheduleFlyoutAudition(item.Path);
        }
        else if (args.Key == VirtualKey.Enter)
        {
            args.Handled = true;
            _flyoutAuditionDebounce?.Cancel();
            _flyoutRevertRequested = false;
            var chosen = SiblingLutList.SelectedItem as CubeSwitchItem ?? _visibleSwitchItems.FirstOrDefault();
            LutSwitcherFlyout.Hide();
            if (chosen is not null)
            {
                if (await ResolveSwitchItemPathAsync(chosen.Path) is not string resolved) return;
                if (!string.Equals(resolved, _inputPath, StringComparison.OrdinalIgnoreCase))
                    await LoadLutAsync(resolved);
                else
                    RememberMedia(lut: resolved);
            }
        }
    }

    private void ScheduleFlyoutAudition(string path)
    {
        if (string.Equals(path, _inputPath, StringComparison.OrdinalIgnoreCase)) return;
        CancelAndClear(ref _flyoutAuditionDebounce);
        var cts = new System.Threading.CancellationTokenSource();
        _flyoutAuditionDebounce = cts;
        _ = RunFlyoutAuditionAsync(path, cts);
    }

    private async Task RunFlyoutAuditionAsync(string path, System.Threading.CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(110, cts.Token);
            if (cts.IsCancellationRequested || !_active || !_flyoutOpen) return;
            if (await ResolveSwitchItemPathAsync(path) is not string resolved) return;
            if (cts.IsCancellationRequested || !_active || !_flyoutOpen) return;
            _flyoutAuditioned = true;
            await LoadLutAsync(resolved, fromFlyoutPreview: true);
        }
        catch (TaskCanceledException) { }
    }

    private void UpdateLutHeaderIndexOnly(string activePath)
    {
        int activeIdx = _siblingCubes.FindIndex(p => string.Equals(p, activePath, StringComparison.OrdinalIgnoreCase));
        if (_siblingCubes.Count >= 2 && activeIdx >= 0)
        {
            LutIndexText.Text = $"{activeIdx + 1}/{_siblingCubes.Count}";
            LutIndexText.Visibility = Visibility.Visible;
        }
    }

    private int _libraryVersion;
    private readonly LutDirectoryCache _lutDirectoryCache = new();
    private string _activeLutCacheFolder = string.Empty;
    private Dictionary<string, int> _cubeGridSizes = new(StringComparer.OrdinalIgnoreCase);

    private async Task<bool> RefreshSiblingCubesAsync(string activePath)
    {
        int version = ++_libraryVersion;
        long navigation = _navigationVersion;
        string folder = _lutLibraryFolder;
        string builtInDir = BuiltInLutDirectory();
        if (_recentCubes.Count == 0 && _settings.Snapshot.Workspace.RecentLuts.Count > 0)
            _recentCubes.AddRange(_settings.Snapshot.Workspace.RecentLuts);
        var extras = new List<string>(_recentCubes.Count + _settings.Snapshot.Workspace.FavoriteLuts.Count + 1);
        if (!string.IsNullOrWhiteSpace(activePath)) extras.Add(activePath);
        extras.AddRange(_settings.Snapshot.Workspace.FavoriteLuts);
        extras.AddRange(_recentCubes);

        // 缓存优先：命中同一 LUT 文件夹库缓存时先毫秒级渲染切换清单，后台再差量校验刷新。
        string normalizedFolder = LutDirectoryCache.NormalizeRoot(folder);
        IReadOnlyList<LutDirectoryCacheEntry> cachedEntries = Array.Empty<LutDirectoryCacheEntry>();
        bool folderAllowed = !string.IsNullOrWhiteSpace(normalizedFolder)
            && (!global::MediaTools.Core.AppPaths.IsTestIsolationEnabled || global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(normalizedFolder));
        if (folderAllowed)
        {
            cachedEntries = _lutDirectoryCache.LoadForRoot(normalizedFolder);
            if (cachedEntries.Count > 0 && (_siblingCubes.Count == 0
                || !string.Equals(_activeLutCacheFolder, normalizedFolder, StringComparison.OrdinalIgnoreCase)))
            {
                _activeLutCacheFolder = normalizedFolder;
                _siblingCubes.Clear();
                var cachedSizes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (LutDirectoryCacheEntry item in cachedEntries)
                {
                    if (string.IsNullOrWhiteSpace(item.Path)) continue;
                    _siblingCubes.Add(item.Path);
                    if (item.GridSize > 0) cachedSizes[item.Path] = item.GridSize;
                }
                _cubeGridSizes = cachedSizes;
                RebuildSwitchItems(activePath, hasLibrary: true);
                UpdateControls();
            }
        }

        var cacheSnapshot = new Dictionary<string, LutDirectoryCacheEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (LutDirectoryCacheEntry item in cachedEntries)
            if (!string.IsNullOrWhiteSpace(item.Path))
                cacheSnapshot[item.Path] = item;

        var library = await Task.Run(() => ReadCubeDirectory(folder, activePath, builtInDir, extras, cacheSnapshot, _lutDirectoryCache));
        if (!_active || Shutdown.IsCancellationRequested || version != _libraryVersion || navigation != _navigationVersion) return false;
        _activeLutCacheFolder = library.HasLibrary ? normalizedFolder : string.Empty;
        _siblingCubes.Clear();
        _siblingCubes.AddRange(library.Files);
        _cubeGridSizes = library.GridSizes;
        if (!string.IsNullOrWhiteSpace(activePath))
        {
            bool changed = _recentCubes.Count == 0 || !string.Equals(_recentCubes[0], activePath, StringComparison.OrdinalIgnoreCase);
            _recentCubes.RemoveAll(p => string.Equals(p, activePath, StringComparison.OrdinalIgnoreCase));
            _recentCubes.Insert(0, activePath);
            if (_recentCubes.Count > 10) _recentCubes.RemoveRange(10, _recentCubes.Count - 10);
            if (changed && !global::MediaTools.Core.AppPaths.IsTestIsolationEnabled && _settings.CanSave)
            {
                try
                {
                    var saved = _settings.Snapshot;
                    saved.Workspace.RecentLuts = new List<string>(_recentCubes);
                    _settings.SaveDeferred(saved);
                }
                catch (Exception error)
                {
                    global::MediaTools.Core.Logging.AppLog.Warn("LUT", "保存最近使用 LUT 失败：" + error.Message);
                }
            }
        }

        RebuildSwitchItems(activePath, library.HasLibrary);
        return true;
    }

    private static (List<string> Files, bool HasLibrary, Dictionary<string, int> GridSizes) ReadCubeDirectory(
        string folder,
        string activePath,
        string builtInDir,
        IReadOnlyList<string> extraPaths,
        IReadOnlyDictionary<string, LutDirectoryCacheEntry>? cacheSnapshot = null,
        LutDirectoryCache? cacheStore = null)
    {
        var files = new List<string>();
        var sizes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        bool hasLibrary = !string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder)
            && (!global::MediaTools.Core.AppPaths.IsTestIsolationEnabled || global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(folder));

        if (hasLibrary)
        {
            try
            {
                var options = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true };
                foreach (string file in Directory.EnumerateFiles(folder, "*.cube", options)
                    .OrderBy(path => Path.GetRelativePath(folder, path), StringComparer.OrdinalIgnoreCase))
                    files.Add(file);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        else if (!string.IsNullOrWhiteSpace(activePath))
        {
            try
            {
                string? dir = Path.GetDirectoryName(activePath);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)
                    && (!global::MediaTools.Core.AppPaths.IsTestIsolationEnabled || global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(dir)))
                {
                    foreach (string file in Directory.EnumerateFiles(dir, "*.cube", SearchOption.TopDirectoryOnly)
                        .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                        files.Add(file);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }

        List<LutDirectoryCacheEntry>? nextCache = hasLibrary && cacheStore is not null
            ? new List<LutDirectoryCacheEntry>(files.Count)
            : null;
        foreach (string file in files)
        {
            int gridSize = 0;
            bool statOk = LutDirectoryCache.TryStat(file, out long fileLen, out long mtimeTicks);
            if (statOk && cacheSnapshot is not null
                && cacheSnapshot.TryGetValue(file, out LutDirectoryCacheEntry? cached)
                && LutDirectoryCache.MatchesFile(cached, fileLen, mtimeTicks)
                && cached.GridSize > 0)
            {
                gridSize = cached.GridSize;
            }
            else
            {
                gridSize = ResolveCubeGridSize(file, builtInDir);
            }
            if (!sizes.ContainsKey(file)) sizes[file] = gridSize;
            if (nextCache is not null && statOk)
                nextCache.Add(new LutDirectoryCacheEntry(file, fileLen, mtimeTicks, gridSize));
        }

        if (nextCache is not null)
            cacheStore!.SaveForRoot(folder, nextCache);

        foreach (string extra in extraPaths)
            if (!string.IsNullOrWhiteSpace(extra) && !sizes.ContainsKey(extra))
                sizes[extra] = ResolveCubeGridSize(extra, builtInDir);

        return (files, hasLibrary, sizes);
    }

    private void RebuildSwitchItems(string activePath, bool hasLibrary)
    {
        _allSwitchItems.Clear();
        var favorites = new HashSet<string>(_settings.Snapshot.Workspace.FavoriteLuts, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int order = 0;

        int RecentRankOf(string path)
        {
            int idx = _recentCubes.FindIndex(r => string.Equals(r, path, StringComparison.OrdinalIgnoreCase));
            return idx >= 0 ? idx : 9999;
        }

        // 1. 当前导入目录或同目录的 .cube
        string builtInDir = BuiltInLutDirectory();
        int GridSizeOf(string path, bool isBuiltIn)
        {
            if (isBuiltIn) return MediaTools.Services.Lut.BuiltInLuts.DefaultGridSize;
            if (_cachedCube is not null && string.Equals(path, _inputPath, StringComparison.OrdinalIgnoreCase))
                return _cachedCube.Size;
            return _cubeGridSizes.TryGetValue(path, out int cached) ? cached : 0;
        }
        foreach (string p in _siblingCubes)
        {
            if (!seen.Add(p)) continue;
            bool isBuiltIn = MediaTools.Services.Lut.BuiltInLuts.IsBuiltInCubePath(p, builtInDir);
            string tag;
            if (string.Equals(p, activePath, StringComparison.OrdinalIgnoreCase)) tag = "当前";
            else if (isBuiltIn) tag = "内置";
            else if (hasLibrary)
            {
                string? relDir = Path.GetDirectoryName(Path.GetRelativePath(_lutLibraryFolder, p));
                tag = string.IsNullOrEmpty(relDir) ? "目录" : relDir;
            }
            else tag = "同目录";
            _allSwitchItems.Add(new CubeSwitchItem(p, MediaTools.Services.Lut.BuiltInLuts.FormatDisplayName(p, builtInDir), tag,
                GridSizeOf(p, isBuiltIn), favorites.Contains(p), isBuiltIn, RecentRankOf(p), order++));
        }
        // 2. 跨目录收藏的 LUT（即便切换了目录也能随时在 ★ 收藏里切回）
        foreach (string p in _settings.Snapshot.Workspace.FavoriteLuts)
        {
            if ((MediaTools.Services.Lut.BuiltInLuts.IsBuiltInCubePath(p) || File.Exists(p)) && seen.Add(p))
            {
                bool isBuiltIn = MediaTools.Services.Lut.BuiltInLuts.IsBuiltInCubePath(p, builtInDir);
                string tag = string.Equals(p, activePath, StringComparison.OrdinalIgnoreCase) ? "当前" : isBuiltIn ? "内置" : "收藏";
                _allSwitchItems.Add(new CubeSwitchItem(p, MediaTools.Services.Lut.BuiltInLuts.FormatDisplayName(p, builtInDir), tag,
                    GridSizeOf(p, isBuiltIn), true, isBuiltIn, RecentRankOf(p), order++));
            }
        }
        // 3. 最近使用过的 LUT
        foreach (string p in _recentCubes)
        {
            if (File.Exists(p) && seen.Add(p))
            {
                bool isBuiltIn = MediaTools.Services.Lut.BuiltInLuts.IsBuiltInCubePath(p, builtInDir);
                _allSwitchItems.Add(new CubeSwitchItem(p, MediaTools.Services.Lut.BuiltInLuts.FormatDisplayName(p, builtInDir),
                    isBuiltIn ? "内置" : "最近", GridSizeOf(p, isBuiltIn), favorites.Contains(p), isBuiltIn, RecentRankOf(p), order++));
            }
        }
        // 4. 始终列出 2 个内置 Sony S-Log3 官方还原 LUT（供「内置」筛选及方向键盲刷）
        foreach (var preset in MediaTools.Services.Lut.BuiltInLuts.All)
        {
            string expectedPath = Path.Combine(builtInDir, preset.FileName);
            string keyPath = File.Exists(expectedPath) ? expectedPath : "builtin:" + preset.Id;
            if (seen.Any(p => string.Equals(p, expectedPath, StringComparison.OrdinalIgnoreCase)
                || string.Equals(p, "builtin:" + preset.Id, StringComparison.OrdinalIgnoreCase))) continue;
            seen.Add(keyPath);
            string tag = string.Equals(expectedPath, activePath, StringComparison.OrdinalIgnoreCase) ? "当前" : "内置";
            _allSwitchItems.Add(new CubeSwitchItem(keyPath, preset.DisplayName, tag,
                MediaTools.Services.Lut.BuiltInLuts.DefaultGridSize,
                favorites.Contains(keyPath) || favorites.Contains(expectedPath), true, RecentRankOf(expectedPath), order++));
        }

        string folderName = hasLibrary ? Path.GetFileName(Path.TrimEndingDirectorySeparator(_lutLibraryFolder)) : string.Empty;
        if (string.IsNullOrEmpty(folderName) && hasLibrary) folderName = _lutLibraryFolder;
        LutFolderTitleText.Text = hasLibrary ? $"已导入目录：{folderName}" : "同目录与最近 LUT";
        ClearLutFolderButton.Visibility = hasLibrary ? Visibility.Visible : Visibility.Collapsed;
        SiblingCountText.Text = $"{_allSwitchItems.Count} 个";

        int activeIdx = _siblingCubes.FindIndex(p => string.Equals(p, activePath, StringComparison.OrdinalIgnoreCase));
        if (_siblingCubes.Count >= 2 && activeIdx >= 0)
        {
            LutIndexText.Text = $"{activeIdx + 1}/{_siblingCubes.Count}";
            LutIndexText.Visibility = Visibility.Visible;
        }
        else if (hasLibrary && _siblingCubes.Count > 0)
        {
            LutIndexText.Text = $"{_siblingCubes.Count} 个";
            LutIndexText.Visibility = Visibility.Visible;
        }
        else
        {
            LutIndexText.Visibility = Visibility.Collapsed;
        }

        ApplyLutSearchFilter();
        bool canStep = _siblingCubes.Count >= 2 && !IsLocked;
        PrevCubeButton.IsEnabled = NextCubeButton.IsEnabled = canStep;
    }

    private async Task StepSiblingCubeAsync(int delta)
    {
        if (IsLocked || _siblingCubes.Count < 2) return;
        int current = _siblingCubes.FindIndex(p => string.Equals(p, _inputPath, StringComparison.OrdinalIgnoreCase));
        int next = current < 0 ? 0 : (current + delta + _siblingCubes.Count) % _siblingCubes.Count;
        await LoadLutAsync(_siblingCubes[next]);
    }

    private async void OnPreviousCube(object sender, RoutedEventArgs args) => await StepSiblingCubeAsync(-1);
    private async void OnNextCube(object sender, RoutedEventArgs args) => await StepSiblingCubeAsync(1);

    private async void OnSiblingLutClicked(object sender, ItemClickEventArgs args)
    {
        _flyoutAuditionDebounce?.Cancel();
        _flyoutRevertRequested = false;
        LutSwitcherFlyout.Hide();
        if (args.ClickedItem is CubeSwitchItem item)
        {
            if (await ResolveSwitchItemPathAsync(item.Path) is not string resolved) return;
            if (!string.Equals(resolved, _inputPath, StringComparison.OrdinalIgnoreCase))
                await LoadLutAsync(resolved);
            else
                RememberMedia(lut: resolved);
        }
    }

    private void OnPickLutFromFlyout(object sender, RoutedEventArgs args)
    {
        LutSwitcherFlyout.Hide();
        OnPickLut(sender, args);
    }

    private void OnOpenExportFolder(object sender, RoutedEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(_lastExportPath)) return;
        try
        {
            if (File.Exists(_lastExportPath))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_lastExportPath}\"") { UseShellExecute = false })?.Dispose();
            else if (Directory.Exists(_lastExportPath))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_lastExportPath}\"") { UseShellExecute = false })?.Dispose();
        }
        catch (Exception error) { ShowError("打开导出目录失败", error.Message); }
    }

    // ─── 当前帧明暗/色彩真实分离实测 ───
    private void UpdateDeltaScope(byte[] origBgra, byte[]? prevBgra)
    {
        if (prevBgra is null || prevBgra.Length != origBgra.Length || origBgra.Length < 4)
        {
            _lastChromaDelta = _lastLumaDelta = -1;
            ChromaDeltaText.Text = LumaDeltaText.Text = "—";
            DeltaSummaryText.Text = "等待渲染";
            RefreshDeltaBarWidths();
            return;
        }
        int pixelCount = origBgra.Length / 4;
        int step = Math.Max(1, pixelCount / 1200);
        double lumaSum = 0, chromaSum = 0;
        int samples = 0;
        for (int p = 0; p < pixelCount; p += step)
        {
            int o = p * 4;
            double ob = origBgra[o] / 255.0, og = origBgra[o + 1] / 255.0, or_ = origBgra[o + 2] / 255.0;
            double pb = prevBgra[o] / 255.0, pg = prevBgra[o + 1] / 255.0, pr = prevBgra[o + 2] / 255.0;
            double oy = 0.2126 * or_ + 0.7152 * og + 0.0722 * ob;
            double py = 0.2126 * pr + 0.7152 * pg + 0.0722 * pb;
            lumaSum += Math.Abs(py - oy);
            double dc = (Math.Abs((pr - py) - (or_ - oy)) + Math.Abs((pg - py) - (og - oy)) + Math.Abs((pb - py) - (ob - oy))) / 3.0;
            chromaSum += dc;
            samples++;
        }
        if (samples == 0) return;
        _lastLumaDelta = lumaSum / samples * 100.0;
        _lastChromaDelta = chromaSum / samples * 100.0;
        ChromaDeltaText.Text = $"{_lastChromaDelta:0.0}%";
        LumaDeltaText.Text = $"{_lastLumaDelta:0.0}%";
        DeltaSummaryText.Text = _lastLumaDelta < 0.8 && _lastChromaDelta >= 0.8 ? "明暗不变 · 仅调色彩"
            : _lastChromaDelta < 0.8 && _lastLumaDelta >= 0.8 ? "色彩不变 · 仅调明暗"
            : _lastChromaDelta < 0.4 && _lastLumaDelta < 0.4 ? "与原图基本一致" : "色彩与明暗联动";
        RefreshDeltaBarWidths();
    }

    private void RefreshDeltaBarWidths()
    {
        if (ChromaDeltaTrack is null || LumaDeltaTrack is null) return;
        double cw = ChromaDeltaTrack.ActualWidth;
        double lw = LumaDeltaTrack.ActualWidth;
        ChromaDeltaBar.Width = _lastChromaDelta < 0 || cw <= 0 ? 0 : Math.Clamp(_lastChromaDelta / 25.0, 0, 1) * cw;
        LumaDeltaBar.Width = _lastLumaDelta < 0 || lw <= 0 ? 0 : Math.Clamp(_lastLumaDelta / 25.0, 0, 1) * lw;
    }
}
