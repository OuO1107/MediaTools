#nullable enable
using System;

namespace MediaTools.Services.PhotoLayout;

public sealed class PhotoLayoutWatermark
{
    public string SourcePath { get; set; } = string.Empty;
    public double SplitRatio { get; set; } = 0.5;
    public bool TopEnabled { get; set; }
    public bool BottomEnabled { get; set; }
    public double WidthPercent { get; set; } = 100;
    public double TopXPercent { get; set; } = 50;
    public double TopYPercent { get; set; }
    public double BottomXPercent { get; set; } = 50;
    public double BottomYPercent { get; set; } = 100;
    public double Opacity { get; set; } = 1;

    public void Normalize()
    {
        PhotoWatermarkResult normalized = PhotoNativeBridge.Execute<PhotoWatermarkWire, PhotoWatermarkResult>(
            "photo.layout.watermark.normalize", PhotoWatermarkWire.From(this));
        PhotoWatermarkResult.Apply(normalized, this);
    }

    internal PhotoWatermarkWire ToWire() => PhotoWatermarkWire.From(this);

    public PhotoLayoutWatermark Copy() => new()
    {
        SourcePath = SourcePath,
        SplitRatio = SplitRatio,
        TopEnabled = TopEnabled,
        BottomEnabled = BottomEnabled,
        WidthPercent = WidthPercent,
        TopXPercent = TopXPercent,
        TopYPercent = TopYPercent,
        BottomXPercent = BottomXPercent,
        BottomYPercent = BottomYPercent,
        Opacity = Opacity
    };
}
