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
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Windows.Foundation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;

namespace MediaTools.WinUI.Pages;

public sealed partial class PhotoLayoutPage : Page, IStudioShellAware
{
    private IStudioShellHost? _shell;
    private IStudioShellHost? Shell => _shell ?? StudioShell.Current;
    void IStudioShellAware.SetShellHost(IStudioShellHost? host) => _shell = host;
    private bool TryInitializePicker(object picker)
    {
        if (Shell is { } shell && shell.TryGetWindowHandle(out nint hwnd))
        {
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            return true;
        }
        Feedback.Text = "窗口尚未就绪，暂时无法打开选择器。";
        return false;
    }
    private const double ImportGap = 40;
    private const double MinimumFrameSize = 8;
    private const double EdgeHitSize = 12;
    private const int PreviewWidth = 1600;
    private static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".bmp", ".tif", ".tiff", ".webp", ".heic", ".heif"];
    private static readonly Regex NaturalParts = new(@"(\d+)", RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private const int MaximumHistoryItems = 80;
    private static readonly CropPreset[] CropPresets =
    [
        new("原", -1), new("自由", 0), new("1:1", 1), new("4:3", 4d / 3), new("3:2", 3d / 2),
        new("16:9", 16d / 9), new("9:16", 9d / 16), new("21:9", 21d / 9), new("2:3", 2d / 3), new("3:4", 3d / 4)
    ];

    private readonly List<PhotoLayoutPhoto> _photos;
    private readonly Dictionary<Guid, PhotoVisual> _visuals = [];
    private readonly List<GroupVisual> _groupVisuals = [];
    private readonly HashSet<Guid> _selectedPhotoIds = [];
    private readonly HashSet<Guid> _previewLoaded = [];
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
    private PhotoLayoutOrientation _orientation = PhotoLayoutOrientation.Horizontal;
    private Border? _insertionMarker;
    private bool _batchReady;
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
    private bool _draggingWatermarkTop;
    private bool _draggingWatermarkBottom;
    private uint _watermarkSplitPointerId;

    private enum DragKind { MovePhoto, MoveGroup, ResizeFrame, PanImage, RotatePhoto, PanCanvas }
    [Flags]
    private enum ResizeEdges { None = 0, Left = 1, Right = 2, Top = 4, Bottom = 8 }
    private sealed record CropPreset(string Label, double Ratio);
    private sealed record WatermarkSourceEntry(string Label, string Path, double Opacity);
    private sealed record ExportFormatEntry(string Label, PhotoLayoutExportFormat Format);

    private sealed class PhotoVisual
    {
        internal Grid Root { get; } = new() { Background = new SolidColorBrush(global::Microsoft.UI.Colors.Transparent) };
        internal Canvas ImageLayer { get; } = new();
        internal Image Image { get; } = new() { Stretch = Stretch.Fill, IsHitTestVisible = false };
        internal Button Frame { get; } = new() { Background = new SolidColorBrush(global::Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(1), IsHitTestVisible = false };
        internal Border LabelBackground { get; } = new() { Height = 22, Padding = new Thickness(5, 1, 5, 1), HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false };
        internal TextBlock Label { get; } = new() { FontSize = 10, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        internal Button Missing { get; } = new() { Content = "原图不可用 · 点击重新定位", FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(6, 3, 6, 3), Visibility = Visibility.Collapsed };
        internal Canvas RotationLayer { get; } = new() { IsHitTestVisible = true };
        internal List<Border> RotationHandles { get; } = [];
    }

    private sealed class GroupVisual(Button frame, Guid[] photoIds)
    {
        internal Button Frame { get; } = frame;
        internal Guid[] PhotoIds { get; } = photoIds;
    }

    private sealed class PhotoLayoutDragState
    {
        internal required UIElement Source { get; init; }
        internal required uint PointerId { get; init; }
        internal required DragKind Kind { get; init; }
        internal required Point StartCanvas { get; init; }
        internal required Guid PhotoId { get; init; }
        internal required Dictionary<Guid, (double X, double Y)> StartPositions { get; init; }
        internal required double StartX { get; init; }
        internal required double StartY { get; init; }
        internal required double StartWidth { get; init; }
        internal required double StartHeight { get; init; }
        internal required double StartOffsetX { get; init; }
        internal required double StartOffsetY { get; init; }
        internal required double StartRotation { get; init; }
        internal required double StartAngle { get; init; }
        internal required string StartSnapshot { get; init; }
        internal required Point StartLocal { get; init; }
        internal required ResizeEdges Edges { get; init; }
        internal Point LastCanvas { get; set; }
        internal bool Moved { get; set; }
    }

    public PhotoLayoutPage()
    {
        _watermark = LoadWatermarkState();
        _exportSettings = LoadExportSettings();
        _exportSettingsSyncing = true;
        InitializeComponent();
        UiErrorBlackBox.Attach(this, "照片拼版");
        Loaded += OnPageLoaded;
        NavigationCacheMode = NavigationCacheMode.Required;
        _photos = LoadState();
        _orientation = LoadOrientation();
        PhotoLayoutBatchValidation validation = PhotoLayoutBatchPlanner.Validate(_photos);
        _batchReady = validation.IsCompatible;
        if (_batchReady)
        {
            if (_orientation == PhotoLayoutOrientation.Horizontal && !validation.CanHorizontal
                || _orientation == PhotoLayoutOrientation.Vertical && !validation.CanVertical)
                _orientation = validation.DefaultOrientation;
            PhotoLayoutBatchPlanner.ApplyLayout(_photos, _orientation);
        }
        LoadExportSettingsControls();
        BuildCropPresetButtons();
        LoadWatermarkSources();
        WatermarkPreview.SizeChanged += OnWatermarkPreviewSizeChanged;
        CanvasScroll.SizeChanged += OnViewportSizeChanged;
        ActualThemeChanged += (_, _) => RefreshScene();
        RefreshScene();
    }

    private void OnPageLoaded(object sender, RoutedEventArgs args)
    {
        if (_watermarkControlsInitialized) return;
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

    protected override async void OnNavigatedTo(NavigationEventArgs args)
    {
        base.OnNavigatedTo(args);
        if (args.Parameter is string[] paths && paths.Length > 0)
            await ImportPathsAsync(paths);
        else if (AppPaths.IsTestIsolationEnabled && _photos.Count == 0 && TestPhotoFixture() is string fixture
            && !string.IsNullOrWhiteSpace(fixture))
            await ImportPathsAsync([fixture]);
        else
            await LoadPreviewsAsync(_photos.Where(photo => !_previewLoaded.Contains(photo.Id)).ToArray());
        int missing = _photos.Count(photo => !File.Exists(photo.SourcePath));
        if (missing > 0)
        {
            Feedback.Text = $"有 {missing} 张原图无法找到；点击对应照片上的“原图不可用”重新定位。";
            Shell?.ShowToast($"有 {missing} 张原图无法找到，可逐张重新定位。", ToastSeverity.Warning);
        }
        UpdateStatus();
    }

    private static List<PhotoLayoutPhoto> LoadState()
    {
        string path = Path.Combine(AppPaths.AppFolder, "photo-layout.json");
        if (!File.Exists(path)) return [];
        try
        {
            return PhotoLayoutJsonStore.Load<List<PhotoLayoutPhoto>>(path, 32 * 1024 * 1024, JsonOptions)?
                .Where(photo => photo.Id != Guid.Empty && !string.IsNullOrWhiteSpace(photo.SourcePath)
                    && photo.Width > 0 && photo.Height > 0 && double.IsFinite(photo.X) && double.IsFinite(photo.Y))
                .ToList() ?? [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            MediaTools.Core.Logging.AppLog.Warn("照片拼版", "画布状态读取失败：" + error.Message);
            return [];
        }
    }

    private PhotoLayoutOrientation LoadOrientation()
    {
        if (!File.Exists(_orientationStatePath)) return PhotoLayoutOrientation.Horizontal;
        try
        {
            PhotoLayoutOrientation orientation = PhotoLayoutJsonStore.Load<PhotoLayoutOrientation>(
                _orientationStatePath, 1024, JsonOptions);
            return Enum.IsDefined(orientation) ? orientation : PhotoLayoutOrientation.Horizontal;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            MediaTools.Core.Logging.AppLog.Warn("照片拼版", "拼接方向读取失败：" + error.Message);
            return PhotoLayoutOrientation.Horizontal;
        }
    }

    private void SaveOrientation()
    {
        try
        {
            if (AppPaths.IsTestIsolationEnabled && !AppPaths.IsPathWithinTestRoot(_orientationStatePath))
                throw new IOException("测试隔离模式禁止写入测试目录外的拼接方向设置。");
            PhotoLayoutJsonStore.SaveAtomic(_orientationStatePath, _orientation, JsonOptions);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            Feedback.Text = "拼接方向未能自动保存：" + error.Message;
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
        if (!File.Exists(_exportSettingsPath)) return new();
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
        BackgroundColorButton.Content = $"空角：{colorLabel}";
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
        string[] dirs = _photos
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
        string? source = _photos.FirstOrDefault()?.SourcePath;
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
        UpdateExportSettingsPresentation();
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

    private async void OnChooseOutputFolder(object sender, RoutedEventArgs args)
    {
        if (_busy) return;
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
        picker.FileTypeFilter.Add("*");
        if (!TryInitializePicker(picker)) return;
        StorageFolder? folder = await picker.PickSingleFolderAsync();
        if (folder is null) return;
        if (AppPaths.IsTestIsolationEnabled && !AppPaths.IsPathWithinTestRoot(folder.Path))
        {
            Shell?.ShowToast("隔离模式不允许把拼版输出到测试目录外。", ToastSeverity.Warning);
            return;
        }
        _exportSettings.OutputDirectory = Path.GetFullPath(folder.Path);
        SaveExportSettings();
        UpdateExportSettingsPresentation();
    }

    private async void OnChooseBackgroundColor(object sender, RoutedEventArgs args)
    {
        if (_busy) return;
        ColorPicker picker = new() { Color = ParseBackgroundColor(_exportSettings.BackgroundColorHex) };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            Title = "选择空角颜色",
            Content = picker,
            PrimaryButtonText = "使用顏色",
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
        if (_busy || sender is not Button { Tag: Guid id }) return;
        PhotoLayoutPhoto? photo = _photos.FirstOrDefault(item => item.Id == id);
        if (photo is null) return;
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
        foreach (string extension in ImageExtensions) picker.FileTypeFilter.Add(extension);
        if (!TryInitializePicker(picker)) return;
        StorageFile? file = await picker.PickSingleFileAsync();
        if (file is null) return;
        if (AppPaths.IsTestIsolationEnabled && !AppPaths.IsPathWithinTestRoot(file.Path))
        {
            Shell?.ShowToast("隔离模式未接收测试目录外的照片。", ToastSeverity.Warning);
            return;
        }
        try
        {
            (int width, int height) = await WicImageProbe.ReadAsync(file.Path, default);
            photo.SourcePath = Path.GetFullPath(file.Path);
            photo.PixelWidth = width;
            photo.PixelHeight = height;
            _previewLoaded.Remove(id);
            SaveState();
            RefreshScene();
            await LoadPreviewAsync(photo);
            Feedback.Text = $"已重新定位原图：{Path.GetFileName(file.Path)}。原排版、裁切和旋转已保留。";
        }
        catch (Exception error)
        {
            Feedback.Text = "无法读取所选原图：" + error.Message;
            Shell?.ShowToast("重新定位失败。", ToastSeverity.Error, error.Message);
        }
    }

    private void UpdatePrintSizeHint()
    {
        PhotoLayoutGroup? group = SelectedGroups(GetGroups()).FirstOrDefault();
        if (group is null)
        {
            PrintSizeHint.Text = "PPI 只写入打印信息，不改变像素；成品像素不足时会显示实际打印尺寸。";
            return;
        }
        double naturalWidth = group.Bounds.Width * 10;
        double scale = _exportSettings.OutputWidth > 0 ? _exportSettings.OutputWidth / naturalWidth : 1;
        double naturalHeight = group.Bounds.Height * 10;
        double maxScale = Math.Min(16000 / naturalWidth, 16000 / naturalHeight);
        maxScale = Math.Min(maxScale, Math.Sqrt(40_000_000 / (naturalWidth * naturalHeight)));
        scale = Math.Min(scale, maxScale);
        int width = Math.Max(1, (int)Math.Round(naturalWidth * scale));
        int height = Math.Max(1, (int)Math.Round(group.Bounds.Height * 10 * scale));
        PrintSizeHint.Text = $"当前预估 {width}×{height}px；按 {_exportSettings.Ppi}PPI 约 {width / (double)_exportSettings.Ppi:0.##}×{height / (double)_exportSettings.Ppi:0.##} 英寸。";
    }

    private void BuildCropPresetButtons()
    {
        for (int index = 0; index < CropPresets.Length; index++)
        {
            CropPreset preset = CropPresets[index];
            double ratio = preset.Ratio < 0 ? 4d / 3 : preset.Ratio > 0 ? preset.Ratio : 3d / 2;
            double width = Math.Min(33, 24 * Math.Sqrt(ratio));
            double height = width / ratio;
            if (height > 23) { height = 23; width = height * ratio; }
            var shape = new Border
            {
                Width = Math.Max(14, width),
                Height = Math.Max(14, height),
                BorderBrush = Brush("StudioTextSecondaryBrush"),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = preset.Label,
                    FontSize = preset.Label.Length > 3 ? 8 : 9,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextAlignment = TextAlignment.Center
                }
            };
            var button = new Button
            {
                Height = 42,
                MinWidth = 0,
                Padding = new Thickness(1),
                Style = (Style)Application.Current.Resources["StudioGhostButtonStyle"],
                Content = shape,
                Tag = preset
            };
            button.Click += (_, _) => ApplyCropPreset(preset);
            ToolTipService.SetToolTip(button, preset.Ratio < 0 ? "原比例" : preset.Ratio == 0 ? "自由裁切" : preset.Label);
            AutomationProperties.SetAutomationId(button, "PhotoLayoutCrop_" + (index + 1));
            AutomationProperties.SetName(button, preset.Ratio < 0 ? "原比例" : preset.Ratio == 0 ? "自由裁切" : preset.Label);
            Grid.SetColumn(button, index % 5);
            Grid.SetRow(button, index / 5);
            CropPresetPanel.Children.Add(button);
        }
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
            PhotoLayoutJsonStore.SaveAtomic(_statePath, _photos, JsonOptions);
            SaveOrientation();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            Feedback.Text = "画布未能自动保存：" + error.Message;
            Shell?.ShowToast("拼版画布未能保存。", ToastSeverity.Error, error.Message);
        }
    }

    private void OnViewportSizeChanged(object sender, SizeChangedEventArgs args)
    {
        UpdateCanvasGeometry();
        foreach (PhotoLayoutPhoto photo in _photos) RenderPhoto(photo);
        UpdateGroupFrames();
    }

    private void OnDragOver(object sender, DragEventArgs args)
    {
        args.Handled = true;
        args.AcceptedOperation = args.DataView.Contains(StandardDataFormats.StorageItems)
            ? DataPackageOperation.Copy : DataPackageOperation.None;
    }

    private async void OnDrop(object sender, DragEventArgs args)
    {
        args.Handled = true;
        if (!args.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var deferral = args.GetDeferral();
        try
        {
            var items = await args.DataView.GetStorageItemsAsync();
            string[] paths = items.Select(item => item.Path).Where(path => !string.IsNullOrWhiteSpace(path)).ToArray();
            if (AppPaths.IsTestIsolationEnabled && paths.Any(path => !AppPaths.IsPathWithinTestRoot(path)))
            {
                Shell?.ShowToast("隔离模式未接收测试目录外的照片或文件夹。");
                return;
            }
            await ImportPathsAsync(paths);
        }
        catch (Exception error) { Shell?.ShowToast("无法读取拖入的照片或文件夹。", ToastSeverity.Warning, error.Message); }
        finally { deferral.Complete(); }
    }

    private async void OnPickPhotos(object sender, RoutedEventArgs args)
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
        foreach (string extension in ImageExtensions) picker.FileTypeFilter.Add(extension);
        if (!TryInitializePicker(picker)) return;
        IReadOnlyList<StorageFile> files = await picker.PickMultipleFilesAsync();
        if (files.Count > 0) await ImportPathsAsync(files.Select(file => file.Path));
    }

    private async void OnPickFolder(object sender, RoutedEventArgs args)
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
        picker.FileTypeFilter.Add("*");
        if (!TryInitializePicker(picker)) return;
        StorageFolder? folder = await picker.PickSingleFolderAsync();
        if (folder is not null) await ImportPathsAsync([folder.Path]);
    }

    private async Task ImportPathsAsync(IEnumerable<string> paths)
    {
        if (_busy) return;
        string[] files = ExpandPhotoPaths(paths).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var known = new HashSet<string>(_photos.Select(photo => Path.GetFullPath(photo.SourcePath)), StringComparer.OrdinalIgnoreCase);
        string[] additions = files.Where(path => !known.Contains(path)).ToArray();
        if (additions.Length == 0)
        {
            Shell?.ShowToast(files.Length == 0 ? "没有找到支持的照片。" : "这些照片已经在当前画布中。");
            return;
        }

        var failures = new List<string>();
        var candidates = new List<PhotoLayoutPhoto>();
        foreach (string path in additions.OrderBy(Path.GetFileName, NaturalPathComparer.Instance))
        {
            try
            {
                (int width, int height) = await WicImageProbe.ReadAsync(path, default);
                candidates.Add(new PhotoLayoutPhoto
                {
                    SourcePath = Path.GetFullPath(path),
                    PixelWidth = width,
                    PixelHeight = height,
                    Width = width / 10.0,
                    Height = height / 10.0,
                    ImageScale = 1
                });
            }
            catch (Exception error)
            {
                failures.Add(Path.GetFileName(path) + "：" + error.Message);
            }
        }

        if (failures.Count > 0)
        {
            Feedback.Text = $"本次导入未添加；{failures.Count} 张照片无法读取尺寸。";
            Shell?.ShowToast(Feedback.Text, ToastSeverity.Warning, string.Join(Environment.NewLine, failures.Take(5)));
            return;
        }

        var combined = _photos.Concat(candidates).ToList();
        PhotoLayoutBatchValidation validation = PhotoLayoutBatchPlanner.Validate(combined);
        if (!validation.IsCompatible)
        {
            string details = string.Join("、", combined
                .Where(photo => validation.IncompatiblePhotoIds.Contains(photo.Id))
                .Select(photo => $"{Path.GetFileName(photo.SourcePath)}（{photo.PixelWidth}×{photo.PixelHeight}）")
                .Take(8));
            Feedback.Text = _photos.Count == 0
                ? validation.Message
                : "新增照片与当前拼接不匹配，原来的照片和顺序没有改变。";
            if (!string.IsNullOrWhiteSpace(details)) Feedback.Text += " 不匹配：" + details;
            Shell?.ShowToast(Feedback.Text, ToastSeverity.Warning);
            return;
        }

        if (_photos.Count == 0) _orientation = validation.DefaultOrientation;
        else if (_orientation == PhotoLayoutOrientation.Horizontal && !validation.CanHorizontal
            || _orientation == PhotoLayoutOrientation.Vertical && !validation.CanVertical)
            _orientation = validation.DefaultOrientation;
        _photos.AddRange(candidates);
        _batchReady = true;
        PhotoLayoutBatchPlanner.ApplyLayout(_photos, _orientation);
        FitToWindow();
        RefreshScene();
        foreach (PhotoLayoutPhoto photo in candidates) await LoadPreviewAsync(photo);
        FitToWindow();
        SaveState();
        Feedback.Text = $"已自动拼好 {_photos.Count} 张照片，可以拖动调整顺序。";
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

    private async Task LoadPreviewsAsync(IEnumerable<PhotoLayoutPhoto> photos)
    {
        foreach (PhotoLayoutPhoto photo in photos) await LoadPreviewAsync(photo);
        RefreshScene();
    }

    private async Task LoadPreviewAsync(PhotoLayoutPhoto photo)
    {
        if (!_visuals.TryGetValue(photo.Id, out PhotoVisual? visual))
        {
            RefreshScene();
            if (!_visuals.TryGetValue(photo.Id, out visual)) return;
        }
        if (!File.Exists(photo.SourcePath))
        {
            visual.Missing.Visibility = Visibility.Visible;
            _previewLoaded.Add(photo.Id);
            return;
        }
        try
        {
            StorageFile file = await StorageFile.GetFileFromPathAsync(photo.SourcePath);
            using var stream = await file.OpenReadAsync();
            var bitmap = new BitmapImage { DecodePixelWidth = Math.Min(PreviewWidth, Math.Max(1, photo.PixelWidth)) };
            await bitmap.SetSourceAsync(stream);
            if (!_visuals.TryGetValue(photo.Id, out visual)) return;
            visual.Image.Source = bitmap;
            visual.Missing.Visibility = Visibility.Collapsed;
            _previewLoaded.Add(photo.Id);
            RenderPhoto(photo);
        }
        catch (Exception error)
        {
            if (_visuals.TryGetValue(photo.Id, out visual)) visual.Missing.Visibility = Visibility.Visible;
            _previewLoaded.Add(photo.Id);
            MediaTools.Core.Logging.AppLog.Warn("照片拼版", $"预览读取失败：{photo.SourcePath} 原因={error.Message}");
        }
    }

    private void RefreshScene()
    {
        var previews = new Dictionary<Guid, ImageSource?>();
        foreach (var pair in _visuals) previews.Add(pair.Key, pair.Value.Image.Source);
        LayoutCanvas.Children.Clear();
        _visuals.Clear();
        _groupVisuals.Clear();
        UpdateCanvasGeometry();
        IReadOnlyList<PhotoLayoutGroup> groups = GetGroups();
        NormalizeSelection(groups);
        foreach (PhotoLayoutPhoto photo in _photos)
        {
            PhotoVisual visual = CreatePhotoVisual(photo);
            if (previews.TryGetValue(photo.Id, out ImageSource? preview)) visual.Image.Source = preview;
            _visuals.Add(photo.Id, visual);
            LayoutCanvas.Children.Add(visual.Root);
            RenderPhoto(photo);
        }
        ApplySelectionStyles(groups);
        UpdateStatus();
    }

    private PhotoVisual CreatePhotoVisual(PhotoLayoutPhoto photo)
    {
        var visual = new PhotoVisual();
        visual.Root.Tag = photo.Id;
        visual.Missing.Tag = photo.Id;
        visual.Missing.Style = Application.Current.Resources["StudioGhostButtonStyle"] as Style;
        visual.Missing.Click += OnRelinkPhoto;
        visual.ImageLayer.Children.Add(visual.Image);
        visual.LabelBackground.Child = visual.Label;
        visual.LabelBackground.Background = Brush("StudioSurfaceCardBrush");
        visual.Root.Children.Add(visual.ImageLayer);
        visual.Root.Children.Add(visual.Frame);
        visual.Root.Children.Add(visual.LabelBackground);
        visual.Root.Children.Add(visual.Missing);
        visual.Root.Children.Add(visual.RotationLayer);
        for (int index = 0; index < 4; index++)
        {
            var handle = new Border
            {
                Width = 11,
                Height = 11,
                CornerRadius = new CornerRadius(6),
                Background = Brush("StudioAccentBrush"),
                BorderBrush = Brush("StudioSurfaceCardBrush"),
                BorderThickness = new Thickness(1),
                Tag = photo.Id
            };
            handle.PointerPressed += OnRotationHandlePressed;
            ToolTipService.SetToolTip(handle, "拖动旋转");
            AutomationProperties.SetName(handle, "照片旋转手柄");
            AutomationProperties.SetAutomationId(handle, $"PhotoLayoutRotate_{index + 1}_{photo.Id:N}");
            visual.RotationLayer.Children.Add(handle);
            visual.RotationHandles.Add(handle);
        }
        AutomationProperties.SetName(visual.Root, Path.GetFileName(photo.SourcePath));
        AutomationProperties.SetAutomationId(visual.Root, "PhotoLayoutPhoto_" + photo.Id.ToString("N"));
        visual.Root.PointerPressed += OnPhotoPointerPressed;
        visual.Root.PointerMoved += OnPhotoPointerMoved;
        visual.Root.PointerReleased += OnPhotoPointerReleased;
        visual.Root.PointerCaptureLost += OnPhotoPointerCaptureLost;
        visual.Root.PointerCanceled += OnPhotoPointerReleased;
        visual.Root.PointerWheelChanged += OnPhotoWheel;
        return visual;
    }

    private void AddGroupFrame(PhotoLayoutGroup group)
    {
        var frame = new Button
        {
            Background = new SolidColorBrush(global::Microsoft.UI.Colors.Transparent),
            BorderBrush = Brush("StudioBorderStrongBrush"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(0),
            MinWidth = 0,
            MinHeight = 0,
            Style = (Style)Resources["PhotoLayoutGroupFrame"],
            Tag = group.Photos.Select(photo => photo.Id).ToArray()
        };
        var visual = new GroupVisual(frame, group.Photos.Select(photo => photo.Id).ToArray());
        frame.PointerPressed += (sender, args) => OnGroupPointerPressed(visual, args);
        frame.PointerMoved += OnPhotoPointerMoved;
        frame.PointerReleased += OnPhotoPointerReleased;
        frame.PointerCaptureLost += OnPhotoPointerCaptureLost;
        frame.PointerCanceled += OnPhotoPointerReleased;
        frame.Click += (_, _) =>
        {
            PhotoLayoutGroup? current = GetGroups().FirstOrDefault(candidate =>
                candidate.Photos.Any(photo => visual.PhotoIds.Contains(photo.Id)));
            if (current is not null) SelectGroup(current, false);
        };
        frame.IsHitTestVisible = true;
        AutomationProperties.SetName(frame, $"照片组，{group.Photos.Count} 张");
        AutomationProperties.SetAutomationId(frame, "PhotoLayoutGroup_" + group.Key.ToString("N"));
        Canvas.SetZIndex(frame, 0);
        LayoutCanvas.Children.Add(frame);
        _groupVisuals.Add(visual);
        RenderGroupFrame(visual, group);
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
        visual.RotationLayer.Width = width;
        visual.RotationLayer.Height = height;
        visual.Root.Clip = new RectangleGeometry { Rect = new Rect(0, 0, width, height) };
        visual.ImageLayer.Clip = new RectangleGeometry { Rect = new Rect(0, 0, width, height) };
        Canvas.SetLeft(visual.Root, (photo.X - _originX) * _zoom);
        Canvas.SetTop(visual.Root, (photo.Y - _originY) * _zoom);

        visual.Label.Text = Path.GetFileName(photo.SourcePath);
        visual.LabelBackground.Visibility = Visibility.Collapsed;
        bool selected = _selectedPhotoIds.Contains(photo.Id);
        visual.LabelBackground.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        visual.Frame.BorderBrush = Brush(selected ? "StudioAccentBrush" : "StudioBorderStrongBrush");
        visual.Frame.BorderThickness = new Thickness(selected ? 2 : 1);

        if (photo.PixelWidth <= 0 || photo.PixelHeight <= 0 || visual.Image.Source is null) return;
        double fit = Math.Max(photo.Width / photo.PixelWidth, photo.Height / photo.PixelHeight);
        double imageWidth = photo.PixelWidth * fit * Math.Clamp(photo.ImageScale, 1, 6) * _zoom;
        double imageHeight = photo.PixelHeight * fit * Math.Clamp(photo.ImageScale, 1, 6) * _zoom;
        double panX = Math.Max(0, imageWidth - width) / 2 * Math.Clamp(photo.ImageOffsetX, -1, 1);
        double panY = Math.Max(0, imageHeight - height) / 2 * Math.Clamp(photo.ImageOffsetY, -1, 1);
        visual.Image.Width = imageWidth;
        visual.Image.Height = imageHeight;
        visual.Image.RenderTransformOrigin = new Point(0.5, 0.5);
        visual.Image.RenderTransform = new RotateTransform { Angle = PhotoLayoutEngine.NormalizeRotation(photo.RotationDegrees) };
        Canvas.SetLeft(visual.Image, (width - imageWidth) / 2 - panX);
        Canvas.SetTop(visual.Image, (height - imageHeight) / 2 - panY);

        bool showRotationHandles = _selectedPhotoIds.Count == 1 && _selectedPhotoIds.Contains(photo.Id) && !_busy;
        visual.RotationLayer.Visibility = Visibility.Collapsed;
        visual.RotationLayer.IsHitTestVisible = showRotationHandles;
        if (showRotationHandles)
        {
            Point[] corners = [new(0, 0), new(width, 0), new(0, height), new(width, height)];
            for (int index = 0; index < visual.RotationHandles.Count; index++)
            {
                Border handle = visual.RotationHandles[index];
                Canvas.SetLeft(handle, corners[index].X - handle.Width / 2);
                Canvas.SetTop(handle, corners[index].Y - handle.Height / 2);
            }
        }
    }

    private void RenderGroupFrame(GroupVisual visual, PhotoLayoutGroup group)
    {
        double pad = 8;
        double left = (group.Bounds.Left - _originX) * _zoom - pad;
        double top = (group.Bounds.Top - _originY) * _zoom - pad;
        visual.Frame.Width = group.Bounds.Width * _zoom + pad * 2;
        visual.Frame.Height = group.Bounds.Height * _zoom + pad * 2;
        Canvas.SetLeft(visual.Frame, left);
        Canvas.SetTop(visual.Frame, top);
        bool selected = group.Photos.Any(photo => _selectedPhotoIds.Contains(photo.Id));
        visual.Frame.BorderBrush = Brush(selected ? "StudioAccentBrush" : "StudioBorderStrongBrush");
        visual.Frame.BorderThickness = new Thickness(selected ? 2 : 1);
    }

    private void UpdateCanvasGeometry()
    {
        double viewWidth = Math.Max(320, CanvasScroll.ActualWidth - 12);
        double viewHeight = Math.Max(260, CanvasScroll.ActualHeight - 12);
        if (_photos.Count == 0)
        {
            _originX = _originY = 0;
            LayoutCanvas.Width = viewWidth;
            LayoutCanvas.Height = viewHeight;
            ZoomLabel.Text = $"{_zoom:P0}";
            return;
        }
        PhotoLayoutBounds bounds = PhotoLayoutEngine.BoundsOf(_photos);
        _originX = Math.Min(0, bounds.Left - 40);
        _originY = Math.Min(0, bounds.Top - 40);
        LayoutCanvas.Width = Math.Max(viewWidth, (bounds.Right - _originX + 40) * _zoom);
        LayoutCanvas.Height = Math.Max(viewHeight, (bounds.Bottom - _originY + 40) * _zoom);
        ZoomLabel.Text = $"{_zoom:P0}";
    }

    private void UpdateGroupFrames()
    {
        IReadOnlyList<PhotoLayoutGroup> groups = GetGroups();
        foreach (GroupVisual visual in _groupVisuals)
        {
            PhotoLayoutGroup? group = groups.FirstOrDefault(candidate => candidate.Photos.Any(photo => visual.PhotoIds.Contains(photo.Id)));
            if (group is not null) RenderGroupFrame(visual, group);
        }
    }

    private void ApplySelectionStyles()
    {
        ApplySelectionStyles(GetGroups());
    }

    private void ApplySelectionStyles(IReadOnlyList<PhotoLayoutGroup> groups)
    {
        foreach (PhotoLayoutGroup group in groups)
        {
            bool selected = group.Photos.Any(photo => _selectedPhotoIds.Contains(photo.Id));
            foreach (PhotoLayoutPhoto photo in group.Photos)
            {
                if (!_visuals.TryGetValue(photo.Id, out PhotoVisual? visual)) continue;
                visual.LabelBackground.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
                visual.Frame.BorderBrush = Brush(selected ? "StudioAccentBrush" : "StudioBorderStrongBrush");
                visual.Frame.BorderThickness = new Thickness(selected ? 2 : 1);
                bool showRotationHandles = selected && group.Photos.Count == 1 && !_busy;
                visual.RotationLayer.Visibility = showRotationHandles ? Visibility.Visible : Visibility.Collapsed;
                visual.RotationLayer.IsHitTestVisible = showRotationHandles;
            }
            GroupVisual? frame = _groupVisuals.FirstOrDefault(candidate => candidate.PhotoIds.Any(id => group.Photos.Any(photo => photo.Id == id)));
            if (frame is not null)
            {
                frame.Frame.BorderBrush = Brush(selected ? "StudioAccentBrush" : "StudioBorderStrongBrush");
                frame.Frame.BorderThickness = new Thickness(selected ? 2 : 1);
            }
        }
    }

    private void NormalizeSelection(IReadOnlyList<PhotoLayoutGroup> groups)
    {
        foreach (PhotoLayoutGroup group in groups)
            if (group.Photos.Any(photo => _selectedPhotoIds.Contains(photo.Id)))
                foreach (PhotoLayoutPhoto photo in group.Photos) _selectedPhotoIds.Add(photo.Id);
    }

    private void UpdateStatus()
    {
        IReadOnlyList<PhotoLayoutGroup> groups = GetGroups();
        PhotoLayoutBatchValidation validation = PhotoLayoutBatchPlanner.Validate(_photos);
        CanvasSummary.Text = _photos.Count == 0 ? "导入照片后自动拼接" : $"{_photos.Count} 张照片 · {_orientation switch { PhotoLayoutOrientation.Horizontal => "横拼", _ => "竖拼" }}";
        PhotoCount.Text = $"照片：{_photos.Count} 张";
        GroupCount.Text = validation.IsCompatible ? "尺寸检查：通过" : "尺寸检查：未通过";
        SelectionCount.Text = _photos.Count == 0 ? string.Empty : "拖动照片即可调整顺序";
        UngroupedWarning.Text = validation.IsCompatible ? string.Empty : validation.Message;
        EmptyHint.Visibility = _photos.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ExportButton.IsEnabled = _photos.Count > 0 && !_busy;
        ClearButton.IsEnabled = _photos.Count > 0 && !_busy;
        HorizontalButton.IsEnabled = !_busy && validation.CanHorizontal;
        VerticalButton.IsEnabled = !_busy && validation.CanVertical;
        HorizontalButton.Label = _orientation == PhotoLayoutOrientation.Horizontal ? "横拼 ✓" : "横拼";
        VerticalButton.Label = _orientation == PhotoLayoutOrientation.Vertical ? "竖拼 ✓" : "竖拼";
        PickPhotos.IsEnabled = PickFolder.IsEnabled = FitButton.IsEnabled = !_busy;
        ExportFormat.IsEnabled = MaximumFileSize.IsEnabled = ExportPpi.IsEnabled = ExportWidth.IsEnabled = !_busy;
        BackgroundColorButton.IsEnabled = TransparentBackgroundCheck.IsEnabled = !_busy;
        OpenOutputFolderCheck.IsEnabled = !_busy;
        UpdateEditorControls(groups);
        UpdateExportSettingsPresentation();
        UpdateUndoButtons();
    }

    private void SetOrientation(PhotoLayoutOrientation orientation)
    {
        if (_busy || _photos.Count == 0) return;
        PhotoLayoutBatchValidation validation = PhotoLayoutBatchPlanner.Validate(_photos);
        if (orientation == PhotoLayoutOrientation.Horizontal && !validation.CanHorizontal
            || orientation == PhotoLayoutOrientation.Vertical && !validation.CanVertical)
        {
            Feedback.Text = "当前照片尺寸不支持这个方向。";
            return;
        }
        string snapshot = SnapshotPhotos();
        _orientation = orientation;
        PhotoLayoutBatchPlanner.ApplyLayout(_photos, _orientation);
        RecordUndo(snapshot);
        RefreshScene();
        SaveState();
        FitToWindow();
    }

    private void OnHorizontalLayout(object sender, RoutedEventArgs args) => SetOrientation(PhotoLayoutOrientation.Horizontal);
    private void OnVerticalLayout(object sender, RoutedEventArgs args) => SetOrientation(PhotoLayoutOrientation.Vertical);

    private PhotoLayoutPhoto? EditablePhoto(IReadOnlyList<PhotoLayoutGroup> groups)
    {
        if (_selectedPhotoIds.Count != 1) return null;
        Guid id = _selectedPhotoIds.First();
        PhotoLayoutGroup? group = groups.FirstOrDefault(item => item.Photos.Any(photo => photo.Id == id));
        return group?.Photos.Count == 1 ? group.Photos[0] : null;
    }

    private void UpdateEditorControls(IReadOnlyList<PhotoLayoutGroup> groups)
    {
        PhotoLayoutPhoto? photo = EditablePhoto(groups);
        bool enabled = photo is not null && !_busy;
        EditHint.Text = photo is null
            ? "先选中一张未贴合的照片。"
            : $"正在编辑：{Path.GetFileName(photo.SourcePath)}";
        foreach (Button button in CropPresetPanel.Children.OfType<Button>()) button.IsEnabled = enabled;
        ScalePhotoDownButton.IsEnabled = ScalePhotoUpButton.IsEnabled = enabled;
        RotationValue.Text = photo is null ? "旋转 —" : $"旋转 {PhotoLayoutEngine.NormalizeRotation(photo.RotationDegrees):0.#}°";
        ResetRotationButton.IsEnabled = enabled && Math.Abs(photo!.RotationDegrees % 360) > 0.01;
        UpdateWatermarkSourceAvailability();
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
        SaveWatermarkState();
    }

    private async void OnImportWatermark(object sender, RoutedEventArgs args)
    {
        if (_busy) return;
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
        foreach (string extension in ImageExtensions) picker.FileTypeFilter.Add(extension);
        if (!TryInitializePicker(picker)) return;
        StorageFile? file = await picker.PickSingleFileAsync();
        if (file is null) return;
        try
        {
            await WicImageProbe.ReadAsync(file.Path, default);
            _watermark.SourcePath = file.Path;
            _watermark.Opacity = 1;
            _watermark.TopEnabled = false;
            _watermark.BottomEnabled = false;
            LoadWatermarkSources();
            WatermarkSources.SelectedItem = _watermarkSources.FirstOrDefault(source =>
                string.Equals(source.Path, file.Path, StringComparison.OrdinalIgnoreCase));
            LoadWatermarkControls();
            SaveWatermarkState();
            Feedback.Text = "水印图片已载入；可拖动分割线拆分上下部分。";
        }
        catch (Exception error)
        {
            Feedback.Text = "无法读取这张水印图片：" + error.Message;
            Shell?.ShowToast("水印图片读取失败。", ToastSeverity.Warning, error.Message);
        }
    }

    private void OnWatermarkEnabledChanged(object sender, RoutedEventArgs args)
    {
        if (_watermarkSyncing) return;
        _watermark.TopEnabled = WatermarkTopEnabled.IsChecked == true;
        _watermark.BottomEnabled = WatermarkBottomEnabled.IsChecked == true;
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
        SaveWatermarkState();
    }

    private void OnWatermarkPreviewSizeChanged(object sender, SizeChangedEventArgs args) => UpdateWatermarkPreview();

    private void UpdateWatermarkPreview()
    {
        if (WatermarkPreviewImage is null || WatermarkSplitLine is null || WatermarkPreview is null) return;
        double width = Math.Max(0, WatermarkPreview.ActualWidth);
        double height = Math.Max(0, WatermarkPreview.ActualHeight);
        WatermarkPreviewImage.Width = width;
        WatermarkPreviewImage.Height = height;
        WatermarkPreviewImage.Source = !string.IsNullOrWhiteSpace(_watermark.SourcePath) && File.Exists(_watermark.SourcePath)
            ? new BitmapImage { UriSource = new Uri(Path.GetFullPath(_watermark.SourcePath)) }
            : null;
        WatermarkSplitLine.Width = width;
        Canvas.SetLeft(WatermarkSplitLine, 0);
        Canvas.SetTop(WatermarkSplitLine, height * _watermark.SplitRatio - WatermarkSplitLine.Height / 2);
        WatermarkSplitLine.Visibility = WatermarkPreviewImage.Source is null ? Visibility.Collapsed : Visibility.Visible;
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
    }

    private string SnapshotPhotos() => JsonSerializer.Serialize(_photos, JsonOptions);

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
        if (_busy || from.Count == 0) return;
        string current = SnapshotPhotos();
        string snapshot = from[^1];
        from.RemoveAt(from.Count - 1);
        to.Add(current);
        try
        {
            List<PhotoLayoutPhoto> restored = JsonSerializer.Deserialize<List<PhotoLayoutPhoto>>(snapshot, JsonOptions) ?? [];
            _photos.Clear();
            _photos.AddRange(restored);
            _selectedPhotoIds.RemoveWhere(id => !_photos.Any(photo => photo.Id == id));
            RefreshScene();
            SaveState();
            _ = LoadPreviewsAsync(_photos.Where(photo => !_previewLoaded.Contains(photo.Id)).ToArray());
            Feedback.Text = from == _undoHistory ? "已撤销。" : "已重做。";
        }
        catch (JsonException error)
        {
            from.Add(snapshot);
            to.RemoveAt(to.Count - 1);
            Feedback.Text = "无法恢复这一步操作：" + error.Message;
        }
        UpdateUndoButtons();
    }

    private void ApplyCropPreset(CropPreset preset)
    {
        PhotoLayoutPhoto? photo = EditablePhoto(GetGroups());
        if (_busy || photo is null) return;
        double ratio = preset.Ratio < 0
            ? photo.PixelWidth > 0 && photo.PixelHeight > 0 ? (double)photo.PixelWidth / photo.PixelHeight : photo.Width / photo.Height
            : preset.Ratio;
        string snapshot = SnapshotPhotos();
        PhotoLayoutEngine.SetCropAspectRatio(photo, ratio);
        RecordUndo(snapshot);
        RefreshScene();
        SaveState();
        Feedback.Text = preset.Ratio == 0 ? "已切换为自由裁切。" : $"已应用 {preset.Label} 裁切比例。";
    }

    private void ScaleSelectedPhoto(double factor)
    {
        PhotoLayoutPhoto? photo = EditablePhoto(GetGroups());
        if (_busy || photo is null) return;
        string snapshot = SnapshotPhotos();
        PhotoLayoutEngine.ScalePhoto(photo, factor);
        RecordUndo(snapshot);
        RefreshScene();
        SaveState();
    }

    private void OnScalePhotoDown(object sender, RoutedEventArgs args) => ScaleSelectedPhoto(0.9);
    private void OnScalePhotoUp(object sender, RoutedEventArgs args) => ScaleSelectedPhoto(1.1);

    private void OnResetRotation(object sender, RoutedEventArgs args)
    {
        PhotoLayoutPhoto? photo = EditablePhoto(GetGroups());
        if (_busy || photo is null || Math.Abs(photo.RotationDegrees % 360) < 0.01) return;
        RecordUndo(SnapshotPhotos());
        photo.RotationDegrees = 0;
        RefreshScene();
        SaveState();
    }

    private void OnUndo(object sender, RoutedEventArgs args) => Undo();
    private void OnRedo(object sender, RoutedEventArgs args) => Redo();

    private IReadOnlyList<PhotoLayoutGroup> GetGroups() => PhotoLayoutEngine.GetGroups(_photos);

    private PhotoLayoutGroup[] SelectedGroups(IReadOnlyList<PhotoLayoutGroup> groups) => groups
        .Where(group => group.Photos.Any(photo => _selectedPhotoIds.Contains(photo.Id)))
        .OrderBy(group => group.Bounds.Top).ThenBy(group => group.Bounds.Left).ToArray();

    private void SelectGroup(PhotoLayoutGroup group, bool control)
    {
        Guid[] ids = group.Photos.Select(photo => photo.Id).ToArray();
        bool wasSelected = ids.Any(_selectedPhotoIds.Contains);
        if (!control) _selectedPhotoIds.Clear();
        if (control && wasSelected)
            foreach (Guid id in ids) _selectedPhotoIds.Remove(id);
        else
            foreach (Guid id in ids) _selectedPhotoIds.Add(id);
        ApplySelectionStyles();
        UpdateStatus();
    }

    private void OnPhotoPointerPressed(object sender, PointerRoutedEventArgs args)
    {
        if (_busy || sender is not Grid root || root.Tag is not Guid id || _photos.FirstOrDefault(photo => photo.Id == id) is not PhotoLayoutPhoto photo) return;
        PhotoLayoutGroup? group = GetGroups().FirstOrDefault(candidate => candidate.Photos.Any(member => member.Id == id));
        if (group is null) return;
        bool control = args.KeyModifiers.HasFlag(VirtualKeyModifiers.Control);
        SelectGroup(group, control);
        if (control || !args.GetCurrentPoint(root).Properties.IsLeftButtonPressed) { args.Handled = true; return; }

        Point local = args.GetCurrentPoint(root).Position;
        double width = Math.Max(1, root.ActualWidth);
        double height = Math.Max(1, root.ActualHeight);
        BeginDrag(root, args, photo, DragKind.MovePhoto, ResizeEdges.None, [photo]);
        args.Handled = true;
    }

    private void OnGroupPointerPressed(GroupVisual visual, PointerRoutedEventArgs args)
    {
        if (_busy || !args.GetCurrentPoint(visual.Frame).Properties.IsLeftButtonPressed) return;
        PhotoLayoutPhoto[] members = _photos.Where(photo => visual.PhotoIds.Contains(photo.Id)).ToArray();
        PhotoLayoutGroup? group = GetGroups().FirstOrDefault(candidate => candidate.Photos.Any(photo => members.Any(member => member.Id == photo.Id)));
        if (group is null) return;
        bool control = args.KeyModifiers.HasFlag(VirtualKeyModifiers.Control);
        SelectGroup(group, control);
        if (control) { args.Handled = true; return; }
        BeginDrag(visual.Frame, args, group.Photos[0], DragKind.MoveGroup, ResizeEdges.None, group.Photos);
        args.Handled = true;
    }

    private void BeginDrag(UIElement source, PointerRoutedEventArgs args, PhotoLayoutPhoto photo,
        DragKind kind, ResizeEdges edges, IReadOnlyCollection<PhotoLayoutPhoto> members)
    {
        if (!source.CapturePointer(args.Pointer)) return;
        Point canvas = args.GetCurrentPoint(LayoutCanvas).Position;
        Point local = args.GetCurrentPoint(source).Position;
        var positions = members.ToDictionary(member => member.Id, member => (member.X, member.Y));
        _drag = new PhotoLayoutDragState
        {
            Source = source,
            PointerId = args.Pointer.PointerId,
            Kind = kind,
            StartCanvas = canvas,
            LastCanvas = canvas,
            PhotoId = photo.Id,
            StartPositions = positions,
            StartX = photo.X,
            StartY = photo.Y,
            StartWidth = photo.Width,
            StartHeight = photo.Height,
            StartOffsetX = photo.ImageOffsetX,
            StartOffsetY = photo.ImageOffsetY,
            StartRotation = photo.RotationDegrees,
            StartAngle = AngleAt(local, photo.Width, photo.Height),
            StartSnapshot = SnapshotPhotos(),
            StartLocal = local,
            Edges = edges
        };
    }

    private void OnRotationHandlePressed(object sender, PointerRoutedEventArgs args)
    {
        if (_busy || sender is not Border handle || handle.Tag is not Guid id
            || _visuals.GetValueOrDefault(id) is not PhotoVisual visual
            || _photos.FirstOrDefault(photo => photo.Id == id) is not PhotoLayoutPhoto photo
            || GetGroups().FirstOrDefault(group => group.Photos.Any(item => item.Id == id)) is not PhotoLayoutGroup group
            || group.Photos.Count != 1)
            return;
        if (!args.GetCurrentPoint(handle).Properties.IsLeftButtonPressed) return;
        SelectGroup(group, false);
        BeginDrag(visual.Root, args, photo, DragKind.RotatePhoto, ResizeEdges.None, group.Photos);
        args.Handled = true;
    }

    private static double AngleAt(Point point, double width, double height) =>
        Math.Atan2(point.Y - height / 2, point.X - width / 2) * 180 / Math.PI;

    private static double SignedAngleDelta(double angle) =>
        angle > 180 ? angle - 360 : angle < -180 ? angle + 360 : angle;

    private void OnPhotoPointerMoved(object sender, PointerRoutedEventArgs args) => UpdateDrag(args);

    private void UpdateDrag(PointerRoutedEventArgs args)
    {
        PhotoLayoutDragState? drag = _drag;
        if (drag is null || args.Pointer.PointerId != drag.PointerId) return;
        Point canvas = args.GetCurrentPoint(LayoutCanvas).Position;
        drag.LastCanvas = canvas;
        double dx = (canvas.X - drag.StartCanvas.X) / _zoom;
        double dy = (canvas.Y - drag.StartCanvas.Y) / _zoom;
        if (!drag.Moved && Math.Abs(dx) + Math.Abs(dy) < 2) return;
        drag.Moved = true;

        if (drag.Kind == DragKind.PanCanvas)
        {
            CanvasScroll.ChangeView(Math.Max(0, drag.StartX - (canvas.X - drag.StartCanvas.X)),
                Math.Max(0, drag.StartY - (canvas.Y - drag.StartCanvas.Y)), null, true);
        }
        else if (drag.Kind == DragKind.MoveGroup)
        {
            foreach (var pair in drag.StartPositions)
                if (_photos.FirstOrDefault(photo => photo.Id == pair.Key) is PhotoLayoutPhoto member)
                {
                    member.X = pair.Value.X + dx;
                    member.Y = pair.Value.Y + dy;
                }
            RenderMovingScene();
        }
        else if (_photos.FirstOrDefault(photo => photo.Id == drag.PhotoId) is PhotoLayoutPhoto photo)
        {
            switch (drag.Kind)
            {
                case DragKind.MovePhoto:
                    photo.X = drag.StartX + dx;
                    photo.Y = drag.StartY + dy;
                    break;
                case DragKind.ResizeFrame:
                    ResizePhoto(photo, drag, dx, dy);
                    break;
                case DragKind.PanImage:
                    Point local = args.GetCurrentPoint(drag.Source).Position;
                    (double imageWidth, double imageHeight) = ImageSize(photo);
                    double frameWidth = Math.Max(1, photo.Width * _zoom);
                    double frameHeight = Math.Max(1, photo.Height * _zoom);
                    double maxX = Math.Max(1, (imageWidth - frameWidth) / 2);
                    double maxY = Math.Max(1, (imageHeight - frameHeight) / 2);
                    photo.ImageOffsetX = Math.Clamp(drag.StartOffsetX - (local.X - drag.StartLocal.X) / maxX, -1, 1);
                    photo.ImageOffsetY = Math.Clamp(drag.StartOffsetY - (local.Y - drag.StartLocal.Y) / maxY, -1, 1);
                    break;
                case DragKind.RotatePhoto:
                    Point rotatePoint = args.GetCurrentPoint(drag.Source).Position;
                    double angle = AngleAt(rotatePoint, drag.StartWidth, drag.StartHeight);
                    photo.RotationDegrees = PhotoLayoutEngine.NormalizeRotation(drag.StartRotation
                        + SignedAngleDelta(angle - drag.StartAngle));
                    break;
            }
            RenderMovingScene();
        }
        args.Handled = true;
    }

    private static void ResizePhoto(PhotoLayoutPhoto photo, PhotoLayoutDragState drag, double dx, double dy)
    {
        bool left = drag.Edges.HasFlag(ResizeEdges.Left), right = drag.Edges.HasFlag(ResizeEdges.Right);
        bool top = drag.Edges.HasFlag(ResizeEdges.Top), bottom = drag.Edges.HasFlag(ResizeEdges.Bottom);
        if (photo.CropAspectRatio > 0)
        {
            double ratio = photo.CropAspectRatio;
            double centerX = drag.StartX + drag.StartWidth / 2;
            double centerY = drag.StartY + drag.StartHeight / 2;
            double width;
            double height;
            if ((left || right) && (top || bottom))
            {
                double requestedWidth = Math.Max(MinimumFrameSize, drag.StartWidth + (right ? dx : -dx));
                double requestedHeight = Math.Max(MinimumFrameSize / ratio, drag.StartHeight + (bottom ? dy : -dy));
                if (Math.Abs(requestedWidth - drag.StartWidth) >= Math.Abs(requestedHeight - drag.StartHeight) * ratio)
                {
                    width = requestedWidth;
                    height = width / ratio;
                }
                else
                {
                    height = requestedHeight;
                    width = height * ratio;
                }
                photo.X = left ? drag.StartX + drag.StartWidth - width : drag.StartX;
                photo.Y = top ? drag.StartY + drag.StartHeight - height : drag.StartY;
            }
            else if (left || right)
            {
                width = Math.Max(MinimumFrameSize, drag.StartWidth + (right ? dx : -dx));
                height = width / ratio;
                photo.X = left ? drag.StartX + drag.StartWidth - width : drag.StartX;
                photo.Y = centerY - height / 2;
            }
            else if (top || bottom)
            {
                height = Math.Max(MinimumFrameSize / ratio, drag.StartHeight + (bottom ? dy : -dy));
                width = height * ratio;
                photo.Y = top ? drag.StartY + drag.StartHeight - height : drag.StartY;
                photo.X = centerX - width / 2;
            }
            return;
        }
        if (left)
        {
            double edge = drag.StartX + drag.StartWidth;
            photo.X = Math.Min(drag.StartX + dx, edge - MinimumFrameSize);
            photo.Width = edge - photo.X;
        }
        else if (right) photo.Width = Math.Max(MinimumFrameSize, drag.StartWidth + dx);
        if (top)
        {
            double edge = drag.StartY + drag.StartHeight;
            photo.Y = Math.Min(drag.StartY + dy, edge - MinimumFrameSize);
            photo.Height = edge - photo.Y;
        }
        else if (bottom) photo.Height = Math.Max(MinimumFrameSize, drag.StartHeight + dy);
    }

    private void OnPhotoPointerReleased(object sender, PointerRoutedEventArgs args) => FinishDrag(args, true);
    private void OnPhotoPointerCaptureLost(object sender, PointerRoutedEventArgs args) => FinishDrag(args, false);

    private void FinishDrag(PointerRoutedEventArgs args, bool release)
    {
        PhotoLayoutDragState? drag = _drag;
        if (drag is null || args.Pointer.PointerId != drag.PointerId) return;
        drag.LastCanvas = args.GetCurrentPoint(LayoutCanvas).Position;
        if (release) drag.Source.ReleasePointerCapture(args.Pointer);
        _drag = null;
        if (!drag.Moved) return;

        if (drag.Kind == DragKind.MovePhoto
            && _photos.FirstOrDefault(photo => photo.Id == drag.PhotoId) is PhotoLayoutPhoto moving)
        {
            double dropX = drag.LastCanvas.X / _zoom + _originX;
            double dropY = drag.LastCanvas.Y / _zoom + _originY;
            ReorderAfterDrop(moving, dropX, dropY);
        }
        if (drag.Kind != DragKind.PanCanvas) RecordUndo(drag.StartSnapshot);
        RefreshScene();
        SaveState();
    }

    private void ReorderAfterDrop(PhotoLayoutPhoto moving, double dropX, double dropY)
    {
        int oldIndex = _photos.IndexOf(moving);
        if (oldIndex < 0) return;
        var remaining = _photos.Where(photo => photo.Id != moving.Id).ToList();
        double pointer = _orientation == PhotoLayoutOrientation.Horizontal ? dropX : dropY;
        int insertIndex = remaining.Count;
        for (int index = 0; index < remaining.Count; index++)
        {
            double midpoint = _orientation == PhotoLayoutOrientation.Horizontal
                ? remaining[index].X + remaining[index].Width / 2
                : remaining[index].Y + remaining[index].Height / 2;
            if (pointer < midpoint) { insertIndex = index; break; }
        }
        if (insertIndex == oldIndex) return;
        remaining.Insert(Math.Clamp(insertIndex, 0, remaining.Count), moving);
        _photos.Clear();
        _photos.AddRange(remaining);
        PhotoLayoutBatchPlanner.ApplyLayout(_photos, _orientation);
        Feedback.Text = "顺序已调整。";
    }

    private void OnCanvasPointerPressed(object sender, PointerRoutedEventArgs args)
    {
        if (_busy) return;
        if (_spacePressed && args.GetCurrentPoint(LayoutCanvas).Properties.IsLeftButtonPressed)
        {
            if (LayoutCanvas.CapturePointer(args.Pointer))
            {
                Point point = args.GetCurrentPoint(LayoutCanvas).Position;
                _drag = new PhotoLayoutDragState
                {
                    Source = LayoutCanvas,
                    PointerId = args.Pointer.PointerId,
                    Kind = DragKind.PanCanvas,
                    StartCanvas = point,
                    LastCanvas = point,
                    PhotoId = Guid.Empty,
                    StartPositions = [],
                    StartX = CanvasScroll.HorizontalOffset,
                    StartY = CanvasScroll.VerticalOffset,
                    StartWidth = 0,
                    StartHeight = 0,
                    StartOffsetX = 0,
                    StartOffsetY = 0,
                    StartRotation = 0,
                    StartAngle = 0,
                    StartSnapshot = string.Empty,
                    StartLocal = point,
                    Edges = ResizeEdges.None
                };
                args.Handled = true;
            }
            return;
        }
        if (!args.KeyModifiers.HasFlag(VirtualKeyModifiers.Control))
        {
            _selectedPhotoIds.Clear();
            ApplySelectionStyles();
            UpdateStatus();
        }
    }

    private void OnCanvasPointerMoved(object sender, PointerRoutedEventArgs args) => UpdateDrag(args);
    private void OnCanvasPointerReleased(object sender, PointerRoutedEventArgs args) => FinishDrag(args, true);
    private void OnCanvasPointerCaptureLost(object sender, PointerRoutedEventArgs args) => FinishDrag(args, false);

    private void OnKeyDown(object sender, KeyRoutedEventArgs args)
    {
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

    private void OnKeyUp(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Control) _controlPressed = false;
        if (args.Key == VirtualKey.Space) { _spacePressed = false; args.Handled = true; }
    }

    private void OnCanvasWheel(object sender, PointerRoutedEventArgs args)
    {
        int delta = args.GetCurrentPoint(CanvasScroll).Properties.MouseWheelDelta;
        if (delta == 0) return;
        SetZoom(_zoom * Math.Pow(1.1, delta / 120.0));
        args.Handled = true;
    }

    private void OnPhotoWheel(object sender, PointerRoutedEventArgs args)
    {
        if (_busy || sender is not Grid root || root.Tag is not Guid id) return;
        PhotoLayoutPhoto? photo = _photos.FirstOrDefault(item => item.Id == id);
        PhotoLayoutGroup? group = GetGroups().FirstOrDefault(candidate => candidate.Photos.Any(item => item.Id == id));
        if (photo is null || group is null || group.Photos.Count > 1) return;
        int delta = args.GetCurrentPoint(root).Properties.MouseWheelDelta;
        if (delta == 0) return;
        string snapshot = SnapshotPhotos();
        photo.ImageScale = Math.Clamp(photo.ImageScale * Math.Pow(1.1, delta / 120.0), 1, 6);
        RenderPhoto(photo);
        RecordUndo(snapshot);
        SaveState();
        args.Handled = true;
    }

    private (double Width, double Height) ImageSize(PhotoLayoutPhoto photo)
    {
        if (photo.PixelWidth <= 0 || photo.PixelHeight <= 0) return (photo.Width * _zoom, photo.Height * _zoom);
        double fit = Math.Max(photo.Width / photo.PixelWidth, photo.Height / photo.PixelHeight);
        double scale = fit * Math.Clamp(photo.ImageScale, 1, 6) * _zoom;
        return (photo.PixelWidth * scale, photo.PixelHeight * scale);
    }

    private double SnapThreshold => Math.Clamp(18 / Math.Max(0.08, _zoom), 14, 120);

    private void OnZoomIn(object sender, RoutedEventArgs args) => SetZoom(_zoom * 1.15);
    private void OnZoomOut(object sender, RoutedEventArgs args) => SetZoom(_zoom / 1.15);

    private void SetZoom(double zoom)
    {
        _zoom = Math.Clamp(zoom, 0.08, 1.25);
        UpdateCanvasGeometry();
        foreach (PhotoLayoutPhoto photo in _photos) RenderPhoto(photo);
        UpdateGroupFrames();
    }

    private void OnFit(object sender, RoutedEventArgs args) => FitToWindow();

    private void FitToWindow()
    {
        if (_photos.Count == 0) { SetZoom(0.5); return; }
        PhotoLayoutBounds bounds = PhotoLayoutEngine.BoundsOf(_photos);
        double width = Math.Max(1, CanvasScroll.ActualWidth - 80);
        double height = Math.Max(1, CanvasScroll.ActualHeight - 80);
        _zoom = Math.Clamp(Math.Min(width / (bounds.Width + ImportGap * 2), height / (bounds.Height + ImportGap * 2)), 0.08, 1.25);
        UpdateCanvasGeometry();
        foreach (PhotoLayoutPhoto photo in _photos) RenderPhoto(photo);
        UpdateGroupFrames();
        CanvasScroll.ChangeView(0, 0, null, true);
    }

    private void RenderMovingScene()
    {
        UpdateCanvasGeometry();
        foreach (PhotoLayoutPhoto photo in _photos) RenderPhoto(photo);
        UpdateGroupFrames();
    }

    private void OnClear(object sender, RoutedEventArgs args) => _ = ConfirmClearAsync();

    private async Task ConfirmClearAsync()
    {
        if (_busy || _photos.Count == 0) return;
        IReadOnlyList<PhotoLayoutGroup> groups = GetGroups();
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            Title = "清空照片拼版",
            Content = $"将清除画布上的 {_photos.Count} 张照片和 {groups.Count} 个组；原图不会删除。",
            PrimaryButtonText = "清空画布",
            CloseButtonText = "取消"
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        _photos.Clear();
        _selectedPhotoIds.Clear();
        _previewLoaded.Clear();
        _undoHistory.Clear();
        _redoHistory.Clear();
        SaveState();
        RefreshScene();
        Feedback.Text = "画布已清空，可以开始新一轮。";
    }

    private async void OnExport(object sender, RoutedEventArgs args)
    {
        if (_busy) return;
        PhotoLayoutBatchValidation validation = PhotoLayoutBatchPlanner.Validate(_photos);
        if (_photos.Count == 0 || !validation.IsCompatible)
        {
            Feedback.Text = validation.Message;
            Shell?.ShowToast("请先导入符合尺寸规则的照片。", ToastSeverity.Warning);
            return;
        }

        string? outputDirectory = CurrentOutputDirectory();
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            Feedback.Text = "请先导入照片，再选择输出位置。";
            return;
        }
        PhotoLayoutBatchPlanner.ApplyLayout(_photos, _orientation);
        PhotoLayoutGroup selected = new(Guid.NewGuid(), _photos.ToArray(), PhotoLayoutEngine.BoundsOf(_photos));
        PhotoLayoutWatermark? watermark = _watermark.TopEnabled || _watermark.BottomEnabled ? _watermark.Copy() : null;
        var staged = new List<(string TemporaryPath, string Destination)>();
        var generated = new List<string>();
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
                settings.Format = PhotoLayoutExportFormat.Jpeg;
                string[] destinations = PlanOutputPaths(outputDirectory, 1, ".jpg");
                try
                {
                    for (int index = 0; index < 1; index++)
                    {
                        string temporary = Path.Combine(outputDirectory, $".photolayout-{Guid.NewGuid():N}.stage");
                        staged.Add((temporary, destinations[index]));
                        Feedback.Text = "正在导出拼接图…";
                        var result = await Task.Run(async () => await _exporter.ExportAsync(
                            selected, temporary, settings, watermark, shutdown));
                        task?.Report(100,
                            $"{Path.GetFileName(destinations[index])} · {result.Width}×{result.Height}px");
                    }
                    break;
                }
                catch (PhotoLayoutExportLimitException error)
                {
                    foreach ((string temporary, _) in staged)
                        if (File.Exists(temporary)) File.Delete(temporary);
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
                File.Move(temporary, destination, false);
                generated.Add(destination);
            }
            _selectedPhotoIds.Clear();
            Feedback.Text = $"已导出拼接图：{Path.GetFileName(generated[0])}。";
            Shell?.ShowToast("拼接图导出完成。", ToastSeverity.Success);
            if (_exportSettings.OpenOutputFolder)
            {
                try
                {
                    string targetFile = generated[0];
                    if (File.Exists(targetFile))
                    {
                        MediaTools.Core.Logging.AppLog.Info("照片拼版", $"导出完成，自动打开资源管理器并定位：{targetFile}");
                        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{targetFile}\"") { UseShellExecute = false })?.Dispose();
                    }
                    else
                    {
                        MediaTools.Core.Logging.AppLog.Info("照片拼版", $"导出完成，自动打开输出目录：{outputDirectory}");
                        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{outputDirectory}\"") { UseShellExecute = false })?.Dispose();
                    }
                }
                catch (Exception error)
                {
                    MediaTools.Core.Logging.AppLog.Warn("照片拼版", $"自动打开输出目录失败：{outputDirectory}", error);
                    Feedback.Text += " 输出文件夹未能打开：" + error.Message;
                }
            }
        }
        catch (OperationCanceledException)
        {
            foreach (string path in generated)
                if (File.Exists(path)) File.Delete(path);
            Feedback.Text = "导出已取消，未完成的临时文件已清理。";
        }
        catch (Exception error)
        {
            foreach (string path in generated)
                if (File.Exists(path)) File.Delete(path);
            Feedback.Text = generated.Count == 0 ? "导出失败：" + error.Message : $"已生成 {generated.Count} 张，后续导出失败：{error.Message}";
            if (generated.Count > 0) Feedback.Text = "导出失败，已撤销本批临时输出：" + error.Message;
            Shell?.ShowToast("照片拼版导出失败。", ToastSeverity.Error, error.Message);
        }
        finally
        {
            foreach ((string temporary, _) in staged)
                if (File.Exists(temporary)) File.Delete(temporary);
            SetBusy(false);
            RefreshScene();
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
