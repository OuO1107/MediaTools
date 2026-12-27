#nullable enable
using System;
using System.IO;
using System.Threading.Tasks;
using MediaTools.Services;
using MediaTools.WinUI.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MediaTools.WinUI.Pages;

internal static class MediaToolPrompt
{
    public static async Task<bool> EnsureAsync(XamlRoot root, SettingsService settings, string id)
    {
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) return true;
        MediaToolDefinition tool = MediaDependencies.GetTool(id);
        WinUiSettings current = settings.Snapshot;
        if (current.ToolInstallations.TryGetValue(id, out ToolInstallationRecord? ready)
            && !string.IsNullOrWhiteSpace(ready?.Path) && File.Exists(ready.Path)) return true;
        string? configured = ReadPath(current, id);
        string? found = await Task.Run(() => MediaDependencies.FindTool(id, configured));
        if (found is not null)
        {
            try
            {
                string version = await Task.Run(() => MediaDependencies.ValidateTool(id, found));
                if (!current.ToolInstallations.TryGetValue(id, out ToolInstallationRecord? record)
                    || !string.Equals(record.Path, found, StringComparison.OrdinalIgnoreCase))
                    Save(settings, current, tool, found, version);
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                or System.ComponentModel.Win32Exception or BadImageFormatException or NotSupportedException) { }
        }

        ElementTheme theme = (root.Content as FrameworkElement)?.ActualTheme ?? ElementTheme.Default;
        var body = new StackPanel { Spacing = 8 };
        var headline = new TextBlock
        {
            Text = $"此操作需要 {tool.DisplayName}，当前尚未下载或路径已失效。",
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        if (root.Content is FrameworkElement hostElement)
            headline.Foreground = StudioMotion.Brush(hostElement, "StudioErrorBrush");
        body.Children.Add(headline);
        body.Children.Add(new TextBlock
        {
            Text = MediaToolStatus.GetImpactDescription(id),
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.85
        });
        body.Children.Add(new TextBlock
        {
            Text = "程序不会自动联网下载。请在“设置 → 外部工具”中单独下载，或扫描/选择本地已有文件。",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.72
        });

        var dialog = new ContentDialog
        {
            Title = "缺少 " + tool.DisplayName,
            XamlRoot = root,
            RequestedTheme = theme,
            PrimaryButtonText = "前往设置下载",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            Content = body
        };
        ContentDialogResult choice = await dialog.ShowAsync();
        if (choice == ContentDialogResult.Primary)
            StudioShell.Current?.NavigateTo("settings", "tools");
        return false;
    }

    private static string? ReadPath(WinUiSettings settings, string id)
    {
        if (id == "mpv") return ToolPathSettings.ResolveMpvPath(settings);
        if (settings.ToolInstallations.TryGetValue(id, out ToolInstallationRecord? record)
            && !string.IsNullOrWhiteSpace(record?.Path)) return record.Path;
        return id switch
        {
            "ffmpeg" => settings.Tools.FfmpegPath,
            "mpv" => settings.Tools.MpvPath,
            "ffprobe" => settings.Tools.FfprobePath,
            "orientation-model" => settings.OnnxModelPath,
            "onnx-runtime" => settings.OnnxRuntimePath,
            "parse-video" => settings.Tools.ParseVideoPath,
            _ => null
        };
    }

    private static void Save(SettingsService service, WinUiSettings settings, MediaToolDefinition tool,
        string path, string version)
    {
        if (tool.Id == "mpv")
        {
            ToolPathSettings.SaveMpvInstallation(settings, path, version, DateTimeOffset.Now);
            service.Save(settings);
            return;
        }
        settings.ToolInstallations[tool.Id] = new ToolInstallationRecord
        {
            Path = Path.GetFullPath(path),
            Version = version,
            VerifiedAt = DateTimeOffset.Now
        };
        switch (tool.Id)
        {
            case "ffmpeg": settings.Tools.FfmpegPath = path; break;
            case "ffprobe": settings.Tools.FfprobePath = path; break;
            case "orientation-model": settings.OnnxModelPath = path; break;
            case "onnx-runtime": settings.OnnxRuntimePath = path; break;
            case "parse-video": settings.Tools.ParseVideoPath = path; break;
        }
        service.Save(settings);
        if (tool.Id == "onnx-runtime")
            MediaTools.Services.Gpu.OnnxOrientationClassifier.ConfigureRuntimePath(path);
    }
}
