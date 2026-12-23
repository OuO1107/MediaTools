#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core;
using MediaTools.Core.Logging;
using MediaTools.Core.Platform;
using MediaTools.Core.Settings;
using MediaTools.Services.SceneSplit;
using MediaTools.WinUI.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace MediaTools.WinUI.Pages;

public sealed partial class SceneSplitPage : Page, IStudioShellAware
{
    private readonly SettingsService _settings = ((App)Application.Current).Settings;
    private readonly ObservableCollection<SceneSegmentViewItem> _items = new();
    private readonly Stack<IReadOnlyList<SceneSegment>> _undoStack = new();

    private IStudioShellHost? _shell;
    private IStudioShellHost? Shell => _shell ?? StudioShell.Current;
    void IStudioShellAware.SetShellHost(IStudioShellHost? host) => _shell = host;

    private SceneSplitVideoInfo? _video;
    private IReadOnlyList<SceneSegment> _segments = Array.Empty<SceneSegment>();
    private SceneSplitSensitivity _sensitivity = SceneSplitSensitivity.Medium;
    private string _exportRootDirectory = string.Empty;
    private bool _openFolderAfterExport = true;
    private int _lastSuppressedFlashes;
    private bool _initialized;

    private CancellationTokenSource? _activeOpCts;
    private CancellationTokenSource? _thumbCts;
    private string? _thumbCacheDir;
    private bool _busy;

    public SceneSplitPage()
    {
        InitializeComponent();
        SegmentsList.ItemsSource = _items;
        LoadSavedOptions();
        _initialized = true;
        Unloaded += OnPageUnloaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs args)
    {
        base.OnNavigatedTo(args);
        if (args.Parameter is string videoPath && SceneSplitService.IsSupportedVideoPath(videoPath) && File.Exists(videoPath))
        {
            _ = LoadAndDetectVideoAsync(videoPath);
        }
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs args)
    {
        CancelThumbnails();
        CleanupThumbnailCache();
    }

    private void LoadSavedOptions()
    {
        WinUiSettings snap = _settings.Snapshot;
        _sensitivity = SceneSplitNaming.ParseSensitivity(snap.SceneSplit.Sensitivity);
        _exportRootDirectory = snap.SceneSplit.ExportDirectory;
        _openFolderAfterExport = snap.SceneSplit.OpenOutputFolder;
        OpenFolderCheckBox.IsChecked = _openFolderAfterExport;
        SyncSensitivityButtons();
    }

    private void SaveOptions()
    {
        if (!_initialized) return;
        WinUiSettings next = _settings.Snapshot;
        next.SceneSplit.Sensitivity = SceneSplitNaming.SensitivityToKey(_sensitivity);
        next.SceneSplit.ExportDirectory = _exportRootDirectory;
        next.SceneSplit.OpenOutputFolder = _openFolderAfterExport;
        _settings.Save(next);
    }

    private void SyncSensitivityButtons()
    {
        SensitivityDullButton.IsChecked = _sensitivity == SceneSplitSensitivity.Dull;
        SensitivityMediumButton.IsChecked = _sensitivity == SceneSplitSensitivity.Medium;
        SensitivitySharpButton.IsChecked = _sensitivity == SceneSplitSensitivity.Sharp;
    }

    private void OnSensitivityClick(object sender, RoutedEventArgs args)
    {
        if (sender is not ToggleButton button || button.Tag is not string tag) return;
        SceneSplitSensitivity next = SceneSplitNaming.ParseSensitivity(tag);
        if (next == _sensitivity)
        {
            SyncSensitivityButtons();
            return;
        }
        if (_busy)
        {
            SyncSensitivityButtons();
            ShowStatus("当前任务进行中，请先等待完成或取消后再切换灵敏度。", InfoBarSeverity.Informational);
            return;
        }

        _sensitivity = next;
        SyncSensitivityButtons();
        SaveOptions();

        if (_video is not null)
        {
            _ = RunDetectionAsync(_video);
        }
    }

    private async void OnPickVideoClick(object sender, RoutedEventArgs args)
    {
        if (_busy) return;
        try
        {
            var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
            foreach (string ext in SceneSplitService.SupportedVideoExtensions)
                picker.FileTypeFilter.Add(ext);

            PickFileResult? picked = await picker.PickSingleFileAsync();
            if (picked is null || string.IsNullOrWhiteSpace(picked.Path)) return;
            await LoadAndDetectVideoAsync(picked.Path);
        }
        catch (Exception error)
        {
            AppLog.Warn("拆段学节奏", "选择视频失败：" + error.Message, error);
            ShowStatus("无法打开文件选择器：" + error.Message, InfoBarSeverity.Error);
        }
    }

