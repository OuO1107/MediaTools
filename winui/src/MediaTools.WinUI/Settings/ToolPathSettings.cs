#nullable enable

using System;
using System.IO;
using MediaTools.Core.Settings;

namespace MediaTools.WinUI.Settings;

/// <summary>
/// 旧设置同时存在 ToolInstallations["mpv"].Path 与 Tools.MpvPath 两份记录。
/// 所有读写统一走这里，避免选择文件夹后其中一份为空导致播放回退。
/// </summary>
public static class ToolPathSettings
{
    public static string? ResolveMpvPath(WinUiSettings settings)
    {
        if (settings is null) return null;
        string recorded = settings.ToolInstallations.TryGetValue("mpv", out ToolInstallationRecord? record)
            ? record?.Path?.Trim() ?? string.Empty : string.Empty;
        string configured = settings.Tools?.MpvPath?.Trim() ?? string.Empty;
        if (PathExists(recorded)) return Path.GetFullPath(recorded);
        if (PathExists(configured)) return Path.GetFullPath(configured);
        if (recorded.Length > 0) return recorded;
        return configured.Length > 0 ? configured : null;
    }

    public static void NormalizeMpvPath(WinUiSettings settings)
    {
        string? path = ResolveMpvPath(settings);
        if (string.IsNullOrWhiteSpace(path)) return;
        settings.Tools ??= new ToolOptions();
        settings.Tools.MpvPath = path;
        if (settings.ToolInstallations.TryGetValue("mpv", out ToolInstallationRecord? record) && record is not null)
            record.Path = path;
    }

    public static void SaveMpvInstallation(WinUiSettings settings, string path, string version, DateTimeOffset verifiedAt)
    {
        string full = Path.GetFullPath(path);
        settings.ToolInstallations["mpv"] = new ToolInstallationRecord
        {
            Path = full,
            Version = version,
            VerifiedAt = verifiedAt
        };
        settings.Tools.MpvPath = full;
    }

    private static bool PathExists(string path)
        => !string.IsNullOrWhiteSpace(path) && File.Exists(path);
}
