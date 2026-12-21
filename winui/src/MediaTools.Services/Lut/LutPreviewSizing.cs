#nullable enable

using System;
using System.Globalization;

namespace MediaTools.Services.Lut;

public readonly record struct LutPreviewDimensions(int Width, int Height);

/// <summary>按源画幅和预览区物理像素计算目标帧，竖屏保持竖屏，不把素材塞进固定横画布。</summary>
public static class LutPreviewSizing
{
    public const int MaximumLongEdge = 3840;
    public const double MaximumFps = 240;

    public static LutPreviewDimensions Resolve(int sourceWidth, int sourceHeight,
        double viewportWidthPx, double viewportHeightPx)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0)
        {
            sourceWidth = 1920;
            sourceHeight = 1080;
        }

        double fit = 1.0;
        if (double.IsFinite(viewportWidthPx) && viewportWidthPx > 0
            && double.IsFinite(viewportHeightPx) && viewportHeightPx > 0)
            fit = Math.Min(viewportWidthPx / sourceWidth, viewportHeightPx / sourceHeight);

        double cap = Math.Min(1.0, MaximumLongEdge / (double)Math.Max(sourceWidth, sourceHeight));
        double scale = Math.Min(Math.Min(1.0, fit), cap);
        int width = Even(sourceWidth * scale);
        int height = Even(sourceHeight * scale);
        return new LutPreviewDimensions(width, height);
    }

    public static string BuildFilter(int width, int height)
    {
        width = Math.Max(2, width);
        height = Math.Max(2, height);
        return string.Create(CultureInfo.InvariantCulture,
            $"scale={width}:{height}:force_original_aspect_ratio=decrease:force_divisible_by=2:flags=lanczos");
    }

    public static string BuildContainFilter(int maxWidth, int maxHeight)
    {
        maxWidth = Math.Max(2, maxWidth);
        maxHeight = Math.Max(2, maxHeight);
        return string.Create(CultureInfo.InvariantCulture,
            $"scale='min({maxWidth},iw)':'min({maxHeight},ih)':force_original_aspect_ratio=decrease:force_divisible_by=2:flags=lanczos");
    }

    public static double NormalizeFps(double fps) =>
        double.IsFinite(fps) && fps > 0 ? Math.Clamp(fps, 1.0, MaximumFps) : 24.0;

    private static int Even(double value)
    {
        if (!double.IsFinite(value) || value <= 2.0) return 2;
        int rounded = (int)Math.Round(value / 2.0, MidpointRounding.AwayFromZero) * 2;
        return Math.Max(2, rounded);
    }
}
