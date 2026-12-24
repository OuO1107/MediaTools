#nullable enable
using System;
using System.Globalization;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using MediaTools.Core.Platform;
using MediaTools.Services.Watermark;
using MediaTools.WinUI.Ingest;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Media.Animation;
using global::Windows.ApplicationModel.DataTransfer;
using global::Windows.Storage;

namespace MediaTools.WinUI.Pages;

public sealed partial class HomePage : Page, IStudioRevealable, IStudioShellAware
{
    private IStudioShellHost? _shell;
    private IStudioShellHost? Shell => _shell ?? StudioShell.Current;
    void IStudioShellAware.SetShellHost(IStudioShellHost? host) => _shell = host;
    void IStudioRevealable.Reveal() => Reveal();
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private readonly DispatcherTimer _status = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _active, _refreshing;
    private DateTime _lastDraftRead = DateTime.MinValue;
    private DateTime _lastToolCheck = DateTime.MinValue;
    private IReadOnlyList<MissingToolInfo> _missingTools = [];
    private HomeDraft[] _drafts = [];
    private string _chord = string.Empty;
    private double _capacity;
    private readonly Image _draftCoverBackdrop = new() { Stretch = Stretch.UniformToFill, Opacity = 0.28 };
    private readonly Border _draftCoverVeil = new();
    private readonly Image _draftCover = new() { Stretch = Stretch.UniformToFill };
    private readonly Border _draftCoverFrame = new()
    {
        MinHeight = 82,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Stretch,
        CornerRadius = new CornerRadius(8),
        BorderThickness = new Thickness(1),
        Visibility = Visibility.Collapsed
    };
    public HomePage()
    {
        InitializeComponent();
        UiErrorBlackBox.Attach(this, "概览");
        var coverLayer = new Grid();
        coverLayer.Children.Add(_draftCoverBackdrop);
        coverLayer.Children.Add(_draftCoverVeil);
        coverLayer.Children.Add(_draftCover);
        _draftCoverFrame.Child = coverLayer;
        ApplyDraftCoverTheme();
        DraftCoverHost.Children.Add(_draftCoverFrame);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_draftCover, "最近草稿真实封面");
        NavigationCacheMode = NavigationCacheMode.Required;
        SizeChanged += (_, _) => ApplyLayout();
        ActualThemeChanged += (_, _) => { ApplyDraftCoverTheme(); MiniKeys.Children.Clear(); ShowStatus(); DrawDraft(); };
        _clock.Tick += (_, _) => ShowClock();
        _status.Tick += async (_, _) => { ShowStatus(); await RefreshAsync(); };
        Loaded += (_, _) => InstallCardMotion();
        Loaded += async (_, _) =>
        {
            if (!MediaTools.Core.AppPaths.IsTestIsolationEnabled
                || string.Equals(Environment.GetEnvironmentVariable("MEDIATOOLS_UI_CAPTURE_MODE"), "navigation-recovery", StringComparison.Ordinal))
                return;
            await TestScreenshotCapture.CaptureAsync("home");
        };
        Loaded += async (_, _) =>
        {
            if (MediaTools.Core.AppPaths.IsTestIsolationEnabled
                && string.Equals(Environment.GetEnvironmentVariable("MEDIATOOLS_UI_CAPTURE_MODE"), "navigation-recovery", StringComparison.Ordinal))
            {
                Environment.SetEnvironmentVariable("MEDIATOOLS_UI_CAPTURE_PAGE", "home");
                await TestScreenshotCapture.CaptureAsync("home");
                LogNavigationRecovery();
                return;
            }
            string? capture = Environment.GetEnvironmentVariable("MEDIATOOLS_UI_CAPTURE_PAGE");
            if (capture is "home-top" or "home-sidebar")
            {
                await Task.Delay(400);
                HomeScroll.ChangeView(null, HomeScroll.ScrollableHeight, null, true);
                await Task.Delay(250);
            }
            await TestScreenshotCapture.CaptureAsync("home-top");
            await TestScreenshotCapture.CaptureAsync("home-sidebar");
        };
    }

    private void LogNavigationRecovery()
    {
        try
        {
            string root = MediaTools.Core.AppPaths.TestRoot;
            string log = Path.Combine(root, "verify.log");
            string text = File.Exists(log) ? File.ReadAllText(log) : string.Empty;
            File.WriteAllText(log, text + "PASS_NAVIGATION_RECOVERY" + Environment.NewLine);
            MediaTools.Core.Logging.AppLog.Flush();
            Environment.ExitCode = 0;
        }
        catch (Exception error)
        {
            Environment.ExitCode = 1;
            MediaTools.Core.Logging.AppLog.Warn("页面故障隔离", "无法记录导航恢复验收结果：" + error.Message, error);
        }
        finally { Application.Current.Exit(); }
    }
    protected override void OnNavigatedTo(NavigationEventArgs args)
    {
        base.OnNavigatedTo(args); _active = true; ApplyLayout(); ShowStatus();
        var preset = ((App)Application.Current).Settings.Snapshot.Watermark.ActivePreset;
        WatermarkName.Text = preset?.Name ?? "暂无预设";
        string landscape = preset != null && WatermarkPresetStore.IsReady(preset, false) ? "已就绪" : "未设置";
        string portrait = preset != null && WatermarkPresetStore.IsReady(preset, true) ? "已就绪" : "未设置";
        WatermarkStatus.Text = $"横版{landscape} · 竖版{portrait}";
        AutomationProperties.SetName(WatermarkTile, $"批量水印，{WatermarkName.Text}，{WatermarkStatus.Text}，拖入图片或文件夹");
        _lastToolCheck = DateTime.MinValue;
        _status.Start(); _ = RefreshAsync();
    }
    protected override void OnNavigatedFrom(NavigationEventArgs args)
    { _active = false; _clock.Stop(); _status.Stop(); base.OnNavigatedFrom(args); }
    private void ShowClock()
    {
        var shell = Shell;
        if (!_active || shell is null) { _clock.Stop(); return; }
        Microsoft.UI.Windowing.AppWindow? appWindow;
        try { appWindow = shell.AppWindow; }
        catch (Exception) { _clock.Stop(); return; }
        if (appWindow is null) { _clock.Stop(); return; }
        try
        {
            if (!appWindow.IsVisible
                || appWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized })
            { _clock.Stop(); return; }
        }
        catch (Exception) { _clock.Stop(); return; }
        var now = DateTime.Now;
        if (_clockHour != (now.Date, now.Hour))
        {
            _clockHour = (now.Date, now.Hour);
            DateText.Text = now.ToString("yyyy.MM.dd · ddd", CultureInfo.InvariantCulture).ToUpperInvariant();
            GreetingWord.Text = now.Hour < 6 ? "夜深了" : now.Hour < 12 ? "早上好" : now.Hour < 18 ? "下午好" : "晚上好";
        }
        ClockText.Text = now.ToString("HH:mm:ss:") + (now.Millisecond / 40).ToString("00");
        if (!_clock.IsEnabled) _clock.Start();
    }
    private (DateTime Date, int Hour) _clockHour;
    private async Task RefreshAsync()
    {
        if (_refreshing || !_active) return;
        _refreshing = true;
        try
        {
            var settings = ((App)Application.Current).Settings.Snapshot;
            bool draftsDue = DateTime.Now - _lastDraftRead > TimeSpan.FromSeconds(30);
            bool toolsDue = DateTime.Now - _lastToolCheck > TimeSpan.FromSeconds(15);
            var data = await Task.Run(() =>
            {
                var cards = global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
                    ? (IReadOnlyList<RemovableCard>)Array.Empty<RemovableCard>() : CardIngestService.GetRemovableDrives();
                string name = "尚未插入存储卡", detail = "只读拷入 · 按后缀自动归类", capacity = "等待插入存储卡"; double used = 0;
                if (cards.Count > 0)
                {
                    var first = cards[0]; name = first.DisplayName;
                    try { var drive = new DriveInfo(first.Root); long total = drive.TotalSize; used = total > 0 ? 100.0 * (total - drive.AvailableFreeSpace) / total : 0; detail = $"{total / 1073741824.0:0.#} GB · 拷入后可选整理"; capacity = $"卷容量已用 {used:0}%"; }
                    catch (IOException) { capacity = "存储卡已移除"; } catch (UnauthorizedAccessException) { capacity = "卷容量暂不可读"; }
                }
                var drafts = draftsDue ? HomePageSupport.ReadDrafts(global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
                    ? Path.Combine(global::MediaTools.Core.AppPaths.TestRoot, "Drafts") : settings.Workspace.DraftRoot) : null;
                var missingTools = toolsDue
                    ? MediaToolStatus.GetMissingTools(settings, allowHostProbe: !global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
                    : null;
                return (cards.Count, name, detail, capacity, used, drafts, missingTools);
            });
            if (!_active) return;
            CardCount.Text = data.Count + " 张卡"; CardName.Text = data.name; CardDetail.Text = data.detail; CapacityText.Text = data.capacity;
            _capacity = data.used; UpdateCapacity();
            if (data.missingTools is not null)
            {
                _lastToolCheck = DateTime.Now;
                _missingTools = data.missingTools;
                UpdateMissingToolsBanner();
            }
            if (data.drafts is not null)
            {
                _drafts = data.drafts; _lastDraftRead = DateTime.Now;
                DraftName.Text = _drafts.FirstOrDefault()?.Entry.Title ?? "尚未发现剪映草稿";
                DraftDetail.Text = _drafts.FirstOrDefault()?.Detail ?? "剪映草稿转达芬奇 XML";
                await ShowDraftCoverAsync(_drafts.FirstOrDefault());
                Shell?.ReplaceCommands("home-drafts", _drafts.Select(d => new StudioCommand("剪映草稿", d.Entry.Title, () => Shell?.NavigateTo("timeline", d.Entry.JsonPath), d.Entry.ProjectPath, "draft:" + d.Entry.JsonPath)));
                DrawDraft();
            }
            ShowStatus();
        }
        catch (Exception error) { Shell?.ShowToast("概览状态暂不可读：" + error.Message, ToastSeverity.Warning); }
        finally { _refreshing = false; }
    }
    private Brush ResourceBrush(string key)
    {
        var resources = Application.Current.Resources;
        string theme = MediaTools.WinUI.StudioAccessibility.HighContrast
            ? "HighContrast" : ActualTheme == ElementTheme.Light ? "Light" : "Default";
        var merged = resources.MergedDictionaries;
        for (int i = merged.Count - 1; i >= 0; i--)
        {
            var dictionary = merged[i];
            if (dictionary.ThemeDictionaries.TryGetValue(theme, out var value) && value is ResourceDictionary themed && themed.TryGetValue(key, out var item) && item is Brush brush) return brush;
            if (dictionary.TryGetValue(key, out var direct) && direct is Brush directBrush) return directBrush;
        }
        return (Brush)resources[key];
    }
    private void ShowStatus()
    {
        if (!_active || Shell is not { } shell) return;
        ShowClock();
        var boss = shell.BossKey.Snapshot;
        BossState.Text = boss.Summary;
        BossState.Foreground = ResourceBrush(boss.SummaryBrush);
        var bindings = boss.Connected ? boss.Bindings : shell.BossKey.Preferences.Bindings;
        string firstTitle = bindings.Length > 0
            ? (string.IsNullOrWhiteSpace(bindings[0].Title) ? bindings[0].ProcessName : bindings[0].Title)
            : string.Empty;
        BossTarget.Text = bindings.Length == 0 ? "→ 未绑定窗口"
            : bindings.Length == 1 ? $"→ {firstTitle}"
            : $"→ {firstTitle} 等 {bindings.Length} 个窗口";
        string chord = (boss.Connected && boss.Registered ? boss.ActualChord : shell.BossKey.Preferences.Saved).ToString();
        bool spaciousKeys = ActualWidth >= 1440;
        string chordKey = chord + (spaciousKeys ? "|L" : "|M");
        if (_chord != chordKey || MiniKeys.Children.Count == 0)
        {
            _chord = chordKey; MiniKeys.Children.Clear();
            var keys = chord.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            double capH = spaciousKeys ? 38 : 32;
            double fontSize = spaciousKeys ? 13 : 11.5;
            double padX = spaciousKeys ? 12 : 9;
            foreach (string key in keys)
            {
                bool modifier = key is "Ctrl" or "Alt" or "Shift" or "Win";
                // 3B 零渐变纯实底键帽 + 1px 精雕细边框 + 2px 实体厚度边
                var keycap = new Border
                {
                    Height = capH,
                    MinWidth = capH,
                    CornerRadius = new(7),
                    Padding = new(0, 0, 0, 2),
                    Background = ResourceBrush(modifier ? "StudioKeycapSideBrush" : "StudioAccentKeycapSideBrush"),
                    Child = new Border
                    {
                        CornerRadius = new(6),
                        Padding = new(padX, 0, padX, 0),
                        BorderThickness = new(1),
                        BorderBrush = ResourceBrush(modifier ? "StudioBorderStrongBrush" : "StudioAccentBrush"),
                        Background = ResourceBrush(modifier ? "StudioKeycapTopBrush" : "StudioAccentBrush"),
                        Child = new TextBlock
                        {
                            Text = key,
                            FontSize = fontSize,
                            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                            FontFamily = new FontFamily("Cascadia Mono"),
                            VerticalAlignment = VerticalAlignment.Center,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            Foreground = ResourceBrush(modifier ? "StudioTextPrimaryBrush" : "StudioTextOnAccentBrush")
                        }
                    }
                };
                MiniKeys.Children.Add(keycap);
            }
        }
    }
    private void DrawDraft()
    {
        DraftCanvas.Children.Clear();
        bool hasTracks = _drafts.FirstOrDefault() is HomeDraft draft && draft.Duration > 0 && draft.Segments.Any();
        // 无有效轨道且已展示封面时折叠空轨道区，避免卡片底部留出大段空白，同时让封面高度更舒展。
        bool showCanvas = hasTracks || _draftCoverFrame.Visibility != Visibility.Visible;
        DraftCanvas.Visibility = showCanvas ? Visibility.Visible : Visibility.Collapsed;
        DraftPlayhead.Visibility = hasTracks ? Visibility.Visible : Visibility.Collapsed;
        DraftCoverHost.Visibility = _draftCoverFrame.Visibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
        if (!hasTracks || _drafts.FirstOrDefault() is not HomeDraft current) return;
        double width = DraftCanvas.ActualWidth;
        double height = DraftCanvas.ActualHeight > 0 ? DraftCanvas.ActualHeight : DraftCanvas.Height;
        if (width <= 0) return;
        DraftCanvas.Clip = new RectangleGeometry { Rect = new global::Windows.Foundation.Rect(0, 0, width, height) };
        var strong = ResourceBrush("StudioBorderStrongBrush");
        var accent = ResourceBrush("StudioAccentBorderBrush");
        foreach (var segment in current.Segments)
        {
            if (segment.Row < 0 || segment.Row * 16 + 10 > height) continue;
            double left = Math.Clamp(segment.Start / current.Duration * width, 0, width);
            double blockWidth = Math.Max(1, Math.Min(segment.Duration / current.Duration * width, width - left));
            var block = new Border { Width = blockWidth, Height = 10, CornerRadius = new(2), Background = segment.Row == 1 ? accent : strong };
            Canvas.SetLeft(block, left); Canvas.SetTop(block, segment.Row * 16); DraftCanvas.Children.Add(block);
        }
    }
    private void ApplyDraftCoverTheme()
    {
        // 竖屏封面采用同图低不透明度柔光铺底 + 主题薄雾罩层，取代浅色模式下突兀的纯黑左右柱边。
        bool isLight = ActualTheme == ElementTheme.Light && !MediaTools.WinUI.StudioAccessibility.HighContrast;
        _draftCoverFrame.Background = ResourceBrush("StudioSurfaceInsetBrush");
        _draftCoverFrame.BorderBrush = ResourceBrush("StudioBorderBrush");
        _draftCoverBackdrop.Opacity = isLight ? 0.24 : 0.30;
        var veilBase = ResourceBrush("StudioWindowBrush") is SolidColorBrush windowBrush
            ? windowBrush.Color
            : (isLight ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black);
        _draftCoverVeil.Background = new SolidColorBrush(global::Windows.UI.Color.FromArgb(
            (byte)(isLight ? 165 : 155), veilBase.R, veilBase.G, veilBase.B));
    }

    private async Task ShowDraftCoverAsync(HomeDraft? draft)
    {
        _draftCover.Source = null;
        _draftCoverBackdrop.Source = null;
        _draftCoverFrame.Visibility = Visibility.Collapsed;
        string? path = global::MediaTools.Core.AppPaths.IsTestIsolationEnabled ? null : draft?.CoverPath;
        if (path is null)
        {
            MediaTools.Core.Logging.AppLog.Info("首页03卡", $"草稿={draft?.Entry.Title ?? "无"} 封面来源=无可用草稿封面");
            return;
        }
        try
        {
            StorageFile file = await StorageFile.GetFileFromPathAsync(path);
            using var stream = await file.OpenReadAsync();
            var bitmap = new BitmapImage { DecodePixelWidth = 480 };
            await bitmap.SetSourceAsync(stream);
            if (_drafts.FirstOrDefault() != draft) return;
            bool portrait = bitmap.PixelHeight > bitmap.PixelWidth;
            _draftCover.Stretch = portrait ? Stretch.Uniform : Stretch.UniformToFill;
            _draftCover.Source = bitmap;
            _draftCoverBackdrop.Source = portrait ? bitmap : null;
            _draftCoverBackdrop.Visibility = _draftCoverVeil.Visibility = portrait ? Visibility.Visible : Visibility.Collapsed;
            _draftCoverFrame.Visibility = Visibility.Visible;
            DrawDraft();
            MediaTools.Core.Logging.AppLog.Info("首页03卡", $"草稿={draft!.Entry.Title} 封面来源={path} 解码尺寸={bitmap.PixelWidth}x{bitmap.PixelHeight}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            MediaTools.Core.Logging.AppLog.Warn("首页03卡", $"封面读取失败：{path} 原因={error.Message}");
        }
    }
    private void OnDraftCanvasSizeChanged(object sender, SizeChangedEventArgs args) => DrawDraft();
    private void UpdateMissingToolsBanner()
    {
        if (MissingToolsBanner is null || MissingToolsText is null) return;
        if (_missingTools.Count == 0)
        {
            bool changed = MissingToolsBanner.Visibility != Visibility.Collapsed;
            MissingToolsBanner.Visibility = Visibility.Collapsed;
            MissingToolsText.Text = string.Empty;
            if (changed && _active) ApplyLayout();
            return;
        }
        string summary = MediaToolStatus.FormatHomeSummary(_missingTools);
        MissingToolsText.Text = summary;
        AutomationProperties.SetName(MissingToolsBanner, summary);
        MissingToolsBanner.Visibility = Visibility.Visible;
        if (_active) ApplyLayout();
    }

    private async void OnMissingToolsClick(object sender, RoutedEventArgs args)
    {
        if (_missingTools.Count == 0 || XamlRoot is null) return;
        var panel = new StackPanel { Spacing = 10 };
        foreach (MissingToolInfo item in _missingTools)
        {
            var entry = new StackPanel { Spacing = 2 };
            entry.Children.Add(new TextBlock
            {
                Text = item.DisplayName,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = ResourceBrush("StudioErrorBrush"),
                TextWrapping = TextWrapping.Wrap
            });
            entry.Children.Add(new TextBlock
            {
                Text = item.Impact,
                FontSize = 12.5,
                Foreground = ResourceBrush("StudioTextSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap
            });
            if (item.HasInvalidRecordedPath)
            {
                entry.Children.Add(new TextBlock
                {
                    Text = "记录路径已失效，请重选：" + item.RecordedPath,
                    FontSize = 12,
                    Foreground = ResourceBrush("StudioErrorBrush"),
                    TextWrapping = TextWrapping.Wrap
                });
            }
            panel.Children.Add(entry);
        }
        panel.Children.Add(new TextBlock
        {
            Text = "工具未下载不会报错，也不会自动联网下载。请在“设置 → 外部工具”中按需下载，或扫描/选择本地已有文件。",
            FontSize = 12,
            Foreground = ResourceBrush("StudioTextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0)
        });

        var dialog = new ContentDialog
        {
            Title = "以下工具尚未下载",
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            PrimaryButtonText = "前往设置下载",
            CloseButtonText = "知道了",
            DefaultButton = ContentDialogButton.Primary,
            Content = new ScrollViewer
            {
                MaxHeight = 360,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = panel
            }
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            Shell?.NavigateTo("settings", "tools");
    }

    private void OnNavigate(object sender, RoutedEventArgs args) { if (sender is Button { Tag: string page }) Shell?.NavigateTo(page); }
    private void OnRecentDraft(object sender, RoutedEventArgs args) => Shell?.NavigateTo("timeline", _drafts.FirstOrDefault()?.Entry.JsonPath);
    private void OnFolderDragOver(object sender, DragEventArgs args)
    { args.Handled = true; args.AcceptedOperation = args.DataView.Contains(StandardDataFormats.StorageItems) ? DataPackageOperation.Copy : DataPackageOperation.None; }
    private async void OnConvertDrop(object sender, DragEventArgs args)
    {
        args.Handled = true;
        if (!args.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var deferral = args.GetDeferral();
        try
        {
            var items = await args.DataView.GetStorageItemsAsync();
            string[] paths = items.Select(item => item.Path).Where(path => !string.IsNullOrWhiteSpace(path)).ToArray();
            if (!_active) return;
            if (paths.Length == 0) Shell?.ShowToast("请拖入本地文件或文件夹");
            else if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled && paths.Any(path => !global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(path)))
                Shell?.ShowToast("隔离模式未接收外部文件或文件夹。");
            else Shell?.NavigateTo("convert", paths);
        }
        catch (Exception) { Shell?.ShowToast("无法读取拖入的文件或文件夹"); }
        finally { deferral.Complete(); }
    }
    private async void OnWatermarkDrop(object sender, DragEventArgs args)
    {
        args.Handled = true;
        if (!args.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var deferral = args.GetDeferral();
        try
        {
            var items = await args.DataView.GetStorageItemsAsync();
            string[] paths = items.Select(item => item.Path).Where(path => !string.IsNullOrWhiteSpace(path)).ToArray();
            if (!_active) return;
            if (paths.Length == 0) Shell?.ShowToast("请拖入本地图片或文件夹");
            else if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled && paths.Any(path => !global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(path)))
                Shell?.ShowToast("隔离模式未接收外部图片或文件夹。");
            else Shell?.NavigateTo("watermark", paths);
        }
        catch (Exception) { Shell?.ShowToast("无法读取拖入的图片或文件夹"); }
        finally { deferral.Complete(); }
    }
    private async void OnFolderDrop(object sender, DragEventArgs args)
    {
        args.Handled = true;
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
        {
            Shell?.ShowToast("隔离模式未接收外部素材目录。");
            return;
        }
        var deferral = args.GetDeferral();
        try
        {
            if (!args.DataView.Contains(StandardDataFormats.StorageItems)) return;
            var items = await args.DataView.GetStorageItemsAsync();
            if (items.Count == 1 && items[0] is StorageFolder folder) Shell?.NavigateTo("sorter", folder.Path);
            else Shell?.ShowToast("请拖入一个本地文件夹");
        }
        catch (Exception) { Shell?.ShowToast("无法读取拖入的文件夹"); }
        finally { deferral.Complete(); }
    }
    private void ApplyLayout()
    {
        double w = ActualWidth, h = ActualHeight;
        bool narrow = w < 760, wide = w >= 1080, spacious = w >= 1440;
        bool hasBanner = MissingToolsBanner.Visibility == Visibility.Visible;
        bool stretchHeight = !narrow && h >= (wide ? (hasBanner ? 960 : 910) : 960);
        PageContent.Padding = narrow ? new(14, 14, 14, 20) : spacious ? new(34, 20, 34, 28) : wide ? new(28, 16, 28, 24) : new(20, 16, 20, 22);
        // 卡片行数随列数和卡片数变化；仅在足够高的桌面视口内等比分配行高，避免内容被压扁。
        HomeScroll.VerticalScrollBarVisibility = stretchHeight ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        HomeScroll.VerticalScrollMode = stretchHeight ? ScrollMode.Disabled : ScrollMode.Enabled;
        HomeScroll.VerticalContentAlignment = stretchHeight ? VerticalAlignment.Stretch : VerticalAlignment.Top;
        if (stretchHeight && HomeScroll.VerticalOffset > 0) HomeScroll.ChangeView(null, 0, null, true);
        _draftCoverFrame.MaxHeight = stretchHeight ? double.PositiveInfinity : 148;
        Grid.SetRow(ClockPanel, narrow ? 1 : 0); Grid.SetColumn(ClockPanel, narrow ? 0 : 1);
        ClockPanel.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        Greeting.FontSize = narrow ? 24 : spacious ? 34 : 30;
        Greeting.LineHeight = narrow ? 28 : spacious ? 38 : 34;
        double gap = spacious ? 16 : 12;
        Bento.ColumnSpacing = Bento.RowSpacing = gap;
        Bento.ColumnDefinitions.Clear(); Bento.RowDefinitions.Clear();
        if (narrow) Bento.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        else
        {
            Bento.ColumnDefinitions.Add(new() { Width = new(wide ? 1.22 : 1.15, GridUnitType.Star) });
            Bento.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            if (wide) Bento.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        }
        var tiles = new[] { SorterTile, IngestTile, PhotoLayoutTile, LutTile, DraftTile, WatermarkTile, ConvertTile, ParserTile, BossTile };
        int columns = Bento.ColumnDefinitions.Count;
        int rowCount = (tiles.Length + columns - 1) / columns;
        for (int i = 0; i < rowCount; i++)
        {
            Bento.RowDefinitions.Add(new()
            {
                Height = stretchHeight ? new GridLength(1, GridUnitType.Star) : GridLength.Auto,
                MinHeight = narrow ? 0 : stretchHeight ? 210 : i == 0 ? 236 : 228
            });
        }
        SorterTile.MinHeight = narrow ? 248 : 228;
        Thickness tilePad = spacious ? new(20) : new(16);
        for (int index = 0; index < tiles.Length; index++)
        {
            Grid.SetRow(tiles[index], index / columns);
            Grid.SetColumn(tiles[index], index % columns);
            tiles[index].Padding = tilePad;
        }
        if (_active) ShowStatus();
    }

    internal void Reveal()
    {
        StudioMotion.Reveal(GreetingGrid, 0, 180, 4, fadeIn: false);
        for (int index = 0; index < Workflow.Children.Count; index++)
        {
            if (Workflow.Children[index] is FrameworkElement element)
                StudioMotion.Reveal(element, 14 + index * 16, 170, 4, fadeIn: false);
        }
        var tiles = new[] { SorterTile, IngestTile, PhotoLayoutTile, LutTile, DraftTile, WatermarkTile, ConvertTile, ParserTile, BossTile };
        for (int index = 0; index < tiles.Length; index++)
            StudioMotion.Reveal(tiles[index], 18 + index * 20, 190, 5, fadeIn: false);
    }
    private bool _cardMotionInstalled;
    private void InstallCardMotion()
    {
        if (_cardMotionInstalled) return;
        _cardMotionInstalled = true;
        StudioMotion.AttachHomeTileMotion(SorterTile, SorterArrow, AnimateFrames);
        StudioMotion.AttachHomeTileMotion(IngestTile, IngestArrow, AnimateIngest);
        StudioMotion.AttachHomeTileMotion(PhotoLayoutTile, PhotoLayoutArrow, AnimatePhotoLayout);
        StudioMotion.AttachHomeTileMotion(LutTile, LutArrow, AnimateLutSplit);
        StudioMotion.AttachHomeTileMotion(DraftTile, DraftArrow, AnimateDraftTimeline);
        StudioMotion.AttachHomeTileMotion(WatermarkTile, WatermarkArrow, AnimateWatermarkStamp);
        StudioMotion.AttachHomeTileMotion(ConvertTile, ConvertArrow, AnimateConvertTile);
        StudioMotion.AttachHomeTileMotion(ParserTile, ParserTileArrow, AnimateParserTile);
        StudioMotion.AttachHomeTileMotion(BossTile, BossArrow, AnimateBossKey);

        foreach (Button pill in new[] { FlowIngest, FlowSorter, FlowTimeline, FlowLut, FlowWatermark })
            StudioMotion.AttachFlowPillMotion(pill);
    }
    private void AnimateIngest(bool over)
    {
        StudioMotion.SpringTranslate(IngestCardVisual, over ? new(5, 0, 0) : Vector3.Zero, dampingRatio: StudioMotion.HoverDamping, periodMs: 42f);
        StudioMotion.SpringTranslate(IngestBulkPacket, over ? new(14, 0, 0) : Vector3.Zero, dampingRatio: 0.72f, periodMs: 36f);
        StudioMotion.SpringTranslate(IngestSmallPacket, over ? new(10, 0, 0) : Vector3.Zero, dampingRatio: 0.74f, periodMs: 40f);
    }
    private void AnimatePhotoLayout(bool over)
    {
        StudioMotion.SpringTranslate(PhotoLayoutBackFrame, over ? new(-9, 4, 0) : Vector3.Zero, dampingRatio: 0.72f, periodMs: 42f);
        StudioMotion.SpringTranslate(PhotoLayoutMiddleFrame, over ? new(0, -5, 0) : Vector3.Zero, dampingRatio: 0.72f, periodMs: 40f);
        StudioMotion.SpringTranslate(PhotoLayoutFrontFrame, over ? new(9, 4, 0) : Vector3.Zero, dampingRatio: 0.72f, periodMs: 42f);
    }
    private void AnimateLutSplit(bool over)
    {
        StudioMotion.SpringTranslate(LutColorSignal, over ? new(5, -3, 0) : Vector3.Zero, dampingRatio: 0.72f, periodMs: 38f);
        StudioMotion.SpringScale(LutColorSignal, over ? 1.28f : 1f, dampingRatio: 0.72f, periodMs: 38f);
        StudioMotion.SpringTranslate(LutLightSignal, over ? new(4, 4, 0) : Vector3.Zero, dampingRatio: 0.72f, periodMs: 42f);
        StudioMotion.SpringScale(LutLightSignal, over ? 1.28f : 1f, dampingRatio: 0.72f, periodMs: 42f);
    }
    private void AnimateDraftTimeline(bool over)
    {
        if (_draftCoverFrame.Visibility == Visibility.Visible)
            StudioMotion.SpringScale(_draftCover, over ? 1.035f : 1f, dampingRatio: StudioMotion.HoverDamping, periodMs: 44f);
        if (DraftPlayhead.Visibility != Visibility.Visible) return;
        StudioMotion.SpringTranslate(DraftPlayhead, over ? new(28, 0, 0) : Vector3.Zero, dampingRatio: 0.76f, periodMs: 46f);
        StudioMotion.DoubleTo(DraftPlayhead, "Opacity", over ? 0.95 : 0, over ? 180 : 140);
    }
    private void AnimateWatermarkStamp(bool over)
    {
        StudioMotion.SpringScale(WatermarkStamp, over ? 1.26f : 1f, dampingRatio: 0.68f, periodMs: 36f);
        StudioMotion.SpringTranslate(WatermarkStamp, over ? new(-2, -2, 0) : Vector3.Zero, dampingRatio: 0.72f, periodMs: 38f);
    }
    private void AnimateBossKey(bool over)
    {
        StudioMotion.DoubleTo(BossHiddenWindow, "Opacity", over ? 0.36 : 1, 180);
        StudioMotion.SpringTranslate(BossHiddenWindow, over ? new(4, -3, 0) : Vector3.Zero, dampingRatio: 0.74f, periodMs: 42f);
        StudioMotion.SpringScale(BossHideIcon, over ? 1.14f : 1f, dampingRatio: 0.68f, periodMs: 36f);
        for (int i = 0; i < MiniKeys.Children.Count; i++)
        {
            if (MiniKeys.Children[i] is FrameworkElement cap)
                StudioMotion.SpringTranslate(cap, over ? new(0, 1.8f, 0) : Vector3.Zero, dampingRatio: 0.72f, periodMs: 34f + i * 6f);
        }
    }
    private void AnimateParserTile(bool over)
    {
        StudioMotion.SpringScale(ParserTileIcon, over ? 1.10f : 1f, dampingRatio: 0.72f, periodMs: 38f);
        StudioMotion.SpringTranslate(ParserTileIcon, over ? new(4, -2, 0) : Vector3.Zero, dampingRatio: 0.72f, periodMs: 38f);
    }
    private void AnimateConvertTile(bool over)
    {
        StudioMotion.SpringScale(ConvertTileIcon, over ? 1.08f : 1f, dampingRatio: 0.72f, periodMs: 38f);
        StudioMotion.SpringTranslate(ConvertTileIcon, over ? new(4, -2, 0) : Vector3.Zero, dampingRatio: 0.72f, periodMs: 38f);
    }
    private bool _framesHovered;
    private void ComputeFrameSizes(bool over, out double lw, out double lh, out double pw, out double ph)
    {
        double fw = Math.Max(80, Frames.ActualWidth);
        double fh = Math.Max(80, Frames.ActualHeight);
        double maxLw = fw * (over ? .75 : .68);
        double maxLh = fh * (over ? .77 : .68);
        lw = Math.Min(maxLw, maxLh * 16.0 / 9.0);
        lh = lw * 9.0 / 16.0;
        double maxPh = fh * (over ? .88 : .78);
        double maxPw = fw * (over ? .48 : .42);
        ph = Math.Min(maxPh, maxPw * 16.0 / 9.0);
        pw = ph * 9.0 / 16.0;
    }
    private void OnFramesSizeChanged(object sender, SizeChangedEventArgs args)
    {
        ComputeFrameSizes(_framesHovered, out double lw, out double lh, out double pw, out double ph);
        LandscapeFrame.Width = lw; LandscapeFrame.Height = lh;
        PortraitFrame.Width = pw; PortraitFrame.Height = ph;
    }
    private void AnimateFrames(bool over)
    {
        _framesHovered = over;
        ComputeFrameSizes(over, out double landscapeWidth, out double landscapeHeight, out double portraitWidth, out double portraitHeight);
        StudioMotion.SpringTranslate(LandscapeFrame, over ? new(-4, -2, 0) : Vector3.Zero, dampingRatio: 0.74f, periodMs: 42f);
        StudioMotion.SpringTranslate(PortraitFrame, over ? new(4, 2, 0) : Vector3.Zero, dampingRatio: 0.74f, periodMs: 42f);
        if (!StudioMotion.Enabled)
        {
            LandscapeFrame.Width = landscapeWidth; LandscapeFrame.Height = landscapeHeight;
            PortraitFrame.Height = portraitHeight; PortraitFrame.Width = portraitWidth;
            return;
        }
        var story = new Storyboard();
        void Animate(FrameworkElement target, string property, double value)
        {
            var animation = StudioMotion.DoubleTrack(value, 240, cssEase: false);
            Storyboard.SetTarget(animation, target); Storyboard.SetTargetProperty(animation, property); story.Children.Add(animation);
        }
        Animate(LandscapeFrame, "Width", landscapeWidth); Animate(LandscapeFrame, "Height", landscapeHeight);
        Animate(PortraitFrame, "Height", portraitHeight); Animate(PortraitFrame, "Width", portraitWidth);
        story.Begin();
    }
    private void OnCapacitySizeChanged(object sender, SizeChangedEventArgs args) => UpdateCapacity();
    private void UpdateCapacity()
    {
        CapacityFill.Width = Math.Max(0, CapacityTrack.ActualWidth * _capacity / 100);
        CapacityPercent.Text = $"{_capacity:0}%";
    }
}
