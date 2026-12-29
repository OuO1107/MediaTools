#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Services;
using MediaTools.Services.FormatConvert;
using MediaTools.WinUI.Settings;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.Windows.Storage.Pickers;
using global::Windows.ApplicationModel.DataTransfer;
using global::Windows.Storage;
using global::Windows.UI;

namespace MediaTools.WinUI.Pages;

public sealed partial class FormatConvertPage : Page, IStudioShellAware
{
    private IStudioShellHost? _shell;
    private IStudioShellHost? Shell => _shell ?? StudioShell.Current;
    void IStudioShellAware.SetShellHost(IStudioShellHost? host) => _shell = host;

    private readonly SettingsService _settings;
    private readonly FormatConversionService _conversionService = new();
    private readonly FormatConvertHistoryStore _historyStore = new();
    private readonly List<FormatQueueItem> _allItems = new();
    private readonly ObservableCollection<FormatQueueItem> _visibleItems = new();
    private readonly ObservableCollection<FormatConvertHistoryEntry> _history = new();
    private readonly HashSet<string> _queuedPaths = new(StringComparer.OrdinalIgnoreCase);

    private string _activeFilter = FormatConvertPageSupport.FilterAll;
    private string _outputDirectory = string.Empty;
    private bool _openOutputFolderAfterConvert = true;
    private bool _loadingPreferences;
    private bool _historyLoaded;
    private readonly List<string> _lastBatchOutputPaths = new();
    private bool _isRunning;
    private bool _ffmpegReady = true;
    private string? _resolvedFfmpegPath;
    private string? _resolvedFfprobePath;
    private CancellationTokenSource? _batchCts;
    private CancellationTokenSource? _probeCts;

    public FormatConvertPage()
    {
        _loadingPreferences = true;
        _settings = ((App)Application.Current).Settings;
        InitializeComponent();
        UiErrorBlackBox.Attach(this, "格式转换");
        NavigationCacheMode = NavigationCacheMode.Required;
        QueueList.ItemsSource = _visibleItems;
        ConvertHistoryList.ItemsSource = _history;

        LoadPreferencesFromSettings();
        RefreshSummaryAndControls();
        UpdateHistorySummary();

        SizeChanged += OnPageSizeChanged;
        ActualThemeChanged += (_, _) => RefreshItemThemeBrushes();
        Loaded += OnPageLoaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs args)
    {
        base.OnNavigatedTo(args);
        LoadPreferencesFromSettings();
        _ = RefreshToolAvailabilityAsync();
        if (args.Parameter is string singlePath && !string.IsNullOrWhiteSpace(singlePath))
        {
            EnqueuePaths(new[] { singlePath });
        }
        else if (args.Parameter is IEnumerable<string> paths)
        {
            EnqueuePaths(paths);
        }
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs args)
    {
        await RefreshToolAvailabilityAsync();
        await EnsureHistoryLoadedAsync();
        UpdateQueueCardMaxHeight();
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
        {
            string? capture = Environment.GetEnvironmentVariable("MEDIATOOLS_UI_CAPTURE_PAGE");
            if (string.Equals(capture, "convert", StringComparison.Ordinal))
            {
                SeedIsolatedDemoIfEmpty();
                SeedConvertHistoryDemoForTest();
                await Task.Delay(300);
                await TestScreenshotCapture.CaptureAsync("convert");
            }
        }
    }

    private async Task EnsureHistoryLoadedAsync()
    {
        if (_historyLoaded) return;
        _historyLoaded = true;
        try
        {
            List<FormatConvertHistoryEntry> loaded = await _historyStore.LoadAsync();
            foreach (FormatConvertHistoryEntry entry in loaded)
            {
                if (_history.Any(existing => existing.Id == entry.Id)) continue;
                _history.Add(entry);
            }
            UpdateHistorySummary();
        }
        catch (Exception ex)
        {
            MediaTools.Core.Logging.AppLog.Warn("格式转换", "读取转换历史失败：" + ex.Message, ex);
        }
    }

    internal void SeedConvertHistoryDemoForTest()
    {
        if (!global::MediaTools.Core.AppPaths.IsTestIsolationEnabled || _history.Count > 0) return;
        string demoDir = Directory.CreateDirectory(Path.Combine(global::MediaTools.Core.AppPaths.TestRoot, "convert-demo")).FullName;
        var samples = new[]
        {
            new FormatConvertHistoryEntry
            {
                CreatedAt = DateTimeOffset.Now.AddMinutes(-4),
                SourcePath = Path.Combine(demoDir, "夜曲_无损母带.ncm"),
                OutputPath = Path.Combine(demoDir, "夜曲_无损母带.flac"),
                FileName = "夜曲_无损母带.ncm",
                Category = FormatMediaCategory.EncryptedMusic,
                SourceFormatBadge = "NCM",
                TargetId = "restore",
                TargetLabel = "原样还原 · 无损",
                Succeeded = true,
                UsedTranscode = false,
                Summary = "无损还原"
            },
            new FormatConvertHistoryEntry
            {
                CreatedAt = DateTimeOffset.Now.AddMinutes(-16),
                SourcePath = Path.Combine(demoDir, "花海_拍摄实录_4K60_长文件名两行截断验证测试.mov"),
                OutputPath = Path.Combine(demoDir, "花海_拍摄实录_4K60_长文件名两行截断验证测试.mp4"),
                FileName = "花海_拍摄实录_4K60_长文件名两行截断验证测试.mov",
                Category = FormatMediaCategory.Video,
                SourceFormatBadge = "MOV",
                TargetId = "mp4",
                TargetLabel = "MP4（流复制优先）",
                Succeeded = true,
                UsedTranscode = false,
                Summary = "无损换封装"
            },
            new FormatConvertHistoryEntry
            {
                CreatedAt = DateTimeOffset.Now.AddMinutes(-38),
                SourcePath = Path.Combine(demoDir, "人像精修_01.jpg"),
                OutputPath = Path.Combine(demoDir, "人像精修_01.png"),
                FileName = "人像精修_01.jpg",
                Category = FormatMediaCategory.Image,
                SourceFormatBadge = "JPG",
                TargetId = "png",
                TargetLabel = "PNG（无损）",
                Succeeded = true,
                UsedTranscode = false,
                Summary = "无损转换"
            },
            new FormatConvertHistoryEntry
            {
                CreatedAt = DateTimeOffset.Now.AddHours(-1),
                SourcePath = Path.Combine(demoDir, "旁白录音.flac"),
                OutputPath = Path.Combine(demoDir, "旁白录音.wav"),
                FileName = "旁白录音.flac",
                Category = FormatMediaCategory.Audio,
                SourceFormatBadge = "FLAC",
                TargetId = "wav",
                TargetLabel = "WAV（无损）",
                Succeeded = true,
                UsedTranscode = false,
                Summary = "无损转换"
            }
        };
        foreach (FormatConvertHistoryEntry sample in samples) _history.Add(sample);
        UpdateHistorySummary();
    }

