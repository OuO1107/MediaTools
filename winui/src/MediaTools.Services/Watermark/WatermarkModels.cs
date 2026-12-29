#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;

namespace MediaTools.Services.Watermark;

public enum OverlayMode { FullFrame, Local }
public enum FullFrameFit { Contain, Cover }
public enum OutputFormat { Auto, Jpeg, Png }
public enum OrientationChoice { Auto, Landscape, Portrait, Skip }

public sealed record LocalPlacement
{
    public int Anchor { get; set; } = 8;
    public double ScalePercent { get; set; } = 20;
    public double MarginPercent { get; set; } = 3;
    public double OffsetXPercent { get; set; }
    public double OffsetYPercent { get; set; }

    internal void Normalize()
    {
        Anchor = Math.Clamp(Anchor, 0, 8);
        ScalePercent = Math.Clamp(double.IsFinite(ScalePercent) ? ScalePercent : 20, 1, 100);
        MarginPercent = Math.Clamp(double.IsFinite(MarginPercent) ? MarginPercent : 3, 0, 50);
        OffsetXPercent = Math.Clamp(double.IsFinite(OffsetXPercent) ? OffsetXPercent : 0, -100, 100);
        OffsetYPercent = Math.Clamp(double.IsFinite(OffsetYPercent) ? OffsetYPercent : 0, -100, 100);
    }
}

public sealed record WatermarkSlot
{
    [JsonIgnore]
    public string? PendingPath { get; set; }
    public string CachedFileName { get; set; } = "";
    public string OriginalFileName { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public LocalPlacement LocalPlacement { get; set; } = new();

    internal void Normalize()
    {
        LocalPlacement ??= new();
        LocalPlacement.Normalize();
        OriginalFileName = Path.GetFileName(OriginalFileName ?? "");
        if (!WatermarkPresetStore.ValidName(CachedFileName) || Width <= 0 || Height <= 0)
            CachedFileName = "";
    }
}

public sealed record WatermarkPreset
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "默认水印";
    public OverlayMode OverlayMode { get; set; }
    public FullFrameFit FullFrameFit { get; set; }
    public double Opacity { get; set; } = 1;
    public WatermarkSlot LandscapeSlot { get; set; } = new();
    public WatermarkSlot PortraitSlot { get; set; } = new();
    public WatermarkSlot Slot(bool portrait) => portrait ? PortraitSlot : LandscapeSlot;

    internal void Normalize()
    {
        Name = string.IsNullOrWhiteSpace(Name) ? "默认水印" : Name.Trim();
        if (!Enum.IsDefined(OverlayMode)) OverlayMode = OverlayMode.FullFrame;
        if (!Enum.IsDefined(FullFrameFit)) FullFrameFit = FullFrameFit.Contain;
        Opacity = double.IsFinite(Opacity) ? Math.Clamp(Opacity, 0, 1) : 1;
        LandscapeSlot ??= new();
        PortraitSlot ??= new();
        LandscapeSlot.Normalize();
        PortraitSlot.Normalize();
    }

    public WatermarkPreset Copy() => this with
    {
        LandscapeSlot = LandscapeSlot with { LocalPlacement = LandscapeSlot.LocalPlacement with { } },
        PortraitSlot = PortraitSlot with { LocalPlacement = PortraitSlot.LocalPlacement with { } }
    };
}

public sealed class WatermarkOptions
{
    private static readonly Guid LegacyDefaultId = new("cb09ac3f-aa54-4beb-867b-cde3bf123ed0");
    public Guid ActivePresetId { get; set; }
    public List<WatermarkPreset> Presets { get; set; } = [];
    public bool UseCustomOutputDirectory { get; set; }
    public string CustomOutputDirectory { get; set; } = "";
    public OutputFormat OutputFormat { get; set; }
    public int JpegQuality { get; set; } = 95;
    public bool KeepMetadata { get; set; }
    public bool OpenOutputAfterExport { get; set; }

    [JsonIgnore]
    public WatermarkPreset? ActivePreset => Presets.FirstOrDefault(item => item.Id == ActivePresetId) ?? Presets.FirstOrDefault();

    public void Normalize()
    {
        Presets ??= [];
        Presets.RemoveAll(item => item is null);
        Presets.RemoveAll(item => item.Id == LegacyDefaultId && item == new WatermarkPreset { Id = LegacyDefaultId });
        var seen = new HashSet<Guid>();
        foreach (var preset in Presets)
        {
            if (preset.Id == Guid.Empty || !seen.Add(preset.Id)) preset.Id = Guid.NewGuid();
            preset.Normalize();
        }
        ActivePresetId = ActivePreset?.Id ?? Guid.Empty;
        JpegQuality = Math.Clamp(JpegQuality, 60, 100);
        CustomOutputDirectory = CustomOutputDirectory?.Trim() ?? "";
        if (!Enum.IsDefined(OutputFormat)) OutputFormat = OutputFormat.Auto;
    }

    public WatermarkOptions Copy()
    {
        var copy = (WatermarkOptions)MemberwiseClone();
        copy.Presets = Presets.ConvertAll(preset => preset.Copy());
        return copy;
    }
}

public sealed record WatermarkQueueItem(string SourcePath, string? SourceRoot, int DisplayWidth, int DisplayHeight)
{
    public OrientationChoice OverrideMode { get; set; }
    public OrientationChoice DetectedOrientation => DisplayWidth >= DisplayHeight ? OrientationChoice.Landscape : OrientationChoice.Portrait;
    public bool Portrait => (OverrideMode == OrientationChoice.Auto ? DetectedOrientation : OverrideMode) == OrientationChoice.Portrait;
    public bool Skipped => OverrideMode == OrientationChoice.Skip;
    public string Status { get; set; } = "待处理";
}

public sealed record WatermarkRenderItem(
    int Index,
    string SourcePath,
    string WatermarkPath,
    string OutputPath,
    string Extension,
    int Quality,
    bool KeepMetadata,
    double Opacity,
    long X,
    long Y,
    long Width,
    long Height);

public sealed record WatermarkRenderBatchRequest(WatermarkRenderItem[] Items);

public sealed record WatermarkRenderData(int Index, int Width, int Height, long Bytes);

public sealed record WatermarkRenderOutcome(
    int Index,
    bool Ok,
    bool Cancelled,
    bool TimedOut,
    string? Error,
    WatermarkRenderData? Data,
    bool ValidationError = false);

public sealed record WatermarkBatchExportResult(
    IReadOnlyDictionary<string, string> Outputs,
    IReadOnlyDictionary<string, string> Failures);
