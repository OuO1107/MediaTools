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
        SourcePath = SourcePath?.Trim() ?? string.Empty;
        SplitRatio = double.IsFinite(SplitRatio) ? Math.Clamp(SplitRatio, 0.05, 0.95) : 0.5;
        WidthPercent = double.IsFinite(WidthPercent) ? Math.Clamp(WidthPercent, 5, 100) : 100;
        TopXPercent = double.IsFinite(TopXPercent) ? Math.Clamp(TopXPercent, 0, 100) : 50;
        TopYPercent = double.IsFinite(TopYPercent) ? Math.Clamp(TopYPercent, 0, 100) : 0;
        BottomXPercent = double.IsFinite(BottomXPercent) ? Math.Clamp(BottomXPercent, 0, 100) : 50;
        BottomYPercent = double.IsFinite(BottomYPercent) ? Math.Clamp(BottomYPercent, 0, 100) : 100;
        Opacity = double.IsFinite(Opacity) ? Math.Clamp(Opacity, 0, 1) : 1;
    }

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