    private void SeedIsolatedDemoIfEmpty()
    {
        if (_allItems.Count > 0) return;
        string testRoot = global::MediaTools.Core.AppPaths.TestRoot;
        string demoDir = Directory.CreateDirectory(Path.Combine(testRoot, "convert-demo")).FullName;
        string[] samples =
        {
            Path.Combine(demoDir, "夜曲_无损母带.ncm"),
            Path.Combine(demoDir, "花海_拍摄实录.mov"),
            Path.Combine(demoDir, "人像精修_01.jpg"),
            Path.Combine(demoDir, "旁白录音.flac")
        };
        foreach (string s in samples)
        {
            if (!File.Exists(s)) File.WriteAllBytes(s, new byte[4096]);
        }
        EnqueuePaths(samples);
        if (_allItems.Count > 0)
        {
            string demoOut = Path.Combine(demoDir, "夜曲_无损母带.flac");
            if (!File.Exists(demoOut)) File.WriteAllBytes(demoOut, new byte[4096]);
            _allItems[0].MarkCompleted(demoOut, "已完成 · 无损还原", usedTranscode: false);
            _lastBatchOutputPaths.Clear();
            _lastBatchOutputPaths.Add(demoOut);
            RefreshSummaryAndControls();
        }
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs args)
    {
        double width = args.NewSize.Width;
        double narrowBp = Application.Current.Resources.TryGetValue("StudioPageNarrowBreakpoint", out object? bp) && bp is double d ? d : 760d;
        string padKey = width < narrowBp ? "StudioPagePaddingNarrow" : "StudioPagePaddingWide";
        if (Application.Current.Resources.TryGetValue(padKey, out object? pad) && pad is Thickness t)
            RootGrid.Padding = t;

        bool stackPresets = width < 1040;
        Grid.SetRow(PresetBar, stackPresets ? 1 : 0);
        Grid.SetColumn(PresetBar, stackPresets ? 0 : 1);
        Grid.SetColumnSpan(PresetBar, stackPresets ? 2 : 1);
        PresetBar.HorizontalAlignment = stackPresets ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        UpdateQueueCardMaxHeight(args.NewSize.Height);
    }

    private void UpdateQueueCardMaxHeight(double pageHeight = 0)
    {
        if (QueueCard is null) return;
        if (_visibleItems.Count == 0)
        {
            QueueCard.MaxHeight = 132;
            return;
        }
        double totalHeight = pageHeight > 0 ? pageHeight : ActualHeight;
        if (totalHeight <= 0)
        {
            QueueCard.MaxHeight = 280;
            return;
        }
        double pad = RootGrid.Padding.Top + RootGrid.Padding.Bottom;
        double headerH = HeaderGrid.ActualHeight > 0 ? HeaderGrid.ActualHeight + 12 : 52;
        double dropH = DropZoneBorder.ActualHeight > 0 ? DropZoneBorder.ActualHeight + 12 : 76;
        double toolbarH = ToolbarGrid.ActualHeight > 0 ? ToolbarGrid.ActualHeight + 12 : 44;
        double actionH = ActionBarCard.ActualHeight > 0 ? ActionBarCard.ActualHeight + 12 : 98;
        double remaining = Math.Max(300, totalHeight - pad - headerH - dropH - toolbarH - actionH - 12);
        // 至少给底部转换历史留出 176px（完整一排卡片 + 标题栏），队列超出上限则内部滚动不撑页。
        QueueCard.MaxHeight = Math.Max(148, Math.Min(remaining - 176, Math.Floor(remaining * 0.56)));
    }

    private void LoadPreferencesFromSettings()
    {
        _loadingPreferences = true;
        try
        {
            WinUiSettings snap = _settings.Snapshot;
            _outputDirectory = snap.FormatConvert.OutputDirectory;
            _openOutputFolderAfterConvert = snap.FormatConvert.OpenOutputFolderAfterConvert;
            if (OpenFolderAfterConvertCheckBox is not null)
                OpenFolderAfterConvertCheckBox.IsChecked = _openOutputFolderAfterConvert;
            UpdateOutputDirectoryDisplay();
        }
        finally
        {
            _loadingPreferences = false;
        }
    }

    private void OnOpenFolderAfterConvertChanged(object sender, RoutedEventArgs args)
    {
        if (_loadingPreferences) return;
        _openOutputFolderAfterConvert = OpenFolderAfterConvertCheckBox.IsChecked == true;
        SavePreferences(opt => opt.OpenOutputFolderAfterConvert = _openOutputFolderAfterConvert);
    }

    private FormatConvertPreferences ReadFormatPreferences()
    {
        FormatConvertOptions opt = _settings.Snapshot.FormatConvert;
        return new FormatConvertPreferences(
            opt.PreferredAudioTarget,
            opt.PreferredVideoTarget,
            opt.PreferredImageTarget,
            opt.PreferredEncryptedTarget);
    }

    private void SavePreferences(Action<FormatConvertOptions> mutate)
    {
        if (_settings is null || !_settings.CanSave) return;
        WinUiSettings snap = _settings.Snapshot;
        mutate(snap.FormatConvert);
        try { _settings.SaveDeferred(snap); }
        catch (Exception ex)
        {
            MediaTools.Core.Logging.AppLog.Warn("格式转换", "保存格式转换偏好失败：" + ex.Message, ex);
        }
    }

    private async Task RefreshToolAvailabilityAsync()
    {
        WinUiSettings snap = _settings.Snapshot;
        bool isolated = global::MediaTools.Core.AppPaths.IsTestIsolationEnabled;
        var resolved = await Task.Run(() =>
        {
            string? ffmpegCfg = MediaToolStatus.ReadConfiguredPath(snap, "ffmpeg");
            string? ffprobeCfg = MediaToolStatus.ReadConfiguredPath(snap, "ffprobe");
            string? ffmpeg = TryResolveExisting(ffmpegCfg) ?? (!isolated ? MediaDependencies.FindTool("ffmpeg", ffmpegCfg) : null);
            string? ffprobe = TryResolveExisting(ffprobeCfg) ?? (!isolated ? MediaDependencies.FindTool("ffprobe", ffprobeCfg) : null);
            return (ffmpeg, ffprobe);
        });

        _resolvedFfmpegPath = resolved.ffmpeg;
        _resolvedFfprobePath = resolved.ffprobe;
        _ffmpegReady = !string.IsNullOrWhiteSpace(_resolvedFfmpegPath) && File.Exists(_resolvedFfmpegPath);
        FfmpegMissingBanner.Visibility = _ffmpegReady ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string? TryResolveExisting(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return File.Exists(path) ? Path.GetFullPath(path) : null; }
        catch { return null; }
    }

