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

        var dialog = new ContentDialog
        {
            Title = "需要 " + tool.DisplayName,
            XamlRoot = root,
            PrimaryButtonText = "只下载此项",
            SecondaryButtonText = "打开工具设置",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            Content = new TextBlock
            {
                Text = $"此操作需要 {tool.DisplayName}。可单独下载该项，或到设置选择本地路径。",
                TextWrapping = TextWrapping.Wrap
            }
        };
        ContentDialogResult choice = await dialog.ShowAsync();
        if (choice == ContentDialogResult.Secondary)
        {
            StudioShell.Current?.NavigateTo("settings", "tools");
            return false;
        }
        if (choice != ContentDialogResult.Primary) return false;

        try
        {
            string cache = global::MediaTools.Core.AppPaths.ResolveWritableDependenciesDirectory(out _);
            string downloaded = await MediaDependencies.DownloadToolAsync(id, cache, null, default);
            string verified = await Task.Run(() => MediaDependencies.ValidateTool(id, downloaded));
            Save(settings, settings.Snapshot, tool, downloaded, verified);
            return true;
        }
        catch (Exception error)
        {
            string friendly = error is IOException or UnauthorizedAccessException
                ? global::MediaTools.Core.AppPaths.FormatStorageError($"下载 {tool.DisplayName}", null, error)
                : error.Message;
            var failure = new ContentDialog
            {
                Title = tool.DisplayName + " 下载失败",
                XamlRoot = root,
                CloseButtonText = "关闭",
                Content = new TextBlock { Text = friendly, TextWrapping = TextWrapping.Wrap }
            };
            await failure.ShowAsync();
            return false;
        }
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
        }
        service.Save(settings);
        if (tool.Id == "onnx-runtime")
            MediaTools.Services.Gpu.OnnxOrientationClassifier.ConfigureRuntimePath(path);
    }
}
