#nullable enable
using System;
using System.Numerics;
using System.Text.Json.Nodes;
using System.Threading;

namespace MediaTools.Services.Lut;

/// <summary>预览参数快照：4 种模式 + 3 个滑杆 + S-Log 保守。</summary>
public readonly record struct LutPreviewSettings(
    string Mode, int ColorStrength, int LightStrength, int Protect, bool SlogConservative)
{
    public static LutPreviewSettings Default => new("color", 100, 100, 0, false);
}

/// <summary>
/// 4 种模式 × 3 个滑杆 → 3D LUT 采样值映射的唯一实现（位于原生后端 lutcube.mapper.map）。
/// 页面只负责传参数；C# 仅做数据封装与原生调用。
/// </summary>
public static class LutPreviewMapper
{
    public static readonly string[] Modes = { "color", "light", "original", "rebuild" };

    public static string NormalizeMode(string? mode)
    {
        var payload = new JsonObject { ["mode"] = mode is null ? null : JsonValue.Create(mode) };
        JsonObject response = LutCubeNative.Call("lutcube.mapper.normalizemode", payload);
        return response["mode"]?.GetValue<string>() ?? "color";
    }

    public static CubeLut Map(CubeLut source, LutPreviewSettings settings, CancellationToken cancellationToken = default) =>
        MapChecked(source, settings, cancellationToken.ThrowIfCancellationRequested);

    internal static CubeLut MapChecked(CubeLut source, LutPreviewSettings settings, Action checkCancelled)
    {
        ArgumentNullException.ThrowIfNull(source);
        var payload = new JsonObject
        {
            ["size"] = JsonValue.Create(source.Size),
            ["mode"] = JsonValue.Create(settings.Mode ?? "color"),
            ["colorStrength"] = JsonValue.Create(settings.ColorStrength),
            ["lightStrength"] = JsonValue.Create(settings.LightStrength),
            ["protect"] = JsonValue.Create(settings.Protect),
            ["slogConservative"] = JsonValue.Create(settings.SlogConservative)
        };
        JsonObject response = LutCubeNative.Call("lutcube.mapper.map", payload, LutCubeNative.EncodeFloats(source.Values), checkCancelled);
        float[] channels = LutCubeNative.DecodeFloats(response["valuesBase64"]!.GetValue<string>());
        var values = new Vector3[channels.Length / 3];
        for (int i = 0; i < values.Length; i++)
            values[i] = new Vector3(channels[i * 3], channels[i * 3 + 1], channels[i * 3 + 2]);
        return source with { Values = values };
    }
}
