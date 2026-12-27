#nullable enable
using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using MediaTools.Core;
using MediaTools.Services.Watermark;
using MediaTools.WinUI.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;

namespace MediaTools.WinUI.Pages;

public sealed partial class WatermarkPage : Page, IStudioShellAware
{
    private IStudioShellHost? _shell;
    private IStudioShellHost? Shell => _shell ?? StudioShell.Current;
    void IStudioShellAware.SetShellHost(IStudioShellHost? host) => _shell = host;
    private readonly SettingsService _settings = ((App)Application.Current).Settings;
    private readonly ObservableCollection<WatermarkRow> _rows = [];
    private readonly WatermarkOptions _options;
    private WatermarkPreset Preset { get; set; }
    private LocalPlacement Placement => Preset.Slot(Direction.SelectedIndex == 1).LocalPlacement;
    private WatermarkQueueItem? Selected => (Queue.SelectedItem as WatermarkRow)?.Item;
    private bool _syncing = true;
    private bool _busy;
    private string? _output;
    private CancellationTokenSource? _work;
    private CancellationToken Shutdown => Shell?.Tasks.Shutdown ?? CancellationToken.None;
    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
    private void Warn(string text) => Shell?.ShowToast(text, ToastSeverity.Warning);

    public WatermarkPage()
    {
        _options = _settings.Snapshot.Watermark;
        Preset = _options.ActivePreset?.Copy() ?? new();
        InitializeComponent();
        NavigationCacheMode = NavigationCacheMode.Required;
        Queue.ItemsSource = _rows;
        CanvasView.PointerWheelChanged += OnWheel;
        Viewport.PointerWheelChanged += OnWheel;
        string[] labels = ["左上", "上中", "右上", "左中", "居中", "右中", "左下", "下中", "右下"];
        for (int index = 0; index < labels.Length; index++)
        {
            var button = new ToggleButton { Tag = index, Content = "·", Width = 30, Height = 28, MinWidth = 0, MinHeight = 0,
                Padding = new Thickness(0), Style = (Style)Application.Current.Resources["StudioSegmentToggleStyle"] };
            button.Click += OnAnchor;
            AutomationProperties.SetAutomationId(button, $"WatermarkAnchor{index}");
            AutomationProperties.SetName(button, labels[index]);
            ToolTipService.SetToolTip(button, labels[index]);
            Grid.SetRow(button, index / 3);
            Grid.SetColumn(button, index % 3);
            Anchors.Children.Add(button);
        }
        LoadOptions();
        Loaded += (_, _) =>
        {
            if (_thumbnailLifetime.IsCancellationRequested) _thumbnailLifetime = new CancellationTokenSource();
        };
        Unloaded += (_, _) => _thumbnailLifetime.Cancel();
    }

    protected override async void OnNavigatedTo(NavigationEventArgs args)
    {
        base.OnNavigatedTo(args);
        try
        {
        if (_busy)
        {
            if (args.Parameter is string[]) Warn("正在处理图片，请稍后重新拖入。");
            return;
        }
        RefreshQueue();
        if (args.Parameter is string[] paths) await EnqueueAsync(paths);
        else if (AppPaths.IsTestIsolationEnabled && _rows.Count == 0 && Environment.GetEnvironmentVariable("MEDIATOOLS_WATERMARK_FIXTURE") == "1")
        {
            await EnqueueAsync([Path.Combine(AppPaths.TestRoot, "WatermarkFixture")]);
            if (Environment.GetEnvironmentVariable("MEDIATOOLS_WATERMARK_PREVIEW") is string mode && mode is "zoom" or "pan")
            {
                if (Photo.Source == null) await PreviewAsync();
                Viewport.UpdateLayout();
                var center = new global::Windows.Foundation.Point(Viewport.ActualWidth / 2, Viewport.ActualHeight / 2);
                if (mode == "pan") Viewport.ViewChanged += PanAfterZoom;
                ZoomAt(new(CanvasView.Width / 2, CanvasView.Height / 2), center, 3);

                void PanAfterZoom(object? sender, ScrollViewerViewChangedEventArgs change)
                {
                    if (change.IsIntermediate || Viewport.VerticalOffset <= 0) return;
                    Viewport.ViewChanged -= PanAfterZoom;
                    PanPhoto(new(Viewport.HorizontalOffset, Viewport.VerticalOffset), center, new(center.X - 60, center.Y - 80));
                }
            }
        }
        else if (Selected != null && Photo.Source == null) await PreviewAsync();
        }
        catch (Exception error)
        {
            MediaTools.Core.Logging.AppLog.Error("水印", "页面进入/加载队列失败 参数=" + args.Parameter, error);
            Warn(error.Message);
        }
    }

