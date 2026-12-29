#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Services.AssetParser;
using MediaTools.Services.Watermark;
using MediaTools.Windows.Watermark;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.FileProperties;

namespace MediaTools.WinUI.Pages;

public sealed partial class WatermarkPage
{
    private readonly Dictionary<Image, (WatermarkRow Row, long Request)> _pendingThumbnails = new();
    private CancellationTokenSource _thumbnailLifetime = new();
    private long _thumbnailSequence;
    private bool _loadingThumbnails;

    private void OnThumbnail(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is not Image image) return;
        long request = ++_thumbnailSequence;
        image.Tag = request;
        image.Source = null;
        _pendingThumbnails.Remove(image);
        if (args.NewValue is not WatermarkRow row || row.Item.Skipped) return;
        _pendingThumbnails[image] = (row, request);
        if (!_loadingThumbnails) _ = LoadVisibleThumbnailsAsync();
    }

    private async Task LoadVisibleThumbnailsAsync()
    {
        _loadingThumbnails = true;
        try
        {
            // 把这一轮布局请求的可见行合并；滚动复用后的控件只保留最新请求。
            await Task.Yield();
            while (_pendingThumbnails.Count > 0)
            {
                var rows = _pendingThumbnails.ToArray();
                _pendingThumbnails.Clear();
                var token = _thumbnailLifetime.Token;
                if (token.IsCancellationRequested) continue;
                var paths = rows.Select(entry => entry.Value.Row.Item.SourcePath).ToArray();
                var results = await Task.Run(() => LocalThumbnailBackend.ReadThumbnailBgraBatch(paths, 72, token), token);
                for (int i = 0; i < rows.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var (image, (row, request)) = rows[i];
                    if (!IsThumbnailCurrent(image, row, request)) continue;
                    if (results[i].Pixels is not LocalThumbnailPixels pixels)
                    {
                        MediaTools.Core.Logging.AppLog.Warn("水印", $"缩略图读取失败 文件={paths[i]} · {results[i].Error}");
                        continue;
                    }
                    using var bitmap = WicImageProbe.CreateThumbnailBitmap(pixels);
                    var source = new SoftwareBitmapSource();
                    await source.SetBitmapAsync(bitmap).AsTask(token);
                    if (!token.IsCancellationRequested && IsThumbnailCurrent(image, row, request)) image.Source = source;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { MediaTools.Core.Logging.AppLog.Warn("水印", "缩略图批量加载失败", error); }
        finally
        {
            _loadingThumbnails = false;
            if (_pendingThumbnails.Count > 0) _ = LoadVisibleThumbnailsAsync();
        }
    }

    private static bool IsThumbnailCurrent(Image image, WatermarkRow row, long request)
        => image.Tag is long tag && tag == request && ReferenceEquals(image.DataContext, row);

    private void OnSwitchPreset(object sender, SelectionChangedEventArgs args)
    {
        if (_syncing || Presets.SelectedIndex < 0) return;
        _options.ActivePresetId = _options.Presets[Presets.SelectedIndex].Id;
        Preset = _options.Presets[Presets.SelectedIndex].Copy();
        LoadOptions();
        Changed(saveOptions: true);
    }

    private async void OnPresetAction(object sender, RoutedEventArgs args)
    {
        string action = (string)((Button)sender).Tag;
        var current = _options.ActivePreset;
        if (_busy || (current == null && action != "save")) return;
        var input = new TextBox { Text = current?.Name ?? "", MaxLength = 50, PlaceholderText = "预设名称" };
        AutomationProperties.SetAutomationId(input, "WatermarkPresetName");
        var dialog = new ContentDialog { XamlRoot = XamlRoot, RequestedTheme = ActualTheme,
            Title = action switch { "save" => "保存水印预设", "delete" => "删除水印预设", _ => "重命名预设" },
            Content = action == "delete" ? $"删除「{current?.Name}」和缓存的水印副本？" : input,
            PrimaryButtonText = action == "delete" ? "删除" : "保存", CloseButtonText = "取消" };
        WatermarkPreset? created = null, retired = null;
        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            string name = input.Text.Trim();
            if (action != "delete" && (name.Length == 0 || _options.Presets.Any(item => item != current && item.Name.Equals(name, StringComparison.OrdinalIgnoreCase))))
            { Warn("请输入不重复的预设名称。"); return; }
            SetBusy(true);
            if (action == "delete" && current != null)
            {
                retired = current;
                _options.Presets.Remove(current);
                _options.ActivePresetId = _options.Presets.FirstOrDefault()?.Id ?? Guid.Empty;
            }
            else if (action == "save")
            {
                var token = Shutdown;
                created = await Task.Run(() => WatermarkPresetStore.CacheCopyAsync(Preset, name, WicImageProbe.ValidatePngAsync, token));
                if (current != null && name.Equals(current.Name, StringComparison.OrdinalIgnoreCase))
                {
                    retired = current;
                    _options.Presets[_options.Presets.IndexOf(current)] = created;
                }
                else _options.Presets.Add(created);
                _options.ActivePresetId = created.Id;
            }
            else if (current != null) current.Name = name;
            Save(true);
            Preset = _options.ActivePreset?.Copy() ?? new();
        }
        catch (Exception error)
        {
            MediaTools.Core.Logging.AppLog.Error("水印", "预设操作失败 动作=" + action, error);
            var saved = _settings.Snapshot.Watermark;
            _options.Presets = saved.Presets;
            _options.ActivePresetId = saved.ActivePresetId;
            retired = created;
            Warn(error.Message);
        }
        finally
        {
            if (_busy) { LoadOptions(); SetBusy(false); }
        }
        if (retired != null)
        {
            try { WatermarkPresetStore.RemoveCache(retired); }
            catch (Exception error)
            {
                MediaTools.Core.Logging.AppLog.Warn("水印", "清理旧预设缓存失败", error);
                Warn(error.Message);
            }
        }
    }

    private async Task SetMarkAsync(bool portrait, string? path)
    {
        if (_busy) return;
        SetBusy(true);
        try
        {
            var preset = Preset;
            var old = preset.Slot(portrait);
            var token = Shutdown;
            var slot = path is null ? new WatermarkSlot { LocalPlacement = old.LocalPlacement }
                : await Task.Run(() => WatermarkPresetStore.SelectAsync(old, path, WicImageProbe.ValidatePngAsync, token));
            if (portrait) preset.PortraitSlot = slot;
            else preset.LandscapeSlot = slot;
        }
        catch (Exception error)
        {
            MediaTools.Core.Logging.AppLog.Error("水印", "设置水印标记失败 路径=" + (path ?? "(清除)"), error);
            Warn(error.Message);
        }
        finally { LoadOptions(); SetBusy(false); }
    }

    private async void OnClearSlot(object sender, RoutedEventArgs args) => await SetMarkAsync((string)((Button)sender).Tag == "portrait", null);

    private async void OnPickMark(object sender, RoutedEventArgs args)
    {
        try
        {
            var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
            picker.FileTypeFilter.Add(".png");
            if (await picker.PickSingleFileAsync() is { } file) await SetMarkAsync((string)((Button)sender).Tag == "portrait", file.Path);
        }
        catch (Exception error)
        {
            MediaTools.Core.Logging.AppLog.Error("水印", "选择水印 PNG 失败", error);
            Warn(error.Message);
        }
    }

    private async void OnPickPhotos(object sender, RoutedEventArgs args)
    {
        try
        {
            var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
            foreach (string extension in WatermarkOutputPlanner.Extensions) picker.FileTypeFilter.Add(extension);
            var files = await picker.PickMultipleFilesAsync();
            if (files?.Count > 0) await EnqueueAsync(files.Select(file => file.Path).ToArray());
        }
        catch (Exception error)
        {
            MediaTools.Core.Logging.AppLog.Error("水印", "选择图片失败", error);
            Warn(error.Message);
        }
    }

    private async void OnPickFolder(object sender, RoutedEventArgs args)
    {
        try
        {
            var folder = await new FolderPicker(XamlRoot.ContentIslandEnvironment.AppWindowId).PickSingleFolderAsync();
            if (folder != null) await EnqueueAsync([folder.Path]);
        }
        catch (Exception error)
        {
            MediaTools.Core.Logging.AppLog.Error("水印", "选择图片文件夹失败", error);
            Warn(error.Message);
        }
    }

    private async void OnOutputFolder(object sender, RoutedEventArgs args)
    {
        try
        {
            var folder = await new FolderPicker(XamlRoot.ContentIslandEnvironment.AppWindowId).PickSingleFolderAsync();
            if (folder == null) return;
            _options.CustomOutputDirectory = folder.Path;
            RefreshQueue();
            Changed(saveOptions: true);
        }
        catch (Exception error)
        {
            MediaTools.Core.Logging.AppLog.Error("水印", "选择输出文件夹失败", error);
            Warn(error.Message);
        }
    }

    private void OnDragOver(object sender, DragEventArgs args)
    {
        args.Handled = true;
        args.AcceptedOperation = !_busy && args.DataView.Contains(StandardDataFormats.StorageItems) ? DataPackageOperation.Copy : DataPackageOperation.None;
    }

    private async void OnDrop(object sender, DragEventArgs args)
    {
        args.Handled = true;
        if (_busy || !args.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var deferral = args.GetDeferral();
        string[] paths;
        try { paths = (await args.DataView.GetStorageItemsAsync()).Select(item => item.Path).ToArray(); }
        catch (Exception error)
        {
            MediaTools.Core.Logging.AppLog.Error("水印", "拖放读取文件列表失败", error);
            Warn(error.Message);
            return;
        }
        finally { deferral.Complete(); }
        if (sender is Button button)
        {
            if (paths.Length != 1) { Warn("请拖入一张透明 PNG。"); return; }
            await SetMarkAsync((string)button.Tag == "portrait", paths[0]);
        }
        else await EnqueueAsync(paths);
    }

    private async Task EnqueueAsync(string[] paths)
    {
        if (_busy) { Warn("请等待当前任务完成。"); return; }
        SetBusy(true);
        var seen = _rows.Select(row => row.Item.SourcePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int added = 0, errors = 0;
        string? lastError = null;
        try
        {
            using var task = Shell?.Tasks.Begin("watermark", "读取图片");
            using var work = CancellationTokenSource.CreateLinkedTokenSource(task?.Shutdown ?? CancellationToken.None);
            _work = work;
            var token = work.Token;
            SetBusy(true);
            Feedback.Text = "正在读取图片…";
            await Task.Run(async () =>
            {
                var batch = new List<WatermarkQueueItem>(12);
                long lastUpdate = System.Diagnostics.Stopwatch.GetTimestamp();
                async Task AppendBatchAsync()
                {
                    await OnUiAsync(() =>
                    {
                        token.ThrowIfCancellationRequested();
                        foreach (var item in batch) _rows.Add(new WatermarkRow(item, ChoiceChanged));
                        if (_rows.Count == batch.Count) Queue.SelectedIndex = 0;
                        added += batch.Count;
                        Feedback.Text = $"已读取 {added} 张";
                    });
                    batch.Clear();
                    lastUpdate = System.Diagnostics.Stopwatch.GetTimestamp();
                }
                foreach (var file in WatermarkOutputPlanner.Expand(paths, token))
                {
                    if (!seen.Add(file.Path)) continue;
                    try
                    {
                        var size = await WicImageProbe.ReadAsync(file.Path, token);
                        batch.Add(new WatermarkQueueItem(file.Path, file.Root, size.Width, size.Height));
                    }
                    catch (Exception error) when (error is not OperationCanceledException)
                    {
                        errors++; lastError = $"{Path.GetFileName(file.Path)} · {error.Message}";
                        MediaTools.Core.Logging.AppLog.Warn("水印", "读取图片失败 文件=" + file.Path, error);
                    }
                    if (batch.Count > 0 && (added == 0 || batch.Count == batch.Capacity ||
                        System.Diagnostics.Stopwatch.GetElapsedTime(lastUpdate).TotalMilliseconds >= 32))
                        await AppendBatchAsync();
                }
                if (batch.Count > 0) await AppendBatchAsync();
            });
            if (errors > 0) Warn($"{errors} 张读取失败，{lastError}");
            else if (added == 0) Warn($"未找到新的静态图片，已忽略重复项和「{WatermarkOutputPlanner.OutputFolder}」目录。");
        }
        catch (OperationCanceledException error)
        {
            MediaTools.Core.Logging.AppLog.Info("水印", "读取图片队列已取消（非故障） 已读取=" + added + "/" + errors + "错误 " + error.Message);
        }
        catch (Exception error)
        {
            MediaTools.Core.Logging.AppLog.Error("水印", "读取图片队列内部故障 路径数=" + paths.Length + " 已读取=" + added, error);
            Warn(error.Message);
        }
        finally { _work = null; SetBusy(false); RefreshQueue(); }
    }

    private Task OnUiAsync(Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            try { action(); completion.TrySetResult(); }
            catch (Exception error) { completion.TrySetException(error); }
        })) completion.TrySetCanceled();
        return completion.Task;
    }

    private void ChoiceChanged(WatermarkRow row)
    {
        if (_busy || !_rows.Contains(row)) return;
        Queue.SelectedItem = row;
        LoadPlacement(row.Item.Portrait);
        RefreshQueue();
    }

    private void OnRemove(object sender, RoutedEventArgs args)
    {
        if (((Button)sender).DataContext is not WatermarkRow row) return;
        int index = _rows.IndexOf(row);
        _rows.Remove(row);
        if (_rows.Count > 0 && Selected == null) Queue.SelectedIndex = Math.Min(index, _rows.Count - 1);
        RefreshQueue();
    }

    private void OnClear(object sender, RoutedEventArgs args)
    {
        _rows.Clear();
        RefreshQueue();
    }

    private void RefreshQueue()
    {
        int horizontal = 0, vertical = 0, missing = 0;
        bool landscapeReady = WatermarkPresetStore.IsReady(Preset, false), portraitReady = WatermarkPresetStore.IsReady(Preset, true);
        SavePreset.IsEnabled = landscapeReady && portraitReady;
        foreach (var row in _rows)
        {
            if (row.Item.Skipped) { row.SetStatus(this, "跳过"); continue; }
            bool portrait = row.Item.Portrait;
            if (portrait) vertical++; else horizontal++;
            if (portrait ? portraitReady : landscapeReady) row.SetStatus(this, "待处理");
            else { row.SetStatus(this, portrait ? "缺竖版水印" : "缺横版水印", warning: true); missing++; }
        }
        Stats.Text = $"横版 {horizontal} 张   ·   竖版 {vertical} 张" + (missing > 0 ? $"   ·   缺水印 {missing} 张" : "");
        Feedback.Text = missing > 0 ? $"{missing} 张缺少对应水印，请补齐或跳过" : $"待处理 {horizontal + vertical} 张";
        QueueCaption.Text = $"图片队列   {_rows.Count}";
        SetBusy(_busy);
        LayoutPreview();
    }
}
