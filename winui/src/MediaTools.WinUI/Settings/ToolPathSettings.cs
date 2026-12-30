#nullable enable

using System;
using System.Text.Json;
using MediaTools.Core.Settings;

namespace MediaTools.WinUI.Settings;

/// <summary>
/// 旧设置同时存在 ToolInstallations["mpv"].Path 与 Tools.MpvPath 两份记录。
/// 所有读写统一经 Rust settings.tool.* 规则，避免选择文件夹后其中一份为空导致播放回退。
/// </summary>
public static class ToolPathSettings
{
    public static string? ResolveMpvPath(WinUiSettings settings)
    {
        if (settings is null) return null;
        var result = SettingsNative.Call("settings.tool.resolvempvpath",
            SettingsNative.Payload(("settingsJson", SettingsNative.Serialize(settings))));
        return result["path"] is null ? null : result["path"]!.GetValue<string>();
    }

    public static void NormalizeMpvPath(WinUiSettings settings)
    {
        var result = SettingsNative.Call("settings.tool.normalizempvpath",
            SettingsNative.Payload(("settingsJson", SettingsNative.Serialize(settings))));
        var normalized = JsonSerializer.Deserialize<WinUiSettings>(result.RequiredString("json"), SettingsNative.Indented)!;
        settings.Tools = normalized.Tools;
        settings.ToolInstallations = normalized.ToolInstallations;
    }

    public static void SaveMpvInstallation(WinUiSettings settings, string path, string version, DateTimeOffset verifiedAt)
    {
        var result = SettingsNative.Call("settings.tool.savempv",
            SettingsNative.Payload(("path", path)));
        string full = result.RequiredString("path");
        settings.ToolInstallations ??= new(StringComparer.OrdinalIgnoreCase);
        settings.Tools ??= new ToolOptions();
        settings.ToolInstallations["mpv"] = new ToolInstallationRecord
        {
            Path = full,
            Version = version,
            VerifiedAt = verifiedAt
        };
        settings.Tools.MpvPath = full;
    }
}