    private void OnPageDragOver(object sender, DragEventArgs args)
    {
        args.Handled = true;
        args.AcceptedOperation = !_busy && args.DataView.Contains(StandardDataFormats.StorageItems)
            ? DataPackageOperation.Copy
            : DataPackageOperation.None;
    }

    private async void OnPageDrop(object sender, DragEventArgs args)
    {
        args.Handled = true;
        if (_busy || !args.DataView.Contains(StandardDataFormats.StorageItems)) return;
        DragOperationDeferral deferral = args.GetDeferral();
        try
        {
            IReadOnlyList<IStorageItem> items = await args.DataView.GetStorageItemsAsync();
            string? firstVideo = items
                .Select(item => item.Path)
                .FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path) && SceneSplitService.IsSupportedVideoPath(path));

            if (string.IsNullOrWhiteSpace(firstVideo))
            {
                ShowStatus("请拖入支持的视频文件（MP4 / MOV / MKV 等）。", InfoBarSeverity.Warning);
                return;
            }
            if (AppPaths.IsTestIsolationEnabled && !AppPaths.IsPathWithinTestRoot(firstVideo))
            {
                ShowStatus("隔离模式未接收外部视频文件。", InfoBarSeverity.Warning);
                return;
            }

            await LoadAndDetectVideoAsync(firstVideo);
        }
        catch (Exception error)
        {
            AppLog.Warn("拆段学节奏", "读取拖入视频失败：" + error.Message, error);
            ShowStatus("读取拖入视频失败：" + error.Message, InfoBarSeverity.Error);
        }
        finally
        {
            deferral.Complete();
        }
    }

    private async Task LoadAndDetectVideoAsync(string videoPath)
    {
        if (_busy) return;
        if (!await EnsureToolsReadyAsync()) return;

        (string? ffmpegPath, string? ffprobePath) = LocateTools();
        if (string.IsNullOrWhiteSpace(ffmpegPath))
        {
            ShowStatus("未找到可用的 ffmpeg，请在「设置 → 外部工具」中配置。", InfoBarSeverity.Error);
            return;
        }

        CancelThumbnails();
        HideStatus();
        SetBusy(true, "正在探测视频信息...", indeterminate: true);

        using var cts = new CancellationTokenSource();
        _activeOpCts = cts;
        using var shellTask = Shell?.Tasks.Begin("scenesplit", "拆段检测");

        try
        {
            SceneSplitVideoInfo info = await SceneSplitService.ProbeVideoAsync(ffprobePath, ffmpegPath, videoPath, cts.Token);
            _video = info;
            UpdateVideoHeader(info);
            UpdateExportPathPreview();
            WorkspaceBar.Visibility = Visibility.Visible;
            EmptyDropZone.Visibility = Visibility.Collapsed;

            await DetectCoreAsync(ffmpegPath, info, shellTask, cts.Token);
        }
        catch (OperationCanceledException)
        {
            ShowStatus("已取消检测。", InfoBarSeverity.Informational);
        }
        catch (Exception error)
        {
            AppLog.Warn("拆段学节奏", "视频探测或检测失败：" + error.Message, error);
            ShowStatus("检测失败：" + error.Message, InfoBarSeverity.Error);
        }
        finally
        {
            if (ReferenceEquals(_activeOpCts, cts)) _activeOpCts = null;
            SetBusy(false);
        }
    }

    private async Task RunDetectionAsync(SceneSplitVideoInfo video)
    {
        if (_busy) return;
        if (!await EnsureToolsReadyAsync()) return;

        (string? ffmpegPath, _) = LocateTools();
        if (string.IsNullOrWhiteSpace(ffmpegPath))
        {
            ShowStatus("未找到可用的 ffmpeg，请在「设置 → 外部工具」中配置。", InfoBarSeverity.Error);
            return;
        }

        CancelThumbnails();
        HideStatus();
        SetBusy(true, "正在准备防爆闪检测...", indeterminate: false);

        using var cts = new CancellationTokenSource();
        _activeOpCts = cts;
        using var shellTask = Shell?.Tasks.Begin("scenesplit", "拆段检测");

        try
        {
            await DetectCoreAsync(ffmpegPath, video, shellTask, cts.Token);
        }
        catch (OperationCanceledException)
        {
            ShowStatus("已取消检测。", InfoBarSeverity.Informational);
        }
        catch (Exception error)
        {
            AppLog.Warn("拆段学节奏", "重新检测失败：" + error.Message, error);
            ShowStatus("检测失败：" + error.Message, InfoBarSeverity.Error);
        }
        finally
        {
            if (ReferenceEquals(_activeOpCts, cts)) _activeOpCts = null;
            SetBusy(false);
        }
    }

    private async Task DetectCoreAsync(
        string ffmpegPath,
        SceneSplitVideoInfo info,
        StudioTaskHandle? shellTask,
        CancellationToken ct)
    {
        var progress = new Progress<SceneDetectionProgress>(p =>
        {
            OperationProgressBar.IsIndeterminate = false;
            OperationProgressBar.Value = Math.Clamp(p.Percent, 0, 100);
            ProgressStageText.Text = p.Stage;
            shellTask?.Report(p.Percent, p.Stage);
        });

        SceneDetectionResult result = await SceneSplitService.DetectScenesAsync(
            ffmpegPath, info, _sensitivity, progress, ct);

        _undoStack.Clear();
        _lastSuppressedFlashes = result.SuppressedFlashCuts;
        _segments = result.Segments;
        RebuildSegmentViewItems();
        SegmentsCard.Visibility = Visibility.Visible;
        SegmentsScrollViewer.ChangeView(null, 0, null, disableAnimation: true);

        StartThumbnailExtraction(ffmpegPath, info, _segments);
    }

    private void StartThumbnailExtraction(string ffmpegPath, SceneSplitVideoInfo video, IReadOnlyList<SceneSegment> segments)
    {
        CancelThumbnails();
        CleanupThumbnailCache();
        if (segments.Count == 0) return;

        string dir = Path.Combine(Path.GetTempPath(), "mediatools-scenesplit-thumbs-" + Guid.NewGuid().ToString("N")[..8]);
        _thumbCacheDir = dir;
        var cts = new CancellationTokenSource();
        _thumbCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await SceneSplitService.ExtractThumbnailsAsync(
                    ffmpegPath,
                    video,
                    segments,
                    dir,
                    progress: null,
                    onThumbnailReady: (idx, thumbPath) =>
                    {
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            if (cts.IsCancellationRequested) return;
                            if (idx >= 0 && idx < _segments.Count)
                            {
                                var updated = _segments.ToList();
                                updated[idx] = updated[idx] with { ThumbnailPath = thumbPath };
                                _segments = updated;
                            }
                            if (idx >= 0 && idx < _items.Count)
                                _items[idx].SetThumbnailPath(thumbPath);
                        });
                    },
                    cancellationToken: cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                AppLog.Warn("拆段学节奏", "后台封面抽帧部分失败：" + error.Message, error);
            }
        });
    }

    private void OnRedetectClick(object sender, RoutedEventArgs args)
    {
        if (_busy || _video is null) return;
        _ = RunDetectionAsync(_video);
    }

    private void OnMergeWithNextClick(object sender, RoutedEventArgs args)
    {
        if (_busy || sender is not Button button || button.Tag is not int index) return;
        if (index < 0 || index >= _segments.Count - 1) return;

        CancelThumbnails();
        _undoStack.Push(_segments.ToArray());
        _segments = SceneSegmentEditor.MergeWithNext(_segments, index);
        RebuildSegmentViewItems();
    }

    private void OnUndoMergeClick(object sender, RoutedEventArgs args)
    {
        if (_busy || _undoStack.Count == 0) return;
        _segments = _undoStack.Pop();
        RebuildSegmentViewItems();
    }

    private async void OnChooseExportDirClick(object sender, RoutedEventArgs args)
    {
        if (_busy) return;
        try
        {
            var picker = new FolderPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
            PickFolderResult? folder = await picker.PickSingleFolderAsync();
            if (folder is null || string.IsNullOrWhiteSpace(folder.Path)) return;
            _exportRootDirectory = folder.Path;
            SaveOptions();
            UpdateExportPathPreview();
        }
        catch (Exception error)
        {
            AppLog.Warn("拆段学节奏", "选择导出目录失败：" + error.Message, error);
            ShowStatus("无法打开目录选择器：" + error.Message, InfoBarSeverity.Error);
        }
    }

    private void OnOpenFolderOptionChanged(object sender, RoutedEventArgs args)
    {
        if (!_initialized) return;
        _openFolderAfterExport = OpenFolderCheckBox.IsChecked == true;
        SaveOptions();
    }

    private async void OnExportAllClick(object sender, RoutedEventArgs args)
    {
        if (_busy || _video is null || _segments.Count == 0) return;
        if (!await EnsureToolsReadyAsync()) return;

        (string? ffmpegPath, _) = LocateTools();
        if (string.IsNullOrWhiteSpace(ffmpegPath))
        {
            ShowStatus("未找到可用的 ffmpeg，请在「设置 → 外部工具」中配置。", InfoBarSeverity.Error);
            return;
        }

        CancelThumbnails();
        HideStatus();
        SetBusy(true, "正在逐帧重编码导出片段...", indeterminate: false);

        using var cts = new CancellationTokenSource();
        _activeOpCts = cts;
        using var shellTask = Shell?.Tasks.Begin("scenesplit", "导出拆段视频");

        try
        {
            var progress = new Progress<SceneExportProgress>(p =>
            {
                OperationProgressBar.IsIndeterminate = false;
                OperationProgressBar.Value = Math.Clamp(p.Percent, 0, 100);
                ProgressStageText.Text = p.Stage;
                shellTask?.Report(p.Percent, p.Stage);
            });

            var options = new SceneExportOptions(
                ExportRootDirectory: string.IsNullOrWhiteSpace(_exportRootDirectory) ? null : _exportRootDirectory,
                OpenFolderAfterExport: _openFolderAfterExport);

            SceneExportResult result = await SceneSplitService.ExportAsync(
                ffmpegPath, _video, _segments, options, progress, cts.Token);

            string audioSummary = result.AudioFile is not null
                ? $"，整段原声已保存为 {Path.GetFileName(result.AudioFile)}"
                : "（原片无音频轨）";
            ShowStatus($"导出完成：共 {result.VideoFiles.Count} 段视频{audioSummary} → {result.OutputFolder}", InfoBarSeverity.Success);
            Shell?.ShowToast($"已导出 {result.VideoFiles.Count} 段拆段视频");

            if (_openFolderAfterExport && Directory.Exists(result.OutputFolder))
            {
                try
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{result.OutputFolder}\"") { UseShellExecute = false })?.Dispose();
                }
                catch (Exception openErr)
                {
                    AppLog.Warn("拆段学节奏", "打开导出文件夹失败：" + openErr.Message, openErr);
                }
            }
        }
        catch (OperationCanceledException)
        {
            ShowStatus("已取消导出。", InfoBarSeverity.Informational);
        }
        catch (Exception error)
        {
            AppLog.Warn("拆段学节奏", "导出拆段失败：" + error.Message, error);
            ShowStatus("导出失败：" + error.Message, InfoBarSeverity.Error);
        }
        finally
        {
            if (ReferenceEquals(_activeOpCts, cts)) _activeOpCts = null;
            SetBusy(false);
        }
    }

    private void OnCancelOperationClick(object sender, RoutedEventArgs args)
    {
        try { _activeOpCts?.Cancel(); } catch { }
    }

    private void RebuildSegmentViewItems()
    {
        _items.Clear();
        int total = _segments.Count;
        for (int i = 0; i < total; i++)
        {
            var item = new SceneSegmentViewItem(_segments[i], i, total);
            _items.Add(item);
        }

        UndoMergeButton.IsEnabled = _undoStack.Count > 0 && !_busy;
        ExportAllButton.IsEnabled = total > 0 && !_busy;
        UpdateSummaryText();
    }

    private void UpdateSummaryText()
    {
        if (_segments.Count == 0)
        {
            SummaryText.Text = "暂无片段";
            return;
        }

        double minDur = _segments.Min(s => s.DurationSeconds);
        double maxDur = _segments.Max(s => s.DurationSeconds);
        double avgDur = _segments.Average(s => s.DurationSeconds);
        string flashPart = _lastSuppressedFlashes > 0 ? $" · 已过滤 {_lastSuppressedFlashes} 次爆闪/瞬闪" : string.Empty;
        SummaryText.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"共 {_segments.Count} 段 · 最短 {minDur:0.00}s · 最长 {maxDur:0.00}s · 平均 {avgDur:0.00}s{flashPart}");
    }

    private void UpdateVideoHeader(SceneSplitVideoInfo info)
    {
        VideoNameText.Text = Path.GetFileName(info.VideoPath);
        string audioTag = info.HasAudio ? "含整段音轨" : "无音轨";
        VideoMetaText.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"{info.Width}×{info.Height} · {info.Fps:0.##} fps · 时长 {SceneSplitNaming.FormatTimecode(info.DurationSeconds)} · {audioTag}");
    }

    private void UpdateExportPathPreview()
    {
        if (_video is null)
        {
            ExportPathPreviewText.Text = string.IsNullOrWhiteSpace(_exportRootDirectory)
                ? "默认导出至源视频同级目录"
                : _exportRootDirectory;
            return;
        }
        ExportPathPreviewText.Text = SceneSplitNaming.ResolveOutputFolder(
            _video.VideoPath,
            string.IsNullOrWhiteSpace(_exportRootDirectory) ? null : _exportRootDirectory);
    }

    private void SetBusy(bool busy, string? stageText = null, bool indeterminate = false)
    {
        _busy = busy;
        ProgressCard.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (busy)
        {
            ProgressStageText.Text = stageText ?? "处理中...";
            OperationProgressBar.IsIndeterminate = indeterminate;
            if (!indeterminate) OperationProgressBar.Value = 0;
        }

        PickVideoButton.IsEnabled = !busy;
        RedetectButton.IsEnabled = !busy && _video is not null;
        UndoMergeButton.IsEnabled = !busy && _undoStack.Count > 0;
        ChooseExportDirButton.IsEnabled = !busy;
        OpenFolderCheckBox.IsEnabled = !busy;
        ExportAllButton.IsEnabled = !busy && _segments.Count > 0;
        SensitivityDullButton.IsEnabled = !busy;
        SensitivityMediumButton.IsEnabled = !busy;
        SensitivitySharpButton.IsEnabled = !busy;
    }

    private void ShowStatus(string message, InfoBarSeverity severity)
    {
        StatusInfoBar.Severity = severity;
        StatusInfoBar.Message = message;
        StatusInfoBar.IsOpen = true;
    }

    private void HideStatus() => StatusInfoBar.IsOpen = false;

    private async Task<bool> EnsureToolsReadyAsync()
    {
        if (AppPaths.IsTestIsolationEnabled) return true;
        return await MediaToolPrompt.EnsureAsync(XamlRoot, _settings, "ffmpeg");
    }

    private (string? FfmpegPath, string? FfprobePath) LocateTools()
    {
        ToolOptions tools = _settings.Snapshot.Tools;
        ToolStatus ffmpeg = ToolLocator.LocateFfmpeg(tools, probeVersion: false);
        ToolStatus ffprobe = ToolLocator.LocateFfprobe(tools, probeVersion: false);
        return (ffmpeg.Found ? ffmpeg.Path : null, ffprobe.Found ? ffprobe.Path : null);
    }

    private void CancelThumbnails()
    {
        try { _thumbCts?.Cancel(); } catch { }
        try { _thumbCts?.Dispose(); } catch { }
        _thumbCts = null;
    }

    private void CleanupThumbnailCache()
    {
        string? dir = _thumbCacheDir;
        _thumbCacheDir = null;
        if (string.IsNullOrWhiteSpace(dir)) return;
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch { }
    }
}