    private async void OnFfmpegMissingClick(object sender, RoutedEventArgs args)
    {
        if (XamlRoot is null) return;
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            Text = "当前尚未下载 FFmpeg 或记录路径已失效。",
            FontWeight = FontWeights.SemiBold,
            Foreground = ResolveThemeBrush("StudioErrorBrush"),
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(new TextBlock
        {
            Text = "受影响功能：音频互转、视频换封装/转码、视频提取音频、图片格式转换。\n不受影响：加密音乐「原样还原 · 无损」可直接使用。",
            FontSize = 12.5,
            Foreground = ResolveThemeBrush("StudioTextSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(new TextBlock
        {
            Text = "程序不会自动联网下载。请在“设置 → 外部工具”中单独下载 FFmpeg，或选择本地已有文件。",
            FontSize = 12,
            Foreground = ResolveThemeBrush("StudioTextMutedBrush"),
            TextWrapping = TextWrapping.Wrap
        });

        var dialog = new ContentDialog
        {
            Title = "缺少 FFmpeg",
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            PrimaryButtonText = "前往设置下载",
            CloseButtonText = "知道了",
            DefaultButton = ContentDialogButton.Primary,
            Content = panel
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            Shell?.NavigateTo("settings", "tools");
    }

    private void OnPageDragOver(object sender, DragEventArgs args)
    {
        args.Handled = true;
        bool hasItems = args.DataView.Contains(StandardDataFormats.StorageItems);
        args.AcceptedOperation = hasItems ? DataPackageOperation.Copy : DataPackageOperation.None;
        if (hasItems)
        {
            args.DragUIOverride.Caption = "松手加入转换队列";
            SetDropZoneHighlight(true);
        }
    }

    private void OnPageDragLeave(object sender, DragEventArgs args) => SetDropZoneHighlight(false);

    private async void OnPageDrop(object sender, DragEventArgs args)
    {
        args.Handled = true;
        SetDropZoneHighlight(false);
        if (!args.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var deferral = args.GetDeferral();
        try
        {
            var storageItems = await args.DataView.GetStorageItemsAsync();
            string[] paths = storageItems
                .Select(item => item.Path)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .ToArray();
            if (paths.Length == 0)
            {
                Shell?.ShowToast("未读取到有效本地文件或文件夹。", ToastSeverity.Warning);
                return;
            }
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
                && paths.Any(p => !global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(p)))
            {
                Shell?.ShowToast("隔离模式未接收外部路径。", ToastSeverity.Warning);
                return;
            }
            EnqueuePaths(paths);
        }
        catch (Exception ex)
        {
            MediaTools.Core.Logging.AppLog.Error("格式转换", "读取拖入文件失败", ex);
            Shell?.ShowToast("读取拖入文件失败：" + ex.Message, ToastSeverity.Error);
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void SetDropZoneHighlight(bool active)
    {
        DropZoneBorder.Background = ResolveThemeBrush(active ? "StudioAccentSubtleBrush" : "StudioSurfaceInsetBrush");
        DropZoneBorder.BorderBrush = ResolveThemeBrush(active ? "StudioAccentBorderBrush" : "StudioBorderStrongBrush");
    }

    private void OnDropZoneTapped(object sender, TappedRoutedEventArgs args)
    {
        // 点击按钮本身时不重复弹文件框
        for (DependencyObject? cur = args.OriginalSource as DependencyObject; cur is not null && cur != DropZoneBorder; cur = VisualTreeHelper.GetParent(cur))
        {
            if (cur is ButtonBase) return;
        }
        OnPickFilesClick(sender, new RoutedEventArgs());
    }

    private async void OnPickFilesClick(object sender, RoutedEventArgs args)
    {
        if (XamlRoot is null) return;
        try
        {
            var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
            picker.FileTypeFilter.Add("*");
            foreach (string ext in FormatConvertCatalog.AllSupportedFilePickerFilters)
                picker.FileTypeFilter.Add(ext);
            var files = await picker.PickMultipleFilesAsync();
            if (files is null || files.Count == 0) return;
            EnqueuePaths(files.Select(f => f.Path).Where(p => !string.IsNullOrWhiteSpace(p)));
        }
        catch (Exception ex)
        {
            MediaTools.Core.Logging.AppLog.Error("格式转换", "选择文件失败", ex);
            Shell?.ShowToast("选择文件失败：" + ex.Message, ToastSeverity.Error);
        }
    }

    private async void OnPickFolderClick(object sender, RoutedEventArgs args)
    {
        if (XamlRoot is null) return;
        try
        {
            var picker = new FolderPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null || string.IsNullOrWhiteSpace(folder.Path)) return;
            EnqueuePaths(new[] { folder.Path });
        }
        catch (Exception ex)
        {
            MediaTools.Core.Logging.AppLog.Error("格式转换", "选择文件夹失败", ex);
            Shell?.ShowToast("选择文件夹失败：" + ex.Message, ToastSeverity.Error);
        }
    }

    private void EnqueuePaths(IEnumerable<string> rawPaths)
    {
        List<string> expanded = FormatConvertCatalog.ExpandSupportedPaths(rawPaths);
        if (expanded.Count == 0)
        {
            Shell?.ShowToast("未发现可转换的音视频、图片或加密音乐文件。", ToastSeverity.Warning);
            return;
        }

        FormatConvertPreferences prefs = ReadFormatPreferences();
        var newlyAdded = new List<FormatQueueItem>();
        int skippedDuplicates = 0;

        foreach (string path in expanded)
        {
            if (!_queuedPaths.Add(path))
            {
                skippedDuplicates++;
                continue;
            }
            if (!FormatConvertCatalog.TryClassify(path, out FormatMediaCategory category, out string srcBadge))
            {
                _queuedPaths.Remove(path);
                continue;
            }

            long length = 0;
            try { length = new FileInfo(path).Length; } catch { }

            FormatTargetOption defaultTarget = FormatConvertCatalog.SelectDefaultTarget(category, path, prefs);
            var item = new FormatQueueItem(path, category, srcBadge, length, defaultTarget, OnItemTargetChangedByUser, this);
            _allItems.Add(item);
            newlyAdded.Add(item);
        }

        RebuildVisibleQueue();
        RefreshSummaryAndControls();

        if (newlyAdded.Count > 0)
        {
            Shell?.ShowToast(skippedDuplicates > 0
                ? $"已加入 {newlyAdded.Count} 个文件（跳过 {skippedDuplicates} 个重复项）"
                : $"已加入 {newlyAdded.Count} 个文件，已按无损优先配好目标格式");
            _ = ProbeItemsInBackgroundAsync(newlyAdded);
        }
        else if (skippedDuplicates > 0)
        {
            Shell?.ShowToast("所选文件已在队列中。", ToastSeverity.Info);
        }
    }

    private async Task ProbeItemsInBackgroundAsync(IReadOnlyList<FormatQueueItem> items)
    {
        string? ffprobe = _resolvedFfprobePath;
        if (string.IsNullOrWhiteSpace(ffprobe) || !File.Exists(ffprobe)) return;

        var candidates = items.Where(i => i.Category is FormatMediaCategory.Video or FormatMediaCategory.Audio).ToArray();
        if (candidates.Length == 0) return;

        _probeCts ??= new CancellationTokenSource();
        CancellationToken ct = _probeCts.Token;

        foreach (FormatQueueItem item in candidates)
        {
            if (ct.IsCancellationRequested) break;
            MediaStreamInfo info = await _conversionService.ProbeMediaAsync(item.SourcePath, ffprobe, ct).ConfigureAwait(false);
            if (!info.Probed || ct.IsCancellationRequested) continue;
            DispatcherQueue.TryEnqueue(() => item.ApplyStreamInfo(info));
        }
    }

    private void OnItemTargetChangedByUser(FormatQueueItem item, FormatTargetOption target)
    {
        SavePreferences(opt =>
        {
            switch (item.Category)
            {
                case FormatMediaCategory.Audio: opt.PreferredAudioTarget = target.Id; break;
                case FormatMediaCategory.Video: opt.PreferredVideoTarget = target.Id; break;
                case FormatMediaCategory.Image: opt.PreferredImageTarget = target.Id; break;
                case FormatMediaCategory.EncryptedMusic: opt.PreferredEncryptedTarget = target.Id; break;
            }
        });
        RefreshSummaryAndControls();
    }

    private void OnFilterChipClick(object sender, RoutedEventArgs args)
    {
        if (sender is ToggleButton { Tag: string key })
        {
            _activeFilter = key;
            SyncFilterChips();
            RebuildVisibleQueue();
        }
    }

    private void OnPresetClick(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string tag }) return;
        FormatPresetKind preset = tag switch
        {
            "extract-mp3" => FormatPresetKind.ExtractAudioMp3,
            "extract-flac" => FormatPresetKind.ExtractAudioFlac,
            "video-mp4" => FormatPresetKind.VideoToMp4,
            "image-png" => FormatPresetKind.ImageToPng,
            _ => FormatPresetKind.AllLossless
        };

        int changed = 0;
        foreach (FormatQueueItem item in _allItems)
        {
            if (item.Status == FormatJobStatus.Running) continue;
            string? targetId = FormatConvertPageSupport.ResolvePresetTargetId(preset, item.Category, item.SourcePath);
            if (targetId is null) continue;
            FormatTargetOption? option = FormatConvertCatalog.FindTarget(item.Category, targetId);
            if (option is null) continue;
            item.SetTargetProgrammatically(option);
            changed++;
        }

        if (preset == FormatPresetKind.AllLossless)
        {
            SavePreferences(opt =>
            {
                opt.PreferredAudioTarget = string.Empty;
                opt.PreferredVideoTarget = string.Empty;
                opt.PreferredImageTarget = string.Empty;
                opt.PreferredEncryptedTarget = "restore";
            });
            Shell?.ShowToast(changed > 0 ? $"已将 {changed} 项恢复为无损优先目标" : "已重置为无损优先默认偏好");
        }
        else if (changed == 0)
        {
            Shell?.ShowToast("当前队列中没有匹配该预设的条目。", ToastSeverity.Warning);
        }
        else
        {
            string label = preset switch
            {
                FormatPresetKind.ExtractAudioMp3 => "提取音频 MP3",
                FormatPresetKind.ExtractAudioFlac => "提取无损 FLAC",
                FormatPresetKind.VideoToMp4 => "视频转 MP4",
                FormatPresetKind.ImageToPng => "图片转 PNG",
                _ => "无损优先"
            };
            Shell?.ShowToast($"已将 {changed} 项设为「{label}」");
        }
        RefreshSummaryAndControls();
    }

    private async void OnChooseOutputDirectoryClick(object sender, RoutedEventArgs args)
    {
        if (XamlRoot is null) return;
        try
        {
            var picker = new FolderPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null || string.IsNullOrWhiteSpace(folder.Path)) return;
            _outputDirectory = Path.GetFullPath(folder.Path);
            SavePreferences(opt => opt.OutputDirectory = _outputDirectory);
            UpdateOutputDirectoryDisplay();
            Shell?.ShowToast("已设置输出目录。");
        }
        catch (Exception ex)
        {
            MediaTools.Core.Logging.AppLog.Error("格式转换", "选择输出目录失败", ex);
            Shell?.ShowToast("选择输出目录失败：" + ex.Message, ToastSeverity.Error);
        }
    }

    private void OnResetOutputDirectoryClick(object sender, RoutedEventArgs args)
    {
        _outputDirectory = string.Empty;
        SavePreferences(opt => opt.OutputDirectory = string.Empty);
        UpdateOutputDirectoryDisplay();
        Shell?.ShowToast("已切换为输出到原文件目录。");
    }

    private async void OnOpenOutputFolderClick(object sender, RoutedEventArgs args)
    {
        IReadOnlyList<string> completed = CollectCompletedOutputPaths();
        await OpenOutputsAsync(completed, isAutoAfterBatch: false);
    }

    private IReadOnlyList<string> CollectCompletedOutputPaths()
    {
        var currentCompleted = _allItems
            .Where(i => i.Status == FormatJobStatus.Completed && !string.IsNullOrWhiteSpace(i.OutputPath))
            .Select(i => i.OutputPath)
            .ToList();
        if (currentCompleted.Count > 0) return currentCompleted;
        return _lastBatchOutputPaths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
    }

    private async Task OpenOutputsAsync(IReadOnlyList<string> completedOutputPaths, bool isAutoAfterBatch)
    {
        FormatOutputOpenPlan plan = FormatConvertPageSupport.BuildOpenOutputsPlan(completedOutputPaths, _outputDirectory);
        if (!plan.HasTargets)
        {
            if (!isAutoAfterBatch)
                Shell?.ShowToast("输出目录尚未生成或不存在。", ToastSeverity.Warning);
            return;
        }

        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
        {
            MediaTools.Core.Logging.AppLog.Info("格式转换", $"隔离模式跳过拉起资源管理器：{plan.SummaryText}");
            if (!isAutoAfterBatch)
                Shell?.ShowToast(plan.SummaryText, ToastSeverity.Info);
            return;
        }

        if (plan.Groups.Count == 0)
        {
            if (!string.IsNullOrWhiteSpace(plan.FallbackDirectory) && Directory.Exists(plan.FallbackDirectory))
                OpenInExplorer(plan.FallbackDirectory, selectFile: false);
            else if (!isAutoAfterBatch)
                Shell?.ShowToast("输出目录尚未生成或不存在。", ToastSeverity.Warning);
            return;
        }

        if (plan.Groups.Count == 1)
        {
            if (!OpenGroupInExplorer(plan.Groups[0]) && !isAutoAfterBatch)
                Shell?.ShowToast("输出文件或目录已被移动或删除。", ToastSeverity.Warning);
            return;
        }

        if (!plan.RequiresDistributionDialog)
        {
            int opened = 0;
            foreach (FormatOutputFolderGroup group in plan.Groups)
            {
                if (OpenGroupInExplorer(group)) opened++;
            }
            if (opened > 0)
                Shell?.ShowToast($"已打开 {opened} 个输出目录 · {plan.SummaryText}", ToastSeverity.Info);
            else if (!isAutoAfterBatch)
                Shell?.ShowToast("输出目录已不存在或已被移动。", ToastSeverity.Warning);
            return;
        }

        if (XamlRoot is null)
        {
            Shell?.ShowToast(plan.SummaryText, ToastSeverity.Info);
            return;
        }

        await ShowOutputDistributionDialogAsync(plan);
    }

    private bool OpenGroupInExplorer(FormatOutputFolderGroup group)
    {
        string? existingFile = group.OutputFiles.FirstOrDefault(File.Exists);
        if (!string.IsNullOrWhiteSpace(existingFile))
            return OpenInExplorer(existingFile, selectFile: true);
        if (Directory.Exists(group.DirectoryPath))
            return OpenInExplorer(group.DirectoryPath, selectFile: false);
        return false;
    }

    private async Task ShowOutputDistributionDialogAsync(FormatOutputOpenPlan plan)
    {
        if (XamlRoot is null) return;
        var listPanel = new StackPanel { Spacing = 8 };
        listPanel.Children.Add(new TextBlock
        {
            Text = plan.SummaryText,
            FontSize = 12.5,
            Foreground = ResolveThemeBrush("StudioTextSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap
        });

        foreach (FormatOutputFolderGroup group in plan.Groups)
        {
            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock
            {
                Text = $"{group.FolderDisplayName}（{group.OutputFiles.Count} 个文件）",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = ResolveThemeBrush("StudioTextPrimaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            info.Children.Add(new TextBlock
            {
                Text = group.DirectoryPath,
                FontSize = 11.5,
                FontFamily = (FontFamily)Application.Current.Resources["StudioMonoFontFamily"],
                Foreground = ResolveThemeBrush("StudioTextTertiaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            ToolTipService.SetToolTip(info, group.DirectoryPath);
            Grid.SetColumn(info, 0);
            row.Children.Add(info);

            FormatOutputFolderGroup captured = group;
            var openBtn = new Button
            {
                Content = "打开并定位",
                Style = (Style)Application.Current.Resources["StudioCompactButtonStyle"],
                VerticalAlignment = VerticalAlignment.Center
            };
            openBtn.Click += (_, _) => OpenGroupInExplorer(captured);
            Grid.SetColumn(openBtn, 1);
            row.Children.Add(openBtn);

            listPanel.Children.Add(new Border
            {
                Padding = new Thickness(10, 8, 10, 8),
                CornerRadius = new CornerRadius(8),
                Background = ResolveThemeBrush("StudioSurfaceInsetBrush"),
                BorderBrush = ResolveThemeBrush("StudioBorderSubtleBrush"),
                BorderThickness = new Thickness(1),
                Child = row
            });
        }

        var dialog = new ContentDialog
        {
            Title = $"输出文件分布在 {plan.Groups.Count} 个目录",
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            PrimaryButtonText = $"全部打开（{plan.Groups.Count} 个）",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close,
            Content = new ScrollViewer
            {
                MaxHeight = 360,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = listPanel
            }
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            foreach (FormatOutputFolderGroup group in plan.Groups)
                OpenGroupInExplorer(group);
        }
    }

    private void OnOpenSingleItemFolderClick(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: FormatQueueItem item } || string.IsNullOrWhiteSpace(item.OutputPath)) return;
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
        {
            Shell?.ShowToast($"输出路径：{item.OutputPath}", ToastSeverity.Info);
            return;
        }
        if (File.Exists(item.OutputPath))
            OpenInExplorer(item.OutputPath, selectFile: true);
        else if (Path.GetDirectoryName(item.OutputPath) is string dir && Directory.Exists(dir))
            OpenInExplorer(dir, selectFile: false);
        else
            Shell?.ShowToast("输出文件已被移动或删除。", ToastSeverity.Warning);
    }

    private void OnRemoveSingleItemClick(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: FormatQueueItem item }) return;
        if (item.Status == FormatJobStatus.Running) return;
        _allItems.Remove(item);
        _visibleItems.Remove(item);
        _queuedPaths.Remove(item.SourcePath);
        RefreshSummaryAndControls();
    }

    private void OnCancelSingleItemClick(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: FormatQueueItem item }) return;
        item.RequestCancel();
    }

