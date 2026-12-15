#nullable enable
using System;

namespace MediaTools.Services.Watermark;

public static class WatermarkLayoutCalculator
{
    public static (int X, int Y, int Width, int Height) Calculate(WatermarkQueueItem item, WatermarkPreset preset)
    {
        var slot = preset.Slot(item.Portrait);
        int width = item.DisplayWidth, height = item.DisplayHeight;
        if (slot.Width <= 0 || slot.Height <= 0 || width <= 0 || height <= 0)
            throw new ArgumentException("图片或水印尺寸无效。");
        var placement = slot.LocalPlacement;
        double horizontal = (double)width / slot.Width, vertical = (double)height / slot.Height;
        bool local = preset.OverlayMode == OverlayMode.Local;
        double scale = local ? Math.Min(horizontal * placement.ScalePercent / 100, vertical)
            : preset.FullFrameFit == FullFrameFit.Cover ? Math.Max(horizontal, vertical) : Math.Min(horizontal, vertical);
        int markWidth = Math.Max(1, checked((int)Math.Round(slot.Width * scale)));
        int markHeight = Math.Max(1, checked((int)Math.Round(slot.Height * scale)));
        int Position(int length, int size, int anchor, double offset)
        {
            if (!local) return (length - size) / 2;
            double margin = length * placement.MarginPercent / 100;
            double origin = anchor switch { 0 => margin, 1 => (length - size) / 2.0, _ => length - size - margin };
            return (int)Math.Round(Math.Clamp(origin + offset * length / 100, 0, length - size));
        }
        return (Position(width, markWidth, placement.Anchor % 3, placement.OffsetXPercent),
            Position(height, markHeight, placement.Anchor / 3, placement.OffsetYPercent), markWidth, markHeight);
    }

    public static void ApplyDragDelta(LocalPlacement placement, double deltaX, double deltaY, double viewWidth, double viewHeight)
    {
        if (viewWidth <= 0 || viewHeight <= 0) return;
        placement.OffsetXPercent = Math.Clamp(placement.OffsetXPercent + 100 * deltaX / viewWidth, -100, 100);
        placement.OffsetYPercent = Math.Clamp(placement.OffsetYPercent + 100 * deltaY / viewHeight, -100, 100);
    }
}
