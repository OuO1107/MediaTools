#nullable enable
using System;
using MediaTools.Services.PhotoLayout;

namespace MediaTools.Services.Watermark;

internal sealed class QueueItemWire
{
    public string SourcePath { get; set; } = string.Empty;
    public string? SourceRoot { get; set; }
    public int DisplayWidth { get; set; }
    public int DisplayHeight { get; set; }
    public int OverrideMode { get; set; }
    public string Status { get; set; } = "待处理";

    internal static QueueItemWire From(WatermarkQueueItem item) => new()
    {
        SourcePath = item.SourcePath,
        SourceRoot = item.SourceRoot,
        DisplayWidth = item.DisplayWidth,
        DisplayHeight = item.DisplayHeight,
        OverrideMode = (int)item.OverrideMode,
        Status = item.Status
    };
}

public static class WatermarkLayoutCalculator
{
    private sealed class CalculateRequest
    {
        public QueueItemWire Item { get; set; } = new();
        public WatermarkPresetWire Preset { get; set; } = new();
    }
    private sealed class RectResponse
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
    }
    private sealed class DragRequest
    {
        public LocalPlacementWire Placement { get; set; } = new();
        public string DeltaX { get; set; } = "0";
        public string DeltaY { get; set; } = "0";
        public string ViewWidth { get; set; } = "0";
        public string ViewHeight { get; set; } = "0";
    }
    private sealed class DragResponse { public LocalPlacementResult Placement { get; set; } = new(); }

    public static (int X, int Y, int Width, int Height) Calculate(WatermarkQueueItem item, WatermarkPreset preset)
    {
        try
        {
            RectResponse response = PhotoNativeBridge.Execute<CalculateRequest, RectResponse>(
                "photo.watermark.layout.calculate", new CalculateRequest
                {
                    Item = QueueItemWire.From(item),
                    Preset = WatermarkNativeMapping.From(preset)
                });
            return (response.X, response.Y, response.Width, response.Height);
        }
        catch (PhotoNativeException error)
        {
            throw new ArgumentException(error.Message);
        }
    }

    public static void ApplyDragDelta(LocalPlacement placement, double deltaX, double deltaY, double viewWidth, double viewHeight)
    {
        DragResponse response = PhotoNativeBridge.Execute<DragRequest, DragResponse>(
            "photo.watermark.layout.drag", new DragRequest
            {
                Placement = WatermarkNativeMapping.From(placement),
                DeltaX = PhotoNativeBridge.D(deltaX),
                DeltaY = PhotoNativeBridge.D(deltaY),
                ViewWidth = PhotoNativeBridge.D(viewWidth),
                ViewHeight = PhotoNativeBridge.D(viewHeight)
            });
        WatermarkNativeMapping.Apply(WatermarkNativeMapping.ToWire(response.Placement), placement);
    }
}
