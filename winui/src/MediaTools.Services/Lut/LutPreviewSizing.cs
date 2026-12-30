#nullable enable

using System;
using System.Text.Json.Nodes;

namespace MediaTools.Services.Lut;

public readonly record struct LutPreviewDimensions(int Width, int Height);

/// <summary>按源画幅和预览区物理像素计算目标帧（规则实现于原生后端 lutcube.sizing.*）。</summary>
public static class LutPreviewSizing
{
    public const int MaximumLongEdge = 3840;
    public const double MaximumFps = 240;

    public static LutPreviewDimensions Resolve(int sourceWidth, int sourceHeight,
        double viewportWidthPx, double viewportHeightPx)
    {
        var payload = new JsonObject
        {
            ["sourceWidth"] = JsonValue.Create(sourceWidth),
            ["sourceHeight"] = JsonValue.Create(sourceHeight),
            ["viewportWidthPx"] = double.IsFinite(viewportWidthPx) ? JsonValue.Create(viewportWidthPx) : null,
            ["viewportHeightPx"] = double.IsFinite(viewportHeightPx) ? JsonValue.Create(viewportHeightPx) : null
        };
        JsonObject response = LutCubeNative.Call("lutcube.sizing.resolve", payload);
        return new LutPreviewDimensions(response["width"]!.GetValue<int>(), response["height"]!.GetValue<int>());
    }

    public static string BuildFilter(int width, int height)
    {
        var payload = new JsonObject
        {
            ["width"] = JsonValue.Create(width),
            ["height"] = JsonValue.Create(height)
        };
        return LutCubeNative.Call("lutcube.sizing.buildfilter", payload)["filter"]!.GetValue<string>();
    }

    public static string BuildContainFilter(int maxWidth, int maxHeight)
    {
        var payload = new JsonObject
        {
            ["maxWidth"] = JsonValue.Create(maxWidth),
            ["maxHeight"] = JsonValue.Create(maxHeight)
        };
        return LutCubeNative.Call("lutcube.sizing.buildcontainfilter", payload)["filter"]!.GetValue<string>();
    }

    public static double NormalizeFps(double fps)
    {
        var payload = new JsonObject
        {
            ["fps"] = double.IsFinite(fps) ? JsonValue.Create(fps) : null
        };
        return LutCubeNative.Call("lutcube.sizing.normalizefps", payload)["fps"]!.GetValue<double>();
    }
}
