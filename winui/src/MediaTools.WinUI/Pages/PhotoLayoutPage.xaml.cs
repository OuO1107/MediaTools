#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using MediaTools.Core;
using MediaTools.Services.PhotoLayout;
using MediaTools.Windows.PhotoLayout;
using MediaTools.Windows.Watermark;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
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

public sealed partial class PhotoLayoutPage : Page
{
    private const double ImportGap = 40;
    private const double MinimumFrameSize = 8;
    private const double EdgeHitSize = 12;
    private const int PreviewWidth = 1600;
    private static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".bmp", ".tif", ".tiff", ".webp", ".heic", ".heif"];
    private static readonly Regex NaturalParts = new(@"(\d+)", RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly List<PhotoLayoutPhoto> _photos;
    private readonly Dictionary<Guid, PhotoVisual> _visuals = [];
    private readonly List<GroupVisual> _groupVisuals = [];
    private readonly HashSet<Guid> _selectedPhotoIds = [];
    private readonly HashSet<Guid> _previewLoaded = [];
    private readonly WicPhotoLayoutExporter _exporter = new();
    private readonly string _statePath = Path.Combine(AppPaths.AppFolder, "photo-layout.json");
    private PhotoLayoutDragState? _drag;
    private double _zoom = 0.5;
    private double _originX;
    private double _originY;
    private bool _spacePressed;
    private bool _busy;

    private enum DragKind { MovePhoto, MoveGroup, ResizeFrame, PanImage, PanCanvas }
    [Flags]
    private enum ResizeEdges { None = 0, Left = 1, Right = 2, Top = 4, Bottom = 8 }

    private sealed class PhotoVisual
    {
        internal Grid Root { get; } = new() { Background = new SolidColorBrush(global::Microsoft.UI.Colors.Transparent) };
        internal Canvas ImageLayer { get; } = new();
        internal Image Image { get; } = new() { Stretch = Stretch.Fill, IsHitTestVisible = false };
        internal Button Frame { get; } = new() { Background = new SolidColorBrush(global::Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(1), IsHitTestVisible = false };
        internal Border LabelBackground { get; } = new() { Height = 22, Padding = new Thickness(5, 1, 5, 1), HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false };
        internal TextBlock Label { get; } = new() { FontSize = 10, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        internal TextBlock Missing { get; } = new() { Text = "原图不可用", FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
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
        internal required Point StartLocal { get; init; }
        internal required ResizeEdges Edges { get; init; }
        internal Point LastCanvas { get; set; }
        internal bool Moved { get; set; }
    }

    public PhotoLayoutPage()
    {
        InitializeComponent();
        UiErrorBlackBox.Attach(this, "照片拼版");
        NavigationCacheMode = NavigationCacheMode.Required;
        _photos = LoadState();
        CanvasScroll.SizeChanged += OnViewportSizeChanged;
        ActualThemeChanged += (_, _) => RefreshScene();
        RefreshScene();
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
        UpdateStatus();
    }

    private static List<PhotoLayoutPhoto> LoadState()
    {
        string path = Path.Combine(AppPaths.AppFolder, "photo-layout.json");
        if (!File.Exists(path)) return [];
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > 32 * 1024 * 1024) throw new InvalidDataException("拼版状态文件超过安全大小限制。");
            return JsonSerializer.Deserialize<List<PhotoLayoutPhoto>>(stream, JsonOptions)?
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

    private void SaveState()
    {
        try
        {
            string directory = Path.GetDirectoryName(_statePath)!;
            Directory.CreateDirectory(directory);
            if (AppPaths.IsTestIsolationEnabled && !AppPaths.IsPathWithinTestRoot(_statePath))
                throw new IOException("测试隔离模式禁止写入测试目录外的拼版状态。");
            string temporary = _statePath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(_photos, JsonOptions));
            File.Move(temporary, _statePath, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            Feedback.Text = "画布未能自动保存：" + error.Message;
            MainWindow.ActiveShell?.ShowToast("拼版画布未能保存。", ToastSeverity.Error, error.Message);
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
                MainWindow.ActiveShell?.ShowToast("隔离模式未接收测试目录外的照片或文件夹。");
                return;
            }
            await ImportPathsAsync(paths);
        }
        catch (Exception error) { MainWindow.ActiveShell?.ShowToast("无法读取拖入的照片或文件夹。", ToastSeverity.Warning, error.Message); }
        finally { deferral.Complete(); }
    }

    private async void OnPickPhotos(object sender, RoutedEventArgs args)
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
        foreach (string extension in ImageExtensions) picker.FileTypeFilter.Add(extension);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(MainWindow.ActiveShell!));
        IReadOnlyList<StorageFile> files = await picker.PickMultipleFilesAsync();
        if (files.Count > 0) await ImportPathsAsync(files.Select(file => file.Path));
    }

    private async void OnPickFolder(object sender, RoutedEventArgs args)
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(MainWindow.ActiveShell!));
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
            MainWindow.ActiveShell?.ShowToast(files.Length == 0 ? "没有找到支持的照片。" : "这些照片已经在当前画布中。");
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            Title = "导入照片",
            Content = $"找到 {additions.Length} 张照片，按文件名自然排序后加入当前画布。",
            PrimaryButtonText = "加入画布",
            CloseButtonText = "取消"
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        double x = _photos.Count == 0 ? 40 : _photos.Min(photo => photo.X);
        double y = _photos.Count == 0 ? 40 : _photos.Max(photo => photo.Y + photo.Height) + ImportGap;
        int added = 0;
        var failures = new List<string>();
        foreach (string path in additions.OrderBy(Path.GetFileName, NaturalPathComparer.Instance))
        {
            if (!File.Exists(path)) continue;
            try
            {
                (int width, int height) = await WicImageProbe.ReadAsync(path, default);
                var photo = new PhotoLayoutPhoto
                {
                    SourcePath = Path.GetFullPath(path),
                    PixelWidth = width,
                    PixelHeight = height,
                    Width = Math.Max(MinimumFrameSize, width / 10.0),
                    Height = Math.Max(MinimumFrameSize, height / 10.0),
                    X = x,
                    Y = y
                };
                _photos.Add(photo);
                y += photo.Height + ImportGap;
                added++;
                await LoadPreviewAsync(photo);
            }
            catch (Exception error)
            {
                failures.Add(Path.GetFileName(path) + "：" + error.Message);
            }
        }

        if (added == 0)
        {
            MainWindow.ActiveShell?.ShowToast("照片无法读取，画布没有变化。", ToastSeverity.Warning,
                failures.FirstOrDefault() ?? "请检查文件是否仍在原位置。");
            return;
        }
        _zoom = Math.Min(_zoom, 360 / Math.Max(1, _photos.Max(photo => Math.Max(photo.Width, photo.Height))));
        FitToWindow();
        RefreshScene();
        SaveState();
        Feedback.Text = failures.Count == 0 ? $"已加入 {added} 张照片。" : $"已加入 {added} 张，跳过 {failures.Count} 张无法读取的照片。";
        if (failures.Count > 0) MainWindow.ActiveShell?.ShowToast(Feedback.Text, ToastSeverity.Warning, failures[0]);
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
        foreach (PhotoLayoutGroup group in groups) AddGroupFrame(group);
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
        visual.ImageLayer.Children.Add(visual.Image);
        visual.LabelBackground.Child = visual.Label;
        visual.LabelBackground.Background = Brush("StudioSurfaceCardBrush");
        visual.Root.Children.Add(visual.ImageLayer);
        visual.Root.Children.Add(visual.Frame);
        visual.Root.Children.Add(visual.LabelBackground);
        visual.Root.Children.Add(visual.Missing);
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
        visual.Root.Clip = new RectangleGeometry { Rect = new Rect(0, 0, width, height) };
        visual.ImageLayer.Clip = new RectangleGeometry { Rect = new Rect(0, 0, width, height) };
        Canvas.SetLeft(visual.Root, (photo.X - _originX) * _zoom);
        Canvas.SetTop(visual.Root, (photo.Y - _originY) * _zoom);

        visual.Label.Text = Path.GetFileName(photo.SourcePath);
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
        Canvas.SetLeft(visual.Image, (width - imageWidth) / 2 - panX);
        Canvas.SetTop(visual.Image, (height - imageHeight) / 2 - panY);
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
        PhotoLayoutGroup[] selected = SelectedGroups(groups);
        int loosePhotos = groups.Where(group => group.Photos.Count == 1).Sum(group => group.Photos.Count);
        CanvasSummary.Text = $"{_photos.Count} 张照片 · {groups.Count} 个组";
        PhotoCount.Text = $"照片：{_photos.Count} 张";
        GroupCount.Text = $"画布：{groups.Count} 组";
        SelectionCount.Text = $"已选：{selected.Length} 组 · 将各导出一张";
        UngroupedWarning.Text = loosePhotos == 0 ? string.Empty : $"{loosePhotos} 张照片还未贴合成组；不影响已选组导出。";
        EmptyHint.Visibility = _photos.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ExportButton.IsEnabled = _photos.Count > 0 && !_busy;
        ClearButton.IsEnabled = _photos.Count > 0 && !_busy;
        PickPhotos.IsEnabled = PickFolder.IsEnabled = FitButton.IsEnabled = !_busy;
    }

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
        ResizeEdges edges = ResizeEdges.None;
        if (local.X <= EdgeHitSize) edges |= ResizeEdges.Left;
        else if (local.X >= width - EdgeHitSize) edges |= ResizeEdges.Right;
        if (local.Y <= EdgeHitSize) edges |= ResizeEdges.Top;
        else if (local.Y >= height - EdgeHitSize) edges |= ResizeEdges.Bottom;

        DragKind kind = group.Photos.Count > 1 ? DragKind.MovePhoto
            : local.Y < EdgeHitSize * 2 ? DragKind.MovePhoto
            : edges != ResizeEdges.None ? DragKind.ResizeFrame : DragKind.PanImage;
        BeginDrag(root, args, photo, kind, edges, group.Photos);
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
            StartLocal = local,
            Edges = edges
        };
    }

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
            }
            RenderMovingScene();
        }
        args.Handled = true;
    }

    private static void ResizePhoto(PhotoLayoutPhoto photo, PhotoLayoutDragState drag, double dx, double dy)
    {
        bool left = drag.Edges.HasFlag(ResizeEdges.Left), right = drag.Edges.HasFlag(ResizeEdges.Right);
        bool top = drag.Edges.HasFlag(ResizeEdges.Top), bottom = drag.Edges.HasFlag(ResizeEdges.Bottom);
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

        if (drag.Kind == DragKind.MoveGroup)
        {
            PhotoLayoutPhoto[] members = _photos.Where(photo => drag.StartPositions.ContainsKey(photo.Id)).ToArray();
            if (PhotoLayoutEngine.TryFindGroupSnap(members, _photos, SnapThreshold, out var delta))
                foreach (PhotoLayoutPhoto photo in members) { photo.X += delta.DeltaX; photo.Y += delta.DeltaY; }
        }
        else if (drag.Kind is DragKind.MovePhoto or DragKind.ResizeFrame
            && _photos.FirstOrDefault(photo => photo.Id == drag.PhotoId) is PhotoLayoutPhoto moving)
        {
            PhotoLayoutPhoto[] others = _photos.Where(photo => photo.Id != moving.Id).ToArray();
            double dropX = drag.LastCanvas.X / _zoom + _originX;
            double dropY = drag.LastCanvas.Y / _zoom + _originY;
            if (PhotoLayoutEngine.TryFindInsertion(others, dropX, dropY, SnapThreshold, moving.Width, moving.Height, out PhotoLayoutInsertion insertion))
            {
                foreach (Guid id in insertion.ShiftedPhotoIds)
                    if (_photos.FirstOrDefault(photo => photo.Id == id) is PhotoLayoutPhoto shifted)
                    {
                        if (insertion.Direction is PhotoLayoutDirection.Left or PhotoLayoutDirection.Right) shifted.X += moving.Width;
                        else shifted.Y += moving.Height;
                    }
                moving.X = insertion.X;
                moving.Y = insertion.Y;
            }
            else if (PhotoLayoutEngine.TryFindSnap(moving, others, SnapThreshold, out PhotoLayoutSnap snap))
            {
                moving.X = snap.X;
                moving.Y = snap.Y;
            }
        }
        RefreshScene();
        SaveState();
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
        if (args.Key == VirtualKey.Space) { _spacePressed = true; args.Handled = true; }
    }

    private void OnKeyUp(object sender, KeyRoutedEventArgs args)
    {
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
        photo.ImageScale = Math.Clamp(photo.ImageScale * Math.Pow(1.1, delta / 120.0), 1, 6);
        RenderPhoto(photo);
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
        SaveState();
        RefreshScene();
        Feedback.Text = "画布已清空，可以开始新一轮。";
    }

    private async void OnExport(object sender, RoutedEventArgs args)
    {
        if (_busy) return;
        IReadOnlyList<PhotoLayoutGroup> groups = GetGroups();
        PhotoLayoutGroup[] selected = SelectedGroups(groups);
        if (selected.Length == 0)
        {
            Feedback.Text = "先选中要导出的组。";
            MainWindow.ActiveShell?.ShowToast("先选中要导出的组。", ToastSeverity.Warning);
            return;
        }

        PhotoLayoutGroup[] ungrouped = groups.Where(group => group.Photos.Count == 1).ToArray();
        string firstSource = selected[0].Photos[0].SourcePath;
        string outputDirectory = Path.Combine(Path.GetDirectoryName(firstSource)!, "拼版输出");
        var generated = new List<string>();
        SetBusy(true);
        try
        {
            using var task = MainWindow.ActiveShell!.Tasks.Begin("photolayout", "导出照片拼版");
            Directory.CreateDirectory(outputDirectory);
            int outputCount = 0;
            foreach (PhotoLayoutGroup group in selected)
            {
                int index = NextOutputIndex(outputDirectory);
                string destination = Path.Combine(outputDirectory, $"拼版{index:00}.jpg");
                Feedback.Text = $"正在导出第 {outputCount + 1} / {selected.Length} 组…";
                var result = await Task.Run(async () => await _exporter.ExportJpegAsync(group, destination, task.Shutdown));
                generated.Add(destination);
                task.Report((outputCount + 1) * 100.0 / selected.Length, Path.GetFileName(destination));
                outputCount++;
                if (result.Bytes > WicPhotoLayoutExporter.MaximumFileBytes)
                    throw new InvalidDataException("安全校验失败：生成文件超过 3MB。");
            }
            _selectedPhotoIds.Clear();
            Feedback.Text = $"已导出 {generated.Count} 张成品图。";
            if (ungrouped.Length > 0) Feedback.Text += $" 另有 {ungrouped.Sum(group => group.Photos.Count)} 张未贴合照片未选中。";
            MainWindow.ActiveShell?.ShowToast($"拼版导出完成：{generated.Count} 张 JPG · 单张均不超过 3MB。", ToastSeverity.Success);
        }
        catch (OperationCanceledException) { Feedback.Text = "导出已取消，未完成的临时文件已清理。"; }
        catch (Exception error)
        {
            Feedback.Text = generated.Count == 0 ? "导出失败：" + error.Message : $"已生成 {generated.Count} 张，后续导出失败：{error.Message}";
            MainWindow.ActiveShell?.ShowToast("照片拼版导出失败。", ToastSeverity.Error, error.Message);
        }
        finally
        {
            SetBusy(false);
            RefreshScene();
        }
    }

    private static int NextOutputIndex(string directory)
    {
        int index = 1;
        while (File.Exists(Path.Combine(directory, $"拼版{index:00}.jpg"))) index++;
        return index;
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
