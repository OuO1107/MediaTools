#nullable enable

using System;
using System.Collections.Generic;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using global::Windows.Graphics;
using global::Windows.Foundation;

namespace MediaTools.WinUI;

public sealed partial class MainWindow
{
    private const double CustomTitleBarHeight = 56;
    private InputNonClientPointerSource? _nonClient;

    private void ConfigureTitleBar()
    {
        if (SafeMode.Has("no-titlebar"))
        {
            ExtendsContentIntoTitleBar = false;
            WindowCaptionCapsule.Visibility = Visibility.Collapsed;
            StartupTrace.Mark("Studio.TitleBar.system");
            MediaTools.Core.Logging.AppLog.Info("WinUI", "标题栏：使用系统默认（自定义标题栏已禁用）");
            return;
        }
        if (!AppWindowTitleBar.IsCustomizationSupported()) return;
        ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Collapsed;
        SetTitleBar(AppTitleBar);
        try { _nonClient = InputNonClientPointerSource.GetForWindowId(AppWindow.Id); }
        catch (Exception error) { Host.ReportRuntimeFailure("标题栏透传接口不可用，使用排除交互区的原生拖拽矩形。", error); }
        AppTitleBar.SizeChanged += (_, _) => { UpdateNavigationMode(); QueueTitleBarRegionsRefresh(force: true); };
        AppTitleBar.LayoutUpdated += (_, _) =>
        {
            long started = UiPerfCounters.Start();
            UpdateTitleBarRegions();
            UiPerfCounters.Stop("titleRegions", started);
        };
        CenterNavCapsule.SizeChanged += (_, _) => { UpdateNavigationMode(); QueueTitleBarRegionsRefresh(force: true); };
        TitleLeftGroup.SizeChanged += (_, _) => { UpdateNavigationMode(); QueueTitleBarRegionsRefresh(force: true); };
        TitleActions.SizeChanged += (_, _) => { UpdateNavigationMode(); QueueTitleBarRegionsRefresh(force: true); };
        SyncWindowCaptionState();
        StartupTrace.Mark("Studio.TitleBar.floating-capsules");
    }

    private string _regionSignature = string.Empty;
    private bool _titleBarRegionsFailed;
    private bool _regionRefreshQueued;

    private bool _regionRefreshForced;
    private FrameworkElement[]? _regionElements;
    private readonly List<TitleBarHorizontalSpan> _regionSpans = new(8);
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _regionSettleTimer;

