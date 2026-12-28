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
                "ingest" => "ingest",
                "timeline" => "timeline",
                "bosskey" => "bosskey",
                "settings" or "settings-scroll" or "settings-tools" or "settings-ai" or "settings-about" => "settings",
                "assetparser" or "assetparser-history" or "parser-account" => "assetparser",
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
            "settings-about" => "about",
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
        // 先应用自定义界面字体再量测顶部图标坞文字宽度，确保首帧即按真实字体宽度预留展开空间不裁字。
        if (Settings.UiFontRuntime.HasCustomFont) Settings.UiFontRuntime.ApplyWeightsToTree(ShellRoot);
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
        if (UiPerfCounters.Enabled)
        {
            _ = RunIsolatedUiPerfProbeAsync();
        }
        else if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
            && string.Equals(Environment.GetEnvironmentVariable("MEDIATOOLS_UI_SWEEP_ALL_PAGES"), "1", StringComparison.Ordinal))
        {
            _ = RunIsolatedAllPagesSweepAsync();
        }
        else if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
            && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MEDIATOOLS_UI_CAPTURE_PATH")))
        {
            string? capture = Environment.GetEnvironmentVariable("MEDIATOOLS_UI_CAPTURE_PAGE");
            if (capture is "ingest" or "timeline" or "bosskey" or "settings" or "settings-scroll" or "lut" or "lut-empty" or "sorter" or "sorter-scan" or "sorter-flight" or "watermark" or "photolayout" or "convert")
                _ = CaptureIsolatedShellPageAsync(capture);
        }
    }

    private async System.Threading.Tasks.Task RunIsolatedAllPagesSweepAsync()
    {
        var report = new System.Text.StringBuilder();
        var failures = new List<string>();
        void Log(string line) => report.AppendLine(line);
        void Require(bool ok, string desc)
        {
            Log((ok ? "PASS: " : "FAIL: ") + desc);
            if (!ok) failures.Add(desc);
        }

        try
        {
            await System.Threading.Tasks.Task.Delay(350);
            Require(TitleBarSurface.Background is SolidColorBrush tb && tb.Color.A == 0,
                "顶栏外框 TitleBarSurface.Background 为透明");
            Require(BrandCapsule.Background is AcrylicBrush
                && CenterNavCapsule.Background is AcrylicBrush
                && WindowCaptionCapsule.Background is AcrylicBrush,
                "顶栏左中右三段胶囊均为半透明毛玻璃 AcrylicBrush");
            Require(TitleLeftGroup.Children.Count == 1 && ReferenceEquals(TitleLeftGroup.Children[0], BrandCapsule),
                "顶栏左侧仅保留 MediaTools 品牌药丸，无页名药丸");
            var (dockActiveOk, dockHoverOk, dockRestoredOk, dockNoClipOk, dockActiveW, dockHoveredW) = VerifyTopNavDockForTest();
            Require(dockActiveOk && dockHoverOk && dockRestoredOk && dockNoClipOk,
                $"顶部图标坞常驻选中展开与悬停预览无裁切验收：选中宽={dockActiveW:0.#}px 悬停宽={dockHoveredW:0.#}px 复原={dockRestoredOk} 无裁切={dockNoClipOk}");
            var (centerOk, centerMaxDev, centerDetail) = VerifyTopNavContentCenteringForTest();
            Require(centerOk, "顶部图标坞逐项内容组居中药丸量测 " + centerDetail);
            Log("TOPDOCK_CENTER_JSON: " + centerDetail);

            int totalExpanders = 0;
            foreach (string pageKey in StudioPages.Order)
            {
                int prevHandled = _handledNavigationFailure;
                bool ok = NavigateTo(pageKey);
                await System.Threading.Tasks.Task.Delay(220);
                UpdateLayout();
                Type? expected = PageType(pageKey);
                bool loaded = ok && ContentFrame.Content?.GetType() == expected && _handledNavigationFailure == prevHandled;
                Require(loaded, $"打开页面 {pageKey} ({expected?.Name}) 无导航异常");

                if (ContentFrame.Content is FrameworkElement root)
                {
                    var expanders = new List<Expander>();
                    CollectExpanders(root, expanders);
                    foreach (Expander exp in expanders)
                    {
                        totalExpanders++;
                        bool orig = exp.IsExpanded;
                        exp.IsExpanded = !orig;
                        UpdateLayout();
                        exp.IsExpanded = orig;
                        UpdateLayout();
                    }
                    if (expanders.Count > 0)
                        Log($"INFO: 页面 {pageKey} 实测 Expander x{expanders.Count} 展开/收起正常");

                    if (root is Pages.HomePage home)
                    {
                        var (attached, started, stopped) = home.VerifyAllCardLoopsForTest();
                        bool motionEnabled = StudioMotion.Enabled;
                        Require(attached == 9 && stopped == 9 && (!motionEnabled || started == 9),
                            $"首页九卡动效挂载={attached}/9 循环启动={started}/9(motion={motionEnabled}) 停止归位={stopped}/9");
                        string bannerCheck = home.VerifyUpdateBannerCoalescingForTest();
                        Require(bannerCheck.StartsWith("PASS: ", StringComparison.Ordinal), "首页更新横幅重复快照去重与状态序列 " + bannerCheck);
                        Log("UPDATE_BANNER_JSON: " + bannerCheck);
                    }
                }
            }

            Require(totalExpanders >= 8, $"全应用共实测 {totalExpanders} 处标准 Expander（应 >= 8）");

            // 深浅色切换实测 + 深色下重验含 Expander 页面与毛玻璃顶栏 + 关键视觉截图留证（全程最小化无打扰）
            string shotsDir = System.IO.Path.Combine(global::MediaTools.Core.AppPaths.TestRoot, "shots");
            System.IO.Directory.CreateDirectory(shotsDir);

            async System.Threading.Tasks.Task SaveShotAsync(string fileName)
            {
                await System.Threading.Tasks.Task.Delay(420);
                UpdateLayout();
                var bmp = new RenderTargetBitmap();
                await bmp.RenderAsync(ShellRoot);
                if (bmp.PixelWidth == 0 || bmp.PixelHeight == 0) return;
                global::Windows.Storage.Streams.IBuffer pixels = await bmp.GetPixelsAsync();
                byte[] bytes = new byte[(int)pixels.Length];
                using (var reader = global::Windows.Storage.Streams.DataReader.FromBuffer(pixels)) reader.ReadBytes(bytes);
                var folder = await global::Windows.Storage.StorageFolder.GetFolderFromPathAsync(shotsDir);
                var file = await folder.CreateFileAsync(fileName, global::Windows.Storage.CreationCollisionOption.ReplaceExisting);
                using var stream = await file.OpenAsync(global::Windows.Storage.FileAccessMode.ReadWrite);
                var encoder = await global::Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(global::Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream);
                encoder.SetPixelData(global::Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, global::Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied, (uint)bmp.PixelWidth, (uint)bmp.PixelHeight, 96, 96, bytes);
                await encoder.FlushAsync();
                Log($"SHOT: {fileName} ({bmp.PixelWidth}x{bmp.PixelHeight})");
            }

            // 1) 浅色：首页（含左端选中展开、最宽项悬停、最右端老板键悬停、1024px 较窄桌面宽度悬停留证）+ 媒体解析 + 格式转换 + 设置页
            NavigateTo("home");
            await SaveShotAsync("01-home-light.png");
            SetTopNavHoveredForTest(3);
            await SaveShotAsync("01b-topnav-hover-light.png");
            SetTopNavHoveredForTest(9);
            await SaveShotAsync("01c-topnav-hover-right-light.png");
            SizeInt32 savedWindowSize = AppWindow.Size;
            double dpiScale = ShellRoot.XamlRoot?.RasterizationScale ?? 1.0;
            AppWindow.Resize(new SizeInt32((int)Math.Round(1024 * dpiScale), (int)Math.Round(760 * dpiScale)));
            await System.Threading.Tasks.Task.Delay(220);
            UpdateLayout();
            SetTopNavHoveredForTest(3);
            await SaveShotAsync("01d-topnav-1024-hover-light.png");
            Require(TopNavGrid.Visibility == Visibility.Visible && TopNavGrid.ActualWidth >= GetTopNavMaxCapsuleWidth() - 1d,
                $"1024px 宽度下顶部图标坞保持完整显示不裁切（TopNavGrid.ActualWidth={TopNavGrid.ActualWidth:0.#}px / Host={GetTopNavMaxCapsuleWidth():0.#}px）");
            ResetTopNavHoverState();
            AppWindow.Resize(savedWindowSize);
            await System.Threading.Tasks.Task.Delay(180);
            UpdateLayout();

            NavigateTo("assetparser");
            await System.Threading.Tasks.Task.Delay(260);
            if (ContentFrame.Content is Pages.AssetParserPage apPage)
            {
                Require(apPage.FindName("HistoryDrawer") is null
                    && apPage.FindName("HistoryToggleButton") is null,
                    "媒体解析页已彻底移除重复的右上角历史记录抽屉与按钮");
                Require(apPage.FindName("InlineHistoryCard") is Border { Visibility: Visibility.Visible }
                    && apPage.FindName("InlineHistoryScroll") is ScrollViewer,
                    "媒体解析页底部存在可见的内滚动历史区 InlineHistoryCard");
                if (apPage.FindName("ModeAutoButton") is ToggleButton autoBtn && autoBtn.IsChecked != true)
                {
                    var peer = new ToggleButtonAutomationPeer(autoBtn);
                    peer.Toggle();
                    await System.Threading.Tasks.Task.Delay(120);
                }
                Require(apPage.FindName("AutoDownloadAudioCheck") is CheckBox
                    && apPage.FindName("AutoDownloadVideoCheck") is CheckBox
                    && apPage.FindName("AutoDownloadImageCheck") is CheckBox
                    && apPage.FindName("AutoDownloadTextCheck") is CheckBox,
                    "媒体解析页包含音频/视频/图片/文案四项自动下载勾选框");
                await apPage.SeedUniformHistoryDemoForTestAsync();
                await System.Threading.Tasks.Task.Delay(160);
                UpdateLayout();
                string parserCheck = apPage.VerifyParserPersistentInputAndAlignmentForTest();
                Require(parserCheck.StartsWith("PASS: ", StringComparison.Ordinal), "媒体解析输入区常驻与历史卡对齐专项 " + parserCheck);
                Log("PARSER_LAYOUT_JSON: " + parserCheck);
                if (apPage.FindName("InlineHistoryScroll") is ScrollViewer historyScroll
                    && apPage.FindName("InlineHistoryList") is FrameworkElement historyList)
                {
                    double topGap = historyList.TransformToVisual(historyScroll).TransformPoint(new global::Windows.Foundation.Point(0, 0)).Y;
                    Require(topGap >= -1d && topGap <= 4d,
                        $"媒体解析历史标题下卡片网格紧贴顶对齐（无宽空带，实测顶部偏移={topGap:0.#}px）");
                }
                if (apPage.FindName("ResultsScrollViewer") is ScrollViewer resultScroll
                    && resultScroll.Visibility == Visibility.Visible
                    && apPage.FindName("ResultsList") is FrameworkElement resultList)
                {
                    Require(resultList.ActualHeight <= resultScroll.ActualHeight + 1.5d,
                        $"媒体解析结果区一屏完整呈现首排卡片不被裁切（卡片高 {resultList.ActualHeight:0.#}px / 可视高 {resultScroll.ActualHeight:0.#}px）");
                }
                double parserAvailable = ShellRoot.ActualHeight;
                if (apPage.FindName("InlineHistoryCard") is FrameworkElement historyCard)
                {
                    global::Windows.Foundation.Point origin = historyCard.TransformToVisual(ShellRoot).TransformPoint(new global::Windows.Foundation.Point(0, 0));
                    double bottom = origin.Y + historyCard.ActualHeight;
                    Require(bottom <= parserAvailable + 0.5d,
                        $"媒体解析历史区完整落在页面可视范围内，标题与卡片不被窗口裁切（底边 {bottom:0.#}px / 可视 {parserAvailable:0.#}px）");
                }
            }
            await SaveShotAsync("02a-assetparser-light.png");

            NavigateTo("convert");
            await System.Threading.Tasks.Task.Delay(260);
            if (ContentFrame.Content is Pages.FormatConvertPage fcPage)
            {
                Require(fcPage.FindName("ConvertHistoryCard") is Border { Visibility: Visibility.Visible }
                    && fcPage.FindName("ConvertHistoryScroll") is ScrollViewer,
                    "格式转换页底部存在可见的内滚动转换历史区 ConvertHistoryCard");
                fcPage.SeedConvertHistoryDemoForTest();
                await System.Threading.Tasks.Task.Delay(160);
                UpdateLayout();
                if (fcPage.FindName("ConvertHistoryScroll") is ScrollViewer convertScroll
                    && fcPage.FindName("ConvertHistoryList") is FrameworkElement convertList)
                {
                    double topGap = convertList.TransformToVisual(convertScroll).TransformPoint(new global::Windows.Foundation.Point(0, 0)).Y;
                    Require(topGap >= -1d && topGap <= 4d,
                        $"格式转换历史标题下卡片网格紧贴顶对齐（无宽空带，实测顶部偏移={topGap:0.#}px）");
                }
            }
            await SaveShotAsync("02b-convert-light.png");

            NavigateTo("ingest");
            await System.Threading.Tasks.Task.Delay(180);
            if (ContentFrame.Content is FrameworkElement ingestRoot && ingestRoot.FindName("MoreOptions") is Expander moreExp)
                moreExp.IsExpanded = true;
            await SaveShotAsync("02-ingest-expander-light.png");

            NavigateTo("sorter");
            await System.Threading.Tasks.Task.Delay(260);
            await SaveShotAsync("02c-sorter-light.png");

            NavigateTo("timeline");
            await System.Threading.Tasks.Task.Delay(260);
            await SaveShotAsync("02d-timeline-light.png");

            NavigateTo("lut");
            await System.Threading.Tasks.Task.Delay(650);
            await SaveShotAsync("02e-lut-light.png");

            NavigateTo("watermark");
            await System.Threading.Tasks.Task.Delay(320);
            await SaveShotAsync("02f-watermark-light.png");

            NavigateTo("photolayout");
            await System.Threading.Tasks.Task.Delay(320);
            await SaveShotAsync("02g-photolayout-light.png");

            NavigateTo("bosskey");
            await System.Threading.Tasks.Task.Delay(320);
            await SaveShotAsync("02h-bosskey-light.png");

            NavigateTo("settings");
            await System.Threading.Tasks.Task.Delay(260);
            await SaveShotAsync("03a-settings-top-light.png");
            if (ContentFrame.Content is FrameworkElement setRoot && setRoot.FindName("SettingsScroll") is ScrollViewer setScroll)
                setScroll.ChangeView(null, 240, null, true);
            await SaveShotAsync("03-settings-scroll-light.png");

            // 2) 深浅色切换实测 + 深色：首页 + 时间线（展开 Expander）+ 设置页滚动透顶栏
            foreach (string mode in new[] { "Dark", "Light" })
            {
                var snap = Host.Settings.Snapshot;
                snap.ThemeMode = mode;
                Host.Settings.Save(snap);
                Host.ApplyTheme();
                await System.Threading.Tasks.Task.Delay(220);
                UpdateLayout();
                Require(TitleBarSurface.Background is SolidColorBrush tbMode && tbMode.Color.A == 0,
                    $"切换 {mode} 主题后顶栏外框保持透明");
                Require(BrandCapsule.Background is AcrylicBrush && CenterNavCapsule.Background is AcrylicBrush && WindowCaptionCapsule.Background is AcrylicBrush,
                    $"切换 {mode} 主题后三段胶囊保持 AcrylicBrush");
                int prevFail = _handledNavigationFailure;
                bool navIngest = NavigateTo("ingest");
                await System.Threading.Tasks.Task.Delay(180);
                bool navTimeline = NavigateTo("timeline");
                await System.Threading.Tasks.Task.Delay(180);
                Require(navIngest && navTimeline && _handledNavigationFailure == prevFail,
                    $"{mode} 主题下收卡台与时间线转换均正常打开");
                if (mode == "Dark")
                {
                    if (ContentFrame.Content is FrameworkElement tlRoot && tlRoot.FindName("AdvancedExpander") is Expander tlExp)
                        tlExp.IsExpanded = true;
                    await SaveShotAsync("04-timeline-expander-dark.png");

                    NavigateTo("home");
                    await SaveShotAsync("05-home-dark.png");

                    NavigateTo("assetparser");
                    await System.Threading.Tasks.Task.Delay(220);
                    await SaveShotAsync("05b-assetparser-dark.png");

                    NavigateTo("convert");
                    await System.Threading.Tasks.Task.Delay(220);
                    await SaveShotAsync("05c-convert-dark.png");

                    NavigateTo("settings");
                    await System.Threading.Tasks.Task.Delay(220);
                    if (ContentFrame.Content is FrameworkElement setRootDark && setRootDark.FindName("SettingsScroll") is ScrollViewer setScrollDark)
                        setScrollDark.ChangeView(null, 240, null, true);
                    await SaveShotAsync("06-settings-scroll-dark.png");
                }
            }

            // 3) 窄窗不遮挡验证（640x760 浅色首页顶沿 + 滚动后透顶栏 + 窄窗收起中导航防重叠）
            ShellRoot.HorizontalAlignment = HorizontalAlignment.Left;
            ShellRoot.VerticalAlignment = VerticalAlignment.Top;
            ShellRoot.Width = 640;
            ShellRoot.Height = 760;
            NavigateTo("home");
            await System.Threading.Tasks.Task.Delay(320);
            UpdateLayout();
            Require(CenterNavCapsule.Visibility == Visibility.Collapsed,
                "窄窗 640px 自动收起中间导航胶囊，避免与左右胶囊重叠");
            if (ContentFrame.Content is FrameworkElement narrowHome && narrowHome.FindName("HomeScroll") is ScrollViewer narrowScroll)
            {
                narrowScroll.ChangeView(null, 0, null, true);
                await SaveShotAsync("07-home-narrow-top-light.png");
                narrowScroll.ChangeView(null, 240, null, true);
                await SaveShotAsync("08-home-narrow-scrolled-light.png");
            }
            ShellRoot.Width = double.NaN;
            ShellRoot.Height = double.NaN;
            ShellRoot.HorizontalAlignment = HorizontalAlignment.Stretch;
            ShellRoot.VerticalAlignment = VerticalAlignment.Stretch;

            // 3) Toast 规范实测：无前置图标；错误红描边；正常纯文字默认边框
            ShowToast("示例错误提示", ToastSeverity.Error);
            await System.Threading.Tasks.Task.Delay(220);
            bool toastNoIcon = FindFirstVisualChild<FontIcon>(ToastHost) is null;
            bool errorBorder = ToastHost.BorderBrush is SolidColorBrush errBrush && StudioMotion.Brush(ShellRoot, "StudioErrorBrush") is SolidColorBrush expectedErr && errBrush.Color == expectedErr.Color;
            bool errorCapsule = ToastHost.ActualHeight > 0 && ToastHost.CornerRadius.TopLeft >= ToastHost.ActualHeight / 2d - 0.6d && ToastHost.CornerRadius.BottomRight >= ToastHost.ActualHeight / 2d - 0.6d;
            bool errorCentered = ToastText.TextAlignment == TextAlignment.Center && ToastText.HorizontalAlignment == HorizontalAlignment.Center;
            Require(ToastHost.Visibility == Visibility.Visible && ToastText.Text == "示例错误提示" && toastNoIcon && errorBorder && errorCapsule && errorCentered,
                $"Toast 错误态纯文字无图标、胶囊全圆角、文字水平居中且红色描边（visible={ToastHost.Visibility} noIcon={toastNoIcon} redBorder={errorBorder} capsule={errorCapsule} centered={errorCentered} h={ToastHost.ActualHeight:0.#} r={ToastHost.CornerRadius.TopLeft:0.#}）");
            await System.Threading.Tasks.Task.Delay(3100);
            ShowToast("示例正常提示", ToastSeverity.Info);
            await System.Threading.Tasks.Task.Delay(220);
            bool normalNoIcon = FindFirstVisualChild<FontIcon>(ToastHost) is null;
            bool normalBorder = ToastHost.BorderBrush is SolidColorBrush infoBrush && StudioMotion.Brush(ShellRoot, "StudioToastBorderBrush") is SolidColorBrush expectedInfo && infoBrush.Color == expectedInfo.Color;
            bool normalCapsule = ToastHost.ActualHeight > 0 && ToastHost.CornerRadius.TopLeft >= ToastHost.ActualHeight / 2d - 0.6d && ToastHost.CornerRadius.BottomRight >= ToastHost.ActualHeight / 2d - 0.6d;
            bool normalCentered = ToastText.TextAlignment == TextAlignment.Center && ToastText.HorizontalAlignment == HorizontalAlignment.Center;
            Require(ToastHost.Visibility == Visibility.Visible && ToastText.Text == "示例正常提示" && normalNoIcon && normalBorder && normalCapsule && normalCentered,
                $"Toast 正常提示纯文字无图标、胶囊全圆角、文字水平居中且默认边框（visible={ToastHost.Visibility} noIcon={normalNoIcon} defaultBorder={normalBorder} capsule={normalCapsule} centered={normalCentered} h={ToastHost.ActualHeight:0.#} r={ToastHost.CornerRadius.TopLeft:0.#}）");
            await System.Threading.Tasks.Task.Delay(3100);

            nint trayHost = FindWindowW("Shell_TrayWnd", null);
            bool trayHostMissing = trayHost == 0;
            string? runtimeWarning = Host.RuntimeWarning;
            bool trayCreateFailed = !string.IsNullOrEmpty(runtimeWarning)
                && runtimeWarning.Contains("托盘图标创建失败", StringComparison.Ordinal)
                && runtimeWarning.Contains("0x80131509", StringComparison.Ordinal);
            if (string.IsNullOrEmpty(runtimeWarning))
            {
                Require(true, "全程零 RuntimeWarning");
            }
            else if (trayHostMissing && trayCreateFailed)
            {
                Log("BLOCKED_ENVIRONMENT: 当前桌面没有 Windows Shell 托盘承载器（Shell_TrayWnd 不存在）；托盘 TryCreate 失败 0x80131509 属环境不适用，不计入页面巡检 FAIL。真机复核点：在带 Explorer 的交互桌面启动同一构建，日志须出现「应用启动；托盘=True」，并复核关闭到托盘与托盘恢复。");
                Require(true, "除专用桌面缺少 Windows Shell 托盘承载器外全程零 RuntimeWarning");
            }
            else
            {
                Require(false, "全程零 RuntimeWarning：" + runtimeWarning);
            }
            Log(failures.Count == 0 ? "PASS_ALL_11_PAGES" : $"FAIL_ALL_11_PAGES count={failures.Count}");
            Environment.ExitCode = failures.Count == 0 ? 0 : 1;
        }
        catch (Exception error)
        {
            Log("EXCEPTION: " + error);
            Environment.ExitCode = 1;
        }
        finally
        {
            try
            {
                string logPath = System.IO.Path.Combine(global::MediaTools.Core.AppPaths.TestRoot, "all-pages-verify.log");
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(logPath)!);
                System.IO.File.WriteAllText(logPath, report.ToString(), System.Text.Encoding.UTF8);
            }
            catch (Exception) { }
            MediaTools.Core.Logging.AppLog.Flush();
            CloseForExit();
        }
    }

    private static void CollectExpanders(DependencyObject root, List<Expander> target)
    {
        if (root is Expander expander) target.Add(expander);
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
            CollectExpanders(VisualTreeHelper.GetChild(root, i), target);
    }

    private async System.Threading.Tasks.Task CaptureIsolatedShellPageAsync(string capturePage)
    {
        try
        {
            await System.Threading.Tasks.Task.Delay(capturePage == "lut" ? 1600 : 850);
            if (capturePage == "settings-scroll" && ContentFrame.Content is Pages.SettingsPage settingsPage
                && settingsPage.FindName("SettingsScroll") is ScrollViewer settingsScroll)
            {
                settingsScroll.ChangeView(null, 220, null, true);
                await System.Threading.Tasks.Task.Delay(350);
            }
            await Pages.TestScreenshotCapture.CaptureAsync(capturePage);
            if (string.Equals(Environment.GetEnvironmentVariable("MEDIATOOLS_UI_CAPTURE_EXIT"), "1", StringComparison.Ordinal))
            {
                await System.Threading.Tasks.Task.Delay(120);
                CloseForExit();
            }
        }
        catch (Exception error)
        {
            MediaTools.Core.Logging.AppLog.Warn("WinUI",
                error.GetType().Name + " 壳层隔离截图失败，页面=" + capturePage + "。", error);
        }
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
        foreach (var button in RailButtons) button.IsChecked = (string)button.Tag == page;
        foreach (var button in TopNavButtons) button.IsChecked = (string)button.Tag == page;
        SyncTopNavActivePill(page, animate: _loaded);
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
        long syncStarted = UiPerfCounters.Start();
        if (page is not null) SyncNavigation(page);
        UiPerfCounters.Stop("syncNav", syncStarted);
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
        QueueTitleBarRegionsAfterTransition();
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
        UpdateTitleBarCentering();
        MoveNavIndicator(_currentPage, animate: false);
        UpdateTitleBarRegions();
    }

    private void UpdateTitleBarCentering()
    {
        if (CenterNavCapsule is null || AppTitleBar is null || TitleLeftGroup is null || TitleActions is null) return;
        double barWidth = AppTitleBar.ActualWidth > 0 ? AppTitleBar.ActualWidth : Math.Max(0, ShellRoot.ActualWidth - 32);
        // 始终按最大展开宽度参与顶栏布局，确保任何项展开时父列不裁剪左右两侧。
        double maxNavWidth = GetTopNavMaxCapsuleWidth();
        double leftWidth = TitleLeftGroup.ActualWidth > 0 ? TitleLeftGroup.ActualWidth : TitleBarLayoutCalculator.DefaultLeftGroupWidth;
        double rightWidth = TitleActions.ActualWidth > 0
            ? TitleActions.ActualWidth
            : (BackgroundTaskButton.Visibility == Visibility.Visible ? 380 : TitleBarLayoutCalculator.DefaultRightActionsWidth);

        TitleBarCenterNavLayout layout = TitleBarLayoutCalculator.ComputeCenterNavLayout(
            barWidth, leftWidth, maxNavWidth, rightWidth, _sidebarOpen);

        Visibility targetVisibility = layout.ShowTopNav ? Visibility.Visible : Visibility.Collapsed;
        bool layoutChanged = false;
        if (CenterNavCapsule.Visibility != targetVisibility)
        {
            CenterNavCapsule.Visibility = targetVisibility;
            if (targetVisibility == Visibility.Collapsed) ResetTopNavHoverState();
            layoutChanged = true;
        }
        if (TopNavGrid is not null && TopNavGrid.Visibility != targetVisibility)
        {
            TopNavGrid.Visibility = targetVisibility;
            layoutChanged = true;
        }
        if (Grid.GetColumn(CenterNavCapsule) != layout.TargetColumn)
        {
            Grid.SetColumn(CenterNavCapsule, layout.TargetColumn);
            layoutChanged = true;
        }
        if (TopNavGrid is not null && Grid.GetColumn(TopNavGrid) != layout.TargetColumn)
        {
            Grid.SetColumn(TopNavGrid, layout.TargetColumn);
            layoutChanged = true;
        }
        if (Grid.GetColumnSpan(CenterNavCapsule) != layout.TargetColumnSpan)
        {
            Grid.SetColumnSpan(CenterNavCapsule, layout.TargetColumnSpan);
            layoutChanged = true;
        }
        if (TopNavGrid is not null && Grid.GetColumnSpan(TopNavGrid) != layout.TargetColumnSpan)
        {
            Grid.SetColumnSpan(TopNavGrid, layout.TargetColumnSpan);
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
        long started = UiPerfCounters.Start();
        OnShellTickCore();
        UiPerfCounters.Stop("shellTick", started);
    }

    private void OnShellTickCore()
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
            string taskText = task.Title + progress + (tasks.Length > 1 ? $" +{tasks.Length - 1}" : "");
            if (!string.Equals(BackgroundTaskText.Text, taskText, StringComparison.Ordinal)) BackgroundTaskText.Text = taskText;
            string taskTip = string.Join("\n", tasks.Select(t => t.Title + " · " + t.Detail));
            if (ToolTipService.GetToolTip(BackgroundTaskButton) is not string shownTip || !string.Equals(shownTip, taskTip, StringComparison.Ordinal))
                ToolTipService.SetToolTip(BackgroundTaskButton, taskTip);
            if (!string.Equals(AutomationProperties.GetName(BackgroundTaskButton), taskText, StringComparison.Ordinal))
                AutomationProperties.SetName(BackgroundTaskButton, taskText);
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
        if (TopBossKeyStatusDot is not null && !ReferenceEquals(TopBossKeyStatusDot.Fill, BossKeyStatusDot.Fill)) TopBossKeyStatusDot.Fill = BossKeyStatusDot.Fill;
        if (ToolTipService.GetToolTip(TopBossKeyNav) is ToolTip topTip)
        {
            string bossTip = "老板键 · " + boss.Lifecycle;
            if (topTip.Content is not string shown || !string.Equals(shown, bossTip, StringComparison.Ordinal)) topTip.Content = bossTip;
        }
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
        // Toast 规范：全应用纯文字无前置图标；仅错误提示用红色描边，其余恢复默认细边框。
        ToastHost.BorderBrush = StudioMotion.Brush(ShellRoot, toast.Severity == ToastSeverity.Error ? "StudioErrorBrush" : "StudioToastBorderBrush");
        AutomationProperties.SetName(ToastHost, ToastText.Text);
        ToastHost.Visibility = Visibility.Visible;
        AnimateToast(true);
        FrameworkElementAutomationPeer.FromElement(ToastHost)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        _toastTimer.Start();
    }

    private void OnToastHostSizeChanged(object sender, SizeChangedEventArgs args)
    {
        // Toast 统一胶囊形：圆角始终等于实际高度的一半，两端全圆；多行/副标题变高时同步跟随。
        if (args.NewSize.Height > 0) ToastHost.CornerRadius = new CornerRadius(args.NewSize.Height / 2d);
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
        HandleCloseRequest();
    }

    private void HandleCloseRequest()
    {
        if (_readyToClose || _draining || _isClosed) return;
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
            long started = UiPerfCounters.Start();
            Settings.UiFontRuntime.ApplyWeightsToTree(page);
            UiPerfCounters.Stop("fontWeights", started);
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
        DisposeTopNavDockVisuals();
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
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true)]
    private static extern nint FindWindowW(string lpClassName, string? lpWindowName);
    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetProcessWorkingSetSize(nint process, nint minimumWorkingSetSize, nint maximumWorkingSetSize);
}