    private void OnClearQueueClick(object sender, RoutedEventArgs args)
    {
        if (_isRunning)
        {
            Shell?.ShowToast("请先停止或等待当前转换任务结束。", ToastSeverity.Warning);
            return;
        }
        _allItems.Clear();
        _visibleItems.Clear();
        _queuedPaths.Clear();
        RefreshSummaryAndControls();
    }

    private void OnCancelAllClick(object sender, RoutedEventArgs args)
    {
        if (!_isRunning) return;
        _batchCts?.Cancel();
        foreach (FormatQueueItem item in _allItems)
        {
            if (item.Status is FormatJobStatus.Running or FormatJobStatus.Pending)
                item.RequestCancel();
        }
    }

    private async void OnStartConvertClick(object sender, RoutedEventArgs args)
    {
        if (_isRunning) return;
        var runnable = _allItems
            .Where(i => i.Status is FormatJobStatus.Pending or FormatJobStatus.Failed or FormatJobStatus.Cancelled)
            .ToList();

        if (runnable.Count == 0)
        {
            if (_allItems.Count == 0)
                Shell?.ShowToast("请先拖入或选择要转换的文件。", ToastSeverity.Warning);
            else
                Shell?.ShowToast("队列中所有文件已完成，可拖入新文件或修改目标格式后重转。", ToastSeverity.Info);
            return;
        }

        await RefreshToolAvailabilityAsync();
        bool needsFfmpeg = runnable.Any(item => FormatConvertCatalog.RequiresFfmpeg(item.Category, item.SelectedTarget.Id));
        if (needsFfmpeg && !_ffmpegReady)
        {
            if (XamlRoot is not null)
                await MediaToolPrompt.EnsureAsync(XamlRoot, _settings, "ffmpeg");
            await RefreshToolAvailabilityAsync();
            if (!_ffmpegReady) return;
        }

        // 启动批量转换
        _isRunning = true;
        _batchCts?.Dispose();
        _batchCts = new CancellationTokenSource();
        StudioTaskHandle? shellTask = null;
        try
        {
            shellTask = Shell?.Tasks.Begin("convert", "格式转换");
        }
        catch (Exception ex)
        {
            _isRunning = false;
            MediaTools.Core.Logging.AppLog.Error("格式转换", "启动转换任务失败", ex);
            Shell?.ShowToast(ex.Message, ToastSeverity.Warning);
            return;
        }

        using CancellationTokenRegistration shutdownReg = shellTask is not null
            ? shellTask.Shutdown.Register(() => _batchCts?.Cancel())
            : default;

        foreach (FormatQueueItem item in runnable) item.ResetForRun();
        RefreshSummaryAndControls();

        var pathResolver = new FormatOutputPathResolver();
        int total = runnable.Count;
        int succeeded = 0;
        int failed = 0;
        int cancelled = 0;
        var batchOutputPaths = new List<string>(total);

        MediaTools.Core.Logging.AppLog.Info("格式转换",
            $"开始批量转换：共 {total} 项，输出目录={(string.IsNullOrWhiteSpace(_outputDirectory) ? "与原文件同目录" : _outputDirectory)}，导出后打开={_openOutputFolderAfterConvert}");

        FormatConvertRequest RequestFor(FormatQueueItem item) => new(
            item.SourcePath, item.Category, item.SelectedTarget.Id,
            string.IsNullOrWhiteSpace(_outputDirectory) ? null : _outputDirectory,
            _resolvedFfmpegPath, _resolvedFfprobePath, item.StreamInfo);

        void Complete(FormatQueueItem item, FormatConvertResult result)
        {
            if (result.Cancelled)
            {
                item.MarkCancelled();
                cancelled++;
                MediaTools.Core.Logging.AppLog.Info("格式转换", FormatConvertPageSupport.FormatConversionLogEntry(
                    "已取消", item.SourcePath, null, item.Category, item.SelectedTarget.Id, result.UsedTranscode, detail: "用户取消"));
            }
            else if (result.Success)
            {
                item.MarkCompleted(result.OutputPath, result.SummaryText, result.UsedTranscode);
                if (!string.IsNullOrWhiteSpace(result.OutputPath))
                    batchOutputPaths.Add(result.OutputPath);
                succeeded++;
                RecordHistoryEntry(item, succeeded: true, result.OutputPath, result.UsedTranscode, result.SummaryText);
                MediaTools.Core.Logging.AppLog.Info("格式转换", FormatConvertPageSupport.FormatConversionLogEntry(
                    "转换完成", item.SourcePath, result.OutputPath, item.Category, item.SelectedTarget.Id, result.UsedTranscode, detail: result.SummaryText));
            }
            else
            {
                item.MarkFailed(result.ErrorMessage);
                failed++;
                RecordHistoryEntry(item, succeeded: false, outputPath: string.Empty, result.UsedTranscode, result.ErrorMessage);
                MediaTools.Core.Logging.AppLog.Warn("格式转换", FormatConvertPageSupport.FormatConversionLogEntry(
                    "转换失败", item.SourcePath, null, item.Category, item.SelectedTarget.Id, result.UsedTranscode, detail: result.ErrorMessage));
            }
        }

        async Task ConvertImagesAsync()
        {
            var images = runnable.Where(item => item.Category == FormatMediaCategory.Image).ToArray();
            var jobs = new List<FormatConvertBatchItem>(images.Length);
            var tokens = new List<CancellationTokenSource>(images.Length);
            try
            {
                foreach (var image in images)
                {
                    var source = CancellationTokenSource.CreateLinkedTokenSource(_batchCts.Token);
                    tokens.Add(source);
                    if (image.IsCancelRequested) source.Cancel();
                    if (!source.IsCancellationRequested) image.BeginRunning();
                    image.AttachActiveCancellation(source);
                    jobs.Add(new FormatConvertBatchItem(RequestFor(image), source.Token));
                }
                RefreshSummaryAndControls();
                shellTask?.Report((succeeded + failed + cancelled) * 100d / total, $"正在转换 {images.Length} 张图片");
                var results = await _conversionService.ConvertImagesBatchAsync(jobs, pathResolver,
                    (i, progress) => DispatcherQueue.TryEnqueue(() => images[i].UpdateProgress(
                        progress.Percent, progress.StageText, progress.UsedTranscode)), _batchCts.Token);
                for (int i = 0; i < images.Length; i++) Complete(images[i], results[i]);
            }
            finally
            {
                foreach (var image in images) image.DetachActiveCancellation();
                foreach (var source in tokens) source.Dispose();
                RefreshSummaryAndControls();
            }
        }

        try
        {
            bool imagesProcessed = false;
            foreach (FormatQueueItem item in runnable)
            {
                if (item.Category == FormatMediaCategory.Image)
                {
                    if (!imagesProcessed) await ConvertImagesAsync();
                    imagesProcessed = true;
                    continue;
                }
                if (_batchCts.IsCancellationRequested || item.IsCancelRequested)
                {
                    Complete(item, FormatConvertResult.Canceled());
                    continue;
                }

                int index = succeeded + failed + cancelled;
                item.BeginRunning();
                RefreshSummaryAndControls();
                shellTask?.Report((double)index / total * 100.0, $"{index + 1}/{total} · {item.FileName}");
                using var itemCts = CancellationTokenSource.CreateLinkedTokenSource(_batchCts.Token);
                item.AttachActiveCancellation(itemCts);
                try
                {
                    var progress = new Progress<FormatConvertProgress>(p =>
                    {
                        if (item.Status != FormatJobStatus.Running) return;
                        item.UpdateProgress(p.Percent, p.StageText, p.UsedTranscode);
                        double overall = ((index + p.Percent / 100.0) / total) * 100.0;
                        shellTask?.Report(overall, $"{index + 1}/{total} · {item.FileName}");
                    });
                    Complete(item, await _conversionService.ConvertAsync(RequestFor(item), pathResolver, progress, itemCts.Token));
                }
                finally { item.DetachActiveCancellation(); }
                RefreshSummaryAndControls();
            }
        }
        finally
        {
            if (batchOutputPaths.Count > 0)
            {
                _lastBatchOutputPaths.Clear();
                _lastBatchOutputPaths.AddRange(batchOutputPaths);
            }
            shellTask?.Dispose();
            _isRunning = false;
            RefreshSummaryAndControls();
        }

        FormatOutputOpenPlan batchPlan = FormatConvertPageSupport.BuildOpenOutputsPlan(batchOutputPaths, _outputDirectory);
        MediaTools.Core.Logging.AppLog.Info("格式转换",
            $"批次结束：成功 {succeeded}，失败 {failed}，取消 {cancelled}；落点：{batchPlan.SummaryText}");
        MediaTools.Core.Logging.AppLog.Flush();

        if (cancelled > 0 && succeeded == 0 && failed == 0)
            Shell?.ShowToast($"已取消 {cancelled} 项任务。", ToastSeverity.Warning);
        else if (failed == 0 && cancelled == 0)
            Shell?.ShowToast($"已完成全部 {succeeded} 项格式转换。", ToastSeverity.Success);
        else
            Shell?.ShowToast($"转换结束：成功 {succeeded} 项，失败 {failed} 项" + (cancelled > 0 ? $"，取消 {cancelled} 项" : ""),
                failed > 0 ? ToastSeverity.Warning : ToastSeverity.Info);

        if (succeeded > 0 && _openOutputFolderAfterConvert)
            await OpenOutputsAsync(batchOutputPaths, isAutoAfterBatch: true);
    }

