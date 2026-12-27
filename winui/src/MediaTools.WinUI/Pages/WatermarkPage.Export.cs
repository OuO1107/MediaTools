#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core;
using MediaTools.Services.Watermark;
using MediaTools.Windows.Watermark;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace MediaTools.WinUI.Pages;

public sealed partial class WatermarkPage
{
    private void SetBusy(bool busy)
    {
        _busy = busy;
        Queue.IsEnabled = SettingsScroll.IsEnabled = !busy;
        foreach (Button button in Pickers.Children) button.IsEnabled = !busy;
        Clear.IsEnabled = !busy && _rows.Count > 0;
        Open.IsEnabled = !busy && _output != null;
        Start.Visibility = Show(!busy || _work == null);
        Start.IsEnabled = !busy && _rows.Any(row => !row.Item.Skipped);
        Cancel.Visibility = Progress.Visibility = Show(busy && _work != null);
        Cancel.IsEnabled = true;
        UpdatePaths();
        LayoutPreview();
    }

    private void UpdatePaths()
    {
        Paths.Visibility = Show(Selected != null);
        if (Queue.SelectedItem is not WatermarkRow row) return;
        SourcePath.Text = row.Item.SourcePath;
        try
        {
            ExportPath.Text = row.Item.Skipped ? "跳过" : row.Status == "已完成" ? row.Detail
                : WatermarkOutputPlanner.Destination(row.Item, _options);
        }
        catch (Exception error) when (error is IOException or ArgumentException or NotSupportedException)
        {
            MediaTools.Core.Logging.AppLog.Warn("水印", "计算导出路径失败 文件=" + row.Item.SourcePath, error);
            ExportPath.Text = error.Message;
        }
        ToolTipService.SetToolTip(SourcePath, SourcePath.Text);
        ToolTipService.SetToolTip(ExportPath, ExportPath.Text);
    }

    private async void OnStart(object sender, RoutedEventArgs args)
    {
        if (_busy) return;
        RefreshQueue();
        if (Preset.Opacity <= 0) { Warn("请提高水印不透明度。"); return; }
        var candidates = _rows.Where(row => !row.Item.Skipped).ToArray();
        bool landscapeReady = WatermarkPresetStore.IsReady(Preset, false), portraitReady = WatermarkPresetStore.IsReady(Preset, true);
        var ready = candidates.Where(row => row.Item.Portrait ? portraitReady : landscapeReady).ToArray();
        if (ready.Length == 0) { Warn("请先导入对应方向的透明 PNG 水印。"); return; }
        if (_options.UseCustomOutputDirectory && !Path.IsPathFullyQualified(_options.CustomOutputDirectory))
        { Warn("请先选择输出文件夹。"); Advanced.IsExpanded = true; return; }
        string? failing = null;
        try
        {
            SetBusy(true);
            if (ready.Length != candidates.Length)
            {
                var dialog = new ContentDialog { XamlRoot = XamlRoot, RequestedTheme = ActualTheme, Title = "部分图片缺少水印",
                    Content = $"{candidates.Length - ready.Length} 张图片缺少对应方向的水印。仅导出已就绪的 {ready.Length} 张？",
                    PrimaryButtonText = "仅导出就绪项", CloseButtonText = "先补齐水印" };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            }
            using var task = Shell?.Tasks.Begin("watermark", "批量水印");
            using var work = CancellationTokenSource.CreateLinkedTokenSource(task?.Shutdown ?? CancellationToken.None);
            _work = work;
            SetBusy(true);
            Progress.Value = 0;
            Feedback.Text = $"正在处理 0 / {ready.Length}";
            var options = _options.Copy();
            var preset = Preset.Copy();
            options.Presets = [preset];
            options.ActivePresetId = preset.Id;
            var processor = new WicWatermarkProcessor();
            var items = ready.Select(row => row.Item).ToArray();
            var outputs = await Task.Run(() => WatermarkOutputPlanner.ExportAsync(items, options,
                async (item, temp, extension, token) =>
                {
                    string png = WatermarkPresetStore.FilePath(preset, item.Portrait);
                    try
                    {
                        await processor.RenderAsync(item.SourcePath, png, temp, extension, options.JpegQuality, options.KeepMetadata,
                            preset.Opacity, WatermarkLayoutCalculator.Calculate(item, preset), token);
                    }
                    catch (Exception error) when (error is not OperationCanceledException)
                    {
                        MediaTools.Core.Logging.AppLog.Error("水印", "导出单张失败 文件=" + item.SourcePath, error);
                        Interlocked.CompareExchange(ref failing, item.SourcePath, null);
                        throw;
                    }
                },
                (count, path) =>
                {
                    string message = $"正在处理 {count} / {items.Length}";
                    double percent = 100.0 * count / items.Length;
                    task?.Report(percent, Path.GetFileName(path));
                    DispatcherQueue.TryEnqueue(() => { Progress.Value = percent; Feedback.Text = message; });
                },
                () => OnUiAsync(() => { Cancel.IsEnabled = false; Feedback.Text = "正在保存…"; failing = null; }),
                work.Token, maxDegreeOfParallelism: 2));
            foreach (var row in ready) row.SetStatus(this, "已完成", outputs[row.Item.SourcePath]);
            _output = options.UseCustomOutputDirectory ? options.CustomOutputDirectory : Path.GetDirectoryName(outputs.Values.First());
            Feedback.Text = $"已导出 {outputs.Count} 张，跳过 {_rows.Count - outputs.Count} 张";
            Shell?.ShowToast(Feedback.Text, ToastSeverity.Success);
            if (options.OpenOutputAfterExport) await OpenOutputAsync();
        }
        catch (OperationCanceledException error)
        {
            MediaTools.Core.Logging.AppLog.Warn("水印", "导出被取消（非故障）", error);
            Feedback.Text = "已取消，未导出图片";
        }
        catch (Exception error)
        {
            MediaTools.Core.Logging.AppLog.Error("水印", "批量导出内部故障 失败文件=" + (failing ?? "(未知)"), error);
            ready.FirstOrDefault(row => row.Item.SourcePath == failing)?.SetStatus(this, "失败", error.Message, true);
            Feedback.Text = "导出失败 · " + (failing == null ? error.Message : Path.GetFileName(failing));
            Warn(error.Message);
        }
        finally { _work = null; SetBusy(false); }
    }

    private void OnCancel(object sender, RoutedEventArgs args)
    {
        Cancel.IsEnabled = false;
        Feedback.Text = "正在取消…";
        _work?.Cancel();
    }

    private async void OnOpen(object sender, RoutedEventArgs args) => await OpenOutputAsync();
    private async Task OpenOutputAsync()
    {
        if (AppPaths.IsTestIsolationEnabled || _output == null) return;
        try
        {
            string folder = Queue.SelectedItem is WatermarkRow { Status: "已完成" } row ? Path.GetDirectoryName(row.Detail)! : _output;
            if (!Directory.Exists(folder) || !await Launcher.LaunchFolderPathAsync(folder)) Warn("无法打开输出目录。");
        }
        catch (Exception error)
        {
            MediaTools.Core.Logging.AppLog.Warn("水印", "打开输出目录失败 folder=" + _output, error);
            Warn(error.Message);
        }
    }
}
