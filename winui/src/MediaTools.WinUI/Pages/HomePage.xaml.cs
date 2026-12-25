#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using MediaTools.Services.Updates;
using MediaTools.Services.Watermark;
using MediaTools.WinUI.Ingest;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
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
    private (DateTime Date, int Hour) _clockHour;
    private bool _cardMotionInstalled;

    public HomePage()
    {
        InitializeComponent();
        InstallCardMotion();
        UiErrorBlackBox.Attach(this, "概览");
        NavigationCacheMode = NavigationCacheMode.Required;
        SizeChanged += (_, _) => ApplyLayout();
        ActualThemeChanged += (_, _) => { MiniKeys.Children.Clear(); _chord = string.Empty; ShowStatus(); };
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
        base.OnNavigatedTo(args);
        _active = true;
        ApplyLayout();
        ShowStatus();
        var preset = ((App)Application.Current).Settings.Snapshot.Watermark.ActivePreset;
        WatermarkName.Text = preset?.Name ?? "暂无预设";
        string landscape = preset != null && WatermarkPresetStore.IsReady(preset, false) ? "已就绪" : "未设置";
        string portrait = preset != null && WatermarkPresetStore.IsReady(preset, true) ? "已就绪" : "未设置";
        WatermarkStatus.Text = $"横版{landscape} · 竖版{portrait}";
        AutomationProperties.SetName(WatermarkTile, $"批量水印，{WatermarkName.Text}，{WatermarkStatus.Text}，拖入图片或文件夹");
        _lastToolCheck = DateTime.MinValue;
        _status.Start();
        if (Shell is { } shell)
        {
            shell.Updates.Changed += OnUpdateChanged;
            ApplyUpdateBanner(shell.Updates.Snapshot);
        }
        _ = RefreshAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs args)
    {
        _active = false;
        _clock.Stop();
        _status.Stop();
        if (Shell is { } shell) shell.Updates.Changed -= OnUpdateChanged;
        base.OnNavigatedFrom(args);
    }

    private void ShowClock()
    {
        var shell = Shell;
        if (!_active || shell is null) { _clock.Stop(); return; }
        AppWindow? appWindow;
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
                string name = "尚未插入存储卡", detail = "只读拷入 · 按后缀自动归类", capacity = "等待插卡";
                double used = 0;
                if (cards.Count > 0)
                {
                    var first = cards[0];
                    name = first.DisplayName;
                    try
                    {
                        var drive = new DriveInfo(first.Root);
                        long total = drive.TotalSize;
                        used = total > 0 ? 100.0 * (total - drive.AvailableFreeSpace) / total : 0;
                        detail = $"{total / 1073741824.0:0.#} GB · 拷入后可选整理";
                        capacity = "已用";
                    }
                    catch (IOException) { capacity = "已移除"; }
                    catch (UnauthorizedAccessException) { capacity = "暂不可读"; }
                }
                var drafts = draftsDue ? HomePageSupport.ReadDrafts(global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
                    ? Path.Combine(global::MediaTools.Core.AppPaths.TestRoot, "Drafts") : settings.Workspace.DraftRoot) : null;
                var missingTools = toolsDue
                    ? MediaToolStatus.GetMissingTools(settings, allowHostProbe: !global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
                    : null;
                return (cards.Count, name, detail, capacity, used, drafts, missingTools);
            });
            if (!_active) return;
            CardCount.Text = data.Count + " 张卡";
            CardName.Text = data.name;
            CardDetail.Text = data.detail;
            CapacityText.Text = data.capacity;
            _capacity = data.used;
            UpdateCapacity();
            if (data.missingTools is not null)
            {
                _lastToolCheck = DateTime.Now;
                _missingTools = data.missingTools;
                UpdateMissingToolsBanner();
            }
            if (data.drafts is not null)
            {
                _drafts = data.drafts;
                _lastDraftRead = DateTime.Now;
                HomeDraft? latest = _drafts.FirstOrDefault();
                DraftName.Text = latest?.Entry.Title ?? "尚未发现剪映草稿";
                DraftDetail.Text = latest?.Detail ?? "剪映草稿转达芬奇 XML";
                DraftStatusText.Text = latest is null ? "XML" : $"{_drafts.Length} 份草稿";
                Shell?.ReplaceCommands("home-drafts", _drafts.Select(d => new StudioCommand("剪映草稿", d.Entry.Title, () => Shell?.NavigateTo("timeline", d.Entry.JsonPath), d.Entry.ProjectPath, "draft:" + d.Entry.JsonPath)));
            }
            ShowStatus();
        }
        catch (Exception error) { Shell?.ShowToast("概览状态暂不可读：" + error.Message, ToastSeverity.Warning); }
        finally { _refreshing = false; }
    }

    private Brush ResourceBrush(string key)
    {
        var resources = Application.Current.Resources;
        string theme = StudioAccessibility.HighContrast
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
        if (_chord != chord || MiniKeys.Children.Count == 0)
        {
            _chord = chord;
            MiniKeys.Children.Clear();
            var keys = chord.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            foreach (string key in keys)
            {
                bool modifier = key is "Ctrl" or "Alt" or "Shift" or "Win";
                var keycap = new Border
                {
                    Height = 22,
                    MinWidth = 22,
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(6, 0, 6, 0),
                    BorderThickness = new Thickness(1),
                    BorderBrush = ResourceBrush(modifier ? "StudioBorderStrongBrush" : "StudioAccentBrush"),
                    Background = ResourceBrush(modifier ? "StudioSurfaceInsetBrush" : "StudioAccentBrush"),
                    Child = new TextBlock
                    {
                        Text = key,
                        FontSize = 10,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        FontFamily = (FontFamily)Application.Current.Resources["StudioMonoFontFamily"],
                        VerticalAlignment = VerticalAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Foreground = ResourceBrush(modifier ? "StudioTextPrimaryBrush" : "StudioTextOnAccentBrush")
                    }
                };
                MiniKeys.Children.Add(keycap);
            }
        }
    }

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

    private void OnNavigate(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: string page }) Shell?.NavigateTo(page);
    }

    private void OnUpdateBannerClick(object sender, RoutedEventArgs args)
        => Shell?.NavigateTo("settings", SettingsSectionNavSupport.KeyUpdate);

    private void OnUpdateChanged(UpdateSnapshot snapshot)
        => DispatcherQueue.TryEnqueue(() => ApplyUpdateBanner(snapshot));

    private void ApplyUpdateBanner(UpdateSnapshot snapshot)
    {
        if (UpdateBanner is null || UpdateBannerText is null) return;
        bool show = UpdateSchedulePolicy.ShouldShowHomeHint(snapshot.State) && snapshot.Release is not null;
        if (!show)
        {
            UpdateBanner.Visibility = Visibility.Collapsed;
            UpdateBannerText.Text = string.Empty;
            if (_active) ApplyLayout();
            return;
        }
        string version = "v" + snapshot.Release!.Version;
        UpdateBannerText.Text = snapshot.State switch
        {
            UpdateState.Downloading => "正在下载新版本 " + version,
            UpdateState.ReadyToInstall => "新版本 " + version + " 已就绪",
            _ => "发现新版本 " + version
        };
        UpdateBanner.Visibility = Visibility.Visible;
        if (_active) ApplyLayout();
    }

    private void OnRecentDraft(object sender, RoutedEventArgs args)
        => Shell?.NavigateTo("timeline", _drafts.FirstOrDefault()?.Entry.JsonPath);

    private void OnFolderDragOver(object sender, DragEventArgs args)
    {
        args.Handled = true;
        args.AcceptedOperation = args.DataView.Contains(StandardDataFormats.StorageItems)
            ? DataPackageOperation.Copy
            : DataPackageOperation.None;
    }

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

    private Button[] AllTiles => new[]
    {
        SorterTile, IngestTile, PhotoLayoutTile, LutTile, DraftTile, WatermarkTile, ConvertTile, ParserTile, BossTile
    };

    private void ApplyLayout()
    {
        bool hasBanner = MissingToolsBanner.Visibility == Visibility.Visible || UpdateBanner.Visibility == Visibility.Visible;
        var tiles = AllTiles;
        HomeGridMetrics metrics = HomeGridLayout.Compute(ActualWidth, ActualHeight, hasBanner, tiles.Length);
        bool narrow = metrics.Columns == 1;
        bool spacious = ActualWidth >= HomeGridLayout.SpaciousBreakpoint;

        PageContent.Padding = new Thickness(metrics.PaddingLeft, metrics.PaddingTop, metrics.PaddingRight, metrics.PaddingBottom);
        HomeScroll.VerticalScrollBarVisibility = metrics.FitWithoutVerticalScroll ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        HomeScroll.VerticalScrollMode = metrics.FitWithoutVerticalScroll ? ScrollMode.Disabled : ScrollMode.Enabled;
        if (metrics.FitWithoutVerticalScroll && HomeScroll.VerticalOffset > 0)
            HomeScroll.ChangeView(null, 0, null, true);

        Grid.SetRow(ClockPanel, narrow ? 1 : 0);
        Grid.SetColumn(ClockPanel, narrow ? 0 : 1);
        ClockPanel.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        Greeting.FontSize = narrow ? 22 : spacious ? 30 : 26;
        Greeting.LineHeight = narrow ? 26 : spacious ? 34 : 30;

        Bento.ColumnSpacing = Bento.RowSpacing = metrics.Gap;
        Bento.ColumnDefinitions.Clear();
        Bento.RowDefinitions.Clear();

        for (int col = 0; col < metrics.Columns; col++)
            Bento.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(metrics.ColumnStarWeight, GridUnitType.Star) });

        for (int row = 0; row < metrics.Rows; row++)
            Bento.RowDefinitions.Add(new RowDefinition { Height = new GridLength(metrics.RowHeight, GridUnitType.Pixel) });

        Thickness tilePad = spacious ? new Thickness(18, 15, 18, 15) : new Thickness(16, 13, 16, 13);
        for (int index = 0; index < tiles.Length; index++)
        {
            Grid.SetRow(tiles[index], index / metrics.Columns);
            Grid.SetColumn(tiles[index], index % metrics.Columns);
            tiles[index].Padding = tilePad;
            tiles[index].MinHeight = 0;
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

    private void InstallCardMotion()
    {
        if (_cardMotionInstalled) return;
        _cardMotionInstalled = true;
        StudioMotion.AttachHomeTileMotion(SorterTile, SorterArrow, AnimateSorterDecor);
        StudioMotion.AttachHomeTileMotion(IngestTile, IngestArrow, AnimateIngestDecor);
        StudioMotion.AttachHomeTileMotion(PhotoLayoutTile, PhotoLayoutArrow, AnimatePhotoLayoutDecor);
        StudioMotion.AttachHomeTileMotion(LutTile, LutArrow, AnimateLutDecor);
        StudioMotion.AttachHomeTileMotion(DraftTile, DraftArrow, AnimateDraftDecor);
        StudioMotion.AttachHomeTileMotion(WatermarkTile, WatermarkArrow, AnimateWatermarkDecor);
        StudioMotion.AttachHomeTileMotion(ConvertTile, ConvertArrow, AnimateConvertDecor);
        StudioMotion.AttachHomeTileMotion(ParserTile, ParserTileArrow, AnimateParserDecor);
        StudioMotion.AttachHomeTileMotion(BossTile, BossArrow, AnimateBossDecor);

        foreach (Button pill in new[] { FlowIngest, FlowSorter, FlowTimeline, FlowLut, FlowWatermark })
            StudioMotion.AttachFlowPillMotion(pill);
    }

    private void AnimateSorterDecor(bool over)
    {
        StudioMotion.SpringScale(SorterReticle, over ? 1.08f : 1f, dampingRatio: 0.74f, periodMs: 38f);
        StudioMotion.SpringTranslate(SorterLandscapeCard, over ? new Vector3(3f, -2f, 0f) : Vector3.Zero, dampingRatio: 0.74f, periodMs: 40f);
        StudioMotion.SpringTranslate(SorterPortraitCard, over ? new Vector3(4f, 2f, 0f) : Vector3.Zero, dampingRatio: 0.74f, periodMs: 40f);
    }

    private void AnimateIngestDecor(bool over)
    {
        StudioMotion.SpringTranslate(IngestCardVisual, over ? new Vector3(3f, 0f, 0f) : Vector3.Zero, dampingRatio: 0.76f, periodMs: 42f);
        StudioMotion.SpringTranslate(IngestBulkPacket, over ? new Vector3(10f, 0f, 0f) : Vector3.Zero, dampingRatio: 0.72f, periodMs: 36f);
        StudioMotion.SpringTranslate(IngestSmallPacket, over ? new Vector3(7f, 0f, 0f) : Vector3.Zero, dampingRatio: 0.74f, periodMs: 40f);
    }

    private void AnimatePhotoLayoutDecor(bool over)
    {
        StudioMotion.SpringTranslate(PhotoLayoutStack, over ? new Vector3(4f, 0f, 0f) : Vector3.Zero, dampingRatio: 0.74f, periodMs: 40f);
        StudioMotion.SpringScale(PhotoLayoutHeroCell, over ? 1.05f : 1f, dampingRatio: 0.72f, periodMs: 38f);
    }

    private void AnimateLutDecor(bool over)
    {
        StudioMotion.SpringTranslate(LutColorSignal, over ? new Vector3(4f, -2f, 0f) : Vector3.Zero, dampingRatio: 0.72f, periodMs: 38f);
        StudioMotion.SpringScale(LutColorSignal, over ? 1.24f : 1f, dampingRatio: 0.72f, periodMs: 38f);
        StudioMotion.SpringTranslate(LutLightSignal, over ? new Vector3(3f, -3f, 0f) : Vector3.Zero, dampingRatio: 0.72f, periodMs: 40f);
        StudioMotion.SpringScale(LutLightSignal, over ? 1.24f : 1f, dampingRatio: 0.72f, periodMs: 40f);
    }

    private void AnimateDraftDecor(bool over)
    {
        StudioMotion.SpringTranslate(DraftPlayheadVisual, over ? new Vector3(18f, 0f, 0f) : Vector3.Zero, dampingRatio: 0.76f, periodMs: 44f);
    }

    private void AnimateWatermarkDecor(bool over)
    {
        StudioMotion.SpringScale(WatermarkStamp, over ? 1.18f : 1f, dampingRatio: 0.70f, periodMs: 36f);
        StudioMotion.SpringTranslate(WatermarkStamp, over ? new Vector3(-2f, -1.5f, 0f) : Vector3.Zero, dampingRatio: 0.72f, periodMs: 38f);
    }

    private void AnimateConvertDecor(bool over)
    {
        StudioMotion.SpringScale(ConvertHubVisual, over ? 1.07f : 1f, dampingRatio: 0.72f, periodMs: 38f);
        StudioMotion.SpringTranslate(ConvertOutputCard, over ? new Vector3(3f, -1.5f, 0f) : Vector3.Zero, dampingRatio: 0.74f, periodMs: 40f);
    }

    private void AnimateParserDecor(bool over)
    {
        StudioMotion.SpringTranslate(ParserDownloadBadge, over ? new Vector3(0f, 2.5f, 0f) : Vector3.Zero, dampingRatio: 0.70f, periodMs: 36f);
        StudioMotion.SpringScale(ParserDownloadBadge, over ? 1.08f : 1f, dampingRatio: 0.72f, periodMs: 38f);
    }

    private void AnimateBossDecor(bool over)
    {
        StudioMotion.DoubleTo(BossStealthVisual, "Opacity", over ? 0.42 : 1, 180);
        StudioMotion.SpringTranslate(BossStealthVisual, over ? new Vector3(3f, -2f, 0f) : Vector3.Zero, dampingRatio: 0.74f, periodMs: 40f);
    }

    private void OnCapacitySizeChanged(object sender, SizeChangedEventArgs args) => UpdateCapacity();

    private void UpdateCapacity()
    {
        CapacityFill.Width = Math.Max(0, CapacityTrack.ActualWidth * _capacity / 100);
        CapacityPercent.Text = $"{_capacity:0}%";
    }
}
