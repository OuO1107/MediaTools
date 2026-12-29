#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core;
using MediaTools.Services.PhotoLayout;
using MediaTools.Windows.PhotoLayout;
using MediaTools.Windows.Watermark;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.Windows.Storage.Pickers;
using Windows.Foundation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;
using Windows.UI.Core;

namespace MediaTools.WinUI.Pages;

public sealed partial class PhotoLayoutPage : Page, IStudioShellAware
{
    private IStudioShellHost? _shell;
    private IStudioShellHost? Shell => _shell ?? StudioShell.Current;
    void IStudioShellAware.SetShellHost(IStudioShellHost? host) => _shell = host;
    private FileOpenPicker PhotoPicker()
    {
        var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
        foreach (string extension in _workspace.ImageExtensions) picker.FileTypeFilter.Add(extension);
        return picker;
    }

    private FolderPicker PhotoFolderPicker() => new(XamlRoot.ContentIslandEnvironment.AppWindowId);
    private const int PreviewWidth = 1600;
    private readonly IPhotoLayoutWorkspace _workspace;
    private readonly FaultBoundary _faultBoundary;
    private readonly IPhotoLayoutSettingsSource _settingsSource = new AppPhotoLayoutSettingsSource();
    private readonly IPhotoLayoutOutputFolderOpener _outputFolders;
    private IReadOnlyList<IPhotoLayoutTile> _landscape => _workspace.Landscape;
    private IReadOnlyList<IPhotoLayoutTile> _portrait => _workspace.Portrait;
    private IReadOnlyList<IPhotoLayoutTile> Photos => _workspace.Photos;
    private IEnumerable<IPhotoLayoutTile> AllPhotos => _workspace.AllPhotos;
    private bool HasBoth => _workspace.HasBoth;
    private readonly Dictionary<Guid, PhotoVisual> _visuals = [];
    private readonly Border _paper = new() { IsHitTestVisible = false };
    private readonly Border _insertionMarker = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly List<PhotoLayoutWatermarkSource> _watermarkSources = [];
    private PhotoLayoutModeState _layout => _workspace.Layout;
    private PhotoLayoutOptions Options => _workspace.Options;
    private PhotoLayoutExportSettings ExportSettings => _workspace.GetExportSettings();
    private PhotoLayoutWatermark Watermark => _workspace.GetWatermark();
    private PhotoLayoutBounds _bounds;
    private Guid? _panPhotoId;
    private bool _syncingLayout;
    private bool _fit = true;
    private string[]? _pendingImport;
    private PhotoLayoutDragState? _drag;
    private double _zoom = 0.5;
    private double _originX;
    private double _originY;
    private bool _spacePressed;
    private bool _controlPressed;
    private bool _busy;
    private bool _watermarkSyncing;
    private bool _watermarkControlsInitialized;
    private bool _exportSettingsSyncing;
    private bool _draggingWatermarkSplit;
    private uint _watermarkSplitPointerId;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _watermarkSaveTimer;
    private BitmapImage? _watermarkBitmap;
    private int _watermarkPixelWidth;
    private int _watermarkPixelHeight;
    private long _previewLoadGeneration;

    private enum DragKind { MovePhoto, PanImage, PanCanvas }
    private sealed record ExportFormatEntry(string Label, PhotoLayoutExportFormat Format);

    private sealed class PhotoVisual
    {
        internal Grid Root { get; } = new() { Background = new SolidColorBrush(global::Microsoft.UI.Colors.Transparent) };
        internal Canvas ImageLayer { get; } = new();
        internal Image Image { get; } = new() { Stretch = Stretch.Fill, IsHitTestVisible = false };
        internal Border Frame { get; } = new() { IsHitTestVisible = false };
        internal Button Missing { get; } = new() { Content = "重新定位原图", FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(6, 3, 6, 3), Visibility = Visibility.Collapsed };
    }

    private sealed record PhotoLayoutDragState(UIElement Source, uint PointerId, DragKind Kind, Point StartCanvas,
        IPhotoLayoutTile? Photo, double StartX, double StartY, string StartSnapshot, Action ReleaseCapture)
    {
        internal bool Moved { get; set; }
    }

    private readonly record struct DropTarget(int Index, double Left, double Top, double Length, bool HorizontalLine);