    private void OnPageSize(object sender, SizeChangedEventArgs args)
    {
        bool narrow = args.NewSize.Width < 800;
        Workspace.Height = narrow ? 1100 : Math.Max(420, args.NewSize.Height - 84);
        Workspace.ColumnDefinitions[1].Width = narrow ? new GridLength(0) : new GridLength(324);
        Grid.SetRow(Inspector, narrow ? 2 : 1);
        Grid.SetColumn(Inspector, narrow ? 0 : 1);
        Grid.SetColumnSpan(MediaPane, narrow ? 2 : 1);
        Grid.SetColumnSpan(Inspector, narrow ? 2 : 1);
        Inspector.Height = narrow ? 540 : double.NaN;
    }

    private double RowHeight => (double)Resources["QueueRowHeight"];

    private void OnMediaSize(object sender, SizeChangedEventArgs args)
    {
        Queue.Height = Math.Clamp((int)(args.NewSize.Height / 170), 2, 5) * RowHeight;
    }

    private void OnQueuePanelLoaded(object sender, RoutedEventArgs args)
    {
        for (var parent = VisualTreeHelper.GetParent((DependencyObject)sender); parent != null && parent != Queue; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is not ScrollViewer scroll) continue;
            scroll.ViewChanged -= OnQueueScrolled;
            scroll.ViewChanged += OnQueueScrolled;
            break;
        }
    }

    private void OnQueueScrolled(object? sender, ScrollViewerViewChangedEventArgs args)
    {
        if (args.IsIntermediate || sender is not ScrollViewer scroll) return;
        double offset = Math.Min(scroll.ScrollableHeight, Math.Round(scroll.VerticalOffset / RowHeight) * RowHeight);
        if (Math.Abs(offset - scroll.VerticalOffset) > 0.5) scroll.ChangeView(null, offset, null, true);
    }

    private void Save(bool immediate = false)
    {
        var snapshot = _settings.Snapshot;
        snapshot.Watermark = _options.Copy();
        if (immediate) _settings.Save(snapshot);
        else _settings.SaveDeferred(snapshot);
    }

    private void Changed(bool saveOptions = false)
    {
        if (_syncing) return;
        UpdateLabels();
        LayoutPreview();
        UpdatePresetSelection();
        if (!saveOptions) return;
        UpdatePaths();
        try { Save(); }
        catch (Exception error)
        {
            MediaTools.Core.Logging.AppLog.Warn("水印", "保存水印设置失败", error);
            Warn(error.Message);
        }
    }

    private void UpdatePresetSelection()
    {
        _syncing = true;
        Presets.SelectedIndex = _options.Presets.IndexOf(Preset);
        RenamePreset.IsEnabled = DeletePreset.IsEnabled = Presets.SelectedIndex >= 0;
        Presets.PlaceholderText = Preset.LandscapeSlot.PendingPath != null || Preset.PortraitSlot.PendingPath != null || _options.ActivePreset != null
            ? "未保存" : "选择预设";
        _syncing = false;
    }

    private void LoadOptions()
    {
        _syncing = true;
        Presets.ItemsSource = _options.Presets.Select(preset => preset.Name).ToArray();
        Mode.SelectedIndex = (int)Preset.OverlayMode;
        Fit.SelectedIndex = (int)Preset.FullFrameFit;
        Alpha.Value = 100 * Preset.Opacity;
        Destination.SelectedIndex = _options.UseCustomOutputDirectory ? 1 : 0;
        Format.SelectedIndex = (int)_options.OutputFormat;
        Quality.Value = _options.JpegQuality;
        Metadata.IsChecked = _options.KeepMetadata;
        AutoOpen.IsChecked = _options.OpenOutputAfterExport;
        UpdateSlot(false, LandscapeThumb, LandscapeLabel, ClearLandscape);
        UpdateSlot(true, PortraitThumb, PortraitLabel, ClearPortrait);
        UpdatePresetSelection();
        LoadPlacement(Selected?.Portrait ?? false);
        RefreshQueue();
    }

    private void UpdateSlot(bool portrait, Image thumb, TextBlock label, Button clear)
    {
        var slot = Preset.Slot(portrait);
        string path = WatermarkPresetStore.FilePath(Preset, portrait);
        clear.IsEnabled = path.Length > 0;
        bool ready = File.Exists(path);
        label.Text = ready ? $"{slot.Width}×{slot.Height} · {slot.OriginalFileName}" : clear.IsEnabled ? "缓存丢失，请重新导入" : "选择或拖入透明 PNG";
        ToolTipService.SetToolTip(label, label.Text);
        int width = (int)Math.Max(1, Math.Round(slot.Width * Math.Min(1, 1500.0 / Math.Max(1, Math.Max(slot.Width, slot.Height)))));
        thumb.Source = ready ? new BitmapImage { DecodePixelWidth = width, UriSource = new Uri(path) } : null;
    }

    private void LoadPlacement(bool portrait)
    {
        _syncing = true;
        Direction.SelectedIndex = portrait ? 1 : 0;
        LogoScale.Value = Placement.ScalePercent;
        Edge.Value = Placement.MarginPercent;
        OffsetX.Value = Math.Round(Placement.OffsetXPercent, 2);
        OffsetY.Value = Math.Round(Placement.OffsetYPercent, 2);
        foreach (ToggleButton button in Anchors.Children)
        {
            button.IsChecked = (int)button.Tag == Placement.Anchor;
            button.Content = button.IsChecked == true ? "●" : "·";
        }
        _syncing = false;
        UpdateLabels();
        LayoutPreview();
    }

    private void UpdateLabels()
    {
        bool local = Preset.OverlayMode == OverlayMode.Local;
        Fit.Visibility = Show(!local);
        Direction.Visibility = LocalPanel.Visibility = Show(local);
        AlphaLabel.Text = $"{Alpha.Value:0}%";
        ScaleLabel.Text = $"图宽占比   {LogoScale.Value:0}%";
        MarginLabel.Text = $"边距   {Edge.Value:0}%";
        QualityLabel.Text = $"JPG 画质   {Quality.Value:0}%";
        CustomFolder.Visibility = Show(_options.UseCustomOutputDirectory);
        FolderLabel.Text = string.IsNullOrEmpty(_options.CustomOutputDirectory) ? "选择输出文件夹" : _options.CustomOutputDirectory;
        ToolTipService.SetToolTip(CustomFolder, FolderLabel.Text);
        Fallback.Visibility = Show(_options.OutputFormat == OutputFormat.Auto);
        Quality.Visibility = QualityLabel.Visibility = Show(_options.OutputFormat != OutputFormat.Png);
    }

    private void OnOption(object sender, SelectionChangedEventArgs args)
    {
        if (_syncing) return;
        Preset.OverlayMode = (OverlayMode)Mode.SelectedIndex;
        Preset.FullFrameFit = (FullFrameFit)Fit.SelectedIndex;
        _options.OutputFormat = (OutputFormat)Format.SelectedIndex;
        _options.UseCustomOutputDirectory = Destination.SelectedIndex == 1;
        bool outputChanged = ReferenceEquals(sender, Format) || ReferenceEquals(sender, Destination);
        if (outputChanged) RefreshQueue();
        Changed(outputChanged);
    }

    private void OnDirection(object sender, SelectionChangedEventArgs args)
    {
        if (_syncing) return;
        bool portrait = Direction.SelectedIndex == 1;
        LoadPlacement(portrait);
        if (Selected?.Portrait != portrait && _rows.FirstOrDefault(row => !row.Item.Skipped && row.Item.Portrait == portrait) is { } match)
        {
            Queue.SelectedItem = match;
            Queue.ScrollIntoView(match);
        }
    }

    private void OnSlider(object sender, RangeBaseValueChangedEventArgs args)
    {
        if (_syncing) return;
        Preset.Opacity = Alpha.Value / 100;
        Placement.ScalePercent = LogoScale.Value;
        Placement.MarginPercent = Edge.Value;
        _options.JpegQuality = (int)Quality.Value;
        Changed(ReferenceEquals(sender, Quality));
    }

    private void OnAnchor(object sender, RoutedEventArgs args)
    {
        Placement.Anchor = (int)((ToggleButton)sender).Tag;
        ResetOffsets();
    }

    private void OnOffset(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_syncing || !double.IsFinite(args.NewValue)) return;
        if (sender == OffsetX) Placement.OffsetXPercent = args.NewValue;
        else Placement.OffsetYPercent = args.NewValue;
        Changed();
    }

    private void ResetOffsets()
    {
        Placement.OffsetXPercent = Placement.OffsetYPercent = 0;
        LoadPlacement(Direction.SelectedIndex == 1);
        Changed();
    }

    private void OnResetOffsets(object sender, RoutedEventArgs args) => ResetOffsets();
    private void OnCheck(object sender, RoutedEventArgs args)
    {
        _options.KeepMetadata = Metadata.IsChecked == true;
        _options.OpenOutputAfterExport = AutoOpen.IsChecked == true;
        Changed(saveOptions: true);
    }
}