public sealed class SceneSegmentViewItem : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public int ZeroBasedIndex { get; }
    public string IndexDisplay { get; }
    public string FileNameDisplay { get; }
    public string RangeDisplay { get; }
    public string DurationDisplay { get; }
    public Visibility MergeButtonVisibility { get; }

    private BitmapImage? _thumbnailImage;
    public BitmapImage? ThumbnailImage
    {
        get => _thumbnailImage;
        private set
        {
            _thumbnailImage = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ThumbnailImage)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ThumbnailVisibility)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PlaceholderVisibility)));
        }
    }

    public Visibility ThumbnailVisibility => _thumbnailImage is not null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PlaceholderVisibility => _thumbnailImage is null ? Visibility.Visible : Visibility.Collapsed;

    public SceneSegmentViewItem(SceneSegment segment, int zeroBasedIndex, int totalSegments)
    {
        ZeroBasedIndex = zeroBasedIndex;
        int padWidth = Math.Max(3, totalSegments.ToString(CultureInfo.InvariantCulture).Length);
        IndexDisplay = (zeroBasedIndex + 1).ToString(CultureInfo.InvariantCulture).PadLeft(padWidth, '0');
        FileNameDisplay = SceneSplitNaming.FormatSegmentFileName(zeroBasedIndex + 1, segment.DurationSeconds, totalSegments);
        RangeDisplay = $"{SceneSplitNaming.FormatTimecode(segment.StartSeconds)} → {SceneSplitNaming.FormatTimecode(segment.EndSeconds)}";
        DurationDisplay = SceneSplitNaming.FormatDuration(segment.DurationSeconds);
        MergeButtonVisibility = zeroBasedIndex < totalSegments - 1 ? Visibility.Visible : Visibility.Collapsed;

        if (!string.IsNullOrWhiteSpace(segment.ThumbnailPath))
            SetThumbnailPath(segment.ThumbnailPath);
    }

    public void SetThumbnailPath(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            var bitmap = new BitmapImage
            {
                DecodePixelWidth = 240,
                UriSource = new Uri(path)
            };
            ThumbnailImage = bitmap;
        }
        catch { }
    }
}