    private void SyncFilterChips()
    {
        FormatFilterCounts counts = FormatConvertPageSupport.CountByCategory(_allItems.Select(i => i.Category));
        FilterAllChip.Content = $"全部 {counts.All}";
        FilterAudioChip.Content = $"音频 {counts.Audio}";
        FilterVideoChip.Content = $"视频 {counts.Video}";
        FilterImageChip.Content = $"图片 {counts.Image}";
        FilterEncryptedChip.Content = $"加密音乐 {counts.EncryptedMusic}";

        FilterAllChip.IsChecked = _activeFilter == FormatConvertPageSupport.FilterAll;
        FilterAudioChip.IsChecked = _activeFilter == FormatConvertPageSupport.FilterAudio;
        FilterVideoChip.IsChecked = _activeFilter == FormatConvertPageSupport.FilterVideo;
        FilterImageChip.IsChecked = _activeFilter == FormatConvertPageSupport.FilterImage;
        FilterEncryptedChip.IsChecked = _activeFilter == FormatConvertPageSupport.FilterEncrypted;
    }

    private void RebuildVisibleQueue()
    {
        _visibleItems.Clear();
        foreach (FormatQueueItem item in _allItems)
        {
            if (FormatConvertPageSupport.MatchesFilter(item.Category, _activeFilter))
                _visibleItems.Add(item);
        }
        UpdateEmptyState();
    }

