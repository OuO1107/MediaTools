#nullable enable
using System;
using System.Globalization;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using MediaTools.Core.Platform;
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

public sealed partial class HomePage : Page
{
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private readonly DispatcherTimer _status = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _active, _refreshing;
    private DateTime _lastDraftRead = DateTime.MinValue;
    private HomeDraft[] _drafts = [];
    private string _chord = string.Empty;
    private double _capacity;
    private readonly Image _draftCover = new() { Height = 64, Stretch = Stretch.UniformToFill, Visibility = Visibility.Collapsed };
    public HomePage()
    {
        InitializeComponent();
        UiErrorBlackBox.Attach(this, "概览");
        if (DraftTile.Content is StackPanel draftPanel)
            draftPanel.Children.Insert(draftPanel.Children.IndexOf(DraftCanvas), _draftCover);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_draftCover, "最近草稿真实封面");
        NavigationCacheMode = NavigationCacheMode.Required;
        SizeChanged += (_, _) => ApplyLayout();
        ActualThemeChanged += (_, _) => { MiniKeys.Children.Clear(); ShowStatus(); DrawDraft(); foreach (var a in new[] { SorterArrow, IngestArrow, LutArrow, DraftArrow, BossArrow }) StudioMotion.TintShapes(a, ResourceBrush("StudioTextTertiaryBrush"), 0); };
        _clock.Tick += (_, _) => ShowClock();
        _status.Tick += async (_, _) => { ShowStatus(); await RefreshAsync(); };
        Loaded += (_, _) => InstallCardMotion();
    }
    protected override void OnNavigatedTo(NavigationEventArgs args)
    {
        base.OnNavigatedTo(args); _active = true; MiniKeys.Children.Clear(); ApplyLayout(); ShowClock(); ShowStatus();
        _status.Start(); _ = RefreshAsync();
    }
    protected override void OnNavigatedFrom(NavigationEventArgs args)
    { _active = false; _clock.Stop(); _status.Stop(); base.OnNavigatedFrom(args); }
    private void ShowClock()
    {
        var shell = MainWindow.ActiveShell;
        if (!_active || shell is null || !shell.AppWindow.IsVisible
            || shell.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized })
        { _clock.Stop(); return; }
        var now = DateTime.Now;
        DateText.Text = now.ToString("yyyy.MM.dd · ddd", CultureInfo.InvariantCulture).ToUpperInvariant();
        GreetingWord.Text = now.Hour < 6 ? "夜深了" : now.Hour < 12 ? "早上好" : now.Hour < 18 ? "下午好" : "晚上好";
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
                return (cards.Count, name, detail, capacity, used, drafts);
            });
            if (!_active) return;
            CardCount.Text = data.Count + " 张卡"; CardName.Text = data.name; CardDetail.Text = data.detail; CapacityText.Text = data.capacity;
            _capacity = data.used; UpdateCapacity();
            if (data.drafts is not null)
            {
                _drafts = data.drafts; _lastDraftRead = DateTime.Now;
                DraftName.Text = _drafts.FirstOrDefault()?.Entry.Title ?? "尚未发现剪映草稿";
                DraftDetail.Text = _drafts.FirstOrDefault()?.Detail ?? "剪映草稿转达芬奇 XML";
                await ShowDraftCoverAsync(_drafts.FirstOrDefault());
                MainWindow.ActiveShell?.ReplaceCommands("home-drafts", _drafts.Select(d => new StudioCommand("剪映草稿", d.Entry.Title, () => MainWindow.ActiveShell?.NavigateTo("timeline", d.Entry.JsonPath), d.Entry.ProjectPath, "draft:" + d.Entry.JsonPath)));
                DrawDraft();
            }
            ShowStatus();
        }
        catch (Exception error) { MainWindow.ActiveShell?.ShowToast("概览状态暂不可读：" + error.Message, ToastSeverity.Warning); }
        finally { _refreshing = false; }
    }
    private Brush ResourceBrush(string key)
    {
        var resources = Application.Current.Resources;
        foreach (var dictionary in resources.MergedDictionaries)
        {
            string theme = MediaTools.WinUI.StudioAccessibility.HighContrast
                ? "HighContrast" : ActualTheme == ElementTheme.Light ? "Light" : "Default";
            if (dictionary.ThemeDictionaries.TryGetValue(theme, out var value) && value is ResourceDictionary themed && themed.TryGetValue(key, out var item) && item is Brush brush) return brush;
            if (dictionary.TryGetValue(key, out var direct) && direct is Brush directBrush) return directBrush;
        }
        return (Brush)resources[key];
    }
    private void ShowStatus()
    {
        if (!_active || MainWindow.ActiveShell is not MainWindow shell) return;
        ShowClock();
        var boss = shell.BossKey.Snapshot;
        BossState.Text = boss.Summary;
        BossState.Foreground = ResourceBrush(boss.SummaryBrush);
        var bindings = boss.Bindings;
        BossTarget.Text = bindings.Length > 0 ? $"→ {bindings[0].Title} 等 {bindings.Length} 个窗口" : "→ 未绑定窗口";
        string chord = (boss.Connected && boss.Registered ? boss.ActualChord : shell.BossKey.Preferences.Saved).ToString();
        if (_chord != chord || MiniKeys.Children.Count == 0)
        {
            _chord = chord; MiniKeys.Children.Clear();
            var keys = chord.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            foreach (string key in keys)
            {
                bool modifier = key is "Ctrl" or "Alt" or "Shift" or "Win";
                // 3B 零渐变纯实底键帽 + 1px 精雕细边框 + 2px 实体厚度边
                var keycap = new Border
                {
                    Height = 32,
                    MinWidth = 32,
                    CornerRadius = new(7),
                    Padding = new(0, 0, 0, 2),
                    Background = ResourceBrush(modifier ? "StudioKeycapSideBrush" : "StudioAccentKeycapSideBrush"),
                    Child = new Border
                    {
                        CornerRadius = new(6),
                        Padding = new(9, 0, 9, 0),
                        BorderThickness = new(1),
                        BorderBrush = ResourceBrush(modifier ? "StudioBorderStrongBrush" : "StudioAccentBrush"),
                        Background = ResourceBrush(modifier ? "StudioKeycapTopBrush" : "StudioAccentBrush"),
                        Child = new TextBlock
                        {
                            Text = key,
                            FontSize = 11.5,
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
        if (_drafts.FirstOrDefault() is not HomeDraft draft || draft.Duration <= 0) return;
        double width = DraftCanvas.ActualWidth;
        foreach (var segment in draft.Segments)
        {
            var block = new Border { Width = Math.Max(1, Math.Min(width, segment.Duration / draft.Duration * width)), Height = 10, CornerRadius = new(2), Background = ResourceBrush(segment.Row == 1 ? "StudioAccentBorderBrush" : "StudioBorderStrongBrush") };
            Canvas.SetLeft(block, segment.Start / draft.Duration * width); Canvas.SetTop(block, segment.Row * 16); DraftCanvas.Children.Add(block);
        }
    }
    private async Task ShowDraftCoverAsync(HomeDraft? draft)
    {
        _draftCover.Source = null;
        _draftCover.Visibility = Visibility.Collapsed;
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
            _draftCover.Source = bitmap;
            _draftCover.Visibility = Visibility.Visible;
            MediaTools.Core.Logging.AppLog.Info("首页03卡", $"草稿={draft!.Entry.Title} 封面来源={path} 解码尺寸={bitmap.PixelWidth}x{bitmap.PixelHeight}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            MediaTools.Core.Logging.AppLog.Warn("首页03卡", $"封面读取失败：{path} 原因={error.Message}");
        }
    }
    private void OnDraftCanvasSizeChanged(object sender, SizeChangedEventArgs args) => DrawDraft();
    private void OnNavigate(object sender, RoutedEventArgs args) { if (sender is Button { Tag: string page }) MainWindow.ActiveShell?.NavigateTo(page); }
    private void OnRecentDraft(object sender, RoutedEventArgs args) => MainWindow.ActiveShell?.NavigateTo("timeline", _drafts.FirstOrDefault()?.Entry.JsonPath);
    private void OnFolderDragOver(object sender, DragEventArgs args)
    { args.Handled = true; args.AcceptedOperation = args.DataView.Contains(StandardDataFormats.StorageItems) ? DataPackageOperation.Copy : DataPackageOperation.None; }
    private async void OnFolderDrop(object sender, DragEventArgs args)
    {
        args.Handled = true;
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
        {
            MainWindow.ActiveShell?.ShowToast("隔离模式未接收外部素材目录。");
            return;
        }
        var deferral = args.GetDeferral();
        try
        {
            if (!args.DataView.Contains(StandardDataFormats.StorageItems)) return;
            var items = await args.DataView.GetStorageItemsAsync();
            if (items.Count == 1 && items[0] is StorageFolder folder) MainWindow.ActiveShell?.NavigateTo("sorter", folder.Path);
            else MainWindow.ActiveShell?.ShowToast("请拖入一个本地文件夹");
        }
        catch (Exception) { MainWindow.ActiveShell?.ShowToast("无法读取拖入的文件夹"); }
        finally { deferral.Complete(); }
    }
    private void ApplyLayout()
    {
        bool narrow = ActualWidth < 760, wide = ActualWidth >= 1080;
        // 2A 紧凑高效留白与字号
        PageContent.Padding = narrow ? new(14, 14, 14, 24) : wide ? new(28, 16, 28, 32) : new(20, 16, 20, 28);
        Grid.SetRow(ClockPanel, narrow ? 1 : 0); Grid.SetColumn(ClockPanel, narrow ? 0 : 1);
        ClockPanel.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        Greeting.FontSize = narrow ? 24 : 30;
        Greeting.LineHeight = narrow ? 28 : 34;
        Bento.ColumnDefinitions.Clear(); Bento.RowDefinitions.Clear();
        if (narrow) Bento.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        else { Bento.ColumnDefinitions.Add(new() { Width = new(wide ? 1.22 : 1.15, GridUnitType.Star) }); Bento.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); if (wide) Bento.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); }
        for (int i = 0; i < (narrow ? 5 : wide ? 2 : 3); i++) Bento.RowDefinitions.Add(new() { Height = GridLength.Auto, MinHeight = narrow ? 0 : i == 0 ? 186 : 176 });
        Place(SorterTile, 0, 0, narrow ? 1 : 2); Place(IngestTile, narrow ? 1 : 0, narrow ? 0 : 1);
        Place(LutTile, narrow ? 2 : wide ? 0 : 1, narrow ? 0 : wide ? 2 : 1);
        Place(DraftTile, narrow ? 3 : wide ? 1 : 2, narrow || !wide ? 0 : 1);
        Place(BossTile, narrow ? 4 : wide ? 1 : 2, narrow ? 0 : wide ? 2 : 1);
        SorterTile.MinHeight = narrow ? 248 : 372;
    }
    private static void Place(FrameworkElement element, int row, int column, int span = 1) { Grid.SetRow(element, row); Grid.SetColumn(element, column); Grid.SetRowSpan(element, span); }

    internal void Reveal()
    { StudioMotion.Reveal(GreetingGrid, 0, fadeIn: false); StudioMotion.Reveal(Workflow, 30, fadeIn: false); StudioMotion.Reveal(Bento, 60, fadeIn: false); }
    private bool _cardMotionInstalled;
    private void InstallCardMotion()
    {
        if (_cardMotionInstalled) return;
        _cardMotionInstalled = true;
        foreach (var pair in new[] { (SorterTile, SorterArrow), (IngestTile, IngestArrow), (LutTile, LutArrow), (DraftTile, DraftArrow), (BossTile, BossArrow) })
        {
            void Hover(bool over)
            {
                StudioMotion.SpringTranslate(pair.Item2, over ? new(2, -2, 0) : Vector3.Zero, dampingRatio: 0.72f, periodMs: 42);
                StudioMotion.TintShapes(pair.Item2, ResourceBrush(over ? "StudioTextPrimaryBrush" : "StudioTextTertiaryBrush"), 180);
            }
            pair.Item1.PointerEntered += (_, _) => Hover(true);
            pair.Item1.PointerExited += (_, _) => Hover(false);
        }
        SorterTile.PointerEntered += (_, _) => AnimateFrames(true);
        SorterTile.PointerExited += (_, _) => AnimateFrames(false);
    }
    private bool _framesHovered;
    private void OnFramesSizeChanged(object sender, SizeChangedEventArgs args)
    {
        LandscapeFrame.Width = Frames.ActualWidth * .62; LandscapeFrame.Height = LandscapeFrame.Width * 9 / 16;
        PortraitFrame.Height = Frames.ActualHeight * .72; PortraitFrame.Width = PortraitFrame.Height * 9 / 16;
        AnimateFrames(_framesHovered);
    }
    private void AnimateFrames(bool over)
    {
        _framesHovered = over;
        double landscapeWidth = Frames.ActualWidth * (over ? .66 : .62);
        double portraitHeight = Frames.ActualHeight * (over ? .78 : .72);
        if (!StudioMotion.Enabled)
        {
            LandscapeFrame.Width = landscapeWidth; LandscapeFrame.Height = landscapeWidth * 9 / 16;
            PortraitFrame.Height = portraitHeight; PortraitFrame.Width = portraitHeight * 9 / 16;
            return;
        }
        var story = new Storyboard();
        void Animate(FrameworkElement target, string property, double value)
        {
            var animation = StudioMotion.DoubleTrack(value, 360, cssEase: false);
            Storyboard.SetTarget(animation, target); Storyboard.SetTargetProperty(animation, property); story.Children.Add(animation);
        }
        Animate(LandscapeFrame, "Width", landscapeWidth); Animate(LandscapeFrame, "Height", landscapeWidth * 9 / 16);
        Animate(PortraitFrame, "Height", portraitHeight); Animate(PortraitFrame, "Width", portraitHeight * 9 / 16);
        story.Begin();
    }
    private void OnCapacitySizeChanged(object sender, SizeChangedEventArgs args) => UpdateCapacity();
    private void UpdateCapacity()
    {
        CapacityFill.Width = Math.Max(0, CapacityTrack.ActualWidth * _capacity / 100);
        CapacityPercent.Text = $"{_capacity:0}%";
    }
}
