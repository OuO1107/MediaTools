#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core;
using MediaTools.Services.PhotoLayout;
using MediaTools.Services.Watermark;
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
        foreach (string extension in ImageExtensions) picker.FileTypeFilter.Add(extension);
        return picker;
    }

    private FolderPicker PhotoFolderPicker() => new(XamlRoot.ContentIslandEnvironment.AppWindowId);
    private const int PreviewWidth = 1600;
    private static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".bmp", ".tif", ".tiff", ".webp", ".heic", ".heif"];
    private static readonly Regex NaturalParts = new(@"(\d+)", RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private const int MaximumHistoryItems = 80;
    private readonly List<PhotoLayoutPhoto> _landscape = [];
    private readonly List<PhotoLayoutPhoto> _portrait = [];
    private List<PhotoLayoutPhoto> Photos => _layout.Portrait ? _portrait : _landscape;
    private IEnumerable<PhotoLayoutPhoto> AllPhotos => _landscape.Concat(_portrait);
    private bool HasBoth => _landscape.Count > 0 && _portrait.Count > 0;
    private readonly Dictionary<Guid, PhotoVisual> _visuals = [];
    private readonly Border _paper = new() { IsHitTestVisible = false };
    private readonly Border _insertionMarker = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly record struct LayoutState(PhotoLayoutOrientation Mode, bool Portrait, int Gap, int Rows, int Columns);
    private sealed record Snapshot(LayoutState Layout, PhotoLayoutPhoto[] Photos);
    private readonly List<string> _undoHistory = [];
    private readonly List<string> _redoHistory = [];
    private readonly List<WatermarkSourceEntry> _watermarkSources = [];
    private readonly WicPhotoLayoutExporter _exporter = new();
    private readonly string _statePath = Path.Combine(AppPaths.AppFolder, "photo-layout.json");
    private readonly string _watermarkStatePath = Path.Combine(AppPaths.AppFolder, "photo-layout-watermark.json");
    private readonly string _exportSettingsPath = Path.Combine(AppPaths.AppFolder, "photo-layout-export-settings.json");
    private readonly string _orientationStatePath = Path.Combine(AppPaths.AppFolder, "photo-layout-orientation.json");
    private readonly PhotoLayoutWatermark _watermark;
    private PhotoLayoutExportSettings _exportSettings = new();
    private LayoutState _layout;
    private PhotoLayoutOptions Options => new(_layout.Mode, _exportSettings.OutputWidth, _layout.Gap, _layout.Rows, _layout.Columns);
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

    private enum DragKind { MovePhoto, PanImage, PanCanvas }
    private enum ImportChoice { Cancel, Landscape, Portrait, Both }
    private sealed record WatermarkSourceEntry(string Label, string Path, double Opacity);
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
        PhotoLayoutPhoto? Photo, double StartX, double StartY, string StartSnapshot, Action ReleaseCapture)
    {
        internal bool Moved { get; set; }
    }

    private readonly record struct DropTarget(int Index, double Left, double Top, double Length, bool HorizontalLine);

    public PhotoLayoutPage()
    {
        _watermark = LoadWatermarkState();
        _exportSettings = LoadExportSettings();
        _exportSettingsSyncing = true;
        InitializeComponent();
        UiErrorBlackBox.Attach(this, "照片拼版");
        _watermarkSaveTimer = this.DispatcherQueue.CreateTimer();
        _watermarkSaveTimer.Interval = TimeSpan.FromMilliseconds(250);
        _watermarkSaveTimer.IsRepeating = false;
        _watermarkSaveTimer.Tick += (_, _) => SaveWatermarkState();
        Loaded += OnPageLoaded;
        Unloaded += (_, _) =>
        {
            CancelDrag();
            if (_watermarkSaveTimer.IsRunning) SaveWatermarkState();
        };
        AddHandler(UIElement.DragOverEvent, new DragEventHandler(OnDragOver), true);
        AddHandler(UIElement.DropEvent, new DragEventHandler(OnDrop), true);
        LayoutCanvas.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(OnCanvasWheel), true);
        Root.SizeChanged += OnRootSizeChanged;
        NavigationCacheMode = NavigationCacheMode.Required;
        _layout = LoadLayoutState();
        SetPhotos(LoadState());
        LoadExportSettingsControls();
        LoadWatermarkSources();
        WatermarkPreview.SizeChanged += OnWatermarkPreviewSizeChanged;
        CanvasScroll.SizeChanged += OnViewportSizeChanged;
        ActualThemeChanged += (_, _) => RefreshScene();
        RefreshScene();
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs args)
    {
        if (!_watermarkControlsInitialized) InitializeWatermarkControls();
        await GuardAsync(LoadPageAsync);
    }

    private void InitializeWatermarkControls()
    {
        _watermarkControlsInitialized = true;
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
        _watermarkSyncing = false;
        LoadWatermarkControls();
    }

    protected override void OnNavigatedTo(NavigationEventArgs args)
    {
        base.OnNavigatedTo(args);
        _pendingImport = args.Parameter as string[];
        if (IsLoaded) _ = GuardAsync(LoadPageAsync);
    }

    private async Task LoadPageAsync()
    {
        string[]? paths = _pendingImport;
        _pendingImport = null;
        if (IsVerificationRun)
        {
            await VerifyPhotoLayoutAsync();
            return;
        }
        if (paths is { Length: > 0 }) await ImportPathsAsync(paths);
        else if (AppPaths.IsTestIsolationEnabled && Photos.Count == 0 && TestPhotoFixture() is string fixture)
            await ImportPathsAsync([fixture]);
        await LoadPreviewsAsync();
        int missing = AllPhotos.Count(photo => !File.Exists(photo.SourcePath));
        if (missing > 0) Feedback.Text = $"有 {missing} 张原图找不到了，点击照片可重新定位。";
    }

    private async Task GuardAsync(Func<Task> action, string failure = "操作未完成")
    {
        try { await action(); }
        catch (Exception error) { ReportFailure(failure, error); }
    }

    private void ReportFailure(string message, Exception? error = null)
    {
        Feedback.Text = error is null ? message : $"{message}：{error.Message}";
        Shell?.ShowToast(message, ToastSeverity.Warning, error?.Message ?? string.Empty);
        if (error is not null) MediaTools.Core.Logging.AppLog.Warn("照片拼版", Feedback.Text, error);
    }

    private static List<PhotoLayoutPhoto> LoadState()
    {
        string path = Path.Combine(AppPaths.AppFolder, "photo-layout.json");
        if (!File.Exists(path)) return [];
        try
        {
            return PhotoLayoutJsonStore.Load<List<PhotoLayoutPhoto>>(path, 32 * 1024 * 1024, JsonOptions)?
                .Where(photo => photo is not null && photo.Id != Guid.Empty && !string.IsNullOrWhiteSpace(photo.SourcePath)
                    && photo.PixelWidth > 0 && photo.PixelHeight > 0)
                .DistinctBy(photo => photo.Id).ToList() ?? [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            MediaTools.Core.Logging.AppLog.Warn("照片拼版", "画布状态读取失败：" + error.Message);
            return [];
        }
    }

    private static bool IsPortrait(PhotoLayoutPhoto photo) => photo.PixelHeight > photo.PixelWidth;

    private void SetPhotos(IEnumerable<PhotoLayoutPhoto> photos)
    {
        _landscape.Clear();
        _portrait.Clear();
        foreach (PhotoLayoutPhoto photo in photos)
            (IsPortrait(photo) ? _portrait : _landscape).Add(photo);
        if (!HasBoth) _layout = _layout with { Portrait = _portrait.Count > 0 };
        _panPhotoId = null;
    }

    private LayoutState LoadLayoutState()
    {
        if (!File.Exists(_orientationStatePath)) return default;
        try
        {
            JsonElement value = PhotoLayoutJsonStore.Load<JsonElement>(_orientationStatePath, 1024, JsonOptions);
            // 旧版方向文件只有一个枚举值，照片仍沿用原来的列表格式。
            LayoutState saved = value.ValueKind == JsonValueKind.Number
                ? new(value.Deserialize<PhotoLayoutOrientation>(), false, 0, 0, 0)
                : value.Deserialize<LayoutState>();
            return new(Enum.IsDefined(saved.Mode) ? saved.Mode : PhotoLayoutOrientation.Horizontal, saved.Portrait,
                Math.Clamp(saved.Gap, 0, 1000), Math.Clamp(saved.Rows, 0, 2000), Math.Clamp(saved.Columns, 0, 2000));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            MediaTools.Core.Logging.AppLog.Warn("照片拼版", "拼版设置读取失败：" + error.Message);
            return default;
        }
    }

    private static PhotoLayoutWatermark LoadWatermarkState()
    {
        string path = Path.Combine(AppPaths.AppFolder, "photo-layout-watermark.json");
        if (!File.Exists(path)) return new();
        try
        {
            PhotoLayoutWatermark settings = PhotoLayoutJsonStore.Load<PhotoLayoutWatermark>(path, 1024 * 1024, JsonOptions) ?? new();
            settings.Normalize();
            return settings;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            MediaTools.Core.Logging.AppLog.Warn("照片拼版", "水印设置读取失败：" + error.Message);
            return new();
        }
    }

    private PhotoLayoutExportSettings LoadExportSettings()
    {
        if (!File.Exists(_exportSettingsPath)) return new() { OpenOutputFolder = true };
        try
        {
            PhotoLayoutExportSettings settings = PhotoLayoutJsonStore.Load<PhotoLayoutExportSettings>(
                _exportSettingsPath, 1024 * 1024, JsonOptions) ?? new();
            settings.Normalize();
            return settings;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            MediaTools.Core.Logging.AppLog.Warn("照片拼版", "导出设置读取失败：" + error.Message);
            return new();
        }
    }

    private void SaveExportSettings()
    {
        try
        {
            _exportSettings.Normalize();
            if (AppPaths.IsTestIsolationEnabled && !AppPaths.IsPathWithinTestRoot(_exportSettingsPath))
                throw new IOException("测试隔离模式禁止写入测试目录外的导出设置。");
            PhotoLayoutJsonStore.SaveAtomic(_exportSettingsPath, _exportSettings, JsonOptions);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            Feedback.Text = "导出设置未能自动保存：" + error.Message;
            Shell?.ShowToast("拼版导出设置未能保存。", ToastSeverity.Error, error.Message);
        }
    }

    private void LoadExportSettingsControls()
    {
        _exportSettingsSyncing = true;
        ExportFormat.ItemsSource = new[]
        {
            new ExportFormatEntry("JPG", PhotoLayoutExportFormat.Jpeg),
            new ExportFormatEntry("PNG", PhotoLayoutExportFormat.Png)
        };
        ExportFormat.DisplayMemberPath = nameof(ExportFormatEntry.Label);
        ExportFormat.SelectedItem = ((ExportFormatEntry[])ExportFormat.ItemsSource)
            .First(entry => entry.Format == _exportSettings.Format);
        MaximumFileSize.Value = _exportSettings.MaximumFileSizeMegabytes;
        ExportPpi.Value = _exportSettings.Ppi;
        ExportWidth.Value = _exportSettings.OutputWidth;
        TransparentBackgroundCheck.IsChecked = _exportSettings.TransparentBackground;
        OpenOutputFolderCheck.IsChecked = _exportSettings.OpenOutputFolder;
        _exportSettingsSyncing = false;
        UpdateExportSettingsPresentation();
    }

    private void UpdateExportSettingsPresentation()
    {
        if (ExportSummary is null) return;
        string format = _exportSettings.Format == PhotoLayoutExportFormat.Png ? "PNG" : "JPG";
        string width = _exportSettings.OutputWidth == 0 ? "原图宽度" : $"宽 {_exportSettings.OutputWidth}px";
        ExportSummary.Text = $"{format} · {width} · 单张上限 {_exportSettings.MaximumFileSizeMegabytes:0.##}MB";
        TransparentBackgroundCheck.IsEnabled = _exportSettings.Format == PhotoLayoutExportFormat.Png && !_busy;
        string colorLabel = _exportSettings.BackgroundColorHex == "#000000" ? "黑色" : _exportSettings.BackgroundColorHex;
        BackgroundColorButton.Content = $"背景颜色  {colorLabel}";
        _paper.Background = new SolidColorBrush(_exportSettings.Format == PhotoLayoutExportFormat.Png && _exportSettings.TransparentBackground
            ? global::Microsoft.UI.Colors.Transparent : ParseBackgroundColor(_exportSettings.BackgroundColorHex));
        string? outputDirectory = CurrentOutputDirectory();
        OutputDirectoryText.Text = outputDirectory is null ? "导入后自动设为“拼版输出”" : outputDirectory;
        ToolTipService.SetToolTip(OutputDirectoryText, outputDirectory);
        CopyOutputPathButton.IsEnabled = !string.IsNullOrWhiteSpace(outputDirectory);
        ChooseOutputFolderButton.IsEnabled = !_busy;
        UpdateImportDirectoryPresentation();
        UpdatePrintSizeHint();
    }

    private string? CurrentImportDirectorySummary(out string fullTooltip)
    {
        string[] dirs = AllPhotos
            .Select(photo => Path.GetDirectoryName(photo.SourcePath) ?? string.Empty)
            .Where(dir => !string.IsNullOrWhiteSpace(dir))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (dirs.Length == 0)
        {
            fullTooltip = string.Empty;
            return null;
        }
        fullTooltip = string.Join(Environment.NewLine, dirs);
        return dirs.Length == 1 ? dirs[0] : $"{dirs[0]} 等 {dirs.Length} 个目录";
    }

    private void UpdateImportDirectoryPresentation()
    {
        if (ImportDirectoryText is null) return;
        string? summary = CurrentImportDirectorySummary(out string tooltip);
        ImportDirectoryText.Text = summary ?? "尚未导入";
        ToolTipService.SetToolTip(ImportDirectoryText, string.IsNullOrWhiteSpace(tooltip) ? null : tooltip);
        CopyImportPathButton.IsEnabled = !string.IsNullOrWhiteSpace(summary);
    }

    private void OnCopyImportPath(object sender, RoutedEventArgs args)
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
    {
        string? outputDirectory = CurrentOutputDirectory();
        if (string.IsNullOrWhiteSpace(outputDirectory)) return;
        var package = new DataPackage();
        package.SetText(outputDirectory);
        Clipboard.SetContent(package);
        Shell?.ShowToast("已复制导出路径");
    }

    private string? CurrentOutputDirectory()
    {
        if (!string.IsNullOrWhiteSpace(_exportSettings.OutputDirectory)) return _exportSettings.OutputDirectory;
        string? source = AllPhotos.FirstOrDefault()?.SourcePath;
        return string.IsNullOrWhiteSpace(source) ? null
            : Path.Combine(Path.GetDirectoryName(source) ?? string.Empty, "拼版输出");
    }

    private void OnExportFormatChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_exportSettingsSyncing || ExportFormat.SelectedItem is not ExportFormatEntry entry) return;
        _exportSettings.Format = entry.Format;
        SaveExportSettings();
        UpdateExportSettingsPresentation();
    }

    private void OnExportNumberChanged(object sender, NumberBoxValueChangedEventArgs args)
    {
        if (_exportSettingsSyncing || !double.IsFinite(args.NewValue)) return;
        if (ReferenceEquals(sender, MaximumFileSize)) _exportSettings.MaximumFileSizeMegabytes = args.NewValue;
        else if (ReferenceEquals(sender, ExportPpi)) _exportSettings.Ppi = (int)Math.Round(args.NewValue);
        else if (ReferenceEquals(sender, ExportWidth)) _exportSettings.OutputWidth = (int)Math.Round(args.NewValue);
        else return;
        SaveExportSettings();
        if (ReferenceEquals(sender, ExportWidth)) RefreshScene();
        else UpdateExportSettingsPresentation();
    }

    private void OnTransparentBackgroundChanged(object sender, RoutedEventArgs args)
    {
        if (_exportSettingsSyncing) return;
        _exportSettings.TransparentBackground = TransparentBackgroundCheck.IsChecked == true;
        SaveExportSettings();
        UpdateExportSettingsPresentation();
    }

    private void OnOpenOutputFolderChanged(object sender, RoutedEventArgs args)
    {
        if (_exportSettingsSyncing) return;
        _exportSettings.OpenOutputFolder = OpenOutputFolderCheck.IsChecked == true;
        SaveExportSettings();
    }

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
        _exportSettings.OutputDirectory = Path.GetFullPath(folder.Path);
        SaveExportSettings();
        UpdateExportSettingsPresentation();
    }

    private async void OnChooseBackgroundColor(object sender, RoutedEventArgs args) => await GuardAsync(ChooseBackgroundAsync);

    private async Task ChooseBackgroundAsync()
    {
        if (_busy) return;
        ColorPicker picker = new() { Color = ParseBackgroundColor(_exportSettings.BackgroundColorHex) };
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
        _exportSettings.BackgroundColorHex = $"#{picker.Color.R:X2}{picker.Color.G:X2}{picker.Color.B:X2}";
        SaveExportSettings();
        UpdateExportSettingsPresentation();
    }

    private static global::Windows.UI.Color ParseBackgroundColor(string value) => new()
    {
        A = 255,
        R = Convert.ToByte(value.Substring(1, 2), 16),
        G = Convert.ToByte(value.Substring(3, 2), 16),
        B = Convert.ToByte(value.Substring(5, 2), 16)
    };

    private async void OnRelinkPhoto(object sender, RoutedEventArgs args)
    {
        if (_busy || _drag is not null || sender is not Button { Tag: Guid id }) return;
        if (Photos.FirstOrDefault(item => item.Id == id) is { } photo)
            await GuardAsync(() => RelinkAsync(photo), "无法重新定位原图");
    }

    private async Task RelinkAsync(PhotoLayoutPhoto photo)
    {
        var file = await PhotoPicker().PickSingleFileAsync();
        if (file is null) return;
        if (AppPaths.IsTestIsolationEnabled && !AppPaths.IsPathWithinTestRoot(file.Path))
        {
            ReportFailure("隔离模式未接收测试目录外的照片。");
            return;
        }
        (int width, int height) = await WicImageProbe.ReadAsync(file.Path, default);
        if ((height > width) != IsPortrait(photo))
        {
            Feedback.Text = "请选择与原照片方向相同的文件，或从导入照片添加到另一组。";
            return;
        }
        RecordUndo(SnapshotPhotos());
        photo.SourcePath = Path.GetFullPath(file.Path);
        photo.PixelWidth = width;
        photo.PixelHeight = height;
        if (_visuals.Remove(photo.Id, out var old)) LayoutCanvas.Children.Remove(old.Root);
        RefreshScene();
        SaveState();
        await LoadPreviewsAsync();
        Feedback.Text = $"已重新定位 {Path.GetFileName(file.Path)}。";
    }

    private void UpdatePrintSizeHint()
    {
        if (Photos.Count == 0)
        {
            PrintSizeHint.Text = string.Empty;
            return;
        }
        double naturalWidth = _bounds.Width;
        double naturalHeight = _bounds.Height;
        double scale = 1;
        double maxScale = Math.Min(16000 / naturalWidth, 16000 / naturalHeight);
        maxScale = Math.Min(maxScale, Math.Sqrt(40_000_000 / (naturalWidth * naturalHeight)));
        scale = Math.Min(scale, maxScale);
        int width = Math.Max(1, (int)Math.Round(naturalWidth * scale));
        int height = Math.Max(1, (int)Math.Round(naturalHeight * scale));
        PrintSizeHint.Text = $"预计 {width} × {height} px · {width / (double)_exportSettings.Ppi:0.##} × {height / (double)_exportSettings.Ppi:0.##} 英寸";
    }

    private void LoadWatermarkSources()
    {
        _watermarkSyncing = true;
        _watermarkSources.Clear();
        WatermarkOptions options = ((App)Application.Current).Settings.Snapshot.Watermark;
        foreach (WatermarkPreset preset in options.Presets)
        {
            AddWatermarkSource(preset, false);
            AddWatermarkSource(preset, true);
        }
        if (!string.IsNullOrWhiteSpace(_watermark.SourcePath) && File.Exists(_watermark.SourcePath)
            && !_watermarkSources.Any(source => string.Equals(source.Path, _watermark.SourcePath, StringComparison.OrdinalIgnoreCase)))
            _watermarkSources.Add(new("导入水印 · " + Path.GetFileName(_watermark.SourcePath), _watermark.SourcePath, _watermark.Opacity));

        WatermarkSources.ItemsSource = _watermarkSources;
        WatermarkSourceEntry? selected = _watermarkSources.FirstOrDefault(source =>
            string.Equals(source.Path, _watermark.SourcePath, StringComparison.OrdinalIgnoreCase));
        WatermarkSources.SelectedItem = selected;
        _watermarkSyncing = false;
    }

    private void AddWatermarkSource(WatermarkPreset preset, bool portrait)
    {
        string path = WatermarkPresetStore.FilePath(preset, portrait);
        if (path.Length == 0 || !File.Exists(path)) return;
        string orientation = portrait ? "竖版" : "横版";
        _watermarkSources.Add(new(preset.Name + " · " + orientation, path, preset.Opacity));
    }

    private void LoadWatermarkControls()
    {
        _watermark.Normalize();
        _watermarkSyncing = true;
        WatermarkTopEnabled.IsChecked = _watermark.TopEnabled;
        WatermarkBottomEnabled.IsChecked = _watermark.BottomEnabled;
        WatermarkWidth.Value = _watermark.WidthPercent;
        WatermarkTopX.Value = _watermark.TopXPercent;
        WatermarkTopY.Value = _watermark.TopYPercent;
        WatermarkBottomX.Value = _watermark.BottomXPercent;
        WatermarkBottomY.Value = _watermark.BottomYPercent;
        _watermarkSyncing = false;
        UpdateWatermarkPreview();
        UpdateWatermarkSourceAvailability();
        _ = RefreshWatermarkImageAsync();
    }

    private void SaveWatermarkState()
    {
        try
        {
            _watermark.Normalize();
            if (AppPaths.IsTestIsolationEnabled && !AppPaths.IsPathWithinTestRoot(_watermarkStatePath))
                throw new IOException("测试隔离模式禁止写入测试目录外的水印设置。");
            PhotoLayoutJsonStore.SaveAtomic(_watermarkStatePath, _watermark, JsonOptions);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            Feedback.Text = "水印设置未能自动保存：" + error.Message;
            Shell?.ShowToast("拼版水印设置未能保存。", ToastSeverity.Error, error.Message);
        }
    }

    private void SaveState()
    {
        try
        {
            if (AppPaths.IsTestIsolationEnabled && !AppPaths.IsPathWithinTestRoot(_statePath))
                throw new IOException("测试隔离模式禁止写入测试目录外的拼版状态。");
            PhotoLayoutJsonStore.SaveAtomic(_statePath, AllPhotos.ToArray(), JsonOptions);
            PhotoLayoutJsonStore.SaveAtomic(_orientationStatePath, _layout, JsonOptions);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            Feedback.Text = "画布未能自动保存：" + error.Message;
            Shell?.ShowToast("拼版画布未能保存。", ToastSeverity.Error, error.Message);
        }
    }

    private void OnViewportSizeChanged(object sender, SizeChangedEventArgs args)
    {
        CancelDrag();
        UpdateCanvasGeometry();
    }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs args)
    {
        double width = args.NewSize.Width - Root.Padding.Left - Root.Padding.Right;
        bool splitToolbar = width < 720;
        bool stackToolbar = width < 520;
        Toolbar.RowSpacing = splitToolbar ? 5 : 0;
        Grid.SetRow(ImportCommands, splitToolbar ? 1 : 0);
        Grid.SetColumn(ImportCommands, splitToolbar ? 0 : 1);
        Grid.SetRow(EditCommands, stackToolbar ? 2 : splitToolbar ? 1 : 0);
        Grid.SetColumn(EditCommands, stackToolbar ? 0 : splitToolbar ? 1 : 2);
        Grid.SetColumnSpan(EditCommands, stackToolbar ? 3 : splitToolbar ? 2 : 1);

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
            string[] inputs = paths.ToArray();
            if (AppPaths.IsTestIsolationEnabled && inputs.Any(path => !AppPaths.IsPathWithinTestRoot(path)))
            {
                ReportFailure("隔离模式未接收测试目录外的照片或文件夹。");
                return;
            }
            string[] files = await Task.Run(() => ExpandPhotoPaths(inputs).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
            var known = AllPhotos.Select(photo => photo.SourcePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var additions = new List<PhotoLayoutPhoto>();
            int skipped = 0;
            foreach (string path in files.Where(path => !known.Contains(path)).OrderBy(Path.GetFileName, NaturalPathComparer.Instance))
            {
                try
                {
                    if (AppPaths.IsTestIsolationEnabled && !AppPaths.IsPathWithinTestRoot(path))
                        throw new InvalidDataException("超出测试目录");
                    (int width, int height) = await WicImageProbe.ReadAsync(path, default);
                    if (width <= 0 || height <= 0) throw new InvalidDataException("照片尺寸无效");
                    additions.Add(new PhotoLayoutPhoto { SourcePath = path, PixelWidth = width, PixelHeight = height });
                }
                catch (Exception error)
                {
                    skipped++;
                    MediaTools.Core.Logging.AppLog.Warn("照片拼版", $"跳过 {Path.GetFileName(path)}：{error.Message}");
                }
            }
            if (additions.Count == 0)
            {
                ReportFailure(skipped > 0 ? $"{skipped} 张照片无法读取。" : files.Length == 0 ? "没有找到支持的照片。" : "这些照片已导入。");
                return;
            }

            var combined = AllPhotos.Concat(additions).ToList();
            int portraits = combined.Count(IsPortrait);
            if (portraits > 0 && portraits < combined.Count)
            {
                ImportChoice choice = await ChooseImportAsync(combined.Count - portraits, portraits);
                if (choice == ImportChoice.Cancel) return;
                if (choice != ImportChoice.Both) combined.RemoveAll(photo => IsPortrait(photo) != (choice == ImportChoice.Portrait));
                MediaTools.Core.Logging.AppLog.Info("照片拼版", $"混合导入 {choice}，保留 {combined.Count} 张");
            }
            RecordUndo(SnapshotPhotos());
            SetPhotos(combined);
            _fit = true;
            RefreshScene();
            SaveState();
            await LoadPreviewsAsync();
            Feedback.Text = string.Empty;
            if (skipped > 0) ReportFailure($"已跳过 {skipped} 张无法读取的照片。");
        }
        catch (Exception error)
        {
            ReportFailure("导入未完成", error);
        }
        finally { SetBusy(false); }
    }

    private async Task<ImportChoice> ChooseImportAsync(int landscape, int portrait)
    {
        var choices = new StackPanel { Spacing = 8 };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, RequestedTheme = ActualTheme, Title = $"有 {landscape} 张横图、{portrait} 张竖图，怎么拼？",
            Content = choices, CloseButtonText = "取消"
        };
        ImportChoice selected = ImportChoice.Cancel;
        AddChoice("只留横图（竖图移出）", ImportChoice.Landscape);
        AddChoice("只留竖图", ImportChoice.Portrait);
        AddChoice("分开拼两张分别导出", ImportChoice.Both);
        var showing = dialog.ShowAsync();
        if (IsVerificationRun) await VerifyChoiceAsync(dialog, choices);
        await showing;
        return selected;

        void AddChoice(string label, ImportChoice choice)
        {
            var button = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Stretch, Tag = choice };
            AutomationProperties.SetAutomationId(button, "PhotoLayoutImport" + choice);
            button.Click += (_, _) => { selected = choice; dialog.Hide(); };
            choices.Children.Add(button);
        }
    }

    private static IEnumerable<string> ExpandPhotoPaths(IEnumerable<string> paths)
    {
        var result = new List<string>();
        foreach (string path in paths.Where(value => !string.IsNullOrWhiteSpace(value)))
        {
            if (Directory.Exists(path))
            {
                foreach (string file in Directory.EnumerateFiles(path, "*", SearchOption.TopDirectoryOnly))
                    if (IsPhotoPath(file)) result.Add(Path.GetFullPath(file));
            }
            else if (File.Exists(path) && IsPhotoPath(path)) result.Add(Path.GetFullPath(path));
        }
        return result;
    }

    private static bool IsPhotoPath(string path) => ImageExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    private static string? TestPhotoFixture()
    {
        string? fixture = Environment.GetEnvironmentVariable("MEDIATOOLS_PHOTO_LAYOUT_FIXTURE");
        if (!string.IsNullOrWhiteSpace(fixture)) return fixture;
        foreach (string argument in Environment.GetCommandLineArgs())
        {
            const string prefix = "--studio-photo-layout-fixture=";
            if (argument.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return argument[prefix.Length..];
        }
        return null;
    }

    private async Task LoadPreviewsAsync()
    {
        foreach (PhotoLayoutPhoto photo in Photos.ToArray())
        {
            if (!_visuals.TryGetValue(photo.Id, out PhotoVisual? visual) || visual.Image.Source is not null) continue;
            try
            {
                StorageFile file = await StorageFile.GetFileFromPathAsync(photo.SourcePath);
                using var stream = await file.OpenReadAsync();
                var bitmap = new BitmapImage();
                int limit = Photos.Count > 50 ? 512 : PreviewWidth;
                if (IsPortrait(photo)) bitmap.DecodePixelHeight = Math.Min(limit, photo.PixelHeight);
                else bitmap.DecodePixelWidth = Math.Min(limit, photo.PixelWidth);
                await bitmap.SetSourceAsync(stream);
                if (_visuals.GetValueOrDefault(photo.Id) != visual) continue;
                visual.Image.Source = bitmap;
                visual.Missing.Visibility = Visibility.Collapsed;
                RenderPhoto(photo);
            }
            catch (Exception error)
            {
                visual.Missing.Visibility = Visibility.Visible;
                MediaTools.Core.Logging.AppLog.Warn("照片拼版", $"预览读取失败：{photo.SourcePath} 原因={error.Message}");
            }
        }
    }

    private void RefreshScene()
    {
        CancelDrag();
        _bounds = PhotoLayoutBatchPlanner.ApplyLayout(Photos, Options);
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
        foreach (PhotoLayoutPhoto photo in Photos)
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

    private PhotoVisual CreatePhotoVisual(PhotoLayoutPhoto photo)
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

    private void RenderPhoto(PhotoLayoutPhoto photo)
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
        visual.ImageLayer.RenderTransform = new RotateTransform { Angle = PhotoLayoutEngine.NormalizeRotation(photo.RotationDegrees) };
        Canvas.SetLeft(visual.Image, (width - imageWidth) / 2 - panX);
        Canvas.SetTop(visual.Image, (height - imageHeight) / 2 - panY);
    }

    private void UpdateCanvasGeometry()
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
        foreach (PhotoLayoutPhoto photo in Photos) RenderPhoto(photo);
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

        void FillStrip(List<PhotoLayoutPhoto> photos, StackPanel strip, Button button, TextBlock label, string direction, bool active)
        {
            button.Opacity = active ? 1 : 0.5;
            button.BorderBrush = Brush(active ? "StudioAccentBrush" : "StudioBorderStrongBrush");
            label.Text = $"{direction} · {photos.Count} 张";
            AutomationProperties.SetName(button, label.Text);
            ToolTipService.SetToolTip(button, $"切换到{direction}\n" + string.Join("、", photos.Take(12).Select(photo => Path.GetFileName(photo.SourcePath))));
            foreach (PhotoLayoutPhoto photo in photos.Take(3))
            {
                if (!Uri.TryCreate(photo.SourcePath, UriKind.Absolute, out Uri? uri) || !uri.IsFile) continue;
                var bitmap = new BitmapImage { DecodePixelWidth = 72, UriSource = uri };
                strip.Children.Add(new Image { Source = bitmap, Width = 30, Height = 27, Stretch = Stretch.UniformToFill });
            }
        }
    }

    private void UpdateStatus()
    {
        bool grid = _layout.Mode == PhotoLayoutOrientation.Grid;
        _syncingLayout = true;
        (int rows, int columns) = PhotoLayoutBatchPlanner.ResolveGrid(Photos.Count, _layout.Rows, _layout.Columns);
        GridSettings.Visibility = grid ? Visibility.Visible : Visibility.Collapsed;
        GridRows.Value = Math.Max(1, rows);
        GridColumns.Value = Math.Max(1, columns);
        AutoGrid.IsEnabled = _layout.Rows > 0 || _layout.Columns > 0;
        GapBox.Value = _layout.Gap;
        _syncingLayout = false;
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
        if (sender is ToggleButton { Tag: string name } && Enum.TryParse(name, out PhotoLayoutOrientation mode))
            ChangeLayout(_layout with { Mode = mode });
    }

    private void OnGapChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (!_syncingLayout && double.IsFinite(args.NewValue)) ChangeLayout(_layout with { Gap = (int)Math.Round(args.NewValue) });
    }

    private void OnGridSizeChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_syncingLayout || !double.IsFinite(args.NewValue)) return;
        int value = Math.Max(1, (int)Math.Round(args.NewValue));
        // 单独改一边时，另一边随张数自动计算。两边都指定时保留能装下所有照片的组合。
        int rows = sender == GridRows ? value : _layout.Rows;
        int columns = sender == GridColumns ? value : _layout.Columns;
        if (rows * columns < Photos.Count)
        {
            if (sender == GridRows) columns = 0;
            else rows = 0;
        }
        ChangeLayout(_layout with { Rows = rows, Columns = columns });
    }

    private void OnAutoGrid(object sender, RoutedEventArgs args) => ChangeLayout(_layout with { Rows = 0, Columns = 0 });

    private void ChangeLayout(LayoutState next)
    {
        if (_busy || _drag is not null || _layout == next) { UpdateStatus(); return; }
        if (Photos.Count > 0) RecordUndo(SnapshotPhotos());
        _layout = next;
        _fit = true;
        _panPhotoId = null;
        Feedback.Text = string.Empty;
        RefreshScene();
        SaveState();
    }

    private async void OnSwitchGroup(object sender, RoutedEventArgs args) =>
        await GuardAsync(() => SwitchGroupAsync(ReferenceEquals(sender, PortraitGroup)));

    private async Task SwitchGroupAsync(bool portrait)
    {
        if (_busy || _drag is not null || !HasBoth || _layout.Portrait == portrait) return;
        _layout = _layout with { Portrait = portrait };
        _panPhotoId = null;
        _fit = true;
        Feedback.Text = string.Empty;
        RefreshScene();
        SaveState();
        await LoadPreviewsAsync();
    }

    private void UpdateWatermarkSourceAvailability()
    {
        bool sourceReady = !string.IsNullOrWhiteSpace(_watermark.SourcePath) && File.Exists(_watermark.SourcePath);
        WatermarkTopEnabled.IsEnabled = sourceReady && !_busy;
        WatermarkBottomEnabled.IsEnabled = sourceReady && !_busy;
        WatermarkSources.IsEnabled = !_busy;
        WatermarkWidth.IsEnabled = sourceReady && !_busy;
        WatermarkTopX.IsEnabled = WatermarkTopY.IsEnabled = WatermarkBottomX.IsEnabled = WatermarkBottomY.IsEnabled = sourceReady && !_busy;
        if (!sourceReady && (_watermark.TopEnabled || _watermark.BottomEnabled))
        {
            _watermark.TopEnabled = false;
            _watermark.BottomEnabled = false;
            if (WatermarkTopEnabled is not null) WatermarkTopEnabled.IsChecked = false;
            if (WatermarkBottomEnabled is not null) WatermarkBottomEnabled.IsChecked = false;
        }
    }

    private void OnWatermarkSourceChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_watermarkSyncing || WatermarkSources.SelectedItem is not WatermarkSourceEntry source) return;
        _watermark.SourcePath = source.Path;
        _watermark.Opacity = source.Opacity;
        UpdateWatermarkPreview();
        UpdateWatermarkSourceAvailability();
        _ = RefreshWatermarkImageAsync();
        SaveWatermarkState();
    }

    private async void OnImportWatermark(object sender, RoutedEventArgs args)
    {
        await GuardAsync(async () =>
        {
            if (_busy) return;
            var file = await PhotoPicker().PickSingleFileAsync();
            if (file is null) return;
            await WicImageProbe.ReadAsync(file.Path, default);
            _watermark.SourcePath = file.Path;
            _watermark.Opacity = 1;
            _watermark.TopEnabled = false;
            _watermark.BottomEnabled = false;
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
    {
        if (_watermarkSyncing) return;
        _watermark.TopEnabled = WatermarkTopEnabled.IsChecked == true;
        _watermark.BottomEnabled = WatermarkBottomEnabled.IsChecked == true;
        UpdateCanvasWatermarkPreview();
        SaveWatermarkState();
    }

    private void OnWatermarkPlacementChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        if (_watermarkSyncing) return;
        _watermark.WidthPercent = WatermarkWidth.Value;
        _watermark.TopXPercent = WatermarkTopX.Value;
        _watermark.TopYPercent = WatermarkTopY.Value;
        _watermark.BottomXPercent = WatermarkBottomX.Value;
        _watermark.BottomYPercent = WatermarkBottomY.Value;
        UpdateWatermarkPreview();
        UpdateCanvasWatermarkPreview();
        _watermarkSaveTimer.Stop();
        _watermarkSaveTimer.Start();
    }

    private void OnWatermarkPreviewSizeChanged(object sender, SizeChangedEventArgs args) => UpdateWatermarkPreview();

    private void UpdateWatermarkPreview()
    {
        if (WatermarkPreviewImage is null || WatermarkSplitLine is null || WatermarkPreview is null) return;
        double width = Math.Max(0, WatermarkPreview.ActualWidth);
        double height = Math.Max(0, WatermarkPreview.ActualHeight);
        WatermarkPreviewImage.Width = width;
        WatermarkPreviewImage.Height = height;
        WatermarkPreviewImage.Source = _watermarkBitmap;
        WatermarkSplitLine.Width = width;
        Canvas.SetLeft(WatermarkSplitLine, 0);
        Canvas.SetTop(WatermarkSplitLine, height * _watermark.SplitRatio - WatermarkSplitLine.Height / 2);
        WatermarkSplitLine.Visibility = WatermarkPreviewImage.Source is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateCanvasWatermarkPreview();
    }

    private async Task RefreshWatermarkImageAsync()
    {
        string path = _watermark.SourcePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            _watermarkBitmap = null;
            _watermarkPixelWidth = _watermarkPixelHeight = 0;
            UpdateWatermarkPreview();
            return;
        }

        try
        {
            (int width, int height) = await WicImageProbe.ReadAsync(path, default);
            StorageFile file = await StorageFile.GetFileFromPathAsync(path);
            using var stream = await file.OpenReadAsync();
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);
            if (!string.Equals(path, _watermark.SourcePath, StringComparison.OrdinalIgnoreCase)) return;
            _watermarkBitmap = bitmap;
            _watermarkPixelWidth = width;
            _watermarkPixelHeight = height;
            UpdateWatermarkPreview();
        }
        catch (Exception error)
        {
            if (!string.Equals(path, _watermark.SourcePath, StringComparison.OrdinalIgnoreCase)) return;
            _watermarkBitmap = null;
            _watermarkPixelWidth = _watermarkPixelHeight = 0;
            UpdateWatermarkPreview();
            ReportFailure("无法读取水印图片", error);
        }
    }

    private void UpdateCanvasWatermarkPreview()
    {
        if (CanvasWatermarks is null || _watermarkBitmap is null || _watermarkPixelWidth <= 0 || _watermarkPixelHeight <= 0
            || _paper.Width <= 0 || _paper.Height <= 0)
        {
            if (CanvasWatermarks is not null) CanvasWatermarks.Visibility = Visibility.Collapsed;
            return;
        }

        CanvasWatermarks.Width = _paper.Width;
        CanvasWatermarks.Height = _paper.Height;
        Canvas.SetLeft(CanvasWatermarks, Canvas.GetLeft(_paper));
        Canvas.SetTop(CanvasWatermarks, Canvas.GetTop(_paper));
        CanvasWatermarkTopImage.Source = _watermarkBitmap;
        CanvasWatermarkBottomImage.Source = _watermarkBitmap;
        CanvasWatermarkTopImage.Opacity = _watermark.Opacity;
        CanvasWatermarkBottomImage.Opacity = _watermark.Opacity;

        double scale = Math.Max(0.0001, _paper.Width * (_watermark.WidthPercent / 100) / _watermarkPixelWidth);
        double totalHeight = _watermarkPixelHeight * scale;
        int splitPixel = Math.Clamp((int)Math.Round(_watermarkPixelHeight * _watermark.SplitRatio), 1, _watermarkPixelHeight - 1);
        double markWidth = _watermarkPixelWidth * scale;
        double splitHeight = splitPixel * scale;
        double bottomHeight = (_watermarkPixelHeight - splitPixel) * scale;
        LayoutWatermarkPart(CanvasWatermarkTop, CanvasWatermarkTopImage, _watermark.TopEnabled,
            0, markWidth, totalHeight, splitHeight, _watermark.TopXPercent / 100, _watermark.TopYPercent / 100);
        LayoutWatermarkPart(CanvasWatermarkBottom, CanvasWatermarkBottomImage, _watermark.BottomEnabled,
            splitPixel, markWidth, totalHeight, bottomHeight, _watermark.BottomXPercent / 100, _watermark.BottomYPercent / 100);
        CanvasWatermarks.Visibility = _watermark.TopEnabled || _watermark.BottomEnabled
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LayoutWatermarkPart(Canvas host, Image image, bool enabled, int sourceY,
        double markWidth, double totalHeight, double markHeight, double x, double y)
    {
        host.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        if (!enabled) return;
        host.Width = markWidth;
        host.Height = markHeight;
        host.Clip = new RectangleGeometry { Rect = new Rect(0, 0, markWidth, markHeight) };
        image.Width = markWidth;
        image.Height = totalHeight;
        Canvas.SetLeft(image, 0);
        Canvas.SetTop(image, -sourceY * (markWidth / Math.Max(1, _watermarkPixelWidth)));
        Canvas.SetLeft(host, (CanvasWatermarks.Width - markWidth) * Math.Clamp(x, 0, 1));
        Canvas.SetTop(host, (CanvasWatermarks.Height - markHeight) * Math.Clamp(y, 0, 1));
    }

    private void OnWatermarkPreviewPressed(object sender, PointerRoutedEventArgs args)
    {
        if (_busy || !File.Exists(_watermark.SourcePath) || WatermarkPreview.ActualHeight <= 0
            || !args.GetCurrentPoint(WatermarkPreview).Properties.IsLeftButtonPressed)
            return;
        Point point = args.GetCurrentPoint(WatermarkPreview).Position;
        if (Math.Abs(point.Y - WatermarkPreview.ActualHeight * _watermark.SplitRatio) > 14) return;
        if (!WatermarkPreview.CapturePointer(args.Pointer)) return;
        _draggingWatermarkSplit = true;
        _watermarkSplitPointerId = args.Pointer.PointerId;
        UpdateWatermarkSplit(point.Y);
        args.Handled = true;
    }

    private void OnWatermarkPreviewMoved(object sender, PointerRoutedEventArgs args)
    {
        if (!_draggingWatermarkSplit || args.Pointer.PointerId != _watermarkSplitPointerId) return;
        UpdateWatermarkSplit(args.GetCurrentPoint(WatermarkPreview).Position.Y);
        args.Handled = true;
    }

    private void OnWatermarkPreviewReleased(object sender, PointerRoutedEventArgs args)
    {
        if (!_draggingWatermarkSplit || args.Pointer.PointerId != _watermarkSplitPointerId) return;
        _draggingWatermarkSplit = false;
        WatermarkPreview.ReleasePointerCapture(args.Pointer);
        SaveWatermarkState();
        args.Handled = true;
    }

    private void UpdateWatermarkSplit(double y)
    {
        _watermark.SplitRatio = Math.Clamp(y / Math.Max(1, WatermarkPreview.ActualHeight), 0.05, 0.95);
        Canvas.SetTop(WatermarkSplitLine, WatermarkPreview.ActualHeight * _watermark.SplitRatio - WatermarkSplitLine.Height / 2);
        UpdateCanvasWatermarkPreview();
    }

    private string SnapshotPhotos() => JsonSerializer.Serialize(new Snapshot(_layout, AllPhotos.ToArray()));

    private void RecordUndo(string snapshot)
    {
        if (string.IsNullOrWhiteSpace(snapshot)) return;
        _undoHistory.Add(snapshot);
        if (_undoHistory.Count > MaximumHistoryItems) _undoHistory.RemoveAt(0);
        _redoHistory.Clear();
        UpdateUndoButtons();
    }

    private void UpdateUndoButtons()
    {
        UndoButton.IsEnabled = !_busy && _undoHistory.Count > 0;
        RedoButton.IsEnabled = !_busy && _redoHistory.Count > 0;
    }

    private void Undo() => ApplyHistory(_undoHistory, _redoHistory);
    private void Redo() => ApplyHistory(_redoHistory, _undoHistory);

    private void ApplyHistory(List<string> from, List<string> to)
    {
        if (_busy || _drag is not null || from.Count == 0) return;
        try
        {
            Snapshot? restored = JsonSerializer.Deserialize<Snapshot>(from[^1]);
            if (restored is null) return;
            to.Add(SnapshotPhotos());
            from.RemoveAt(from.Count - 1);
            _layout = restored.Layout;
            SetPhotos(restored.Photos);
            _fit = true;
            RefreshScene();
            SaveState();
            _ = GuardAsync(LoadPreviewsAsync);
            Feedback.Text = from == _undoHistory ? "已撤销。" : "已重做。";
        }
        catch (JsonException error) { Feedback.Text = "无法恢复这一步操作：" + error.Message; }
    }

    private void OnUndo(object sender, RoutedEventArgs args) => Undo();
    private void OnRedo(object sender, RoutedEventArgs args) => Redo();

    private void OnPhotoPointerPressed(object sender, PointerRoutedEventArgs args)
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
            photo.ImageOffsetX = slackX > 0 ? Math.Clamp(drag.StartX - dx / slackX, -1, 1) : 0;
            photo.ImageOffsetY = slackY > 0 ? Math.Clamp(drag.StartY - dy / slackY, -1, 1) : 0;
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
            PhotoLayoutPhoto tile = Photos[i];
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

    private void OnPhotoPointerCaptureLost(object sender, PointerRoutedEventArgs args) => CaptureLost(args.Pointer.PointerId);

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
                photo.ImageOffsetX = drag.StartX;
                photo.ImageOffsetY = drag.StartY;
                RenderPhoto(photo);
                return;
            }
            if (drag.Kind == DragKind.MovePhoto)
            {
                int from = Photos.IndexOf(photo);
                int slot = target.Value.Index;
                int to = slot > from ? slot - 1 : slot;
                if (from < 0 || to == from || to < 0 || to >= Photos.Count) { RenderPhoto(photo); return; }
                Photos.RemoveAt(from);
                Photos.Insert(to, photo);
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
    {
        if (args.Key == VirtualKey.Control) _controlPressed = false;
        if (args.Key == VirtualKey.Space) { _spacePressed = false; args.Handled = true; }
    }

    private void OnCanvasWheel(object sender, PointerRoutedEventArgs args)
    {
        if (args.Handled) return;
        if (_busy || _drag is not null) return;
        var point = args.GetCurrentPoint(CanvasScroll);
        int delta = point.Properties.MouseWheelDelta;
        if (delta == 0) return;
        bool control = _controlPressed
            || (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & CoreVirtualKeyStates.Down) != 0;
        double oldZoom = _zoom;
        double oldLeft = Canvas.GetLeft(_paper);
        double oldTop = Canvas.GetTop(_paper);
        double worldX = (CanvasScroll.HorizontalOffset + point.Position.X - oldLeft) / Math.Max(0.0001, oldZoom);
        double worldY = (CanvasScroll.VerticalOffset + point.Position.Y - oldTop) / Math.Max(0.0001, oldZoom);
        SetZoom(_zoom * Math.Pow(1.1, delta / 120.0));
        if (control && oldZoom != _zoom)
        {
            double left = Canvas.GetLeft(_paper) + worldX * _zoom - point.Position.X;
            double top = Canvas.GetTop(_paper) + worldY * _zoom - point.Position.Y;
            CanvasScroll.ChangeView(Math.Max(0, left), Math.Max(0, top), null, true);
        }
        args.Handled = true;
    }

    private void OnPhotoDoubleTapped(object sender, DoubleTappedRoutedEventArgs args)
    {
        if (_busy || _layout.Mode != PhotoLayoutOrientation.Grid || sender is not Grid { Tag: Guid id }) return;
        SetPanPhoto(_panPhotoId == id ? null : id);
        args.Handled = true;
    }

    private void SetPanPhoto(Guid? id)
    {
        if (_panPhotoId == id) return;
        _panPhotoId = id;
        foreach (PhotoLayoutPhoto photo in Photos) RenderPhoto(photo);
        UpdateStatus();
    }

    private void OnPhotoWheel(object sender, PointerRoutedEventArgs args)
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
        ZoomPhoto(photo, point.Position, point.Properties.MouseWheelDelta);
        args.Handled = true;
    }

    private void ZoomPhoto(PhotoLayoutPhoto photo, Point cursor, int delta)
    {
        double previous = Math.Clamp(photo.ImageScale, 1, 6);
        double scale = Math.Clamp(previous * Math.Pow(1.1, delta / 120.0), 1, 6);
        if (previous == scale) return;
        RecordUndo(SnapshotPhotos());
        (double width, double height) = ImageSize(photo);
        photo.ImageScale = scale;
        photo.ImageOffsetX = Offset(photo.ImageOffsetX, width, photo.Width * _zoom, cursor.X);
        photo.ImageOffsetY = Offset(photo.ImageOffsetY, height, photo.Height * _zoom, cursor.Y);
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

    private (double Width, double Height) ImageSize(PhotoLayoutPhoto photo)
    {
        double fit = Math.Max(photo.Width / photo.PixelWidth, photo.Height / photo.PixelHeight);
        double scale = fit * (_layout.Mode == PhotoLayoutOrientation.Grid ? Math.Clamp(photo.ImageScale, 1, 6) : 1) * _zoom;
        return (photo.PixelWidth * scale, photo.PixelHeight * scale);
    }

    private void OnZoomIn(object sender, RoutedEventArgs args) => SetZoom(_zoom * 1.15);
    private void OnZoomOut(object sender, RoutedEventArgs args) => SetZoom(_zoom / 1.15);

    private void SetZoom(double zoom)
    {
        if (_drag is not null) return;
        _fit = false;
        _zoom = Math.Clamp(zoom, 1e-9, Math.Max(1e-9, Math.Min(4, 1000000 / Math.Max(_bounds.Width, _bounds.Height))));
        UpdateCanvasGeometry();
    }

    private void OnFit(object sender, RoutedEventArgs args)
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
        RecordUndo(SnapshotPhotos());
        SetPhotos([]);
        _layout = _layout with { Rows = 0, Columns = 0 };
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
        PhotoLayoutOptions options = Options;
        var jobs = new List<PhotoLayoutGroup>();
        foreach (var group in new[] { _landscape, _portrait })
        {
            if (group.Count == 0) continue;
            var copies = group.Select(photo => photo.CopyForExport(options.Mode)).ToArray();
            var bounds = PhotoLayoutBatchPlanner.ApplyLayout(copies, options);
            jobs.Add(new PhotoLayoutGroup(copies[0].Id, copies, bounds) { PixelsPerUnit = 1 });
        }
        if (jobs.Count == 0) return;
        PhotoLayoutWatermark? watermark = _watermark.TopEnabled || _watermark.BottomEnabled ? _watermark.Copy() : null;
        var staged = new List<(string TemporaryPath, string Destination)>();
        var generated = new List<string>();
        bool committed = false;
        SetBusy(true);
        try
        {
            using var task = Shell?.Tasks.Begin("photolayout", "导出照片拼版");
            CancellationToken shutdown = task?.Shutdown ?? CancellationToken.None;
            Directory.CreateDirectory(outputDirectory);
            while (true)
            {
                staged.Clear();
                PhotoLayoutExportSettings settings = _exportSettings.Copy();
                string extension = settings.Format == PhotoLayoutExportFormat.Png ? ".png" : ".jpg";
                string[] destinations = PlanOutputPaths(outputDirectory, jobs.Count, extension);
                try
                {
                    for (int index = 0; index < jobs.Count; index++)
                    {
                        string temporary = Path.Combine(outputDirectory, $".photolayout-{Guid.NewGuid():N}.stage");
                        staged.Add((temporary, destinations[index]));
                        Feedback.Text = $"正在导出 {index + 1}/{jobs.Count}…";
                        var result = await _exporter.ExportAsync(jobs[index], temporary, settings, watermark, shutdown);
                        task?.Report(100 * (index + 1) / jobs.Count,
                            $"{Path.GetFileName(destinations[index])} · {result.Width}×{result.Height}px");
                    }
                    break;
                }
                catch (PhotoLayoutExportLimitException error)
                {
                    foreach ((string temporary, _) in staged) TryDeleteOutput(temporary);
                    staged.Clear();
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
                    if (choice != ContentDialogResult.Primary)
                    {
                        Feedback.Text = choice == ContentDialogResult.Secondary
                            ? "已取消导出；可调低成品宽度后重新导出。"
                            : "已取消超限 PNG 导出，未生成文件。";
                        return;
                    }
                    _exportSettings.Format = PhotoLayoutExportFormat.Jpeg;
                    _exportSettingsSyncing = true;
                    ExportFormat.SelectedItem = ((ExportFormatEntry[])ExportFormat.ItemsSource)
                        .First(entry => entry.Format == PhotoLayoutExportFormat.Jpeg);
                    _exportSettingsSyncing = false;
                    SaveExportSettings();
                    UpdateExportSettingsPresentation();
                }
            }

            foreach ((string temporary, string destination) in staged)
            {
                shutdown.ThrowIfCancellationRequested();
                File.Move(temporary, destination, false);
                generated.Add(destination);
            }
            committed = true;
            Feedback.Text = "已导出 " + string.Join("、", generated.Select(path => Path.GetFileName(path)));
            Shell?.ShowToast("拼接图导出完成。", ToastSeverity.Success);
            if (_exportSettings.OpenOutputFolder && generated.Count > 0) OpenOutputFolder(generated[0]);
        }
        catch (OperationCanceledException) { Feedback.Text = "导出已取消。"; }
        catch (Exception error)
        {
            Feedback.Text = "导出失败：" + error.Message;
            MediaTools.Core.Logging.AppLog.Warn("照片拼版", Feedback.Text, error);
        }
        finally
        {
            if (!committed)
                foreach (string path in generated) TryDeleteOutput(path);
            foreach ((string temporary, _) in staged) TryDeleteOutput(temporary);
            SetBusy(false);
        }
    }

    private void TryDeleteOutput(string path)
    {
        try { File.Delete(path); }
        catch (Exception error)
        {
            Feedback.Text += " 未能清理 " + Path.GetFileName(path);
            MediaTools.Core.Logging.AppLog.Warn("照片拼版", "清理失败：" + path, error);
        }
    }

    private void OpenOutputFolder(string targetFile)
    {
        try
        {
            var start = new ProcessStartInfo("explorer.exe", $"/select,\"{targetFile}\"") { UseShellExecute = false };
            if (IsVerificationRun) start.WindowStyle = ProcessWindowStyle.Hidden;
            using var explorer = Process.Start(start);
            if (explorer is null) throw new IOException("资源管理器未启动。");
            MediaTools.Core.Logging.AppLog.Info("照片拼版", $"导出完成，自动打开资源管理器并定位：{targetFile}，PID={explorer.Id}");
        }
        catch (Exception error)
        {
            Feedback.Text += " 输出文件夹未能打开：" + error.Message;
            MediaTools.Core.Logging.AppLog.Warn("照片拼版", Feedback.Text, error);
        }
    }

    private static string[] PlanOutputPaths(string directory, int count, string extension)
    {
        var paths = new List<string>(count);
        int index = 1;
        while (paths.Count < count)
        {
            string name = $"拼版{index:00}";
            if (File.Exists(Path.Combine(directory, name + ".jpg"))
                || File.Exists(Path.Combine(directory, name + ".png")))
            {
                index++;
                continue;
            }
            paths.Add(Path.Combine(directory, name + extension));
            index++;
        }
        return paths.ToArray();
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        Root.IsHitTestVisible = !busy;
        UpdateStatus();
    }

    private Brush Brush(string key) => Application.Current.Resources[key] as Brush
        ?? throw new InvalidOperationException("界面主题资源缺失：" + key);

    private sealed class NaturalPathComparer : IComparer<string?>
    {
        internal static NaturalPathComparer Instance { get; } = new();

        public int Compare(string? left, string? right)
        {
            if (ReferenceEquals(left, right)) return 0;
            if (left is null) return -1;
            if (right is null) return 1;
            string[] a = NaturalParts.Split(Path.GetFileName(left));
            string[] b = NaturalParts.Split(Path.GetFileName(right));
            for (int index = 0; index < Math.Min(a.Length, b.Length); index++)
            {
                bool aNumber = BigInteger.TryParse(a[index], out BigInteger aValue);
                bool bNumber = BigInteger.TryParse(b[index], out BigInteger bValue);
                int comparison = aNumber && bNumber ? aValue.CompareTo(bValue)
                    : StringComparer.OrdinalIgnoreCase.Compare(a[index], b[index]);
                if (comparison != 0) return comparison;
            }
            return a.Length.CompareTo(b.Length);
        }
    }
}