    private void QueueTitleBarRegionsRefresh(bool force = false)
    {
        if (_isClosed || _titleBarRegionsFailed) return;
        if (force) { _regionSignature = string.Empty; _regionRefreshForced = true; }
        if (_regionRefreshQueued) return;
        _regionRefreshQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _regionRefreshQueued = false;
            bool forced = _regionRefreshForced;
            _regionRefreshForced = false;
            UpdateTitleBarRegions(force: forced);
        });
    }

    // 切页后的区域复核推迟到过渡动画结束，且仅在几何变化时重写原生区域。
    private void QueueTitleBarRegionsAfterTransition()
    {
        if (_isClosed || _titleBarRegionsFailed) return;
        if (_regionSettleTimer is null)
        {
            _regionSettleTimer = DispatcherQueue.CreateTimer();
            _regionSettleTimer.IsRepeating = false;
            _regionSettleTimer.Interval = TimeSpan.FromMilliseconds(240);
            _regionSettleTimer.Tick += (_, _) => QueueTitleBarRegionsRefresh();
        }
        _regionSettleTimer.Stop();
        _regionSettleTimer.Start();
    }

    private void UpdateTitleBarRegions(bool force = false)
    {
        if (_isClosed || _titleBarRegionsFailed || !ExtendsContentIntoTitleBar || ShellRoot.XamlRoot is null) return;
        double scale = ShellRoot.XamlRoot.RasterizationScale;
        double titleHeight = CustomTitleBarHeight;
        if (AppTitleBar.Height != titleHeight) AppTitleBar.Height = titleHeight;
        var expectedRowHeight = new GridLength(titleHeight);
        if (!ShellRoot.RowDefinitions[0].Height.Equals(expectedRowHeight))
            ShellRoot.RowDefinitions[0].Height = expectedRowHeight;

        var margin = new Thickness(16, 0, 16, 0);
        if (AppTitleBar.Margin != margin) AppTitleBar.Margin = margin;

        int right = Math.Max(0, (int)Math.Floor(ShellRoot.ActualWidth * scale));
        int height = (int)Math.Round(titleHeight * scale);
        var spans = _regionSpans;
        spans.Clear();
        foreach (FrameworkElement element in _regionElements ??= new FrameworkElement[]
        {
            BrandCapsule, TopNavGrid, BackgroundTaskButton,
            SearchTrigger, ThemeButton, SettingsButton, WindowCaptionCapsule
        })
        {
            if (element.Visibility != Visibility.Visible || element.ActualWidth <= 0) continue;
            Point point = element.TransformToVisual(ShellRoot).TransformPoint(new Point());
            double leftDip = point.X;
            double widthDip = element.ActualWidth;
            // 左右各扩展 1px 保护边，消除非整数缩放（125%/150%）边界 1px 误落入拖拽区的问题。
            int x = Math.Max(0, (int)Math.Floor(leftDip * scale) - 1);
            int end = Math.Min(right, (int)Math.Ceiling((leftDip + widthDip) * scale) + 1);
            if (end > x) spans.Add(new TitleBarHorizontalSpan(x, end - x));
        }

        bool modalOpen = CommandOverlay.Visibility == Visibility.Visible || ShortcutOverlay.Visibility == Visibility.Visible;
        if (!force && _regionSignature.Length > 0 && _regionRight == right && _regionHeight == height && _regionModal == modalOpen
            && SameRegionSpans(spans)) return;
        TitleBarRegionPlan plan = TitleBarLayoutCalculator.ComputeRegions(right, spans, modalOpen);
        string signature = $"{right},{height},{modalOpen}:" + string.Join(";", System.Linq.Enumerable.Select(plan.PassthroughSpans, r => $"{r.X},{r.Width}"));
        _regionRight = right; _regionHeight = height; _regionModal = modalOpen;
        _appliedRegionSpans.Clear();
        _appliedRegionSpans.AddRange(spans);
        if (!force && _regionSignature == signature) return;
        UiPerfCounters.Count("titleRegionsApply");
        _regionSignature = signature;
        _regionRefreshForced = false;
        var bar = AppWindow.TitleBar;

        var drag = new RectInt32[plan.DragSpans.Count];
        for (int i = 0; i < plan.DragSpans.Count; i++)
            drag[i] = new RectInt32(plan.DragSpans[i].X, 0, plan.DragSpans[i].Width, height);

        var inputs = new RectInt32[plan.PassthroughSpans.Count];
        for (int i = 0; i < plan.PassthroughSpans.Count; i++)
            inputs[i] = new RectInt32(plan.PassthroughSpans[i].X, 0, plan.PassthroughSpans[i].Width, height);

        try
        {
            bar.SetDragRectangles(drag);
            _nonClient?.SetRegionRects(NonClientRegionKind.Passthrough, inputs);
        }
        catch (Exception error)
        {
            _titleBarRegionsFailed = true;
            StartupTrace.Failure("Studio.TitleBarRegions", error);
        }
    }

    private readonly List<TitleBarHorizontalSpan> _appliedRegionSpans = new(8);
    private int _regionRight, _regionHeight;
    private bool _regionModal;

    private bool SameRegionSpans(List<TitleBarHorizontalSpan> spans)
    {
        if (spans.Count != _appliedRegionSpans.Count) return false;
        for (int i = 0; i < spans.Count; i++)
            if (spans[i].X != _appliedRegionSpans[i].X || spans[i].Width != _appliedRegionSpans[i].Width) return false;
        return true;
    }

    private void OnTitleBarDoubleTapped(object sender, DoubleTappedRoutedEventArgs args)
    {
        if (args.OriginalSource is DependencyObject source)
        {
            DependencyObject? current = source;
            while (current is not null && current != TitleBarSurface)
            {
                if (current is ButtonBase or TextBox || ReferenceEquals(current, BrandCapsule) || ReferenceEquals(current, CenterNavCapsule) || ReferenceEquals(current, TopNavGrid) || ReferenceEquals(current, WindowCaptionCapsule))
                    return;
                current = VisualTreeHelper.GetParent(current);
            }
        }
        ToggleMaximizeRestore();
        args.Handled = true;
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs args)
    {
        if (AppWindow.Presenter is OverlappedPresenter presenter) presenter.Minimize();
    }

    private void OnMaximizeRestoreClick(object sender, RoutedEventArgs args) => ToggleMaximizeRestore();

    private void ToggleMaximizeRestore()
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter) return;
        if (presenter.State == OverlappedPresenterState.Maximized) presenter.Restore();
        else presenter.Maximize();
        SyncWindowCaptionState();
    }

    private void OnCloseWindowClick(object sender, RoutedEventArgs args)
    {
        // Window.Close() 不会触发 AppWindow.Closing，必须直接复用关窗策略，才能退到托盘或排空后台任务。
        HandleCloseRequest();
    }

    private void SyncWindowCaptionState()
    {
        if (_isClosed || MaximizeIcon is null || MaximizeButton is null) return;
        bool maximized = AppWindow.Presenter is OverlappedPresenter presenter && presenter.State == OverlappedPresenterState.Maximized;
        MaximizeIcon.Glyph = maximized ? "\uE923" : "\uE922";
        string label = maximized ? "向下还原" : "最大化";
        ToolTipService.SetToolTip(MaximizeButton, label);
        AutomationProperties.SetName(MaximizeButton, label);
    }

    private void OnShellActivated(object sender, WindowActivatedEventArgs args)
    {
        if (_isClosed) return;
        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            if (CommandOverlay.Visibility == Visibility.Visible) CloseCommands(restoreFocus: false);
            if (ShortcutOverlay.Visibility == Visibility.Visible) CloseShortcuts(restoreFocus: false);
            return;
        }
        ApplyShellSurfaces();
        UpdateTitleBarColors();
        QueueTitleBarRegionsRefresh(force: true);
    }

    private void OnShellActualThemeChanged(FrameworkElement sender, object args)
    {
        ApplyShellSurfaces();
        if (!_isClosed)
        {
            UpdateTitleBarColors();
            QueueTitleBarRegionsRefresh(force: true);
        }
    }

    private void UpdateTitleBarColors()
    {
        string path = ShellRoot.ActualTheme == ElementTheme.Dark
            ? "M12 8 A4 4 0 1 1 11.999 8 M12 2.5v2 M12 19.5v2 M2.5 12h2 M19.5 12h2 M5.3 5.3l1.4 1.4 M17.3 17.3l1.4 1.4 M5.3 18.7l1.4-1.4 M17.3 6.7l1.4-1.4"
            : "M20 14.5A8 8 0 1 1 9.5 4a6.5 6.5 0 0 0 10.5 10.5z";
        var icon = (Microsoft.UI.Xaml.Shapes.Path)Microsoft.UI.Xaml.Markup.XamlReader.Load(
            "<Path xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Data='" + path + "' />");
        var geometry = icon.Data;
        icon.Data = null;
        ThemeIcon.Data = geometry;
        SyncWindowCaptionState();
        if (_isClosed || !AppWindowTitleBar.IsCustomizationSupported()) return;
        var bar = AppWindow.TitleBar;
        bar.PreferredTheme = ShellRoot.ActualTheme == ElementTheme.Dark ? TitleBarTheme.Dark : TitleBarTheme.Light;
        // 系统标题栏回退时也跟随主题，高对比度下交由系统配色。
        if (StudioAccessibility.HighContrast)
        {
            bar.ButtonForegroundColor = bar.ButtonHoverForegroundColor = bar.ButtonPressedForegroundColor = null;
            bar.ButtonHoverBackgroundColor = bar.ButtonPressedBackgroundColor = null;
            return;
        }
        var primary = ThemeColor("StudioTextPrimaryBrush");
        bar.ButtonForegroundColor = primary;
        bar.ButtonHoverForegroundColor = bar.ButtonPressedForegroundColor = primary;
        bar.ButtonHoverBackgroundColor = ThemeColor("StudioSurfaceControlBrush");
        bar.ButtonPressedBackgroundColor = ThemeColor("StudioNavActivePillBrush");
    }

    private global::Windows.UI.Color ThemeColor(string key)
    {
        if (StudioMotion.Brush(ShellRoot, key) is Microsoft.UI.Xaml.Media.SolidColorBrush brush)
            return global::Windows.UI.Color.FromArgb(255, brush.Color.R, brush.Color.G, brush.Color.B);
        return ShellRoot.ActualTheme == ElementTheme.Dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
    }
}
