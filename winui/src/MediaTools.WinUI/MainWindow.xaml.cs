#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using MediaTools.WinUI.Pages;
using global::Windows.Graphics;

namespace MediaTools.WinUI;

public sealed partial class MainWindow : Window, IStudioShellHost
{
    private const string ShellTitle = "MediaTools";
    private bool _isClosed, _exitRequested, _loaded, _narrow, _layoutReady, _saveFailed, _commandsClosing, _sidebarOpen;
    private bool _draining, _readyToClose;
    private bool _navigating, _recoveringNavigation, _recoveryQueued, _backStackClearQueued;
    private int _navigationAttempt, _handledNavigationFailure;
    private int _navigationDirection;
    private bool _bossHandshakeLogged, _bossRegisteredLogged;
    private static readonly string[] VisualNavOrder =
        { "home", "ingest", "sorter", "timeline", "lut", "watermark", "photolayout", "convert", "assetparser", "bosskey", "settings" };
    private string _currentPage = "home";
    internal string CurrentPageForDiagnostics => _currentPage;
    internal string FocusedControlForDiagnostics => GetFocusedControlName();
    private string? _taskPage;
    private readonly DispatcherTimer _shellTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly DispatcherTimer _appearanceTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromMilliseconds(2600) };
    private readonly DispatcherTimer _renderWarmupTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly Queue<StudioToast> _toasts = new();
    private readonly global::Windows.UI.ViewManagement.UISettings _motionSettings = new();
    private double _normalWidth, _normalHeight;
    private FirstFramePresenter? _firstFrame;
    private RenderPipelineDiagnostics? _renderDiagnostics;
    private long _navigationStarted;
    private long _lastTrayTrimTick;
    private bool _wasMinimized;
    private ToggleButton[] RailButtons => new[] { HomeNav, IngestNav, SorterNav, TimelineNav, LutNav, WatermarkNav, PhotoLayoutNav, ConvertNav, AssetParserNav, BossKeyNav, SettingsNav };
    private ToggleButton[] TopNavButtons => new[] { TopHomeNav, TopIngestNav, TopSorterNav, TopTimelineNav, TopLutNav, TopWatermarkNav, TopPhotoLayoutNav, TopConvertNav, TopAssetParserNav, TopBossKeyNav };
    private event Action<string>? _themeModeChanged;
    internal MediaTools.Windows.BossKey.BossKeyController BossKey { get; private set; } = null!;
    internal StudioTaskHub Tasks { get; } = new();
    internal StudioUpdateCoordinator Updates { get; private set; } = null!;
    StudioTaskHub IStudioShellHost.Tasks => Tasks;
    StudioUpdateCoordinator IStudioShellHost.Updates => Updates;
    MediaTools.Windows.BossKey.BossKeyController IStudioShellHost.BossKey => BossKey;
    Microsoft.UI.Dispatching.DispatcherQueue IStudioShellHost.DispatcherQueue => DispatcherQueue;
    AppWindow IStudioShellHost.AppWindow => AppWindow;
    UIElement? IStudioShellHost.Content => Content;
    event Action<string>? IStudioShellHost.ThemeModeChanged
    {
        add => _themeModeChanged += value;
        remove => _themeModeChanged -= value;
    }
    bool IStudioShellHost.TryGetWindowHandle(out nint handle)
    {
        if (_isClosed)
        {
            handle = 0;
            return false;
        }
        handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        return handle != 0;
    }
    bool IStudioShellHost.NavigateTo(string page, object? parameter) => NavigateTo(page, parameter);
    void IStudioShellHost.ShowToast(string message) => ShowToast(message);
    void IStudioShellHost.ShowToast(string message, ToastSeverity severity, string subtitle) => ShowToast(message, severity, subtitle);
    void IStudioShellHost.ReplaceCommands(string provider, IEnumerable<StudioCommand> commands) => ReplaceCommands(provider, commands);
    void IStudioShellHost.RemoveCommands(string provider) => RemoveCommands(provider);
    void IStudioShellHost.OpenShortcuts() => OpenShortcuts();
    void IStudioShellHost.SetUpdateAvailable(bool available) => SetUpdateAvailable(available);
    void IStudioShellHost.SetUpdateInstalling(bool value) => SetUpdateInstalling(value);
    System.Threading.Tasks.Task<bool> IStudioShellHost.RequestRestartAsync() => RequestRestartAsync();
    void IStudioShellHost.CloseForExit() => CloseForExit();
    private App Host => (App)Application.Current;

    public MainWindow()
    {
        StartupTrace.Run("MainWindow.InitializeComponent", InitializeComponent);
        Title = ShellTitle;
        StudioShell.Attach(this);
        Host.Settings.DeferredSaveFailed += OnPreferenceSaveFailed;
        var saved = Host.Settings.Snapshot.Shell;
        _normalWidth = saved.Width; _normalHeight = saved.Height;
        // 构造不提权，沿用窗口级守护的单一生命周期。
        BossKey = new(WinRT.Interop.WindowNative.GetWindowHandle(this), Host.Settings.FilePath is string path ? System.IO.Path.GetDirectoryName(path) : null);
        Updates = new(this);
        ConfigureBackdrop();
        _firstFrame = new FirstFramePresenter(this, DispatcherQueue);
        ConfigureTitleBar();
        RestoreSize(saved.Maximized);
        ContentFrame.NavigationFailed += OnContentNavigationFailed;
        ShellRoot.Loaded += OnShellLoaded;
        ShellRoot.SizeChanged += OnShellSizeChanged;
        ShellRoot.ActualThemeChanged += OnShellActualThemeChanged;
        Activated += OnShellActivated;
        AppWindow.Closing += OnAppWindowClosing;
        AppWindow.Changed += OnAppWindowChanged;
        Closed += OnClosed;
        _shellTimer.Tick += OnShellTick;
        _appearanceTimer.Tick += OnAppearanceTick;
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); SaveShellPreferences(); };
        _toastTimer.Tick += OnToastTimeout;
        _renderWarmupTimer.Tick += OnRenderWarmupTick;
        InstallKeyboard();
        string capturePage = Environment.GetEnvironmentVariable("MEDIATOOLS_UI_CAPTURE_PAGE") ?? string.Empty;
        string startupPage = global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
            ? capturePage switch
            {
                "home" or "home-top" or "home-sidebar" => "home",
                "assetparser" or "assetparser-history" or "parser-account" => "assetparser",
                "settings-tools" or "settings-ai" => "settings",
                "photolayout" => "photolayout",
                "convert" => "convert",
                "lut" or "lut-empty" => "lut",
                "sorter" or "sorter-scan" or "sorter-flight" => "sorter",
                "watermark" => "watermark",
                _ => saved.LastPage
            }
            : saved.LastPage;
        string? navParam = capturePage switch
        {
            "settings-tools" => "tools",
            "settings-ai" => "ai-access",
            _ => null
        };
        NavigateTo(startupPage, navParam);
    }

    private void ConfigureBackdrop()
    {
        // 干净 VM 上窗口级 Mica/SystemBackdrop 会静默接管内容岛目标：首帧已出、
        // UIA 树和时间码都活着，但 DWM 只画了 backdrop 的白色兜底，内容像素不上屏。
        // 这里统一使用应用自己的纯色外壳，不再创建任何 SystemBackdrop。
        SystemBackdrop = null;
        try
        {
            ShellRoot.Background = StudioMotion.Brush(ShellRoot, "StudioWindowBrush");
        }
        catch (Exception error)
        {
            Host.ReportRuntimeFailure("外壳纯色表面不可用。", error);
        }
        MediaTools.Core.Logging.AppLog.Info("WinUI", "窗口表面：纯色（Mica/SystemBackdrop 已禁用）");
        MediaTools.Core.Logging.AppLog.Info("WinUI", "窗口装饰：噪点层已禁用");
        MediaTools.Core.Logging.AppLog.Info("WinUI", "窗口装饰：CommandOverlay 改用实色（Acrylic 已移除）");
        MediaTools.Core.Logging.AppLog.Info("WinUI", "窗口装饰：ThemeShadow/BrushTransition 已移除");
        StartupTrace.Mark("Studio.Backdrop.solid");
        StartupTrace.Mark("Studio.Noise.disabled");
        StartupTrace.Mark("Studio.Overlay.solid");
        StartupTrace.Mark("Studio.CompositionDecorators.disabled");
    }

    private void RestoreSize(bool maximized)
    {
        double scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var size = new SizeInt32(Math.Min(area.Width, (int)Math.Round(_normalWidth * scale)), Math.Min(area.Height, (int)Math.Round(_normalHeight * scale)));
        var position = AppWindow.Position;
        int x = Math.Clamp(position.X, area.X, area.X + area.Width - size.Width);
        int y = Math.Clamp(position.Y, area.Y, area.Y + area.Height - size.Height);
        AppWindow.MoveAndResize(new RectInt32(x, y, size.Width, size.Height));
        if (maximized && AppWindow.Presenter is OverlappedPresenter presenter) presenter.Maximize();
    }

    private void OnShellLoaded(object sender, RoutedEventArgs args)
    {
        _loaded = true;
        InstallShellVisuals();
        // 首次真正可见后立刻把外壳底色/标题栏打到当前主题，避免解析期定值残留。
        ApplyShellSurfaces();
        UpdateLayout();
        UpdateTitleBarColors();
        QueueTitleBarRegionsRefresh(force: true);
        _shellTimer.Start();
        // 高对比度与动画开关改为 UI 线程 2s 轮询（Win32 SPI），不再订阅 WinRT 事件。
        _appearanceTimer.Start();
        Host.OnShellReady(this);
        if (Settings.UiFontRuntime.HasCustomFont) Settings.UiFontRuntime.ApplyWeightsToTree(ShellRoot);
        _ = Updates.StartAutomaticCheckAsync();
        if (Host.Settings.LoadError is string error) ShowToast(error, ToastSeverity.Error);
        if (!global::MediaTools.Core.AppPaths.IsTestIsolationEnabled && MediaTools.Windows.BossKey.BossKeyNative.IsElevated())
        {
            const string message = "普通资源管理器无法拖放到管理员窗口。请用普通权限重开 MediaTools。";
            MediaTools.Core.Logging.AppLog.Info("WinUI", message);
            ShowToast(message, ToastSeverity.Warning);
        }
        StartupTrace.Mark("Studio.ShellLoaded page=" + _currentPage);
        _renderWarmupTimer.Start();
        _renderDiagnostics ??= RenderPipelineDiagnostics.TryStart(this, ShellRoot, ContentFrame);
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
            && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MEDIATOOLS_UI_CAPTURE_PATH")))
        {
            string? capture = Environment.GetEnvironmentVariable("MEDIATOOLS_UI_CAPTURE_PAGE");
            if (capture is "lut" or "lut-empty" or "sorter" or "sorter-scan" or "sorter-flight" or "watermark" or "photolayout" or "convert")
                _ = CaptureIsolatedShellPageAsync(capture);
        }
    }

    private async System.Threading.Tasks.Task CaptureIsolatedShellPageAsync(string capturePage)
    {
        try
        {
            await System.Threading.Tasks.Task.Delay(capturePage == "lut" ? 1600 : 850);
            await Pages.TestScreenshotCapture.CaptureAsync(capturePage);
            if (string.Equals(Environment.GetEnvironmentVariable("MEDIATOOLS_UI_CAPTURE_EXIT"), "1", StringComparison.Ordinal))
            {
                await System.Threading.Tasks.Task.Delay(120);
                CloseForExit();
            }
        }
        catch (Exception) { }
    }

    private async void OnRenderWarmupTick(object? sender, object args)
    {
        _renderWarmupTimer.Stop();
        _renderWarmupTimer.Tick -= OnRenderWarmupTick;
        try
        {
            var bitmap = new RenderTargetBitmap();
            await bitmap.RenderAsync(ShellRoot);
            StartupTrace.Mark($"Studio.RenderWarmup.completed size={bitmap.PixelWidth}x{bitmap.PixelHeight}");
            if (bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0) _firstFrame?.ContentReady();
        }
        catch (Exception error)
        {
            StartupTrace.Failure("Studio.RenderWarmup.failed", error);
        }
    }

    private void OnAppearanceTick(object? sender, object args)
    {
        if (_isClosed) return;
        if (!StudioAccessibility.Refresh()) return;
        // 高对比度变化：重算外壳表面，标题栏三键前景也随之切换。
        ApplyShellSurfaces();
        UpdateTitleBarColors();
        Host.ApplyTheme();
    }

    internal bool NavigateTo(string page, object? parameter = null)
    {
        if (_isClosed || _updateInstalling) return false;
        Type? type = PageType(page);
        if (type is null) return false;
        if (ContentFrame.CurrentSourcePageType != type || parameter is not null)
        {
            _navigationStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            int fromIdx = Array.IndexOf(VisualNavOrder, _currentPage);
            int toIdx = Array.IndexOf(VisualNavOrder, page);
            _navigationDirection = _loaded && fromIdx >= 0 && toIdx >= 0 && fromIdx != toIdx
                ? (toIdx > fromIdx ? 1 : -1)
                : 0;
            // 统一关闭 Frame 旧式垂直跳变，改由 MainWindow.Visuals 单源 Composition 方向过渡承载。
            NavigationTransitionInfo transition = new SuppressNavigationTransitionInfo();
            int attempt = ++_navigationAttempt;
            _navigating = true;
            try
            {
                if (!ContentFrame.Navigate(type, parameter, transition)) return false;
            }
            catch (Exception error)
            {
                ReportNavigationFailure(page, attempt, error);
                return false;
            }
            finally
            {
                _navigating = false;
            }
        }
        else SyncNavigation(page);
        if (_narrow) Navigation.IsPaneOpen = false;
        return true;
    }

    private static Type? PageType(string page) => page switch
    {
        "home" => typeof(HomePage),
        "ingest" => typeof(IngestPage),
        "sorter" => typeof(SorterPage),
        "timeline" => typeof(TimelinePage),
        "lut" => typeof(LutSplitPage),
        "watermark" => typeof(WatermarkPage),
        "photolayout" => typeof(PhotoLayoutPage),
        "convert" => typeof(FormatConvertPage),
        "assetparser" => typeof(AssetParserPage),
        "bosskey" => typeof(BossKeyPage),
        "settings" => typeof(SettingsPage),
        _ => null
    };

    private static string? PageKey(Type? pageType)
    {
        foreach (string page in StudioPages.Order)
            if (PageType(page) == pageType) return page;
        return null;
    }

    private bool _updateInstalling;
    internal void SetUpdateInstalling(bool value)
    {
        void Apply() { _updateInstalling = value; Navigation.IsEnabled = !value; ContentFrame.IsEnabled = !value; SearchTrigger.IsEnabled = !value; }
        if (DispatcherQueue.HasThreadAccess) Apply(); else DispatcherQueue.TryEnqueue(Apply);
    }

    private void SyncNavigation(string page, bool clearBackStack = true)
    {
        _currentPage = page;
        BreadcrumbText.Text = StudioPages.Title(page);
        foreach (var button in RailButtons) button.IsChecked = (string)button.Tag == page;
        foreach (var button in TopNavButtons) button.IsChecked = (string)button.Tag == page;
        MoveNavIndicator(page, animate: _loaded);
        UpdateSettingsButtonVisual();
        ClearBackStackSafely(defer: !clearBackStack || _navigating || _recoveringNavigation);
        RequestSave();
    }

    private void ClearBackStackSafely(bool defer)
    {
        if (_isClosed) return;
        if (defer || _navigating || _recoveringNavigation)
        {
            if (_backStackClearQueued) return;
            _backStackClearQueued = true;
            if (!DispatcherQueue.TryEnqueue(() =>
            {
                _backStackClearQueued = false;
                ClearBackStackSafely(defer: false);
            }))
                _backStackClearQueued = false;
            return;
        }
        try
        {
            if (ContentFrame.BackStack.Count > 0)
                ContentFrame.BackStack.Clear();
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            // WinUI Frame 在异常导航尚未完全退栈前修改 BackStack 会抛 COMException；降级延后清理，绝不打崩整应用。
            StartupTrace.Failure("Frame.BackStackClear.deferred", error);
        }
    }

    private void OnRailClick(object sender, RoutedEventArgs args)
    {
        if (sender is ToggleButton button) NavigateTo((string)button.Tag);
    }

    private void OnTopNavClick(object sender, RoutedEventArgs args)
    {
        if (sender is ToggleButton button) NavigateTo((string)button.Tag);
    }

    private void OnSettingsButtonClick(object sender, RoutedEventArgs args) => NavigateTo("settings");

    private void OnContentNavigated(object sender, NavigationEventArgs args)
    {
        string? page = PageKey(args.SourcePageType);
        if (page is not null) SyncNavigation(page);
        if (ContentFrame.Content is IStudioShellAware aware) aware.SetShellHost(this);
        if (ContentFrame.Content is Page current)
        {
            current.Loaded -= OnPageVisualsLoaded;
            current.Loaded += OnPageVisualsLoaded;
            if (current.IsLoaded) OnPageVisualsLoaded(current, new RoutedEventArgs());
            if (Settings.UiFontRuntime.HasCustomFont)
            {
                current.Loaded -= OnPageFontWeightsLoaded;
                current.Loaded += OnPageFontWeightsLoaded;
                if (current.IsLoaded) Settings.UiFontRuntime.ApplyWeightsToTree(current);
            }
        }
        double milliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(_navigationStarted).TotalMilliseconds;
        StartupTrace.Mark("duration=" + milliseconds.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) + "ms Studio.Navigated " + page);
        QueueTitleBarRegionsRefresh(force: true);
    }

    private void OnContentNavigationFailed(object sender, NavigationFailedEventArgs args)
    {
        args.Handled = true;
        string pageKey = PageKey(args.SourcePageType) ?? _currentPage;
        ReportNavigationFailure(pageKey, _navigationAttempt, args.Exception);
    }

    private void ReportNavigationFailure(string pageKey, int attempt, Exception error)
    {
        if (attempt != 0 && attempt == _handledNavigationFailure) return;
        if (attempt != 0) _handledNavigationFailure = attempt;
        pageKey = StudioPages.IsKnown(pageKey) ? pageKey
            : StudioPages.IsKnown(_currentPage) ? _currentPage : "home";
        string pageTitle = StudioPages.Title(pageKey);
        MediaTools.Core.Logging.AppLog.Warn("页面故障隔离", $"无法打开页面：{pageTitle}", error);
        ShowToast($"无法打开 {pageTitle}", ToastSeverity.Warning, error.Message);
        StartupTrace.Failure("Frame.NavigationFailed " + pageKey, error);
        Host.ReportRuntimeFailure("页面打开失败：" + pageTitle, error);
        ScheduleRecoverNavigation();
    }

    private void ScheduleRecoverNavigation()
    {
        if (_isClosed || _recoveryQueued) return;
        _recoveryQueued = true;
        // 绝不在 Frame.Navigate 尚未退栈的同步回调/异常现场直接改 BackStack 或二次导航。
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            _recoveryQueued = false;
            if (!_isClosed) RecoverNavigation();
        }))
        {
            _recoveryQueued = false;
            if (!_navigating) RecoverNavigation();
        }
    }

    private void RecoverNavigation()
    {
        if (_recoveringNavigation || _isClosed)
        {
            SyncNavigation(StudioPages.IsKnown(_currentPage) ? _currentPage : "home", clearBackStack: false);
            return;
        }

        _recoveringNavigation = true;
        try
        {
            string fallback = StudioPages.IsKnown(_currentPage) ? _currentPage : "home";
            Type? fallbackType = PageType(fallback);
            if (ContentFrame.Content is not null && ContentFrame.CurrentSourcePageType == fallbackType)
            {
                SyncNavigation(fallback, clearBackStack: false);
                return;
            }

            fallback = "home";
            if (ContentFrame.Content is not null && ContentFrame.CurrentSourcePageType == typeof(HomePage))
            {
                SyncNavigation(fallback, clearBackStack: false);
                return;
            }

            _navigationStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            _navigationDirection = 0;
            NavigationTransitionInfo transition = new SuppressNavigationTransitionInfo();
            bool navigated = false;
            _navigating = true;
            try
            {
                navigated = ContentFrame.Navigate(typeof(HomePage), null, transition);
            }
            catch (Exception error)
            {
                MediaTools.Core.Logging.AppLog.Warn("页面故障隔离", "无法恢复概览页。", error);
                StartupTrace.Failure("Frame.NavigationFailed.home-unavailable", error);
                SyncNavigation(fallback, clearBackStack: false);
                return;
            }
            finally
            {
                _navigating = false;
            }
            if (!navigated)
            {
                StartupTrace.Failure("Frame.NavigationFailed.home-unavailable",
                    new InvalidOperationException("无法恢复概览页。"));
                SyncNavigation(fallback, clearBackStack: false);
            }
        }
        finally
        {
            _recoveringNavigation = false;
        }
    }
    private void OnTitleBarPaneToggleClick(object sender, RoutedEventArgs args)
    {
        _sidebarOpen = !_sidebarOpen;
        UpdateNavigationMode();
        RequestSave();
    }

    private void OnPaneClosed(SplitView sender, object args)
    {
        if (_narrow && _sidebarOpen)
        {
            _sidebarOpen = false;
            UpdateNavigationMode();
        }
        RequestSave();
    }

    private void OnShellSizeChanged(object sender, SizeChangedEventArgs args) { UpdateLayout(); RequestSave(); }
    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!_loaded) return;
        SyncWindowCaptionState();
        UpdateLayout();
        RequestSave();
        bool minimized = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized };
        if (minimized && !_wasMinimized) ScheduleTrayMemoryTrim("minimized");
        _wasMinimized = minimized;
    }

    private void UpdateNavigationMode()
    {
        Navigation.DisplayMode = _narrow ? SplitViewDisplayMode.Overlay : SplitViewDisplayMode.Inline;
        Navigation.IsPaneOpen = _sidebarOpen;
        BreadcrumbGroup.Visibility = _sidebarOpen && ShellRoot.ActualWidth >= 640 ? Visibility.Visible : Visibility.Collapsed;
        UpdateTitleBarCentering();
        MoveNavIndicator(_currentPage, animate: false);
        UpdateTitleBarRegions();
    }

    private void UpdateTitleBarCentering()
    {
        if (CenterNavCapsule is null || AppTitleBar is null || TitleLeftGroup is null || TitleActions is null) return;
        double barWidth = AppTitleBar.ActualWidth > 0 ? AppTitleBar.ActualWidth : Math.Max(0, ShellRoot.ActualWidth - 32);
        double navWidth = CenterNavCapsule.ActualWidth > 0
            ? CenterNavCapsule.ActualWidth
            : (CenterNavCapsule.DesiredSize.Width > 0 ? CenterNavCapsule.DesiredSize.Width : TitleBarLayoutCalculator.DefaultCenterNavWidth);
        double leftWidth = TitleLeftGroup.ActualWidth > 0 ? TitleLeftGroup.ActualWidth : TitleBarLayoutCalculator.DefaultLeftGroupWidth;
        double rightWidth = TitleActions.ActualWidth > 0
            ? TitleActions.ActualWidth
            : (BackgroundTaskButton.Visibility == Visibility.Visible ? 380 : TitleBarLayoutCalculator.DefaultRightActionsWidth);

        TitleBarCenterNavLayout layout = TitleBarLayoutCalculator.ComputeCenterNavLayout(
            barWidth, leftWidth, navWidth, rightWidth, _sidebarOpen);

        Visibility targetVisibility = layout.ShowTopNav ? Visibility.Visible : Visibility.Collapsed;
        bool layoutChanged = false;
        if (CenterNavCapsule.Visibility != targetVisibility)
        {
            CenterNavCapsule.Visibility = targetVisibility;
            layoutChanged = true;
        }
        if (Grid.GetColumn(CenterNavCapsule) != layout.TargetColumn)
        {
            Grid.SetColumn(CenterNavCapsule, layout.TargetColumn);
            layoutChanged = true;
        }
        if (Grid.GetColumnSpan(CenterNavCapsule) != layout.TargetColumnSpan)
        {
            Grid.SetColumnSpan(CenterNavCapsule, layout.TargetColumnSpan);
            layoutChanged = true;
        }
        if (layoutChanged)
            QueueTitleBarRegionsRefresh(force: true);
    }

    private void UpdateLayout()
    {
        if (!_loaded || ShellRoot.ActualWidth <= 0) return;
        bool narrow = ShellRoot.ActualWidth < 720;
        if (!_layoutReady)
        {
            _sidebarOpen = Host.Settings.Snapshot.Shell.NarrowPaneOpen;
            _layoutReady = true;
        }
        _narrow = narrow;
        AppNameText.Visibility = Visibility.Visible;
        UpdateNavigationMode();
        UpdateContentViewportClip();
        CommandPanel.MaxHeight = Math.Max(180, ShellRoot.ActualHeight - 104);
        CommandResults.MaxHeight = Math.Max(100, Math.Min(440, ShellRoot.ActualHeight - 190));
        ToastText.MaxWidth = Math.Max(160, Math.Min(460, ShellRoot.ActualWidth - 140));
        QueueTitleBarRegionsRefresh(force: true);
    }

    private void RequestSave() { if (_loaded && !_isClosed && !_draining) { _saveTimer.Stop(); _saveTimer.Start(); } }
    private void SaveShellPreferences()
    {
        if (!Host.Settings.CanSave) return;
        var settings = Host.Settings.Snapshot;
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            settings.Shell.Maximized = presenter.State == OverlappedPresenterState.Maximized;
            if (presenter.State == OverlappedPresenterState.Restored && ShellRoot.XamlRoot is not null)
            {
                double scale = ShellRoot.XamlRoot.RasterizationScale;
                _normalWidth = AppWindow.Size.Width / scale; _normalHeight = AppWindow.Size.Height / scale;
            }
        }
        settings.Shell.Width = _normalWidth; settings.Shell.Height = _normalHeight;
        settings.Shell.LastPage = _currentPage;
        settings.Shell.NarrowPaneOpen = _sidebarOpen;
        try { Host.Settings.SaveDeferred(settings); _saveFailed = false; }
        catch (Exception error)
        {
            if (!_saveFailed) { _saveFailed = true; Host.ReportRuntimeFailure("外壳偏好保存失败，本次继续使用；原设置未覆盖。", error); ShowToast("偏好未保存，请检查设置文件权限"); }
        }
    }

    private string GetFocusedControlName()
    {
        try
        {
            DependencyObject? current = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(ShellRoot.XamlRoot) as DependencyObject;
            while (current is not null && current != ShellRoot)
            {
                if (current is FrameworkElement element)
                {
                    string id = AutomationProperties.GetAutomationId(element);
                    if (!string.IsNullOrWhiteSpace(id)) return id;
                    if (!string.IsNullOrWhiteSpace(element.Name)) return element.Name;
                }
                current = VisualTreeHelper.GetParent(current);
            }
        }
        catch (Exception error) { StartupTrace.Failure("Studio.FocusedControl", error); }
        return "未知";
    }

    private void OnThemeClick(object sender, RoutedEventArgs args) => ToggleTheme();
    private void ToggleTheme()
    {
        var saved = Host.Settings.Snapshot;
        saved.ThemeMode = ShellRoot.ActualTheme == ElementTheme.Dark ? "Light" : "Dark";
        try
        {
            Host.Settings.SaveDeferred(saved);
            Host.ApplyTheme();
            _themeModeChanged?.Invoke(saved.ThemeMode);
        }
        catch (Exception error) { Host.ReportRuntimeFailure("主题保存失败，保留原主题。", error); ShowToast("主题未保存，保留原主题"); }
    }

    private void OnShellTick(object? sender, object args)
    {
        var tasks = Tasks.Snapshot.Where(t => t.ShowInTitleBar).ToArray();
        var task = tasks.FirstOrDefault(t => t.Page != _currentPage) ?? tasks.FirstOrDefault();
        var visibility = task is null ? Visibility.Collapsed : Visibility.Visible;
        bool changed = BackgroundTaskButton.Visibility != visibility;
        BackgroundTaskButton.Visibility = visibility;
        _taskPage = task?.Page;
        if (task is not null)
        {
            string progress = task.Percent is double percent ? $" {percent:0}%" : "…";
            BackgroundTaskText.Text = task.Title + progress + (tasks.Length > 1 ? $" +{tasks.Length - 1}" : "");
            ToolTipService.SetToolTip(BackgroundTaskButton, string.Join("\n", tasks.Select(t => t.Title + " · " + t.Detail)));
            AutomationProperties.SetName(BackgroundTaskButton, BackgroundTaskText.Text);
        }
        var boss = BossKey.Snapshot;
        if (boss.Connected && !_bossHandshakeLogged)
        {
            _bossHandshakeLogged = true;
            Host.LogBossKey("握手成功：" + boss.Detail);
        }
        if (boss.Registered && !_bossRegisteredLogged)
        {
            _bossRegisteredLogged = true;
            Host.LogBossKey("热键注册成功：" + boss.ActualChord);
        }
        var statusColor = ((SolidColorBrush)StudioMotion.Brush(BossKeyStatusDot, boss.Hidden ? "StudioWarningBrush" : boss.Connected && boss.Registered ? "StudioSuccessBrush" : "StudioTextTertiaryBrush")).Color;
        if (BossKeyStatusDot.Fill is not SolidColorBrush currentStatus || currentStatus.Color != statusColor)
        {
            var statusBrush = new SolidColorBrush((BossKeyStatusDot.Fill as SolidColorBrush)?.Color ?? statusColor);
            BossKeyStatusDot.Fill = statusBrush;
            StudioMotion.ColorTo(statusBrush, statusColor, 250);
            StudioMotion.Glow(BossKeyStatusDot, statusColor, 8, boss.Connected);
        }
        if (TopBossKeyStatusDot is not null) TopBossKeyStatusDot.Fill = BossKeyStatusDot.Fill;
        if (ToolTipService.GetToolTip(TopBossKeyNav) is ToolTip topTip) topTip.Content = "老板键 · " + boss.Lifecycle;
        if (changed) { if (task is not null) AnimateTaskPill(); else Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(TaskActivityDot).StopAnimation("Opacity"); UpdateLayout(); }
    }
    private void OnBackgroundTaskClick(object sender, RoutedEventArgs args) { if (_taskPage is not null) NavigateTo(_taskPage); }
    internal void SetUpdateAvailable(bool available) => DispatcherQueue.TryEnqueue(() => { var v = available ? Visibility.Visible : Visibility.Collapsed; UpdateStatusDot.Visibility = v; if (SidebarUpdateStatusDot is not null) SidebarUpdateStatusDot.Visibility = v; });

    private bool ShellOwnsDrop => CommandOverlay.Visibility != Visibility.Visible
        && ShortcutOverlay.Visibility != Visibility.Visible
        && ContentFrame.Content is Pages.HomePage;

    private void OnShellDragOver(object sender, DragEventArgs args)
    {
        // 壳层只接管首页的目录投放，业务页自行决定接收类型。
        if (args.Handled || !ShellOwnsDrop || !args.DataView.Contains(global::Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)) return;
        args.AcceptedOperation = global::Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
        args.Handled = true;
    }
    private async void OnShellDrop(object sender, DragEventArgs args)
    {
        if (args.Handled || !ShellOwnsDrop || !args.DataView.Contains(global::Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)) return;
        args.Handled = true;
        var deferral = args.GetDeferral();
        try
        {
            var items = await args.DataView.GetStorageItemsAsync();
            if (items.Count == 1 && items[0] is global::Windows.Storage.StorageFolder folder) NavigateTo("sorter", folder.Path);
            else ShowToast("请拖入一个文件夹进行素材整理。", ToastSeverity.Warning);
        }
        catch (Exception error)
        {
            Host.ReportRuntimeFailure("读取拖放目录失败。", error);
            ShowToast("读取拖放目录失败。", ToastSeverity.Error);
        }
        finally { deferral.Complete(); }
    }

    internal void ShowToast(string message) => ShowToast(message, StudioToast.Infer(message));
    internal void ShowToast(string message, ToastSeverity severity, string subtitle = "")
    {
        if (string.IsNullOrWhiteSpace(message) || _isClosed) return;
        DispatcherQueue.TryEnqueue(() => { if (_isClosed) return; if (_toasts.Count < 8) _toasts.Enqueue(new(message, severity, subtitle)); if (ToastHost.Visibility != Visibility.Visible) ShowNextToast(); });
    }
    private void ShowNextToast()
    {
        if (_toasts.Count == 0 || _isClosed) return;
        var toast = _toasts.Dequeue();
        ToastText.Text = toast.Message;
        ToastSubText.Text = toast.Subtitle;
        ToastSubText.Visibility = toast.Subtitle.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ToastBadge.Background = StudioMotion.Brush(ShellRoot, toast.BrushKey);
        ToastIcon.Glyph = toast.Glyph;
        ToastIcon.Foreground = StudioMotion.Brush(ShellRoot, toast.Severity is ToastSeverity.Error or ToastSeverity.Warning ? "StudioWindowBrush" : "StudioTextOnAccentBrush");
        AutomationProperties.SetName(ToastHost, ToastText.Text);
        ToastHost.Visibility = Visibility.Visible;
        AnimateToast(true);
        FrameworkElementAutomationPeer.FromElement(ToastHost)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        _toastTimer.Start();
    }

    private void OnPreferenceSaveFailed(Exception error) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_isClosed || _saveFailed) return;
        _saveFailed = true;
        ShowToast("偏好未保存，请检查设置文件。", ToastSeverity.Error, error.Message);
    });

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_readyToClose) return;
        args.Cancel = true;
        if (_draining) return;
        if (Settings.ShellBehavior.CloseToTray(Host.Settings.Snapshot.Startup, Host.TrayAvailable, _exitRequested))
        {
            SaveShellPreferences();
            AppWindow.Hide();
            ScheduleTrayMemoryTrim("close-to-tray");
            return;
        }
        CloseForExit();
    }

    internal async void CloseForExit()
    {
        if (_draining || _isClosed) return;
        _exitRequested = _draining = true;
        _saveTimer.Stop();
        ShellRoot.IsHitTestVisible = false;
        SaveShellPreferences();
        // 让本次 Closing 先返回，继续分发页面收尾所需的 UI 消息。
        await System.Threading.Tasks.Task.Yield();
        try
        {
            await Tasks.StopAsync();
            await Host.Settings.FlushAsync();
        }
        catch (Exception error)
        {
            Host.ReportRuntimeFailure("退出前未能保存全部状态。", error);
        }
        _readyToClose = true;
        Close();
    }

    private void OnPageFontWeightsLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is Page page)
        {
            page.Loaded -= OnPageFontWeightsLoaded;
            Settings.UiFontRuntime.ApplyWeightsToTree(page);
        }
    }

    internal async System.Threading.Tasks.Task<bool> RequestRestartAsync()
    {
        if (_draining || _isClosed || _updateInstalling) return false;
        if (Tasks.Snapshot.Length > 0)
        {
            ShowToast("仍有后台任务正在运行，请等待结束后再重启。", ToastSeverity.Warning);
            return false;
        }
        using var reservation = Tasks.TryReserveInstallation();
        if (reservation is null)
        {
            ShowToast("仍有后台任务正在运行，请等待结束后再重启。", ToastSeverity.Warning);
            return false;
        }
        SetUpdateInstalling(true);
        bool launchingExit = false;
        try
        {
            if (!global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
            {
                await Updates.RestoreHiddenWindowsAsync(default);
                await Updates.StopBossKeyAgentAsync(default);
            }
            if (Tasks.Snapshot.Length > 0)
            {
                ShowToast("检测到新的后台任务，请等待结束后再重启。", ToastSeverity.Warning);
                return false;
            }
            SaveShellPreferences();
            await Host.Settings.FlushAsync();
            MediaTools.Core.Logging.AppLog.Flush();

            string? executable = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(executable) || !System.IO.File.Exists(executable))
                throw new System.InvalidOperationException("无法确定当前程序路径。");
            string installDir = System.IO.Path.GetDirectoryName(executable) ?? AppContext.BaseDirectory;
            string[] relaunchArgs = Settings.UiFontCatalog.ResolveRelaunchArgs(Environment.GetCommandLineArgs());
            using var current = System.Diagnostics.Process.GetCurrentProcess();
            string ticks = current.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);

            string launcher = System.IO.Path.Combine(installDir, "素材工作台.exe");
            System.Diagnostics.ProcessStartInfo start;
            if (System.IO.File.Exists(launcher))
            {
                start = new System.Diagnostics.ProcessStartInfo(launcher)
                {
                    WorkingDirectory = installDir,
                    UseShellExecute = false
                };
                start.ArgumentList.Add("--wait-relaunch");
                start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
                start.ArgumentList.Add(ticks);
                foreach (string arg in relaunchArgs) start.ArgumentList.Add(arg);
            }
            else
            {
                string pwsh = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe");
                if (!System.IO.File.Exists(pwsh))
                    pwsh = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
                string escapedExe = executable.Replace("'", "''");
                string escapedDir = installDir.Replace("'", "''");
                string argArray = string.Join(",", relaunchArgs.Select(a => "'" + a.Replace("'", "''") + "'"));
                string command =
                    $"$p = Get-Process -Id {Environment.ProcessId} -ErrorAction SilentlyContinue; " +
                    $"if ($p -and $p.StartTime.ToUniversalTime().Ticks -eq {ticks}) {{ if (-not $p.WaitForExit(45000)) {{ exit 3 }} }}; " +
                    "Start-Sleep -Milliseconds 150; " +
                    $"Start-Process -FilePath '{escapedExe}' -WorkingDirectory '{escapedDir}' -ArgumentList @({argArray})";
                start = new System.Diagnostics.ProcessStartInfo(pwsh)
                {
                    WorkingDirectory = installDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
                };
                start.ArgumentList.Add("-NoProfile");
                start.ArgumentList.Add("-NonInteractive");
                start.ArgumentList.Add("-WindowStyle");
                start.ArgumentList.Add("Hidden");
                start.ArgumentList.Add("-Command");
                start.ArgumentList.Add(command);
            }
            using var helper = System.Diagnostics.Process.Start(start)
                ?? throw new System.InvalidOperationException("无法启动重启辅助进程。");
            StartupTrace.Mark("Studio.Restart.requested helperPid=" + helper.Id);
            launchingExit = true;
            CloseForExit();
            return true;
        }
        catch (Exception error)
        {
            Host.ReportRuntimeFailure("自动重启失败，字体设置已保存；请手动关闭并重新打开。", error);
            ShowToast("自动重启失败，请手动重新打开应用。", ToastSeverity.Error, error.Message);
            return false;
        }
        finally
        {
            if (!launchingExit) SetUpdateInstalling(false);
        }
    }
    internal void ShowFromTray()
    {
        if (_isClosed) return;
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter presenter && presenter.State == OverlappedPresenterState.Minimized) presenter.Restore();
        Activate();
        nint handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (handle != 0) SetForegroundWindow(handle);
    }
    private void OnClosed(object sender, WindowEventArgs args)
    {
        _isClosed = true;
        Host.Settings.DeferredSaveFailed -= OnPreferenceSaveFailed;
        AccentResources.ResourcesChanged -= OnShellAccentResourcesChanged;
        _shellTimer.Stop(); _appearanceTimer.Stop(); _saveTimer.Stop(); _toastTimer.Stop(); _renderWarmupTimer.Stop(); _toasts.Clear();
        _renderWarmupTimer.Tick -= OnRenderWarmupTick;
        Activated -= OnShellActivated; AppWindow.Closing -= OnAppWindowClosing; AppWindow.Changed -= OnAppWindowChanged;
        ShellRoot.ActualThemeChanged -= OnShellActualThemeChanged; ShellRoot.Loaded -= OnShellLoaded; ShellRoot.SizeChanged -= OnShellSizeChanged;
        ContentFrame.NavigationFailed -= OnContentNavigationFailed;
        Updates.Dispose(); BossKey.Dispose(); StudioShell.Detach(this);
        _firstFrame?.Dispose(); _firstFrame = null;
        _renderDiagnostics?.Dispose(); _renderDiagnostics = null;
    }
    internal void ScheduleTrayMemoryTrim(string reason)
    {
        if (_isClosed || _draining) return;
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        long previous = System.Threading.Interlocked.Read(ref _lastTrayTrimTick);
        if (previous != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(previous, now) < TimeSpan.FromSeconds(15))
            return;
        if (System.Threading.Interlocked.CompareExchange(ref _lastTrayTrimTick, now, previous) != previous)
            return;

        _ = System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                using var process = System.Diagnostics.Process.GetCurrentProcess();
                double beforeMb = process.WorkingSet64 / 1048576.0;
                MediaTools.Services.Resolve.Stage4DraftReader.ClearCache();
                MediaTools.Services.Resolve.Stage4DraftReader.ShutdownDecryptWorker();
                MediaTools.Modules.Sorter.OrientationSortService.ReleaseIdleSharedSession();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
                SetProcessWorkingSetSize(process.Handle, (nint)(-1), (nint)(-1));
                process.Refresh();
                double afterMb = process.WorkingSet64 / 1048576.0;
                MediaTools.Core.Logging.AppLog.Info("WinUI", $"托盘/最小化内存修剪（{reason}）：WS {beforeMb:0.0} MB → {afterMb:0.0} MB");
            }
            catch (Exception error)
            {
                MediaTools.Core.Logging.AppLog.Warn("WinUI", $"托盘/最小化内存修剪跳过（{reason}）：{error.Message}");
            }
        });
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetProcessWorkingSetSize(nint process, nint minimumWorkingSetSize, nint maximumWorkingSetSize);
}
