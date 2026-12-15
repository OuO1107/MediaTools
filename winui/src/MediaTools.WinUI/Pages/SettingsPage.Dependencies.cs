#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core.Settings;
using MediaTools.Services;
using MediaTools.Services.Gpu;
using MediaTools.WinUI.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace MediaTools.WinUI.Pages;

public sealed partial class SettingsPage
{
    private CancellationTokenSource? _configuration;

    private static string ResolveModel(WinUiSettings settings) => string.IsNullOrWhiteSpace(settings.OnnxModelPath)
        ? Path.Combine(AppContext.BaseDirectory, "Assets", "Models", "orientation.onnx") : settings.OnnxModelPath;

    private static string DescribeTools(bool ffmpeg, bool ffprobe, bool model)
    {
        var missing = new List<string>();
        if (!ffmpeg) missing.Add("视频抽帧");
        if (!ffprobe) missing.Add("时间码读取");
        if (!model) missing.Add("方向模型");
        return missing.Count == 0 ? "已配置视频工具和方向模型" : "待配置 · " + string.Join("、", missing);
    }

    private static void ValidatePaths(MediaPaths paths)
    {
        if (paths.Empty) throw new InvalidDataException("目录中未找到 FFmpeg、ffprobe 或方向模型。也可以在下方手动选择文件。");
        var tools = new ToolOptions { FfmpegPath = paths.Ffmpeg ?? "", FfprobePath = paths.Ffprobe ?? "" };
        if (paths.Ffmpeg != null && !SettingsPageSupport.Probe(tools, "ffmpeg").Found)
            throw new InvalidDataException("FFmpeg 无法正常运行，请重新选择工具目录。");
        if (paths.Ffprobe != null && !SettingsPageSupport.Probe(tools, "ffprobe").Found)
            throw new InvalidDataException("ffprobe 无法正常运行，请重新选择工具目录。");
        if (paths.Model != null)
        {
            using var classifier = new OnnxOrientationClassifier(paths.Model, false);
        }
    }

    private async void OnConfigureTools(object sender, RoutedEventArgs args)
    {
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
        {
            ShowError("隔离测试期间已停用工具配置、下载和外部目录选择。", "隔离保护");
            return;
        }
        if (_configuration != null) { _configuration.Cancel(); return; }
        if (_choosingTool || !_settings.CanSave) return;
        using var source = new CancellationTokenSource();
        _configuration = source;
        ManualTools.IsEnabled = ConfigureToolsButton.IsEnabled = false;
        string previousStatus = DependencyStatus.Text;
        try
        {
            var saved = _settings.Snapshot;
            var results = await Task.WhenAll(Task.Run(() => SettingsPageSupport.Probe(saved.Tools, "ffmpeg")),
                Task.Run(() => SettingsPageSupport.Probe(saved.Tools, "ffprobe")));
            bool hasTools = results[0].Found && results[1].Found;
            bool hasModel = File.Exists(ResolveModel(saved));
            if (hasModel)
            {
                try { await Task.Run(() => ValidatePaths(new MediaPaths(Model: ResolveModel(saved)))); }
                catch (Exception) { hasModel = false; }
            }
            source.Token.ThrowIfCancellationRequested();
            var video = new CheckBox { Content = hasTools ? "视频工具 · 已就绪" : "视频工具 · 抽帧和时间码", IsEnabled = !hasTools, IsChecked = !hasTools };
            var model = new CheckBox { Content = hasModel ? "方向模型 · 已就绪" : "方向模型 · 准确整理", IsEnabled = !hasModel, IsChecked = !hasModel };
            var dialog = new ContentDialog
            {
                Title = "一键配置", XamlRoot = XamlRoot, RequestedTheme = ActualTheme,
                Content = new StackPanel { Spacing = 6, Children =
                {
                    new TextBlock { Text = hasTools && hasModel ? "可以选择其他本地工具目录。" : "选择已有工具的文件夹，或勾选需要下载的项目。", TextWrapping = TextWrapping.Wrap },
                    video, model
                } },
                PrimaryButtonText = "选择本地目录", SecondaryButtonText = "下载缺失项", CloseButtonText = "取消",
                IsSecondaryButtonEnabled = !hasTools || !hasModel
            };
            void RefreshDownload(object sender, RoutedEventArgs args) => dialog.IsSecondaryButtonEnabled = video.IsChecked == true || model.IsChecked == true;
            video.Checked += RefreshDownload;
            video.Unchecked += RefreshDownload;
            model.Checked += RefreshDownload;
            model.Unchecked += RefreshDownload;
            var choice = await dialog.ShowAsync();
            if (choice == ContentDialogResult.None) return;
            MediaPaths paths;
            if (choice == ContentDialogResult.Primary)
            {
                var picker = new FolderPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
                var folder = await picker.PickSingleFolderAsync();
                if (folder is null) return;
                string folderPath = folder.Path;
                paths = await Task.Run(() => MediaDependencies.FindLocal(folderPath));
            }
            else
            {
                var requested = new MissingMedia(video.IsChecked == true && !results[0].Found,
                    video.IsChecked == true && !results[1].Found, model.IsChecked == true);
                string local = global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
                    ? global::MediaTools.Core.AppPaths.TestRoot
                    : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string cache = Path.Combine(local, "MediaTools", "Dependencies");
                var progress = new Progress<string>(message => { if (_configuration == source) DependencyStatus.Text = message; });
                ConfigureToolsButton.Content = "取消下载";
                ConfigureToolsButton.IsEnabled = true;
                paths = await Task.Run(() => MediaDependencies.DownloadAsync(requested, cache, progress, source.Token));
                ConfigureToolsButton.IsEnabled = false;
            }
            source.Token.ThrowIfCancellationRequested();
            DependencyStatus.Text = "正在校验…";
            await Task.Run(() => ValidatePaths(paths));
            source.Token.ThrowIfCancellationRequested();
            if (!SaveSettings(candidate =>
            {
                if (paths.Ffmpeg != null) candidate.Tools.FfmpegPath = paths.Ffmpeg;
                if (paths.Ffprobe != null) candidate.Tools.FfprobePath = paths.Ffprobe;
                if (paths.Model != null) candidate.OnnxModelPath = paths.Model;
            }, immediate: true, refreshTools: true)) return;
            previousStatus = DescribeTools(paths.Ffmpeg != null || results[0].Found, paths.Ffprobe != null || results[1].Found, paths.Model != null || hasModel);
            _ = ProbeGpuAccelerationAsync();
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception error)
        {
            string message = error is OperationCanceledException or System.Net.Http.HttpRequestException
                ? "下载未完成，请检查网络后重试，或选择本地目录。" : error.Message;
            ShowError(message, "工具配置未保存", notify: false);
        }
        finally
        {
            _configuration = null;
            DependencyStatus.Text = previousStatus;
            ConfigureToolsButton.Content = "一键配置";
            ManualTools.IsEnabled = ConfigureToolsButton.IsEnabled = true;
        }
    }
}
