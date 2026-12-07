#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MediaTools.Core.Platform;
using MediaTools.WinUI.Ingest;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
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
    private string _tools = "工具链检查中…";
    private string _chord = string.Empty;
    public HomePage()
    {
        InitializeComponent();
        NavigationCacheMode = NavigationCacheMode.Required;
        SizeChanged += (_, _) => ApplyLayout();
        ActualThemeChanged += (_, _) => { MiniKeys.Children.Clear(); ShowStatus(); DrawDraft(); };
        _clock.Tick += (_, _) => ShowClock();
        _status.Tick += async (_, _) => { ShowStatus(); await RefreshAsync(); };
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
        DateText.Text = now.ToString("yyyy年M月d日 · dddd", CultureInfo.GetCultureInfo("zh-CN"));
        Greeting.Text = (now.Hour < 6 ? "夜深了" : now.Hour < 12 ? "早上好" : now.Hour < 18 ? "下午好" : "晚上好") + "，从哪一步开始？";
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
                var cards = CardIngestService.GetRemovableDrives();
                string name = "尚未插入存储卡", detail = "先极速拷，再后台校验", capacity = "等待可移动盘"; double used = 0;
                if (cards.Count > 0)
                {
                    var first = cards[0]; name = first.DisplayName;
                    try { var drive = new DriveInfo(first.Root); long total = drive.TotalSize; used = total > 0 ? 100.0 * (total - drive.AvailableFreeSpace) / total : 0; detail = $"{total / 1073741824.0:0.#} GB · 先极速拷，再后台校验"; capacity = $"卷容量已用 {used:0}%"; }
                    catch (IOException) { capacity = "存储卡已移除"; } catch (UnauthorizedAccessException) { capacity = "卷容量暂不可读"; }
                }
                var drafts = draftsDue ? HomePageSupport.ReadDrafts(settings.Workspace.DraftRoot) : null;
                string tools = string.Join(" · ", new[] { ("Python", ToolLocator.LocatePython(settings.Tools, false).Found), ("ffprobe", ToolLocator.LocateFfprobe(settings.Tools, false).Found), ("ffmpeg", ToolLocator.LocateFfmpeg(settings.Tools, false).Found) }.Select(t => t.Item1 + (t.Item2 ? " 已定位" : " 未找到")));
                return (cards.Count, name, detail, capacity, used, drafts, tools);
            });
            if (!_active) return;
            CardCount.Text = data.Count + " 张卡"; CardName.Text = data.name; CardDetail.Text = data.detail; CapacityText.Text = data.capacity; CapacityBar.Value = data.used;
            _tools = data.tools;
            if (data.drafts is not null)
            {
                _drafts = data.drafts; _lastDraftRead = DateTime.Now;
                DraftName.Text = _drafts.FirstOrDefault()?.Entry.Title ?? "尚未发现剪映草稿";
                DraftDetail.Text = _drafts.FirstOrDefault()?.Detail ?? "剪映转达芬奇";
                MainWindow.ActiveShell?.ReplaceCommands("home-drafts", _drafts.Select(d => new StudioCommand("剪映草稿", d.Entry.Title, () => MainWindow.ActiveShell?.NavigateTo("timeline", d.Entry.JsonPath), d.Entry.ProjectPath)));
                DrawDraft();
            }
            ShowStatus();
        }
        catch (Exception error) { StatusSummary.Text = "概览状态暂不可读：" + error.Message; }
        finally { _refreshing = false; }
    }
    private Brush ResourceBrush(string key)
    {
        // 主题字典必须按当前页面主题读取；强调色实例仍由 AccentResources 统一更新。
        var resources = Application.Current.Resources;
        foreach (var dictionary in resources.MergedDictionaries)
        {
            string theme = new global::Windows.UI.ViewManagement.AccessibilitySettings().HighContrast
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
        BossState.Text = boss.Hidden ? "已隐藏" : boss.Connected ? "守护中" : "未启动";
        BossState.Foreground = ResourceBrush(boss.Hidden ? "StudioWarningBrush" : boss.Connected ? "StudioSuccessBrush" : "StudioTextSecondaryBrush");
        var bindings = boss.Bindings;
        BossTarget.Text = bindings.Length > 0 ? $"→ {bindings[0].Title} 等 {bindings.Length} 个窗口" : "未绑定窗口";
        string chord = boss.Connected && boss.Registered ? boss.ActualChord.ToString() : string.Empty;
        if (_chord != chord || MiniKeys.Children.Count == 0)
        {
            _chord = chord; MiniKeys.Children.Clear();
            var keys = chord.Length == 0 ? new[] { "未生效" } : chord.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            foreach (string key in keys) MiniKeys.Children.Add(new Border { CornerRadius = new(7), Padding = new(10, 10, 10, 13), Background = ResourceBrush("StudioKeycapTopBrush"), BorderBrush = ResourceBrush("StudioKeycapSideBrush"), BorderThickness = new(1, 1, 1, 4), Child = new TextBlock { Text = key, FontSize = 12, FontFamily = new FontFamily("Cascadia Mono"), Foreground = ResourceBrush("StudioTextPrimaryBrush") } });
        }
        var tasks = shell.Tasks.Snapshot;
        StatusSummary.Text = _tools + "  /  " + (tasks.Length == 0 ? "当前没有后台任务" : string.Join(" · ", tasks.Select(t => t.Title + (t.Percent is double p ? $" {p:0}%" : ""))));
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
    private void OnDraftCanvasSizeChanged(object sender, SizeChangedEventArgs args) => DrawDraft();
    private void OnNavigate(object sender, RoutedEventArgs args) { if (sender is Button { Tag: string page }) MainWindow.ActiveShell?.NavigateTo(page); }
    private void OnRecentDraft(object sender, RoutedEventArgs args) => MainWindow.ActiveShell?.NavigateTo("timeline", _drafts.FirstOrDefault()?.Entry.JsonPath);
    private void OnFolderDragOver(object sender, DragEventArgs args)
    { args.Handled = true; args.AcceptedOperation = args.DataView.Contains(StandardDataFormats.StorageItems) ? DataPackageOperation.Copy : DataPackageOperation.None; }
    private async void OnFolderDrop(object sender, DragEventArgs args)
    {
        args.Handled = true; var deferral = args.GetDeferral();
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
        PageContent.Padding = narrow ? new(14,18,14,30) : wide ? new(38,30,38,44) : new(22,24,22,36);
        Grid.SetRow(ClockPanel, narrow ? 1 : 0); Grid.SetColumn(ClockPanel, narrow ? 0 : 1);
        Greeting.FontSize = narrow ? 30 : 40;
        Workflow.ColumnDefinitions.Clear();
        if (narrow) { Workflow.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); Workflow.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); Workflow.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); }
        else for (int i = 0; i < 8; i++) Workflow.ColumnDefinitions.Add(new() { Width = i % 2 == 0 ? GridLength.Auto : new(1, GridUnitType.Star) });
        Grid.SetColumnSpan(WorkflowLabel, narrow ? 3 : 1);
        var flows = new[] { FlowIngest, FlowSorter, FlowTimeline, FlowLut };
        for (int i = 0; i < flows.Length; i++) { Grid.SetRow(flows[i], narrow ? i / 2 + 1 : 0); Grid.SetColumn(flows[i], narrow ? (i % 2) * 2 : i * 2 + 1); }
        var arrows = new[] { FlowArrow1, FlowArrow2, FlowArrow3 };
        for (int i = 0; i < arrows.Length; i++) { Grid.SetRow(arrows[i], narrow ? i / 2 + 1 : 0); Grid.SetColumn(arrows[i], narrow ? 1 : i * 2 + 2); }
        FlowArrow2.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        Bento.ColumnDefinitions.Clear(); Bento.RowDefinitions.Clear();
        if (narrow) Bento.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        else { Bento.ColumnDefinitions.Add(new() { Width = new(wide ? 1.25 : 1.15, GridUnitType.Star) }); Bento.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); if (wide) Bento.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); }
        for (int i = 0; i < (narrow ? 5 : wide ? 2 : 3); i++) Bento.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Place(SorterTile, 0, 0, narrow ? 1 : 2); Place(IngestTile, narrow ? 1 : 0, narrow ? 0 : 1);
        Place(LutTile, narrow ? 2 : wide ? 0 : 1, narrow ? 0 : wide ? 2 : 1);
        Place(DraftTile, narrow ? 3 : wide ? 1 : 2, narrow || !wide ? 0 : 1);
        Place(BossTile, narrow ? 4 : wide ? 1 : 2, narrow ? 0 : wide ? 2 : 1);
        SorterTile.MinHeight = narrow ? 270 : 384;
    }
    private static void Place(FrameworkElement element, int row, int column, int span = 1) { Grid.SetRow(element, row); Grid.SetColumn(element, column); Grid.SetRowSpan(element, span); }
}