    private void UpdateEmptyState()
    {
        bool empty = _visibleItems.Count == 0;
        EmptyQueueState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        QueueList.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        if (_allItems.Count == 0)
        {
            EmptyQueueTitle.Text = "还没有待转换文件";
            EmptyQueueHint.Text = "拖入音视频、图片或加密音乐后会自动配好无损目标格式，直接点「开始转换」即可";
        }
        else if (empty)
        {
            EmptyQueueTitle.Text = "当前筛选分类下暂无文件";
            EmptyQueueHint.Text = "切换上方筛选标签或拖入对应类型的文件";
        }
        UpdateQueueCardMaxHeight();
    }

    private void RecordHistoryEntry(FormatQueueItem item, bool succeeded, string outputPath, bool usedTranscode, string summary)
    {
        long outputBytes = 0;
        if (succeeded && !string.IsNullOrWhiteSpace(outputPath))
        {
            try { if (File.Exists(outputPath)) outputBytes = new FileInfo(outputPath).Length; } catch { }
        }
        var entry = new FormatConvertHistoryEntry
        {
            CreatedAt = DateTimeOffset.Now,
            SourcePath = item.SourcePath,
            OutputPath = outputPath ?? string.Empty,
            FileName = item.FileName,
            Category = item.Category,
            SourceFormatBadge = item.SourceFormatBadge,
            TargetId = item.SelectedTarget.Id,
            TargetLabel = item.SelectedTarget.DisplayLabel,
            Succeeded = succeeded,
            UsedTranscode = usedTranscode,
            Summary = summary ?? string.Empty,
            OutputBytes = outputBytes
        };
        _history.Insert(0, entry);
        while (_history.Count > FormatConvertHistoryStore.MaxEntries)
            _history.RemoveAt(_history.Count - 1);
        UpdateHistorySummary();
        _ = SaveHistorySafeAsync();
    }

    private async Task SaveHistorySafeAsync()
    {
        try
        {
            await _historyStore.SaveAsync(_history.ToArray());
        }
        catch (Exception ex)
        {
            MediaTools.Core.Logging.AppLog.Warn("格式转换", "保存转换历史失败：" + ex.Message, ex);
        }
    }

    private void UpdateHistorySummary()
    {
        int count = _history.Count;
        if (ConvertHistoryCount is not null)
            ConvertHistoryCount.Text = count == 0 ? string.Empty : $"{count} 条";
        if (EmptyConvertHistory is not null)
            EmptyConvertHistory.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (ConvertHistoryScroll is not null)
            ConvertHistoryScroll.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (ClearHistoryButton is not null)
            ClearHistoryButton.IsEnabled = count > 0;
    }

