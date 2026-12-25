#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using MediaTools.Core;
using MediaTools.Services;
using MediaTools.WinUI.Settings;

namespace MediaTools.WinUI.Pages;

internal sealed record MissingToolInfo(
    string Id,
    string DisplayName,
    string ShortName,
    string Impact,
    string? RecordedPath)
{
    public bool HasInvalidRecordedPath => !string.IsNullOrWhiteSpace(RecordedPath);
}

internal static class MediaToolStatus
{
    public static string GetShortName(string id, string fallbackDisplayName) => id.ToLowerInvariant() switch
    {
        "ffmpeg" => "ffmpeg",
        "ffprobe" => "ffprobe",
        "orientation-model" => "方向识别模型",
        "mpv" => "MPV",
        "onnx-runtime" => "ONNX 推理库",
        "parse-video" => "parse-video",
        _ => fallbackDisplayName
    };

    public static string GetImpactDescription(string id) => id.ToLowerInvariant() switch
    {
        "ffmpeg" => "无法使用：格式转换的音视频与图片转码、准确模式方向识别抽帧、LUT 视频帧提取、FFmpeg 视频回退预览与音频预览。",
        "ffprobe" => "无法使用：素材整理的视频元数据与旋转角度探测、剪映转达芬奇的时间码与帧率读取、格式转换的视频流复制预判。",
        "orientation-model" => "无法使用：图片与视频的自动横竖方向智能识别。",
        "mpv" => "无法使用：LUT 拆分页面的 MPV 实时视频预览（将尝试回退 FFmpeg）。",
        "onnx-runtime" => "无法使用：方向识别模型的 ONNX / DirectML 推理加速。",
        "parse-video" => "无法使用：媒体解析页的 parse-video 本地解析源（仍可手动切换 flyparse）。",
        _ => "无法使用依赖此工具的相关功能。"
    };

    public static string? ReadConfiguredPath(WinUiSettings settings, string id)
    {
        if (string.Equals(id, "mpv", StringComparison.OrdinalIgnoreCase))
            return ToolPathSettings.ResolveMpvPath(settings);
        if (settings.ToolInstallations.TryGetValue(id, out ToolInstallationRecord? record)
            && !string.IsNullOrWhiteSpace(record?.Path))
            return record.Path;
        return id.ToLowerInvariant() switch
        {
            "ffmpeg" => settings.Tools.FfmpegPath,
            "ffprobe" => settings.Tools.FfprobePath,
            "mpv" => settings.Tools.MpvPath,
            "orientation-model" => settings.OnnxModelPath,
            "onnx-runtime" => settings.OnnxRuntimePath,
            "parse-video" => settings.Tools.ParseVideoPath,
            _ => null
        };
    }

    /// <summary>纯本地只读检测缺失工具；绝不抛异常、绝不触发联网下载。</summary>
    public static IReadOnlyList<MissingToolInfo> GetMissingTools(WinUiSettings settings, bool allowHostProbe = true)
    {
        var missing = new List<MissingToolInfo>();
        IReadOnlyList<MediaToolDefinition> catalog;
        try { catalog = MediaDependencies.Catalog; }
        catch (Exception error)
        {
            MediaTools.Core.Logging.AppLog.Error("WinUI", "读取外部工具清单失败，首页缺失工具提示可能不准确。", error);
            return missing;
        }

        bool canProbeHost = allowHostProbe && !AppPaths.IsTestIsolationEnabled;
        foreach (MediaToolDefinition tool in catalog)
        {
            string? configured = ReadConfiguredPath(settings, tool.Id);
            bool ready = false;
            if (!string.IsNullOrWhiteSpace(configured))
            {
                try
                {
                    if (File.Exists(configured)) ready = true;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
            }

            if (!ready && string.Equals(tool.Id, "orientation-model", StringComparison.OrdinalIgnoreCase) && canProbeHost)
            {
                try
                {
                    string bundled = Path.Combine(AppContext.BaseDirectory, "Assets", "Models", "orientation.onnx");
                    if (File.Exists(bundled)) ready = true;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
            }

            if (!ready && string.Equals(tool.Id, "parse-video", StringComparison.OrdinalIgnoreCase) && canProbeHost)
            {
                try
                {
                    string bundled = Path.Combine(AppContext.BaseDirectory, "tools", "parse-video.exe");
                    if (File.Exists(bundled)) ready = true;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
            }

            if (!ready && canProbeHost)
            {
                try
                {
                    string? found = MediaDependencies.FindTool(tool.Id, configured);
                    if (!string.IsNullOrWhiteSpace(found) && File.Exists(found)) ready = true;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                    or System.ComponentModel.Win32Exception or BadImageFormatException or NotSupportedException or ArgumentException) { }
            }

            if (!ready)
            {
                missing.Add(new MissingToolInfo(
                    tool.Id,
                    tool.DisplayName,
                    GetShortName(tool.Id, tool.DisplayName),
                    GetImpactDescription(tool.Id),
                    string.IsNullOrWhiteSpace(configured) ? null : configured));
            }
        }
        return missing;
    }

    public static string FormatHomeSummary(IReadOnlyList<MissingToolInfo> missing)
    {
        if (missing.Count == 0) return string.Empty;
        var names = new List<string>(missing.Count);
        foreach (MissingToolInfo item in missing) names.Add(item.ShortName);
        return $"未下载工具：{string.Join("、", names)} · 点击查看影响";
    }
}