    public PhotoLayoutPage()
    {
        _workspace = WrapWorkspaceForVerification(new PhotoLayoutWorkspace(new WicPhotoLayoutExporter(),
            static (path, token) => WicImageProbe.ReadAsync(path, token)));
        _outputFolders = CreateOutputFolderOpener();
        _workspace.RestorePreferences();
        _exportSettingsSyncing = true;
        InitializeComponent();
        _faultBoundary = new FaultBoundary(
            static (operation, error) => MediaTools.Core.Logging.AppLog.Warn("照片拼版故障隔离", operation, error),
            (operation, error) => ShowFailureCore(operation, error),
            action =>
            {
                if (DispatcherQueue.HasThreadAccess)
                {
                    action();
                    return true;
                }
                return DispatcherQueue.TryEnqueue(() => action());
            });
        UiErrorBlackBox.Attach(this, "照片拼版");
        _watermarkSaveTimer = this.DispatcherQueue.CreateTimer();
        _watermarkSaveTimer.Interval = TimeSpan.FromMilliseconds(250);
        _watermarkSaveTimer.IsRepeating = false;
        _watermarkSaveTimer.Tick += (_, _) => SaveWatermarkState();
        Loaded += OnPageLoaded;
        Unloaded += (_, _) => _faultBoundary.Run("离开拼版页时操作未完成", () =>
        {
            CancelDrag();
            if (_watermarkSaveTimer.IsRunning) SaveWatermarkState();
        });
        AddHandler(UIElement.DragOverEvent, new DragEventHandler(OnDragOver), true);
        AddHandler(UIElement.DropEvent, new DragEventHandler(OnDrop), true);
        LayoutCanvas.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(OnCanvasWheel), true);
        Root.SizeChanged += OnRootSizeChanged;
        NavigationCacheMode = NavigationCacheMode.Required;
        _workspace.RestoreCanvas();
        LoadExportSettingsControls();
        LoadWatermarkSources();
        WatermarkPreview.SizeChanged += OnWatermarkPreviewSizeChanged;
        CanvasScroll.SizeChanged += OnViewportSizeChanged;
        ActualThemeChanged += (_, _) => RefreshScene();
        RefreshScene();
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs args)
    {
        await _faultBoundary.RunAsync("无法打开照片拼版页", async () =>
        {
            if (!_watermarkControlsInitialized) InitializeWatermarkControls();
            await LoadPageAsync();
        });
    }

    private void InitializeWatermarkControls()
    {
        _watermarkControlsInitialized = true;
        try
        {
            _watermarkSyncing = true;
            WatermarkWidth.Maximum = 100;
            WatermarkWidth.Minimum = 5;
            WatermarkTopX.Maximum = 100;
            WatermarkTopX.Minimum = 0;
            WatermarkTopY.Maximum = 100;
            WatermarkTopY.Minimum = 0;
            WatermarkBottomX.Maximum = 100;
            WatermarkBottomX.Minimum = 0;
            WatermarkBottomY.Maximum = 100;
            WatermarkBottomY.Minimum = 0;
        }
        finally
        {
            _watermarkSyncing = false;
        }
        LoadWatermarkControls();
    }

    protected override void OnNavigatedTo(NavigationEventArgs args)
        => _faultBoundary.Run("无法进入照片拼版页", () =>
        {
            base.OnNavigatedTo(args);
            _pendingImport = args.Parameter as string[];
            if (IsLoaded) _ = GuardAsync(LoadPageAsync);
        });

    protected override void OnNavigatedFrom(NavigationEventArgs args)
        => _faultBoundary.Run("离开照片拼版页释放缓存", () =>
        {
            CancelDrag();
            if (_watermarkSaveTimer.IsRunning) SaveWatermarkState();
            ReleaseDecodedBitmaps();
            base.OnNavigatedFrom(args);
        });

    private void ReleaseDecodedBitmaps()
    {
        _previewLoadGeneration++;
        foreach (PhotoVisual visual in _visuals.Values)
            visual.Image.Source = null;
        _watermarkBitmap = null;
        if (WatermarkPreviewImage is not null) WatermarkPreviewImage.Source = null;
        if (CanvasWatermarkTopImage is not null) CanvasWatermarkTopImage.Source = null;
        if (CanvasWatermarkBottomImage is not null) CanvasWatermarkBottomImage.Source = null;
        if (LandscapeStrip is not null) LandscapeStrip.Children.Clear();
        if (PortraitStrip is not null) PortraitStrip.Children.Clear();
    }

    private async Task LoadPageAsync()
    {
        string[]? paths = _pendingImport;
        _pendingImport = null;
        if (IsVerificationRun)
        {
            await RunVerificationAsync();
            return;
        }
        if (paths is { Length: > 0 }) await ImportPathsAsync(paths);
        else if (AppPaths.IsTestIsolationEnabled && Photos.Count == 0 && TestPhotoFixture() is string fixture)
            await ImportPathsAsync([fixture]);
        if (HasBoth && LandscapeStrip.Children.Count == 0 && PortraitStrip.Children.Count == 0)
            UpdateDirections();
        await LoadPreviewsAsync();
        if (_watermarkBitmap is null && !string.IsNullOrWhiteSpace(Watermark.SourcePath) && File.Exists(Watermark.SourcePath))
            await RefreshWatermarkImageAsync();
        int missing = AllPhotos.Count(photo => !File.Exists(photo.SourcePath));
        if (missing > 0) Feedback.Text = $"有 {missing} 张原图找不到了，点击照片可重新定位。";
    }

    private Task GuardAsync(Func<Task> action, string failure = "操作未完成")
        => _faultBoundary.RunAsync(failure, action);

    private void ReportFailure(string message, Exception? error = null)
    {
        if (error is not null) MediaTools.Core.Logging.AppLog.Warn("照片拼版", $"{message}：{error.Message}", error);
        if (DispatcherQueue.HasThreadAccess)
        {
            TryShowFailureCore(message, error);
            return;
        }
        try
        {
            if (!DispatcherQueue.TryEnqueue(() => TryShowFailureCore(message, error)))
                MediaTools.Core.Logging.AppLog.Warn("照片拼版", $"故障提示派发失败：{message}");
        }
        catch (Exception dispatchError)
        {
            MediaTools.Core.Logging.AppLog.Warn("照片拼版", $"故障提示派发失败：{message}", dispatchError);
        }
    }

    private void TryShowFailureCore(string message, Exception? error)
    {
        try { ShowFailureCore(message, error); }
        catch (Exception notifyError) { MediaTools.Core.Logging.AppLog.Warn("照片拼版", "故障提示失败：" + message, notifyError); }
    }

    private void ShowFailureCore(string message, Exception? error)
    {
        if (Feedback is not null) Feedback.Text = error is null ? message : $"{message}：{error.Message}";
        Shell?.ShowToast(message, ToastSeverity.Warning, error?.Message ?? string.Empty);
    }

    private void SaveExportSettings() => SaveWithFeedback(_workspace.SaveExportSettings,
        "导出设置未能自动保存", "拼版导出设置未能保存。");

    private void LoadExportSettingsControls()
    {
        PhotoLayoutExportSettings settings = ExportSettings;
        try
        {
            _exportSettingsSyncing = true;
            ExportFormat.ItemsSource = new[]
            {
                new ExportFormatEntry("JPG", PhotoLayoutExportFormat.Jpeg),
                new ExportFormatEntry("PNG", PhotoLayoutExportFormat.Png)
            };
            ExportFormat.DisplayMemberPath = nameof(ExportFormatEntry.Label);
            ExportFormat.SelectedItem = ((ExportFormatEntry[])ExportFormat.ItemsSource)
                .First(entry => entry.Format == settings.Format);
            MaximumFileSize.Value = settings.MaximumFileSizeMegabytes;
            ExportPpi.Value = settings.Ppi;
            ExportWidth.Value = settings.OutputWidth;
            TransparentBackgroundCheck.IsChecked = settings.TransparentBackground;
            OpenOutputFolderCheck.IsChecked = settings.OpenOutputFolder;
        }
        finally
        {
            _exportSettingsSyncing = false;
        }
        UpdateExportSettingsPresentation();
    }

    private void UpdateExportSettingsPresentation()
        => _faultBoundary.Run("更新拼版导出设置视图", UpdateExportSettingsPresentationCore);

    private void UpdateExportSettingsPresentationCore()
    {
        if (ExportSummary is null) return;
        PhotoLayoutExportSettings settings = ExportSettings;
        string format = settings.Format == PhotoLayoutExportFormat.Png ? "PNG" : "JPG";
        string width = settings.OutputWidth == 0 ? "原图宽度" : $"宽 {settings.OutputWidth}px";
        ExportSummary.Text = $"{format} · {width} · 单张上限 {settings.MaximumFileSizeMegabytes:0.##}MB";
        TransparentBackgroundCheck.IsEnabled = settings.Format == PhotoLayoutExportFormat.Png && !_busy;
        string colorLabel = settings.BackgroundColorHex == "#000000" ? "黑色" : settings.BackgroundColorHex;
        BackgroundColorButton.Content = $"背景颜色  {colorLabel}";
        _paper.Background = new SolidColorBrush(settings.Format == PhotoLayoutExportFormat.Png && settings.TransparentBackground
            ? global::Microsoft.UI.Colors.Transparent : BackgroundColor(settings));
        string? outputDirectory = CurrentOutputDirectory();
        OutputDirectoryText.Text = outputDirectory is null ? "导入后自动设为“拼版输出”" : outputDirectory;
        ToolTipService.SetToolTip(OutputDirectoryText, outputDirectory);
        CopyOutputPathButton.IsEnabled = !string.IsNullOrWhiteSpace(outputDirectory);
        ChooseOutputFolderButton.IsEnabled = !_busy;
        UpdateImportDirectoryPresentation();
        UpdatePrintSizeHint();
    }

    private string? CurrentImportDirectorySummary(out string fullTooltip)
        => _workspace.GetImportDirectorySummary(out fullTooltip);

    private void UpdateImportDirectoryPresentation()
    {
        if (ImportDirectoryText is null) return;
        string? summary = CurrentImportDirectorySummary(out string tooltip);
        ImportDirectoryText.Text = summary ?? "尚未导入";
        ToolTipService.SetToolTip(ImportDirectoryText, string.IsNullOrWhiteSpace(tooltip) ? null : tooltip);
        CopyImportPathButton.IsEnabled = !string.IsNullOrWhiteSpace(summary);
    }

    private void OnCopyImportPath(object sender, RoutedEventArgs args)
        => _faultBoundary.Run("无法复制导入路径", CopyImportPath);

    private void CopyImportPath()
    {
        string? summary = CurrentImportDirectorySummary(out string tooltip);
        if (string.IsNullOrWhiteSpace(summary)) return;
        string text = tooltip.Contains(Environment.NewLine, StringComparison.Ordinal) ? tooltip : summary;
        var package = new DataPackage();
        package.SetText(text);
        Clipboard.SetContent(package);
        Shell?.ShowToast("已复制导入路径");
    }

    private void OnCopyOutputPath(object sender, RoutedEventArgs args)
        => _faultBoundary.Run("无法复制导出路径", CopyOutputPath);

    private void CopyOutputPath()
    {
        string? outputDirectory = CurrentOutputDirectory();
        if (string.IsNullOrWhiteSpace(outputDirectory)) return;
        var package = new DataPackage();
        package.SetText(outputDirectory);
        Clipboard.SetContent(package);
        Shell?.ShowToast("已复制导出路径");
    }

    private string? CurrentOutputDirectory()
        => _workspace.GetOutputDirectory();

    private void OnExportFormatChanged(object sender, SelectionChangedEventArgs args)
        => _faultBoundary.Run("更改导出格式", () =>
        {
            if (_exportSettingsSyncing || ExportFormat.SelectedItem is not ExportFormatEntry entry) return;
            _workspace.EditExportSettings(settings => settings.Format = entry.Format);
            SaveExportSettings();
            UpdateExportSettingsPresentation();
        });

    private void OnExportNumberChanged(object sender, NumberBoxValueChangedEventArgs args)
        => _faultBoundary.Run("更改导出尺寸", () =>
        {
            if (_exportSettingsSyncing || !double.IsFinite(args.NewValue)) return;
            if (ReferenceEquals(sender, MaximumFileSize)) _workspace.EditExportSettings(settings => settings.MaximumFileSizeMegabytes = args.NewValue);
            else if (ReferenceEquals(sender, ExportPpi)) _workspace.EditExportSettings(settings => settings.Ppi = (int)Math.Round(args.NewValue));
            else if (ReferenceEquals(sender, ExportWidth)) _workspace.EditExportSettings(settings => settings.OutputWidth = (int)Math.Round(args.NewValue));
            else return;
            SaveExportSettings();
            if (ReferenceEquals(sender, ExportWidth)) RefreshScene();
            else UpdateExportSettingsPresentation();
        });

    private void OnTransparentBackgroundChanged(object sender, RoutedEventArgs args)
        => _faultBoundary.Run("更改透明背景", () =>
        {
            if (_exportSettingsSyncing) return;
            _workspace.EditExportSettings(settings => settings.TransparentBackground = TransparentBackgroundCheck.IsChecked == true);
            SaveExportSettings();
            UpdateExportSettingsPresentation();
        });

    private void OnOpenOutputFolderChanged(object sender, RoutedEventArgs args)
        => _faultBoundary.Run("更改导出后打开目录", () =>
        {
            if (_exportSettingsSyncing) return;
            _workspace.EditExportSettings(settings => settings.OpenOutputFolder = OpenOutputFolderCheck.IsChecked == true);
            SaveExportSettings();
        });

    private async void OnChooseOutputFolder(object sender, RoutedEventArgs args) =>
        await GuardAsync(ChooseOutputFolderAsync, "无法选择导出文件夹");

    private async Task ChooseOutputFolderAsync()
    {
        if (_busy) return;
        var folder = await PhotoFolderPicker().PickSingleFolderAsync();
        if (folder is null) return;
        if (AppPaths.IsTestIsolationEnabled && !AppPaths.IsPathWithinTestRoot(folder.Path))
        {
            ReportFailure("隔离模式不允许把拼版输出到测试目录外。");
            return;
        }
        _workspace.EditExportSettings(settings => settings.OutputDirectory = Path.GetFullPath(folder.Path));
        SaveExportSettings();
        UpdateExportSettingsPresentation();
    }

    private async void OnChooseBackgroundColor(object sender, RoutedEventArgs args) => await GuardAsync(ChooseBackgroundAsync);

    private async Task ChooseBackgroundAsync()
    {
        if (_busy) return;
        ColorPicker picker = new() { Color = BackgroundColor(ExportSettings) };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            Title = "选择背景颜色",
            Content = picker,
            PrimaryButtonText = "使用颜色",
            CloseButtonText = "取消"
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        _workspace.EditExportSettings(settings => settings.BackgroundColorHex = $"#{picker.Color.R:X2}{picker.Color.G:X2}{picker.Color.B:X2}");
        SaveExportSettings();
        UpdateExportSettingsPresentation();
    }

    private static global::Windows.UI.Color BackgroundColor(PhotoLayoutExportSettings settings)
    {
        (byte blue, byte green, byte red) = settings.GetBackgroundColor();
        return new() { A = 255, R = red, G = green, B = blue };
    }

    private async void OnRelinkPhoto(object sender, RoutedEventArgs args)
    {
        await GuardAsync(async () =>
        {
            if (_busy || _drag is not null || sender is not Button { Tag: Guid id }) return;
            if (Photos.FirstOrDefault(item => item.Id == id) is { } photo)
                await RelinkAsync(photo);
        }, "无法重新定位原图");
    }

    private async Task RelinkAsync(IPhotoLayoutTile photo)
    {
        var file = await PhotoPicker().PickSingleFileAsync();
        if (file is null) return;
        if (AppPaths.IsTestIsolationEnabled && !AppPaths.IsPathWithinTestRoot(file.Path))
        {
            ReportFailure("隔离模式未接收测试目录外的照片。");
            return;
        }
        (int width, int height) = await _workspace.ProbeImageAsync(file.Path);
        if (!_workspace.Relink(photo, file.Path, width, height))
        {
            Feedback.Text = "请选择与原照片方向相同的文件，或从导入照片添加到另一组。";
            return;
        }
        if (_visuals.Remove(photo.Id, out var old)) LayoutCanvas.Children.Remove(old.Root);
        RefreshScene();
        SaveState();
        await LoadPreviewsAsync();
        Feedback.Text = $"已重新定位 {Path.GetFileName(file.Path)}。";
    }

    private void UpdatePrintSizeHint() => PrintSizeHint.Text = _workspace.GetPrintSizeHint(_bounds);

    private void LoadWatermarkSources()
    {
        PhotoLayoutWatermark watermark = Watermark;
        IReadOnlyList<PhotoLayoutWatermarkSource> sources =
            PhotoLayoutWatermarkSourceCatalog.Build(_settingsSource.GetWatermarkOptions(), watermark);
        try
        {
            _watermarkSyncing = true;
            _watermarkSources.Clear();
            _watermarkSources.AddRange(sources);
            WatermarkSources.ItemsSource = _watermarkSources;
            PhotoLayoutWatermarkSource? selected = _watermarkSources.FirstOrDefault(source =>
                string.Equals(source.Path, watermark.SourcePath, StringComparison.OrdinalIgnoreCase));
            WatermarkSources.SelectedItem = selected;
        }
        finally
        {
            _watermarkSyncing = false;
        }
    }

    private void LoadWatermarkControls()
    {
        PhotoLayoutWatermark watermark = Watermark;
        try
        {
            _watermarkSyncing = true;
            WatermarkTopEnabled.IsChecked = watermark.TopEnabled;
            WatermarkBottomEnabled.IsChecked = watermark.BottomEnabled;
            WatermarkWidth.Value = watermark.WidthPercent;
            WatermarkTopX.Value = watermark.TopXPercent;
            WatermarkTopY.Value = watermark.TopYPercent;
            WatermarkBottomX.Value = watermark.BottomXPercent;
            WatermarkBottomY.Value = watermark.BottomYPercent;
        }
        finally
        {
            _watermarkSyncing = false;
        }
        UpdateWatermarkPreview();
        UpdateWatermarkSourceAvailability();
        _ = RefreshWatermarkImageAsync();
    }

    private void SaveWatermarkState() => SaveWithFeedback(_workspace.SaveWatermark,
        "水印设置未能自动保存", "拼版水印设置未能保存。");

    private void SaveState() => SaveWithFeedback(_workspace.SaveCanvas,
        "画布未能自动保存", "拼版画布未能保存。");

    private void SaveWithFeedback(Action save, string feedback, string toast)
        => _faultBoundary.Run(feedback, () =>
        {
            try { save(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                Feedback.Text = feedback + "：" + error.Message;
                Shell?.ShowToast(toast, ToastSeverity.Error, error.Message);
            }
        });

    private void OnViewportSizeChanged(object sender, SizeChangedEventArgs args)
        => _faultBoundary.Run("无法调整拼版画布视口", ResizeViewport);

    private void ResizeViewport()
    {
        CancelDrag();
        UpdateCanvasGeometry();
    }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs args)
        => _faultBoundary.Run("无法调整拼版页面尺寸", () => ResizePage(args));

    private void ResizePage(SizeChangedEventArgs args)
    {
        double width = args.NewSize.Width - Root.Padding.Left - Root.Padding.Right;
        HeaderGrid.WrapActions = width < 560;

        static double MeasureWidth(FrameworkElement element, double fallback)
        {
            if (element.ActualWidth > 1) return element.ActualWidth;
            if (element.DesiredSize.Width > 1) return element.DesiredSize.Width;
            return fallback;
        }

        double modeWidth = MeasureWidth(ModeSelector, 290);
        double importWidth = MeasureWidth(ImportCommands, 180);
        double editWidth = MeasureWidth(EditCommands, 285);
        const double dividerWidth = 17;
        const double toolbarGap = 20;
        bool splitToolbar = width < modeWidth + importWidth + dividerWidth + editWidth + toolbarGap;
        bool stackToolbar = splitToolbar && width < importWidth + editWidth + 16;

        Toolbar.RowSpacing = splitToolbar ? 6 : 0;
        ToolbarActionDivider.Visibility = splitToolbar ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetColumnSpan(ModeSelector, splitToolbar ? 5 : 1);
        if (stackToolbar)
        {
            Grid.SetRow(ImportCommands, 1);
            Grid.SetColumn(ImportCommands, 0);
            Grid.SetColumnSpan(ImportCommands, 5);
            ImportCommands.HorizontalAlignment = HorizontalAlignment.Left;

            Grid.SetRow(EditCommands, 2);
            Grid.SetColumn(EditCommands, 0);
            Grid.SetColumnSpan(EditCommands, 5);
            EditCommands.HorizontalAlignment = HorizontalAlignment.Left;
        }
        else if (splitToolbar)
        {
            Grid.SetRow(ImportCommands, 1);
            Grid.SetColumn(ImportCommands, 0);
            Grid.SetColumnSpan(ImportCommands, 2);
            ImportCommands.HorizontalAlignment = HorizontalAlignment.Left;

            Grid.SetRow(EditCommands, 1);
            Grid.SetColumn(EditCommands, 2);
            Grid.SetColumnSpan(EditCommands, 3);
            EditCommands.HorizontalAlignment = HorizontalAlignment.Right;
        }
        else
        {
            Grid.SetRow(ImportCommands, 0);
            Grid.SetColumn(ImportCommands, 2);
            Grid.SetColumnSpan(ImportCommands, 1);
            ImportCommands.HorizontalAlignment = HorizontalAlignment.Right;

            Grid.SetRow(EditCommands, 0);
            Grid.SetColumn(EditCommands, 4);
            Grid.SetColumnSpan(EditCommands, 1);
            EditCommands.HorizontalAlignment = HorizontalAlignment.Right;
        }

        bool stackWorkspace = width < 610;
        Workspace.RowSpacing = stackWorkspace ? 10 : 0;
        Workspace.ColumnSpacing = stackWorkspace ? 0 : 12;
        CanvasRow.Height = new GridLength(stackWorkspace ? 3 : 1, GridUnitType.Star);
        InspectorRow.Height = stackWorkspace ? new GridLength(2, GridUnitType.Star) : new GridLength(0);
        InspectorColumn.Width = new GridLength(stackWorkspace ? 0 : 286);
        Grid.SetRow(Inspector, stackWorkspace ? 1 : 0);
        Grid.SetColumn(Inspector, stackWorkspace ? 0 : 1);
    }

    private void OnDragOver(object sender, DragEventArgs args)
        => _faultBoundary.Run("无法检查拖入的照片", () => HandleDragOver(args));

    private void HandleDragOver(DragEventArgs args)
    {
        args.Handled = true;
        bool files = args.DataView.Contains(StandardDataFormats.StorageItems);
        bool canDrop = files && !_busy && _drag is null;
        args.AcceptedOperation = canDrop ? DataPackageOperation.Copy : DataPackageOperation.None;
        if (files)
        {
            args.DragUIOverride.Caption = canDrop ? "松手即导入照片" : "请等待当前操作完成";
            args.DragUIOverride.IsCaptionVisible = true;
        }
    }

    private async void OnDrop(object sender, DragEventArgs args)
        => await GuardAsync(() => HandleDropAsync(args), "无法读取拖入的照片或文件夹");

    private async Task HandleDropAsync(DragEventArgs args)
    {
        args.Handled = true;
        if (!args.DataView.Contains(StandardDataFormats.StorageItems))
        {
            ReportFailure("请拖入照片或包含照片的文件夹。");
            return;
        }
        if (_busy || _drag is not null)
        {
            ReportFailure("请等待当前操作完成，再拖入照片。");
            return;
        }
        args.AcceptedOperation = DataPackageOperation.Copy;
        var deferral = args.GetDeferral();
        try
        {
            var items = await args.DataView.GetStorageItemsAsync();
            string[] paths = items.Select(item => item.Path).Where(path => !string.IsNullOrWhiteSpace(path)).ToArray();
            await ImportPathsAsync(paths);
        }
        catch (Exception error)
        {
            ReportFailure("无法读取拖入的照片或文件夹", error);
        }
        finally { deferral.Complete(); }
    }

    private async void OnPickPhotos(object sender, RoutedEventArgs args) => await GuardAsync(async () =>
    {
        if (_busy || _drag is not null) return;
        var files = await PhotoPicker().PickMultipleFilesAsync();
        if (files?.Count > 0) await ImportPathsAsync(files.Select(file => file.Path));
    }, "无法打开照片选择器");

    private async void OnPickFolder(object sender, RoutedEventArgs args) => await GuardAsync(async () =>
    {
        if (_busy || _drag is not null) return;
        var folder = await PhotoFolderPicker().PickSingleFolderAsync();
        if (folder is not null) await ImportPathsAsync([folder.Path]);
    }, "无法打开文件夹选择器");

    private async Task ImportPathsAsync(IEnumerable<string> paths)
    {
        if (_busy || _drag is not null)
        {
            ReportFailure("请等待当前操作完成，再导入照片。");
            return;
        }
        try
        {
            SetBusy(true);
            PhotoLayoutImportResult result = await _workspace.ImportAsync(paths, ChooseImportAsync);
            if (!result.Applied)
            {
                if (result.Warning is not null) ReportFailure(result.Warning);
                return;
            }
            _panPhotoId = null;
            _fit = true;
            RefreshScene();
            SaveState();
            await LoadPreviewsAsync();
            Feedback.Text = string.Empty;
            if (result.Warning is not null) ReportFailure(result.Warning);
        }
        catch (Exception error)
        {
            ReportFailure("导入未完成", error);
        }
        finally { SetBusy(false); }
    }

    private async Task<PhotoLayoutImportChoice> ChooseImportAsync(int landscape, int portrait)
    {
        var choices = new StackPanel { Spacing = 8 };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, RequestedTheme = ActualTheme, Title = $"有 {landscape} 张横图、{portrait} 张竖图，怎么拼？",
            Content = choices, CloseButtonText = "取消"
        };
        PhotoLayoutImportChoice selected = PhotoLayoutImportChoice.Cancel;
        AddChoice("只留横图（竖图移出）", PhotoLayoutImportChoice.Landscape);
        AddChoice("只留竖图", PhotoLayoutImportChoice.Portrait);
        AddChoice("分开拼两张分别导出", PhotoLayoutImportChoice.Both);
        var showing = dialog.ShowAsync();
        if (IsVerificationRun) await VerifyChoiceAsync(dialog, choices);
        await showing;
        return selected;

        void AddChoice(string label, PhotoLayoutImportChoice choice)
        {
            var button = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Stretch, Tag = choice };
            AutomationProperties.SetAutomationId(button, "PhotoLayoutImport" + choice);
            button.Click += (_, _) => { selected = choice; dialog.Hide(); };
            choices.Children.Add(button);
        }
    }

    private async Task LoadPreviewsAsync()
    {
        long generation = _previewLoadGeneration;
        foreach (IPhotoLayoutTile photo in Photos.ToArray())
        {
            if (generation != _previewLoadGeneration) return;
            if (!_visuals.TryGetValue(photo.Id, out PhotoVisual? visual) || visual.Image.Source is not null) continue;
            try
            {
                StorageFile file = await StorageFile.GetFileFromPathAsync(photo.SourcePath);
                using var stream = await file.OpenReadAsync();
                var bitmap = new BitmapImage();
                int limit = Photos.Count > 50 ? 512 : PreviewWidth;
                if (photo.PixelHeight > photo.PixelWidth) bitmap.DecodePixelHeight = Math.Min(limit, photo.PixelHeight);
                else bitmap.DecodePixelWidth = Math.Min(limit, photo.PixelWidth);
                await bitmap.SetSourceAsync(stream);
                if (generation != _previewLoadGeneration || _visuals.GetValueOrDefault(photo.Id) != visual) continue;
                visual.Image.Source = bitmap;
                visual.Missing.Visibility = Visibility.Collapsed;
                RenderPhoto(photo);
            }
            catch (Exception error)
            {
                if (generation != _previewLoadGeneration) return;
                visual.Missing.Visibility = Visibility.Visible;
                MediaTools.Core.Logging.AppLog.Warn("照片拼版", $"预览读取失败：{photo.SourcePath} 原因={error.Message}");
            }
        }
    }

    private void RefreshScene() => _faultBoundary.Run("更新拼版画布", RefreshSceneCore);

    private void RefreshSceneCore()
    {
        CancelDrag();
        _bounds = _workspace.CalculateLayout();
        var activeIds = Photos.Select(photo => photo.Id).ToHashSet();
        foreach (Guid id in _visuals.Keys.Where(id => !activeIds.Contains(id)).ToArray())
        {
            LayoutCanvas.Children.Remove(_visuals[id].Root);
            _visuals.Remove(id);
        }
        if (_paper.Parent is null) LayoutCanvas.Children.Add(_paper);
        if (_insertionMarker.Parent is null) LayoutCanvas.Children.Add(_insertionMarker);
        _insertionMarker.Background = Brush("StudioAccentBrush");
        Canvas.SetZIndex(_insertionMarker, 3);
        foreach (IPhotoLayoutTile photo in Photos)
        {
            if (_visuals.ContainsKey(photo.Id)) continue;
            PhotoVisual visual = CreatePhotoVisual(photo);
            _visuals.Add(photo.Id, visual);
            LayoutCanvas.Children.Add(visual.Root);
        }
        UpdateCanvasGeometry();
        UpdateDirections();
        UpdateStatus();
    }

    private PhotoVisual CreatePhotoVisual(IPhotoLayoutTile photo)
    {
        var visual = new PhotoVisual();
        visual.Root.Tag = photo.Id;
        visual.Missing.Tag = photo.Id;
        visual.Missing.Style = Application.Current.Resources["StudioCompactButtonStyle"] as Style;
        visual.Missing.Click += OnRelinkPhoto;
        visual.ImageLayer.Children.Add(visual.Image);
        visual.Root.Children.Add(visual.ImageLayer);
        visual.Root.Children.Add(visual.Frame);
        visual.Root.Children.Add(visual.Missing);
        AutomationProperties.SetName(visual.Root, Path.GetFileName(photo.SourcePath));
        AutomationProperties.SetAutomationId(visual.Root, "PhotoLayoutPhoto_" + photo.Id.ToString("N"));
        visual.Root.PointerPressed += OnPhotoPointerPressed;
        visual.Root.PointerMoved += OnPhotoPointerMoved;
        visual.Root.PointerReleased += OnPhotoPointerReleased;
        visual.Root.PointerCaptureLost += OnPhotoPointerCaptureLost;
        visual.Root.PointerCanceled += OnPhotoPointerCaptureLost;
        visual.Root.PointerWheelChanged += OnPhotoWheel;
        visual.Root.DoubleTapped += OnPhotoDoubleTapped;
        return visual;
    }

    private void RenderPhoto(IPhotoLayoutTile photo)
    {
        if (!_visuals.TryGetValue(photo.Id, out PhotoVisual? visual)) return;
        double width = Math.Max(1, photo.Width * _zoom);
        double height = Math.Max(1, photo.Height * _zoom);
        visual.Root.Width = width;
        visual.Root.Height = height;
        visual.ImageLayer.Width = width;
        visual.ImageLayer.Height = height;
        visual.Root.Clip = new RectangleGeometry { Rect = new Rect(0, 0, width, height) };
        visual.ImageLayer.Clip = new RectangleGeometry { Rect = new Rect(0, 0, width, height) };
        Canvas.SetLeft(visual.Root, (photo.X - _originX) * _zoom);
        Canvas.SetTop(visual.Root, (photo.Y - _originY) * _zoom);

        visual.Frame.BorderBrush = Brush("StudioAccentBrush");
        visual.Frame.BorderThickness = new Thickness(_panPhotoId == photo.Id ? 2 : 0);
        if (photo.PixelWidth <= 0 || photo.PixelHeight <= 0 || visual.Image.Source is null) return;
        (double imageWidth, double imageHeight) = ImageSize(photo);
        double panX = Math.Max(0, imageWidth - width) / 2 * Math.Clamp(photo.ImageOffsetX, -1, 1);
        double panY = Math.Max(0, imageHeight - height) / 2 * Math.Clamp(photo.ImageOffsetY, -1, 1);
        visual.Image.Width = imageWidth;
        visual.Image.Height = imageHeight;
        visual.ImageLayer.RenderTransformOrigin = new Point(0.5, 0.5);
        visual.ImageLayer.RenderTransform = new RotateTransform { Angle = photo.RotationDegrees };
        Canvas.SetLeft(visual.Image, (width - imageWidth) / 2 - panX);
        Canvas.SetTop(visual.Image, (height - imageHeight) / 2 - panY);
    }

    private void UpdateCanvasGeometry() => _faultBoundary.Run("更新拼版画布尺寸", UpdateCanvasGeometryCore);

    private void UpdateCanvasGeometryCore()
    {
        double viewWidth = Math.Max(1, CanvasScroll.ActualWidth - 4);
        double viewHeight = Math.Max(1, CanvasScroll.ActualHeight - 4);
        if (_fit && Photos.Count > 0)
        {
            double scaleX = Math.Max(1, viewWidth - 48) / _bounds.Width;
            double scaleY = Math.Max(1, viewHeight - 88) / _bounds.Height;
            _zoom = Math.Min(2, Math.Min(scaleX, scaleY));
        }
        _paper.Width = _bounds.Width * _zoom;
        _paper.Height = _bounds.Height * _zoom;
        LayoutCanvas.Width = Math.Max(viewWidth, _paper.Width + 48);
        LayoutCanvas.Height = Math.Max(viewHeight, _paper.Height + 88);
        double left = (LayoutCanvas.Width - _paper.Width) / 2;
        double top = (LayoutCanvas.Height - _paper.Height - 36) / 2;
        Canvas.SetLeft(_paper, left);
        Canvas.SetTop(_paper, top);
        _originX = -left / _zoom;
        _originY = -top / _zoom;
        ZoomLabel.Text = _zoom < 0.01 ? $"{_zoom:P1}" : $"{_zoom:P0}";
        foreach (IPhotoLayoutTile photo in Photos) RenderPhoto(photo);
        UpdateCanvasWatermarkPreview();
        if (_fit) CanvasScroll.ChangeView(0, 0, null, true);
    }

    private void UpdateDirections()
    {
        DirectionPicker.Visibility = HasBoth ? Visibility.Visible : Visibility.Collapsed;
        LandscapeStrip.Children.Clear();
        PortraitStrip.Children.Clear();
        if (!HasBoth) return;
        FillStrip(_landscape, LandscapeStrip, LandscapeGroup, LandscapeLabel, "横图", !_layout.Portrait);
        FillStrip(_portrait, PortraitStrip, PortraitGroup, PortraitLabel, "竖图", _layout.Portrait);

        void FillStrip(IReadOnlyList<IPhotoLayoutTile> photos, StackPanel strip, Button button, TextBlock label, string direction, bool active)
        {
            button.Opacity = active ? 1 : 0.5;
            button.BorderBrush = Brush(active ? "StudioAccentBrush" : "StudioBorderStrongBrush");
            label.Text = $"{direction} · {photos.Count} 张";
            AutomationProperties.SetName(button, label.Text);
            ToolTipService.SetToolTip(button, $"切换到{direction}\n" + string.Join("、", photos.Take(12).Select(photo => Path.GetFileName(photo.SourcePath))));
            foreach (IPhotoLayoutTile photo in photos.Take(3))
            {
                if (!Uri.TryCreate(photo.SourcePath, UriKind.Absolute, out Uri? uri) || !uri.IsFile) continue;
                var bitmap = new BitmapImage { DecodePixelWidth = 72, UriSource = uri };
                strip.Children.Add(new Image { Source = bitmap, Width = 30, Height = 27, Stretch = Stretch.UniformToFill });
            }
        }
    }

    private void UpdateStatus() => _faultBoundary.Run("更新拼版页面状态", UpdateStatusCore);

    private void UpdateStatusCore()
    {
        bool grid = _layout.Mode == PhotoLayoutOrientation.Grid;
        try
        {
            _syncingLayout = true;
            (int rows, int columns) = _workspace.ResolveGrid();
            GridSettings.Visibility = grid ? Visibility.Visible : Visibility.Collapsed;
            GridRows.Value = Math.Max(1, rows);
            GridColumns.Value = Math.Max(1, columns);
            AutoGrid.IsEnabled = _layout.Rows > 0 || _layout.Columns > 0;
            GapBox.Value = _layout.Gap;
        }
        finally
        {
            _syncingLayout = false;
        }
        HorizontalButton.IsChecked = _layout.Mode == PhotoLayoutOrientation.Horizontal;
        VerticalButton.IsChecked = _layout.Mode == PhotoLayoutOrientation.Vertical;
        GridButton.IsChecked = grid;
        JustifiedButton.IsChecked = _layout.Mode == PhotoLayoutOrientation.Justified;
        string direction = _layout.Portrait ? "竖图" : "横图";
        CanvasSummary.Text = Photos.Count == 0 ? "导入照片后自动拼接" : $"{direction} · {Photos.Count} 张 · 拖动调整顺序";
        GridHelp.Text = _panPhotoId is null ? "滚轮缩放，双击后拖动调整取景" : "拖动调整取景，双击或按 Esc 完成";
        bool hasPhotos = Photos.Count > 0;
        EmptyHint.Visibility = hasPhotos ? Visibility.Collapsed : Visibility.Visible;
        InspectorScroll.Visibility = hasPhotos ? Visibility.Visible : Visibility.Collapsed;
        ExportButton.Content = HasBoth ? "分别导出两张" : "导出拼接图";
        ExportButton.IsEnabled = ClearButton.IsEnabled = hasPhotos && !_busy;
        ExportUnavailable.Text = _busy ? "正在处理，请稍候。" : "先导入照片，才能导出。";
        ExportUnavailable.Visibility = ExportButton.IsEnabled ? Visibility.Collapsed : Visibility.Visible;
        ModeSelector.IsHitTestVisible = !_busy;
        PickPhotos.IsEnabled = PickFolder.IsEnabled = !_busy;
        FitButton.IsEnabled = hasPhotos && !_busy;
        OpenOutputFolderCheck.IsEnabled = !_busy;
        UpdateWatermarkSourceAvailability();
        UpdateExportSettingsPresentation();
        UpdateUndoButtons();
    }

    private void OnLayoutModeClick(object sender, RoutedEventArgs args)
    {
        _faultBoundary.Run("无法调整拼版布局", () =>
        {
            if (sender is ToggleButton { Tag: string name } && Enum.TryParse(name, out PhotoLayoutOrientation mode))
                ChangeLayout(_layout with { Mode = mode });
        });
    }

    private void OnGapChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
        => _faultBoundary.Run("无法调整拼版间距", () =>
        {
            if (!_syncingLayout && double.IsFinite(args.NewValue)) ChangeLayout(_layout with { Gap = (int)Math.Round(args.NewValue) });
        });

    private void OnGridSizeChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
        => _faultBoundary.Run("无法调整网格行列", () =>
        {
            if (_syncingLayout || !double.IsFinite(args.NewValue)) return;
            int value = Math.Max(1, (int)Math.Round(args.NewValue));
            ChangeLayout(_workspace.WithGridDimension(sender == GridRows, value));
        });

    private void OnAutoGrid(object sender, RoutedEventArgs args)
        => _faultBoundary.Run("无法重置自动网格", () => ChangeLayout(_layout with { Rows = 0, Columns = 0 }));

    private void ChangeLayout(PhotoLayoutModeState next)
    {
        _faultBoundary.Run("无法调整拼版布局", () =>
        {
            if (_busy || _drag is not null || !_workspace.ChangeLayout(next)) { UpdateStatus(); return; }
            _fit = true;
            _panPhotoId = null;
            Feedback.Text = string.Empty;
            RefreshScene();
            SaveState();
        });
    }

    private async void OnSwitchGroup(object sender, RoutedEventArgs args) =>
        await GuardAsync(() => SwitchGroupAsync(ReferenceEquals(sender, PortraitGroup)));

    private async Task SwitchGroupAsync(bool portrait)
    {
        if (_busy || _drag is not null || !_workspace.SwitchGroup(portrait)) return;
        _panPhotoId = null;
        _fit = true;
        Feedback.Text = string.Empty;
        RefreshScene();
        SaveState();
        await LoadPreviewsAsync();
    }

    private void UpdateWatermarkSourceAvailability()
        => _faultBoundary.Run("检查拼版水印状态", UpdateWatermarkSourceAvailabilityCore);

    private void UpdateWatermarkSourceAvailabilityCore()
    {
        PhotoLayoutWatermark watermark = Watermark;
        bool sourceReady = !string.IsNullOrWhiteSpace(watermark.SourcePath) && File.Exists(watermark.SourcePath);
        WatermarkTopEnabled.IsEnabled = sourceReady && !_busy;
        WatermarkBottomEnabled.IsEnabled = sourceReady && !_busy;
        WatermarkSources.IsEnabled = !_busy;
        WatermarkWidth.IsEnabled = sourceReady && !_busy;
        WatermarkTopX.IsEnabled = WatermarkTopY.IsEnabled = WatermarkBottomX.IsEnabled = WatermarkBottomY.IsEnabled = sourceReady && !_busy;
        if (!sourceReady && (watermark.TopEnabled || watermark.BottomEnabled))
        {
            _workspace.EditWatermark(settings =>
            {
                settings.TopEnabled = false;
                settings.BottomEnabled = false;
            });
            if (WatermarkTopEnabled is not null) WatermarkTopEnabled.IsChecked = false;
            if (WatermarkBottomEnabled is not null) WatermarkBottomEnabled.IsChecked = false;
        }
    }

    private void OnWatermarkSourceChanged(object sender, SelectionChangedEventArgs args)
        => _faultBoundary.Run("更改拼版水印来源", () =>
        {
            if (_watermarkSyncing || WatermarkSources.SelectedItem is not PhotoLayoutWatermarkSource source) return;
            _workspace.EditWatermark(watermark =>
            {
                watermark.SourcePath = source.Path;
                watermark.Opacity = source.Opacity;
        });
        UpdateWatermarkPreview();
        UpdateWatermarkSourceAvailability();
        _ = RefreshWatermarkImageAsync();
        SaveWatermarkState();
        });

    private async void OnImportWatermark(object sender, RoutedEventArgs args)
    {
        await GuardAsync(async () =>
        {
            if (_busy) return;
            var file = await PhotoPicker().PickSingleFileAsync();
            if (file is null) return;
            await _workspace.ProbeImageAsync(file.Path);
            _workspace.EditWatermark(watermark =>
            {
                watermark.SourcePath = file.Path;
                watermark.Opacity = 1;
                watermark.TopEnabled = false;
                watermark.BottomEnabled = false;
            });
            LoadWatermarkSources();
            WatermarkSources.SelectedItem = _watermarkSources.FirstOrDefault(source =>
                string.Equals(source.Path, file.Path, StringComparison.OrdinalIgnoreCase));
            LoadWatermarkControls();
            await RefreshWatermarkImageAsync();
            SaveWatermarkState();
            Feedback.Text = "水印图片已载入；可拖动分割线拆分上下部分。";
        }, "无法打开水印图片");
    }

    private void OnWatermarkEnabledChanged(object sender, RoutedEventArgs args)
        => _faultBoundary.Run("更改拼版水印位置", () =>
        {
            if (_watermarkSyncing) return;
            _workspace.EditWatermark(watermark =>
            {
                watermark.TopEnabled = WatermarkTopEnabled.IsChecked == true;
                watermark.BottomEnabled = WatermarkBottomEnabled.IsChecked == true;
        });
        UpdateCanvasWatermarkPreview();
        SaveWatermarkState();
        });

    private void OnWatermarkPlacementChanged(object sender, RangeBaseValueChangedEventArgs args)
        => _faultBoundary.Run("调整拼版水印位置", () =>
        {
            if (_watermarkSyncing) return;
            _workspace.EditWatermark(watermark =>
            {
                watermark.WidthPercent = WatermarkWidth.Value;
                watermark.TopXPercent = WatermarkTopX.Value;
                watermark.TopYPercent = WatermarkTopY.Value;
                watermark.BottomXPercent = WatermarkBottomX.Value;
                watermark.BottomYPercent = WatermarkBottomY.Value;
        });
        UpdateWatermarkPreview();
        UpdateCanvasWatermarkPreview();
        _watermarkSaveTimer.Stop();
        _watermarkSaveTimer.Start();
        });

    private void OnWatermarkPreviewSizeChanged(object sender, SizeChangedEventArgs args)
        => _faultBoundary.Run("调整拼版水印预览大小", UpdateWatermarkPreview);

    private void UpdateWatermarkPreview() => _faultBoundary.Run("更新拼版水印预览", UpdateWatermarkPreviewCore);

    private void UpdateWatermarkPreviewCore()
    {
        if (WatermarkPreviewImage is null || WatermarkSplitLine is null || WatermarkPreview is null) return;
        PhotoLayoutWatermark watermark = Watermark;
        double width = Math.Max(0, WatermarkPreview.ActualWidth);
        double height = Math.Max(0, WatermarkPreview.ActualHeight);
        WatermarkPreviewImage.Width = width;
        WatermarkPreviewImage.Height = height;
        WatermarkPreviewImage.Source = _watermarkBitmap;
        WatermarkSplitLine.Width = width;
        Canvas.SetLeft(WatermarkSplitLine, 0);
        Canvas.SetTop(WatermarkSplitLine, height * watermark.SplitRatio - WatermarkSplitLine.Height / 2);
        WatermarkSplitLine.Visibility = WatermarkPreviewImage.Source is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateCanvasWatermarkPreview();
    }

    private async Task RefreshWatermarkImageAsync()
    {
        long generation = _previewLoadGeneration;
        string path = Watermark.SourcePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            _watermarkBitmap = null;
            _watermarkPixelWidth = _watermarkPixelHeight = 0;
            UpdateWatermarkPreview();
            return;
        }

        try
        {
            (int width, int height) = await _workspace.ProbeImageAsync(path);
            StorageFile file = await StorageFile.GetFileFromPathAsync(path);
            using var stream = await file.OpenReadAsync();
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);
            if (generation != _previewLoadGeneration
                || !string.Equals(path, Watermark.SourcePath, StringComparison.OrdinalIgnoreCase)) return;
            _watermarkBitmap = bitmap;
            _watermarkPixelWidth = width;
            _watermarkPixelHeight = height;
            UpdateWatermarkPreview();
        }
        catch (Exception error)
        {
            if (generation != _previewLoadGeneration
                || !string.Equals(path, Watermark.SourcePath, StringComparison.OrdinalIgnoreCase)) return;
            _watermarkBitmap = null;
            _watermarkPixelWidth = _watermarkPixelHeight = 0;
            UpdateWatermarkPreview();
            ReportFailure("无法读取水印图片", error);
        }
    }

    private void UpdateCanvasWatermarkPreview()
        => _faultBoundary.Run("更新拼版水印画布", UpdateCanvasWatermarkPreviewCore);

    private void UpdateCanvasWatermarkPreviewCore()
    {
        PhotoLayoutWatermark watermark = Watermark;
        if (CanvasWatermarks is null || _watermarkBitmap is null || _watermarkPixelWidth <= 0 || _watermarkPixelHeight <= 0
            || _paper.Width <= 0 || _paper.Height <= 0)
        {
            if (CanvasWatermarks is not null) CanvasWatermarks.Visibility = Visibility.Collapsed;
            return;
        }

        if (!Equals(CanvasWatermarks.Width, _paper.Width)) CanvasWatermarks.Width = _paper.Width;
        if (!Equals(CanvasWatermarks.Height, _paper.Height)) CanvasWatermarks.Height = _paper.Height;
        SetCanvasPoint(CanvasWatermarks, Canvas.GetLeft(_paper), Canvas.GetTop(_paper));
        if (!ReferenceEquals(CanvasWatermarkTopImage.Source, _watermarkBitmap)) CanvasWatermarkTopImage.Source = _watermarkBitmap;
        if (!ReferenceEquals(CanvasWatermarkBottomImage.Source, _watermarkBitmap)) CanvasWatermarkBottomImage.Source = _watermarkBitmap;
        if (!Equals(CanvasWatermarkTopImage.Opacity, watermark.Opacity)) CanvasWatermarkTopImage.Opacity = watermark.Opacity;
        if (!Equals(CanvasWatermarkBottomImage.Opacity, watermark.Opacity)) CanvasWatermarkBottomImage.Opacity = watermark.Opacity;

        double scale = Math.Max(0.0001, _paper.Width * (watermark.WidthPercent / 100) / _watermarkPixelWidth);
        double totalHeight = _watermarkPixelHeight * scale;
        int splitPixel = Math.Clamp((int)Math.Round(_watermarkPixelHeight * watermark.SplitRatio), 1, _watermarkPixelHeight - 1);
        double markWidth = _watermarkPixelWidth * scale;
        double splitHeight = splitPixel * scale;
        double bottomHeight = (_watermarkPixelHeight - splitPixel) * scale;
        LayoutWatermarkPart(CanvasWatermarkTop, CanvasWatermarkTopImage, watermark.TopEnabled,
            0, markWidth, totalHeight, splitHeight, watermark.TopXPercent / 100, watermark.TopYPercent / 100);
        LayoutWatermarkPart(CanvasWatermarkBottom, CanvasWatermarkBottomImage, watermark.BottomEnabled,
            splitPixel, markWidth, totalHeight, bottomHeight, watermark.BottomXPercent / 100, watermark.BottomYPercent / 100);
        CanvasWatermarks.Visibility = watermark.TopEnabled || watermark.BottomEnabled
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LayoutWatermarkPart(Canvas host, Image image, bool enabled, int sourceY,
        double markWidth, double totalHeight, double markHeight, double x, double y)
    {
        host.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        if (!enabled) return;
        if (!Equals(host.Width, markWidth)) host.Width = markWidth;
        if (!Equals(host.Height, markHeight)) host.Height = markHeight;
        var clip = new Rect(0, 0, markWidth, markHeight);
        if (host.Clip is RectangleGeometry geometry)
        {
            if (geometry.Rect != clip) geometry.Rect = clip;
        }
        else host.Clip = new RectangleGeometry { Rect = clip };
        if (!Equals(image.Width, markWidth)) image.Width = markWidth;
        if (!Equals(image.Height, totalHeight)) image.Height = totalHeight;
        double imageTop = -sourceY * (markWidth / Math.Max(1, _watermarkPixelWidth));
        SetCanvasPoint(image, 0, imageTop);
        SetCanvasPoint(host,
            (CanvasWatermarks.Width - markWidth) * Math.Clamp(x, 0, 1),
            (CanvasWatermarks.Height - markHeight) * Math.Clamp(y, 0, 1));
    }

    private static void SetCanvasPoint(FrameworkElement element, double left, double top)
    {
        if (!Equals(Canvas.GetLeft(element), left)) Canvas.SetLeft(element, left);
        if (!Equals(Canvas.GetTop(element), top)) Canvas.SetTop(element, top);
    }

    private void OnWatermarkPreviewPressed(object sender, PointerRoutedEventArgs args)
        => _faultBoundary.Run("拖动拼版水印分割线", () =>
        {
            PhotoLayoutWatermark watermark = Watermark;
            if (_busy || !File.Exists(watermark.SourcePath) || WatermarkPreview.ActualHeight <= 0
                || !args.GetCurrentPoint(WatermarkPreview).Properties.IsLeftButtonPressed)
                return;
            Point point = args.GetCurrentPoint(WatermarkPreview).Position;
            if (Math.Abs(point.Y - WatermarkPreview.ActualHeight * watermark.SplitRatio) > 14) return;
            if (!WatermarkPreview.CapturePointer(args.Pointer)) return;
            _draggingWatermarkSplit = true;
            _watermarkSplitPointerId = args.Pointer.PointerId;
            UpdateWatermarkSplit(point.Y);
            args.Handled = true;
        });

    private void OnWatermarkPreviewMoved(object sender, PointerRoutedEventArgs args)
        => _faultBoundary.Run("拖动拼版水印分割线", () =>
        {
            if (!_draggingWatermarkSplit || args.Pointer.PointerId != _watermarkSplitPointerId) return;
            UpdateWatermarkSplit(args.GetCurrentPoint(WatermarkPreview).Position.Y);
            args.Handled = true;
        });

    private void OnWatermarkPreviewReleased(object sender, PointerRoutedEventArgs args)
        => _faultBoundary.Run("结束拼版水印分割线拖动", () =>
        {
            if (!_draggingWatermarkSplit || args.Pointer.PointerId != _watermarkSplitPointerId) return;
            _draggingWatermarkSplit = false;
            WatermarkPreview.ReleasePointerCapture(args.Pointer);
            SaveWatermarkState();
            args.Handled = true;
        });

    private void UpdateWatermarkSplit(double y)
    {
        double splitRatio = Math.Clamp(y / Math.Max(1, WatermarkPreview.ActualHeight), 0.05, 0.95);
        _workspace.EditWatermark(watermark => watermark.SplitRatio = splitRatio);
        double splitTop = WatermarkPreview.ActualHeight * splitRatio - WatermarkSplitLine.Height / 2;
        if (!Equals(Canvas.GetTop(WatermarkSplitLine), splitTop)) Canvas.SetTop(WatermarkSplitLine, splitTop);
        UpdateCanvasWatermarkPreview();
    }

    private string SnapshotPhotos() => _workspace.CaptureUndo();

    private void RecordUndo(string snapshot)
    {
        _workspace.RecordUndo(snapshot);
        UpdateUndoButtons();
    }

    private void UpdateUndoButtons()
    {
        UndoButton.IsEnabled = !_busy && _workspace.CanUndo;
        RedoButton.IsEnabled = !_busy && _workspace.CanRedo;
    }

    private void Undo() => ApplyHistory(true);
    private void Redo() => ApplyHistory(false);

    private void ApplyHistory(bool undo)
    {
        _faultBoundary.Run("无法恢复这一步操作", () =>
        {
            if (_busy || _drag is not null) return;
            if (!_workspace.ApplyHistory(undo)) return;
            _panPhotoId = null;
            _fit = true;
            RefreshScene();
            SaveState();
            _ = GuardAsync(LoadPreviewsAsync);
            Feedback.Text = undo ? "已撤销。" : "已重做。";
        });
    }

    private void OnUndo(object sender, RoutedEventArgs args) => Undo();
    private void OnRedo(object sender, RoutedEventArgs args) => Redo();

    private void OnPhotoPointerPressed(object sender, PointerRoutedEventArgs args)
        => _faultBoundary.Run("无法处理照片按下", () => HandlePhotoPointerPressed(sender, args));

    private void HandlePhotoPointerPressed(object sender, PointerRoutedEventArgs args)
    {
        if (_busy || _drag is not null || _spacePressed || sender is not Grid root) return;
        try
        {
            var point = args.GetCurrentPoint(LayoutCanvas);
            if (!point.Properties.IsLeftButtonPressed) return;
            Focus(FocusState.Programmatic);
            args.Handled = BeginPhotoDrag(root, args.Pointer.PointerId, point.Position,
                () => root.CapturePointer(args.Pointer), root.ReleasePointerCaptures);
        }
        catch (Exception error) { MediaTools.Core.Logging.AppLog.Warn("照片拼版", "无法开始拖动", error); }
    }

    private bool BeginPhotoDrag(Grid root, uint pointerId, Point start, Func<bool> capture, Action releaseCapture)
    {
        if (root.Tag is not Guid id || Photos.FirstOrDefault(item => item.Id == id) is not { } photo) return false;
        if (_panPhotoId != id) SetPanPhoto(null);
        DragKind kind = _panPhotoId == photo.Id ? DragKind.PanImage : DragKind.MovePhoto;
        string snapshot = SnapshotPhotos();
        if (!capture()) return false;
        _drag = new(root, pointerId, kind, start, photo, photo.ImageOffsetX, photo.ImageOffsetY, snapshot, releaseCapture);
        return true;
    }

    private void OnPhotoPointerMoved(object sender, PointerRoutedEventArgs args)
        => _faultBoundary.Run("无法处理照片拖动", () => HandlePhotoPointerMoved(args));

    private void HandlePhotoPointerMoved(PointerRoutedEventArgs args)
    {
        if (_drag is not { } drag || args.Pointer.PointerId != drag.PointerId) return;
        args.Handled = true;
        try { UpdateDrag(drag, args.GetCurrentPoint(LayoutCanvas).Position); }
        catch (Exception error)
        {
            CancelDrag();
            MediaTools.Core.Logging.AppLog.Warn("照片拼版", "拖动已取消", error);
        }
    }

    private void UpdateDrag(PhotoLayoutDragState drag, Point point)
    {
        double dx = point.X - drag.StartCanvas.X;
        double dy = point.Y - drag.StartCanvas.Y;
        if (!drag.Moved && Math.Abs(dx) + Math.Abs(dy) < 4) return;
        drag.Moved = true;
        if (drag.Kind == DragKind.PanCanvas)
        {
            CanvasScroll.ChangeView(CanvasScroll.HorizontalOffset - dx, CanvasScroll.VerticalOffset - dy, null, true);
            return;
        }
        if (drag.Photo is not { } photo) return;
        if (drag.Kind == DragKind.PanImage)
        {
            (double width, double height) = ImageSize(photo);
            double slackX = (width - photo.Width * _zoom) / 2;
            double slackY = (height - photo.Height * _zoom) / 2;
            _workspace.SetPhotoOffset(photo,
                slackX > 0 ? Math.Clamp(drag.StartX - dx / slackX, -1, 1) : 0,
                slackY > 0 ? Math.Clamp(drag.StartY - dy / slackY, -1, 1) : 0);
            RenderPhoto(photo);
            return;
        }

        // 拖动只移动预览，照片的坐标和顺序到松手才更新。
        drag.Source.Opacity = 0.65;
        Canvas.SetZIndex(drag.Source, 2);
        Canvas.SetLeft(drag.Source, (photo.X - _originX) * _zoom + dx);
        Canvas.SetTop(drag.Source, (photo.Y - _originY) * _zoom + dy);
        DropTarget? target = FindTarget(point);
        _insertionMarker.Visibility = target.HasValue ? Visibility.Visible : Visibility.Collapsed;
        if (target is not { } line) return;
        _insertionMarker.Width = line.HorizontalLine ? line.Length * _zoom : 4;
        _insertionMarker.Height = line.HorizontalLine ? 4 : line.Length * _zoom;
        Canvas.SetLeft(_insertionMarker, (line.Left - _originX) * _zoom - (line.HorizontalLine ? 0 : 2));
        Canvas.SetTop(_insertionMarker, (line.Top - _originY) * _zoom - (line.HorizontalLine ? 2 : 0));
    }

    private DropTarget? FindTarget(Point point)
    {
        double x = point.X / _zoom + _originX;
        double y = point.Y / _zoom + _originY;
        if (!(x >= 0 && y >= 0 && x <= _bounds.Width && y <= _bounds.Height)
            || point.X < CanvasScroll.HorizontalOffset || point.Y < CanvasScroll.VerticalOffset
            || point.X > CanvasScroll.HorizontalOffset + CanvasScroll.ActualWidth
            || point.Y > CanvasScroll.VerticalOffset + CanvasScroll.ActualHeight) return null;
        double nearest = double.PositiveInfinity;
        DropTarget? best = null;
        bool vertical = _layout.Mode == PhotoLayoutOrientation.Vertical;
        for (int i = 0; i < Photos.Count; i++)
        {
            IPhotoLayoutTile tile = Photos[i];
            double dx = Math.Max(0, Math.Abs(x - tile.CenterX) - tile.Width / 2);
            double dy = Math.Max(0, Math.Abs(y - tile.CenterY) - tile.Height / 2);
            double distance = dx * dx + dy * dy;
            if (distance >= nearest) continue;
            nearest = distance;
            bool after = vertical ? y >= tile.CenterY : x >= tile.CenterX;
            int slot = after ? i + 1 : i;
            best = vertical
                ? new(slot, tile.X, after ? tile.Y + tile.Height : tile.Y, tile.Width, true)
                : new(slot, after ? tile.X + tile.Width : tile.X, tile.Y, tile.Height, false);
            if (distance == 0) break;
        }
        return best;
    }

    private void OnPhotoPointerReleased(object sender, PointerRoutedEventArgs args)
        => _faultBoundary.Run("无法处理照片松手", () => HandlePhotoPointerReleased(args));

    private void HandlePhotoPointerReleased(PointerRoutedEventArgs args)
    {
        if (_drag is not { } drag || args.Pointer.PointerId != drag.PointerId) return;
        args.Handled = true;
        try { FinishDrag(args.GetCurrentPoint(LayoutCanvas).Position); }
        catch (Exception error)
        {
            CancelDrag();
            MediaTools.Core.Logging.AppLog.Warn("照片拼版", "松手时已取消拖动", error);
        }
    }

    private void OnPhotoPointerCaptureLost(object sender, PointerRoutedEventArgs args)
        => _faultBoundary.Run("无法清理照片拖动", () => CaptureLost(args.Pointer.PointerId));

    private void CaptureLost(uint pointerId)
    {
        if (_drag?.PointerId == pointerId) CancelDrag();
    }

    private void CancelDrag() => FinishDrag(null);

    private void FinishDrag(Point? release)
    {
        if (_drag is not { } drag) return;
        // 释放指针会同步触发 CaptureLost，先摘掉状态，避免重入提交。
        _drag = null;
        try
        {
            _insertionMarker.Visibility = Visibility.Collapsed;
            drag.Source.Opacity = 1;
            Canvas.SetZIndex(drag.Source, 0);
            if (!drag.Moved || drag.Photo is not { } photo) return;
            DropTarget? target = release is Point point ? FindTarget(point) : null;
            if (target is null)
            {
                _workspace.SetPhotoOffset(photo, drag.StartX, drag.StartY);
                RenderPhoto(photo);
                return;
            }
            if (drag.Kind == DragKind.MovePhoto && !_workspace.MovePhoto(photo, target.Value.Index))
            {
                RenderPhoto(photo);
                return;
            }
            RecordUndo(drag.StartSnapshot);
            RefreshScene();
            SaveState();
        }
        catch (Exception error)
        {
            Feedback.Text = "未能调整照片：" + error.Message;
            MediaTools.Core.Logging.AppLog.Warn("照片拼版", Feedback.Text, error);
        }
        finally
        {
            try { drag.ReleaseCapture(); }
            catch (Exception error) { MediaTools.Core.Logging.AppLog.Warn("照片拼版", "指针已失去捕获", error); }
        }
    }

    private void OnCanvasPointerPressed(object sender, PointerRoutedEventArgs args)
        => _faultBoundary.Run("无法处理拼版画布按下", () => HandleCanvasPointerPressed(args));

    private void HandleCanvasPointerPressed(PointerRoutedEventArgs args)
    {
        if (_busy || _drag is not null) return;
        SetPanPhoto(null);
        if (!_spacePressed || !args.GetCurrentPoint(LayoutCanvas).Properties.IsLeftButtonPressed) return;
        if (!LayoutCanvas.CapturePointer(args.Pointer)) return;
        _drag = new(LayoutCanvas, args.Pointer.PointerId, DragKind.PanCanvas, args.GetCurrentPoint(LayoutCanvas).Position,
            null, CanvasScroll.HorizontalOffset, CanvasScroll.VerticalOffset, string.Empty, LayoutCanvas.ReleasePointerCaptures);
        args.Handled = true;
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs args)
        => _faultBoundary.Run("无法处理拼版键盘输入", () => HandleKeyDown(args));

    private void HandleKeyDown(KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Escape)
        {
            EscapeDrag();
            args.Handled = true;
            return;
        }
        if (args.Key == VirtualKey.Control) _controlPressed = true;
        if (_controlPressed && args.Key == VirtualKey.Z)
        {
            Undo();
            args.Handled = true;
            return;
        }
        if (_controlPressed && args.Key == VirtualKey.Y)
        {
            Redo();
            args.Handled = true;
            return;
        }
        if (args.Key == VirtualKey.Space) { _spacePressed = true; args.Handled = true; }
    }

    private void EscapeDrag()
    {
        CancelDrag();
        SetPanPhoto(null);
    }

    private void OnKeyUp(object sender, KeyRoutedEventArgs args)
        => _faultBoundary.Run("无法处理拼版键盘输入", () => HandleKeyUp(args));

    private void HandleKeyUp(KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Control) _controlPressed = false;
        if (args.Key == VirtualKey.Space) { _spacePressed = false; args.Handled = true; }
    }

    private void OnCanvasWheel(object sender, PointerRoutedEventArgs args)
        => _faultBoundary.Run("无法处理拼版画布滚轮", () => HandleCanvasWheel(args));

    private void HandleCanvasWheel(PointerRoutedEventArgs args)
    {
        if (args.Handled) return;
        if (_busy || _drag is not null) return;
        var point = args.GetCurrentPoint(CanvasScroll);
        int delta = point.Properties.MouseWheelDelta;
        if (delta == 0) return;
        Point canvasPoint = args.GetCurrentPoint(LayoutCanvas).Position;
        // 普通滚轮与 Ctrl+滚轮共用同一套以鼠标为锚点的缩放路径，避免只缩放不平移导致向左上漂移。
        ZoomCanvasAt(_zoom * Math.Pow(1.1, delta / 120.0), canvasPoint);
        args.Handled = true;
    }

    private void ZoomCanvasAt(double targetZoom, Point canvasPoint)
    {
        double oldZoom = _zoom;
        double oldLeft = Canvas.GetLeft(_paper);
        double oldTop = Canvas.GetTop(_paper);
        if (!double.IsFinite(oldLeft)) oldLeft = 0;
        if (!double.IsFinite(oldTop)) oldTop = 0;
        double oldScrollX = CanvasScroll.HorizontalOffset;
        double oldScrollY = CanvasScroll.VerticalOffset;
        double worldX = (canvasPoint.X - oldLeft) / Math.Max(1e-9, oldZoom);
        double worldY = (canvasPoint.Y - oldTop) / Math.Max(1e-9, oldZoom);
        SetZoom(targetZoom);
        if (oldZoom == _zoom) return;
        CanvasScroll.UpdateLayout();
        double newLeft = Canvas.GetLeft(_paper);
        double newTop = Canvas.GetTop(_paper);
        double targetOffsetX = oldScrollX + (newLeft + worldX * _zoom - canvasPoint.X);
        double targetOffsetY = oldScrollY + (newTop + worldY * _zoom - canvasPoint.Y);
        double maxOffsetX = Math.Max(0, CanvasScroll.ScrollableWidth);
        double maxOffsetY = Math.Max(0, CanvasScroll.ScrollableHeight);
        CanvasScroll.ChangeView(Math.Clamp(targetOffsetX, 0, maxOffsetX), Math.Clamp(targetOffsetY, 0, maxOffsetY), null, true);
    }

    private void OnPhotoDoubleTapped(object sender, DoubleTappedRoutedEventArgs args)
        => _faultBoundary.Run("无法切换照片取景", () => HandlePhotoDoubleTap(sender, args));

    private void HandlePhotoDoubleTap(object sender, DoubleTappedRoutedEventArgs args)
    {
        if (_busy || _layout.Mode != PhotoLayoutOrientation.Grid || sender is not Grid { Tag: Guid id }) return;
        SetPanPhoto(_panPhotoId == id ? null : id);
        args.Handled = true;
    }

    private void SetPanPhoto(Guid? id)
    {
        if (_panPhotoId == id) return;
        _panPhotoId = id;
        foreach (IPhotoLayoutTile photo in Photos) RenderPhoto(photo);
        UpdateStatus();
    }

    private void OnPhotoWheel(object sender, PointerRoutedEventArgs args)
        => _faultBoundary.Run("无法处理照片滚轮", () => HandlePhotoWheel(sender, args));

    private void HandlePhotoWheel(object sender, PointerRoutedEventArgs args)
    {
        if (_busy || _drag is not null || _layout.Mode != PhotoLayoutOrientation.Grid || sender is not Grid { Tag: Guid id } root) return;
        bool control = _controlPressed
            || (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & CoreVirtualKeyStates.Down) != 0;
        if (control)
        {
            OnCanvasWheel(sender, args);
            return;
        }
        if (Photos.FirstOrDefault(item => item.Id == id) is not { } photo) return;
        var point = args.GetCurrentPoint(root);
        int delta = point.Properties.MouseWheelDelta;
        if (delta == 0) return;
        ZoomPhoto(photo, point.Position, delta);
        args.Handled = true;
    }

    private void ZoomPhoto(IPhotoLayoutTile photo, Point cursor, int delta)
    {
        double previous = Math.Clamp(photo.ImageScale, 1, 6);
        double scale = Math.Clamp(previous * Math.Pow(1.1, delta / 120.0), 1, 6);
        if (previous == scale) return;
        string undoSnapshot = SnapshotPhotos();
        (double width, double height) = ImageSize(photo);
        double offsetX = Offset(photo.ImageOffsetX, width, photo.Width * _zoom, cursor.X);
        double offsetY = Offset(photo.ImageOffsetY, height, photo.Height * _zoom, cursor.Y);
        if (!_workspace.SetPhotoCrop(photo, scale, offsetX, offsetY)) return;
        RecordUndo(undoSnapshot);
        RenderPhoto(photo);
        SaveState();

        double Offset(double offset, double oldSize, double frame, double mouse)
        {
            double factor = scale / previous;
            double room = oldSize * factor - frame;
            if (room < 0.001) return 0;
            return Math.Clamp(((oldSize - frame) * offset * factor + (2 * mouse - frame) * (factor - 1)) / room, -1, 1);
        }
    }

    private (double Width, double Height) ImageSize(IPhotoLayoutTile photo)
    {
        double fit = Math.Max(photo.Width / photo.PixelWidth, photo.Height / photo.PixelHeight);
        double scale = fit * (_layout.Mode == PhotoLayoutOrientation.Grid ? Math.Clamp(photo.ImageScale, 1, 6) : 1) * _zoom;
        return (photo.PixelWidth * scale, photo.PixelHeight * scale);
    }

    private void OnZoomIn(object sender, RoutedEventArgs args)
        => _faultBoundary.Run("无法放大画布", () => SetZoom(_zoom * 1.15));
    private void OnZoomOut(object sender, RoutedEventArgs args)
        => _faultBoundary.Run("无法缩小画布", () => SetZoom(_zoom / 1.15));

    private void SetZoom(double zoom)
    {
        if (_drag is not null) return;
        _fit = false;
        _zoom = Math.Clamp(zoom, 1e-9, Math.Max(1e-9, Math.Min(4, 1000000 / Math.Max(_bounds.Width, _bounds.Height))));
        UpdateCanvasGeometry();
    }

    private void OnFit(object sender, RoutedEventArgs args)
        => _faultBoundary.Run("无法适应拼版视口", FitCanvas);

    private void FitCanvas()
    {
        if (_drag is not null) return;
        _fit = true;
        UpdateCanvasGeometry();
    }

    private async void OnClear(object sender, RoutedEventArgs args) => await GuardAsync(ConfirmClearAsync);

    private async Task ConfirmClearAsync()
    {
        if (_busy || _drag is not null || Photos.Count == 0) return;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            Title = "清空照片拼版",
            Content = $"移出全部 {AllPhotos.Count()} 张照片，原图会保留。",
            PrimaryButtonText = "清空画布",
            CloseButtonText = "取消"
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        if (_busy || _drag is not null) return;
        _workspace.Clear();
        _panPhotoId = null;
        RefreshScene();
        SaveState();
        Feedback.Text = "画布已清空。";
    }

    private async void OnExport(object sender, RoutedEventArgs args) => await GuardAsync(ExportAsync);

    private async Task ExportAsync()
    {
        if (_busy || _drag is not null || Photos.Count == 0) return;
        string? outputDirectory = CurrentOutputDirectory();
        if (string.IsNullOrWhiteSpace(outputDirectory)
            || AppPaths.IsTestIsolationEnabled && !AppPaths.IsPathWithinTestRoot(outputDirectory))
        {
            Feedback.Text = "请选择可用的导出目录。";
            return;
        }
        PhotoLayoutExportBatch batch = _workspace.PrepareExport();
        if (batch.Count == 0) return;
        SetBusy(true);
        try
        {
            using var task = Shell?.Tasks.Begin("photolayout", "导出照片拼版");
            PhotoLayoutExportCallbacks callbacks = new(
                message => Feedback.Text = message,
                (percent, message) => task?.Report(percent, message),
                async error =>
                {
                    var dialog = new ContentDialog
                    {
                        XamlRoot = XamlRoot,
                        RequestedTheme = ActualTheme,
                        Title = "PNG 超过文件大小上限",
                        Content = $"{error.Message}可改用 JPG 重试，或取消后调低成品宽度；本批不会留下超限文件。",
                        PrimaryButtonText = "改用 JPG 重试",
                        SecondaryButtonText = "取消并调低宽度",
                        CloseButtonText = "暂不导出"
                    };
                    ContentDialogResult choice = await dialog.ShowAsync();
                    return choice == ContentDialogResult.Primary ? PhotoLayoutPngChoice.UseJpeg
                        : choice == ContentDialogResult.Secondary ? PhotoLayoutPngChoice.ReduceWidth
                        : PhotoLayoutPngChoice.Cancel;
                },
                () =>
                {
                    _workspace.EditExportSettings(settings => settings.Format = PhotoLayoutExportFormat.Jpeg);
                    try
                    {
                        _exportSettingsSyncing = true;
                        ExportFormat.SelectedItem = ((ExportFormatEntry[])ExportFormat.ItemsSource)
                            .First(entry => entry.Format == PhotoLayoutExportFormat.Jpeg);
                    }
                    finally
                    {
                        _exportSettingsSyncing = false;
                    }
                    SaveExportSettings();
                    UpdateExportSettingsPresentation();
                })
            {
                Committed = generated =>
                {
                    Shell?.ShowToast("拼接图导出完成。", ToastSeverity.Success);
                    if (ExportSettings.OpenOutputFolder && generated.Count > 0
                        && _outputFolders.Reveal(generated[0]) is string error)
                        Feedback.Text += " 输出文件夹未能打开：" + error;
                },
                AppendFeedback = suffix => Feedback.Text += suffix
            };
            await _workspace.ExportAsync(outputDirectory, batch, callbacks, task?.Shutdown ?? CancellationToken.None);
        }
        finally { SetBusy(false); }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        Root.IsHitTestVisible = !busy;
        UpdateStatus();
    }

    private Brush Brush(string key) => Application.Current.Resources[key] as Brush
        ?? throw new InvalidOperationException("界面主题资源缺失：" + key);

}