    private FormatConvertHistoryEntry? FindHistoryEntry(object sender)
    {
        if (sender is FrameworkElement { Tag: string id })
            return _history.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.Ordinal));
        return null;
    }

    private void OnOpenHistoryOutputClick(object sender, RoutedEventArgs args)
    {
        FormatConvertHistoryEntry? entry = FindHistoryEntry(sender);
        if (entry is null || string.IsNullOrWhiteSpace(entry.OutputPath)) return;
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
        {
            Shell?.ShowToast($"输出路径：{entry.OutputPath}", ToastSeverity.Info);
            return;
        }
        if (File.Exists(entry.OutputPath))
            OpenInExplorer(entry.OutputPath, selectFile: true);
        else if (Path.GetDirectoryName(entry.OutputPath) is string dir && Directory.Exists(dir))
            OpenInExplorer(dir, selectFile: false);
        else
            Shell?.ShowToast("输出文件已被移动或删除。", ToastSeverity.Warning);
    }

    private void OnRequeueHistoryClick(object sender, RoutedEventArgs args)
    {
        FormatConvertHistoryEntry? entry = FindHistoryEntry(sender);
        if (entry is null || string.IsNullOrWhiteSpace(entry.SourcePath)) return;
        if (!File.Exists(entry.SourcePath))
        {
            Shell?.ShowToast("原文件已不存在或被移动。", ToastSeverity.Warning);
            return;
        }
        EnqueuePaths(new[] { entry.SourcePath });
        FormatQueueItem? queued = _allItems.FirstOrDefault(i => string.Equals(i.SourcePath, entry.SourcePath, StringComparison.OrdinalIgnoreCase));
        if (queued is not null && !string.IsNullOrWhiteSpace(entry.TargetId))
        {
            FormatTargetOption? target = FormatConvertCatalog.FindTarget(queued.Category, entry.TargetId);
            if (target is not null && queued.CanEditTarget)
                queued.SetTargetProgrammatically(target);
        }
    }

    private void OnDeleteHistoryClick(object sender, RoutedEventArgs args)
    {
        FormatConvertHistoryEntry? entry = FindHistoryEntry(sender);
        if (entry is null) return;
        _history.Remove(entry);
        UpdateHistorySummary();
        _ = SaveHistorySafeAsync();
    }

    private void OnClearHistoryClick(object sender, RoutedEventArgs args)
    {
        if (_history.Count == 0) return;
        _history.Clear();
        UpdateHistorySummary();
        _ = SaveHistorySafeAsync();
        Shell?.ShowToast("已清空转换历史");
    }

    private void UpdateOutputDirectoryDisplay()
    {
        bool hasCustom = !string.IsNullOrWhiteSpace(_outputDirectory);
        OutputDirectoryText.Text = hasCustom ? _outputDirectory : "与原文件同目录";
        ToolTipService.SetToolTip(OutputDirectoryText, hasCustom ? _outputDirectory : "每个文件转换后保存在原文件所在目录，同名自动加后缀，不覆盖原文件");
        ResetOutputDirButton.Visibility = hasCustom ? Visibility.Visible : Visibility.Collapsed;
        UpdateOpenFolderEnabled();
    }

    private void UpdateOpenFolderEnabled()
    {
        bool canOpen = (!string.IsNullOrWhiteSpace(_outputDirectory) && Directory.Exists(_outputDirectory))
            || _allItems.Any(i => i.Status == FormatJobStatus.Completed && !string.IsNullOrWhiteSpace(i.OutputPath))
            || _lastBatchOutputPaths.Any(p => !string.IsNullOrWhiteSpace(p) && (File.Exists(p) || (Path.GetDirectoryName(p) is string d && Directory.Exists(d))));
        OpenOutputFolderButton.IsEnabled = canOpen;
    }

    private void RefreshSummaryAndControls()
    {
        SyncFilterChips();
        UpdateEmptyState();
        UpdateOpenFolderEnabled();

        int total = _allItems.Count;
        int done = _allItems.Count(i => i.Status == FormatJobStatus.Completed);
        int running = _allItems.Count(i => i.Status == FormatJobStatus.Running);
        int failed = _allItems.Count(i => i.Status == FormatJobStatus.Failed);
        int pending = _allItems.Count(i => i.Status is FormatJobStatus.Pending or FormatJobStatus.Failed or FormatJobStatus.Cancelled);

        BatchSpinner.IsActive = _isRunning;
        BatchSpinner.Visibility = _isRunning ? Visibility.Visible : Visibility.Collapsed;

        string badge = _isRunning ? $"转换中 {done}/{total}"
            : total == 0 ? "无损优先"
            : done == total ? $"全部完成 {done}/{total}"
            : $"队列 {total} 项";
        if (!string.Equals(HeaderStatusBadge.Text, badge, StringComparison.Ordinal))
            HeaderStatusBadge.Text = badge;

        string subtitle = total == 0
            ? "音视频 · 图片 · 加密音乐 · 原文件不动，同名自动加后缀"
            : $"共 {total} 项 · 已完成 {done} · 进行中 {running}" + (failed > 0 ? $" · 失败 {failed}" : "");
        if (!string.Equals(HeaderSubtitle.Text, subtitle, StringComparison.Ordinal))
            HeaderSubtitle.Text = subtitle;

        CancelAllButton.Visibility = _isRunning ? Visibility.Visible : Visibility.Collapsed;
        ClearQueueButton.IsEnabled = !_isRunning && total > 0;
        ChooseOutputDirButton.IsEnabled = !_isRunning;
        ResetOutputDirButton.IsEnabled = !_isRunning;
        StartConvertButton.IsEnabled = !_isRunning && pending > 0;
        string startLabel = _isRunning
            ? "转换中…"
            : (failed > 0 && pending == failed ? "重试失败项" : "开始转换");
        if (!Equals(StartConvertButton.Content, startLabel)) StartConvertButton.Content = startLabel;
    }

    private void RefreshItemThemeBrushes()
    {
        foreach (FormatQueueItem item in _allItems) item.RefreshThemeVisuals();
    }

    internal Brush ResolveThemeBrush(string key) => StudioMotion.Brush(this, key);

    internal Brush ResolveRunningBlueBrush()
    {
        if (StudioAccessibility.HighContrast) return ResolveThemeBrush("StudioAccentBrush");
        bool isLight = ActualTheme == ElementTheme.Light;
        return new SolidColorBrush(isLight
            ? Color.FromArgb(255, 37, 99, 235)   // #2563EB 浅色清晰蓝
            : Color.FromArgb(255, 96, 165, 250)); // #60A5FA 深色高对比亮蓝
    }

    private bool OpenInExplorer(string path, bool selectFile)
    {
        try
        {
            var start = new ProcessStartInfo(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
            {
                UseShellExecute = false,
                Arguments = FormatConvertPageSupport.BuildExplorerArguments(path, selectFile)
            };
            Process.Start(start)?.Dispose();
            return true;
        }
        catch (Exception ex)
        {
            MediaTools.Core.Logging.AppLog.Warn("格式转换", $"打开输出文件夹失败：{path}，原因={ex.Message}", ex);
            Shell?.ShowToast("无法打开文件夹：" + ex.Message, ToastSeverity.Error);
            return false;
        }
    }

    internal sealed class FormatQueueItem : INotifyPropertyChanged
    {
        private readonly Action<FormatQueueItem, FormatTargetOption> _onUserTargetChanged;
        private readonly FormatConvertPage _owner;
        private bool _suppressTargetCallback;
        private FormatTargetOption _selectedTarget;
        private FormatJobStatus _status = FormatJobStatus.Pending;
        private double _progress;
        private string _statusText = "等待中";
        private string _statusTooltip = "等待开始转换";
        private string _outputPath = string.Empty;
        private bool _usedTranscode;
        private bool _cancelRequested;
        private CancellationTokenSource? _activeCts;
        private MediaStreamInfo _streamInfo = MediaStreamInfo.Empty;
        private string _metaLine;

        public event PropertyChangedEventHandler? PropertyChanged;

        public FormatQueueItem(
            string sourcePath,
            FormatMediaCategory category,
            string sourceFormatBadge,
            long fileBytes,
            FormatTargetOption defaultTarget,
            Action<FormatQueueItem, FormatTargetOption> onUserTargetChanged,
            FormatConvertPage owner)
        {
            SourcePath = sourcePath;
            FileName = Path.GetFileName(sourcePath);
            Category = category;
            SourceFormatBadge = sourceFormatBadge;
            FileBytes = fileBytes;
            AvailableTargets = FormatConvertCatalog.GetTargets(category);
            _selectedTarget = defaultTarget;
            _onUserTargetChanged = onUserTargetChanged;
            _owner = owner;
            _metaLine = FormatConvertPageSupport.FormatFileSize(fileBytes);
        }

        public string SourcePath { get; }
        public string FileName { get; }
        public FormatMediaCategory Category { get; }
        public string SourceFormatBadge { get; }
        public long FileBytes { get; }
        public IReadOnlyList<FormatTargetOption> AvailableTargets { get; }
        public string CategoryGlyph => FormatConvertPageSupport.CategoryGlyph(Category);
        public MediaStreamInfo StreamInfo => _streamInfo;
        public FormatJobStatus Status => _status;
        public string OutputPath => _outputPath;
        public bool IsCancelRequested => _cancelRequested;

        public string MetaLine => _metaLine;
        public double Progress => _progress;
        public string StatusText => _statusText;
        public string StatusTooltip => _statusTooltip;
        public bool CanEditTarget => _status != FormatJobStatus.Running;

        public string FileTooltip => string.IsNullOrWhiteSpace(_outputPath)
            ? SourcePath
            : $"源文件：{SourcePath}\n输出文件：{_outputPath}";

        public string OutputPathDisplay => string.IsNullOrWhiteSpace(_outputPath)
            ? string.Empty
            : $"输出：{_outputPath}";

        public string OutputPathTooltip => string.IsNullOrWhiteSpace(_outputPath)
            ? string.Empty
            : $"点击打开所在目录并选中：{_outputPath}";

        public string OutputPathLinkAutomationName => string.IsNullOrWhiteSpace(_outputPath)
            ? "打开输出位置"
            : $"打开输出文件所在目录：{_outputPath}";

        public Visibility CompletedPathVisibility =>
            _status == FormatJobStatus.Completed && !string.IsNullOrWhiteSpace(_outputPath)
                ? Visibility.Visible
                : Visibility.Collapsed;

        public FormatTargetOption SelectedTarget
        {
            get => _selectedTarget;
            set
            {
                if (value is null || Equals(_selectedTarget, value)) return;
                _selectedTarget = value;
                if (_status is FormatJobStatus.Completed or FormatJobStatus.Failed or FormatJobStatus.Cancelled)
                {
                    _status = FormatJobStatus.Pending;
                    _progress = 0;
                    _outputPath = string.Empty;
                    _statusText = "等待中";
                    _statusTooltip = "已修改目标格式，等待重新转换";
                    _usedTranscode = false;
                }
                NotifyAllVisuals();
                if (!_suppressTargetCallback)
                    _onUserTargetChanged(this, value);
            }
        }

        public Visibility TranscodeBadgeVisibility =>
            (_usedTranscode || FormatConvertCatalog.WillRequireVideoTranscode(Category, SourcePath, _selectedTarget.Id, _streamInfo))
                ? Visibility.Visible
                : Visibility.Collapsed;

        public Visibility CanCancelItemVisibility =>
            _status == FormatJobStatus.Running ? Visibility.Visible : Visibility.Collapsed;

        public Visibility CanOpenItemVisibility =>
            _status == FormatJobStatus.Completed && !string.IsNullOrWhiteSpace(_outputPath)
                ? Visibility.Visible
                : Visibility.Collapsed;

        public Visibility CanRemoveItemVisibility =>
            _status != FormatJobStatus.Running ? Visibility.Visible : Visibility.Collapsed;

        public global::Windows.UI.Text.FontWeight StatusFontWeight =>
            _status is FormatJobStatus.Running or FormatJobStatus.Completed or FormatJobStatus.Failed
                ? FontWeights.SemiBold
                : FontWeights.Normal;

        public Brush StatusBrush => _status switch
        {
            FormatJobStatus.Completed => _owner.ResolveThemeBrush("StudioSuccessBrush"),
            FormatJobStatus.Running => _owner.ResolveRunningBlueBrush(),
            FormatJobStatus.Failed => _owner.ResolveThemeBrush("StudioErrorBrush"),
            FormatJobStatus.Cancelled => _owner.ResolveThemeBrush("StudioWarningBrush"),
            _ => _owner.ResolveThemeBrush("StudioTextTertiaryBrush")
        };

        public Brush ProgressBrush => _status switch
        {
            FormatJobStatus.Completed => _owner.ResolveThemeBrush("StudioSuccessBrush"),
            FormatJobStatus.Failed => _owner.ResolveThemeBrush("StudioErrorBrush"),
            FormatJobStatus.Running => _owner.ResolveRunningBlueBrush(),
            _ => _owner.ResolveThemeBrush("StudioAccentBrush")
        };

        public Brush CategoryBadgeBackground => Category switch
        {
            FormatMediaCategory.EncryptedMusic => _owner.ResolveThemeBrush("StudioAccentSubtleBrush"),
            FormatMediaCategory.Video => _owner.ResolveThemeBrush("StudioSurfaceCardBrush"),
            FormatMediaCategory.Audio => _owner.ResolveThemeBrush("StudioSuccessSubtleBrush"),
            _ => _owner.ResolveThemeBrush("StudioSurfaceCardBrush")
        };

        public Brush CategoryBadgeBorder => Category switch
        {
            FormatMediaCategory.EncryptedMusic => _owner.ResolveThemeBrush("StudioAccentBorderBrush"),
            FormatMediaCategory.Audio => _owner.ResolveThemeBrush("StudioSuccessBorderBrush"),
            _ => _owner.ResolveThemeBrush("StudioBorderBrush")
        };

        public Brush CategoryBadgeForeground => Category switch
        {
            FormatMediaCategory.EncryptedMusic => _owner.ResolveThemeBrush("StudioAccentBrush"),
            FormatMediaCategory.Audio => _owner.ResolveThemeBrush("StudioSuccessBrush"),
            _ => _owner.ResolveThemeBrush("StudioTextSecondaryBrush")
        };

        public void SetTargetProgrammatically(FormatTargetOption option)
        {
            _suppressTargetCallback = true;
            try { SelectedTarget = option; }
            finally { _suppressTargetCallback = false; }
        }

        public void ApplyStreamInfo(MediaStreamInfo info)
        {
            _streamInfo = info;
            _metaLine = FormatConvertPageSupport.FormatStreamSummary(FileBytes, info);
            Raise(nameof(MetaLine));
            Raise(nameof(TranscodeBadgeVisibility));
        }

        public void ResetForRun()
        {
            _cancelRequested = false;
            _status = FormatJobStatus.Pending;
            _progress = 0;
            _outputPath = string.Empty;
            _usedTranscode = false;
            _statusText = "排队中";
            _statusTooltip = "等待开始转换";
            NotifyAllVisuals();
        }

        public void BeginRunning()
        {
            _status = FormatJobStatus.Running;
            _progress = 2;
            _statusText = "转换中 0%";
            _statusTooltip = "正在执行转换";
            NotifyAllVisuals();
        }

        public void AttachActiveCancellation(CancellationTokenSource cts) => _activeCts = cts;
        public void DetachActiveCancellation() => _activeCts = null;

        public void RequestCancel()
        {
            _cancelRequested = true;
            try { _activeCts?.Cancel(); } catch { }
            if (_status == FormatJobStatus.Running)
            {
                _statusText = "正在取消…";
                Raise(nameof(StatusText));
            }
            else if (_status == FormatJobStatus.Pending)
            {
                MarkCancelled();
            }
        }

        public void UpdateProgress(double percent, string stageText, bool usedTranscode)
        {
            if (_status != FormatJobStatus.Running) return;
            _progress = Math.Clamp(percent, 0, 100);
            if (usedTranscode) _usedTranscode = true;
            _statusText = percent > 0 ? $"{stageText} {percent:0}%" : stageText;
            _statusTooltip = _statusText;
            Raise(nameof(Progress));
            Raise(nameof(StatusText));
            Raise(nameof(StatusTooltip));
            Raise(nameof(TranscodeBadgeVisibility));
        }

        public void MarkCompleted(string outputPath, string summary, bool usedTranscode)
        {
            _status = FormatJobStatus.Completed;
            _progress = 100;
            _outputPath = outputPath;
            _usedTranscode = usedTranscode;
            _statusText = summary;
            _statusTooltip = $"已完成：{outputPath}";
            NotifyAllVisuals();
        }

        public void MarkFailed(string errorMessage)
        {
            _status = FormatJobStatus.Failed;
            string reason = string.IsNullOrWhiteSpace(errorMessage) ? "转换失败" : errorMessage.Trim();
            _statusText = reason;
            _statusTooltip = reason;
            NotifyAllVisuals();
        }

        public void MarkCancelled()
        {
            _status = FormatJobStatus.Cancelled;
            _statusText = "已取消";
            _statusTooltip = "用户已取消此项转换";
            NotifyAllVisuals();
        }

        public void RefreshThemeVisuals()
        {
            Raise(nameof(StatusBrush));
            Raise(nameof(ProgressBrush));
            Raise(nameof(CategoryBadgeBackground));
            Raise(nameof(CategoryBadgeBorder));
            Raise(nameof(CategoryBadgeForeground));
        }

        private void NotifyAllVisuals()
        {
            Raise(nameof(SelectedTarget));
            Raise(nameof(Progress));
            Raise(nameof(StatusText));
            Raise(nameof(StatusTooltip));
            Raise(nameof(FileTooltip));
            Raise(nameof(OutputPathDisplay));
            Raise(nameof(OutputPathTooltip));
            Raise(nameof(OutputPathLinkAutomationName));
            Raise(nameof(CompletedPathVisibility));
            Raise(nameof(CanEditTarget));
            Raise(nameof(StatusFontWeight));
            Raise(nameof(StatusBrush));
            Raise(nameof(ProgressBrush));
            Raise(nameof(TranscodeBadgeVisibility));
            Raise(nameof(CanCancelItemVisibility));
            Raise(nameof(CanOpenItemVisibility));
            Raise(nameof(CanRemoveItemVisibility));
        }

        private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
