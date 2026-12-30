#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using MediaTools.Services.PhotoLayout;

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
        PlacementNormalizeResponse response = PhotoNativeBridge.Execute<PlacementNormalizeRequest, PlacementNormalizeResponse>(
            "photo.watermark.placement.normalize",
            new PlacementNormalizeRequest { Placement = WatermarkNativeMapping.From(this) });
        WatermarkNativeMapping.Apply(WatermarkNativeMapping.ToWire(response.Placement), this);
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
        SlotNormalizeResponse response = PhotoNativeBridge.Execute<SlotNormalizeRequest, SlotNormalizeResponse>(
            "photo.watermark.slot.normalize",
            new SlotNormalizeRequest { Slot = WatermarkNativeMapping.From(this) });
        WatermarkNativeMapping.Apply(WatermarkNativeMapping.ToWire(response.Slot), this);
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
        PresetNormalizeResponse response = PhotoNativeBridge.Execute<PresetNormalizeRequest, PresetNormalizeResponse>(
            "photo.watermark.preset.normalize",
            new PresetNormalizeRequest { Preset = WatermarkNativeMapping.From(this) });
        WatermarkNativeMapping.Apply(WatermarkNativeMapping.ToWire(response.Preset), this);
    }

    public WatermarkPreset Copy() => this with
    {
        LandscapeSlot = LandscapeSlot with { LocalPlacement = LandscapeSlot.LocalPlacement with { } },
        PortraitSlot = PortraitSlot with { LocalPlacement = PortraitSlot.LocalPlacement with { } }
    };
}

public sealed class WatermarkOptions
{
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
        OptionsNormalizeResponse response = PhotoNativeBridge.Execute<OptionsNormalizeRequest, OptionsNormalizeResponse>(
            "photo.watermark.options.normalize",
            new OptionsNormalizeRequest { Options = WatermarkNativeMapping.From(this) });
        WatermarkNativeMapping.Apply(WatermarkNativeMapping.ToWire(response.Options), this);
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

internal sealed class PlacementNormalizeRequest { public LocalPlacementWire Placement { get; set; } = new(); }
internal sealed class PlacementNormalizeResponse { public LocalPlacementResult Placement { get; set; } = new(); }
internal sealed class SlotNormalizeRequest { public WatermarkSlotWire Slot { get; set; } = new(); }
internal sealed class SlotNormalizeResponse { public WatermarkSlotResult Slot { get; set; } = new(); }
internal sealed class PresetNormalizeRequest { public WatermarkPresetWire Preset { get; set; } = new(); }
internal sealed class PresetNormalizeResponse { public WatermarkPresetResult Preset { get; set; } = new(); }
internal sealed class OptionsNormalizeRequest { public WatermarkOptionsWire Options { get; set; } = new(); }
internal sealed class OptionsNormalizeResponse { public WatermarkOptionsResult Options { get; set; } = new(); }

internal sealed class LocalPlacementResult
{
    public int Anchor { get; set; } = 8;
    public double ScalePercent { get; set; } = 20;
    public double MarginPercent { get; set; } = 3;
    public double OffsetXPercent { get; set; }
    public double OffsetYPercent { get; set; }
}

internal sealed class WatermarkSlotResult
{
    public string? PendingPath { get; set; }
    public string CachedFileName { get; set; } = "";
    public string OriginalFileName { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public LocalPlacementResult? LocalPlacement { get; set; } = new();
}

internal sealed class WatermarkPresetResult
{
    public string Id { get; set; } = Guid.Empty.ToString();
    public string Name { get; set; } = "默认水印";
    public int OverlayMode { get; set; }
    public int FullFrameFit { get; set; }
    public double Opacity { get; set; } = 1;
    public WatermarkSlotResult LandscapeSlot { get; set; } = new();
    public WatermarkSlotResult PortraitSlot { get; set; } = new();
}

internal sealed class WatermarkOptionsResult
{
    public string ActivePresetId { get; set; } = Guid.Empty.ToString();
    public WatermarkPresetResult?[] Presets { get; set; } = [];
    public bool UseCustomOutputDirectory { get; set; }
    public string CustomOutputDirectory { get; set; } = "";
    public int OutputFormat { get; set; }
    public int JpegQuality { get; set; } = 95;
    public bool KeepMetadata { get; set; }
    public bool OpenOutputAfterExport { get; set; }
}

internal sealed class LocalPlacementWire
{
    public int Anchor { get; set; } = 8;
    public string ScalePercent { get; set; } = "20";
    public string MarginPercent { get; set; } = "3";
    public string OffsetXPercent { get; set; } = "0";
    public string OffsetYPercent { get; set; } = "0";
}

internal sealed class WatermarkSlotWire
{
    public string? PendingPath { get; set; }
    public string CachedFileName { get; set; } = "";
    public string OriginalFileName { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public LocalPlacementWire? LocalPlacement { get; set; } = new();
}

internal sealed class WatermarkPresetWire
{
    public string Id { get; set; } = Guid.Empty.ToString();
    public string Name { get; set; } = "默认水印";
    public int OverlayMode { get; set; }
    public int FullFrameFit { get; set; }
    public string Opacity { get; set; } = "1";
    public WatermarkSlotWire LandscapeSlot { get; set; } = new();
    public WatermarkSlotWire PortraitSlot { get; set; } = new();
}

internal sealed class WatermarkOptionsWire
{
    public string ActivePresetId { get; set; } = Guid.Empty.ToString();
    public WatermarkPresetWire?[] Presets { get; set; } = [];
    public bool UseCustomOutputDirectory { get; set; }
    public string CustomOutputDirectory { get; set; } = "";
    public int OutputFormat { get; set; }
    public int JpegQuality { get; set; } = 95;
    public bool KeepMetadata { get; set; }
    public bool OpenOutputAfterExport { get; set; }
}

internal static class WatermarkNativeMapping
{
    private static Guid ParseGuid(string? value)
        => string.IsNullOrWhiteSpace(value) ? Guid.Empty : Guid.Parse(value);

    internal static LocalPlacementWire ToWire(LocalPlacementResult? result)
    {
        result ??= new LocalPlacementResult();
        return new LocalPlacementWire
        {
            Anchor = result.Anchor,
            ScalePercent = PhotoNativeBridge.D(result.ScalePercent),
            MarginPercent = PhotoNativeBridge.D(result.MarginPercent),
            OffsetXPercent = PhotoNativeBridge.D(result.OffsetXPercent),
            OffsetYPercent = PhotoNativeBridge.D(result.OffsetYPercent)
        };
    }

    internal static WatermarkSlotWire ToWire(WatermarkSlotResult? result)
    {
        result ??= new WatermarkSlotResult();
        return new WatermarkSlotWire
        {
            PendingPath = result.PendingPath,
            CachedFileName = result.CachedFileName ?? "",
            OriginalFileName = result.OriginalFileName ?? "",
            Width = result.Width,
            Height = result.Height,
            LocalPlacement = ToWire(result.LocalPlacement)
        };
    }

    internal static WatermarkPresetWire ToWire(WatermarkPresetResult? result)
    {
        result ??= new WatermarkPresetResult();
        return new WatermarkPresetWire
        {
            Id = result.Id ?? "",
            Name = result.Name ?? "",
            OverlayMode = result.OverlayMode,
            FullFrameFit = result.FullFrameFit,
            Opacity = PhotoNativeBridge.D(result.Opacity),
            LandscapeSlot = ToWire(result.LandscapeSlot),
            PortraitSlot = ToWire(result.PortraitSlot)
        };
    }

    internal static WatermarkOptionsWire ToWire(WatermarkOptionsResult? result)
    {
        result ??= new WatermarkOptionsResult();
        return new WatermarkOptionsWire
        {
            ActivePresetId = result.ActivePresetId ?? "",
            Presets = (result.Presets ?? []).Select(preset => preset is null ? null : ToWire(preset)).ToArray(),
            UseCustomOutputDirectory = result.UseCustomOutputDirectory,
            CustomOutputDirectory = result.CustomOutputDirectory ?? "",
            OutputFormat = result.OutputFormat,
            JpegQuality = result.JpegQuality,
            KeepMetadata = result.KeepMetadata,
            OpenOutputAfterExport = result.OpenOutputAfterExport
        };
    }

    internal static LocalPlacementWire From(LocalPlacement? placement)
    {
        placement ??= new LocalPlacement();
        return new LocalPlacementWire
        {
            Anchor = placement.Anchor,
            ScalePercent = PhotoNativeBridge.D(placement.ScalePercent),
            MarginPercent = PhotoNativeBridge.D(placement.MarginPercent),
            OffsetXPercent = PhotoNativeBridge.D(placement.OffsetXPercent),
            OffsetYPercent = PhotoNativeBridge.D(placement.OffsetYPercent)
        };
    }

    internal static void Apply(LocalPlacementWire? wire, LocalPlacement placement)
    {
        if (wire is null) return;
        placement.Anchor = wire.Anchor;
        placement.ScalePercent = PhotoNativeBridge.P(wire.ScalePercent);
        placement.MarginPercent = PhotoNativeBridge.P(wire.MarginPercent);
        placement.OffsetXPercent = PhotoNativeBridge.P(wire.OffsetXPercent);
        placement.OffsetYPercent = PhotoNativeBridge.P(wire.OffsetYPercent);
    }

    internal static WatermarkSlotWire From(WatermarkSlot? slot)
    {
        slot ??= new WatermarkSlot();
        return new WatermarkSlotWire
        {
            PendingPath = slot.PendingPath,
            CachedFileName = slot.CachedFileName ?? "",
            OriginalFileName = slot.OriginalFileName ?? "",
            Width = slot.Width,
            Height = slot.Height,
            LocalPlacement = From(slot.LocalPlacement)
        };
    }

    internal static void Apply(WatermarkSlotWire? wire, WatermarkSlot slot)
    {
        if (wire is null) return;
        slot.PendingPath = wire.PendingPath;
        slot.CachedFileName = wire.CachedFileName ?? "";
        slot.OriginalFileName = wire.OriginalFileName ?? "";
        slot.Width = wire.Width;
        slot.Height = wire.Height;
        slot.LocalPlacement ??= new LocalPlacement();
        Apply(wire.LocalPlacement, slot.LocalPlacement);
    }

    internal static WatermarkSlot ToSlot(WatermarkSlotWire? wire)
    {
        var slot = new WatermarkSlot();
        Apply(wire, slot);
        return slot;
    }

    internal static WatermarkPresetWire From(WatermarkPreset? preset)
    {
        preset ??= new WatermarkPreset();
        return new WatermarkPresetWire
        {
            Id = preset.Id.ToString(),
            Name = preset.Name ?? "",
            OverlayMode = (int)preset.OverlayMode,
            FullFrameFit = (int)preset.FullFrameFit,
            Opacity = PhotoNativeBridge.D(preset.Opacity),
            LandscapeSlot = From(preset.LandscapeSlot),
            PortraitSlot = From(preset.PortraitSlot)
        };
    }

    internal static void Apply(WatermarkPresetWire? wire, WatermarkPreset preset)
    {
        if (wire is null) return;
        preset.Id = ParseGuid(wire.Id);
        preset.Name = wire.Name ?? "";
        preset.OverlayMode = (OverlayMode)wire.OverlayMode;
        preset.FullFrameFit = (FullFrameFit)wire.FullFrameFit;
        preset.Opacity = PhotoNativeBridge.P(wire.Opacity);
        preset.LandscapeSlot ??= new WatermarkSlot();
        Apply(wire.LandscapeSlot, preset.LandscapeSlot);
        preset.PortraitSlot ??= new WatermarkSlot();
        Apply(wire.PortraitSlot, preset.PortraitSlot);
    }

    internal static WatermarkPreset ToPreset(WatermarkPresetWire? wire)
    {
        var preset = new WatermarkPreset();
        Apply(wire, preset);
        return preset;
    }

    internal static WatermarkOptionsWire From(WatermarkOptions options) => new()
    {
        ActivePresetId = options.ActivePresetId.ToString(),
        Presets = (options.Presets ?? []).Select(preset => preset is null ? null : From(preset)).ToArray(),
        UseCustomOutputDirectory = options.UseCustomOutputDirectory,
        CustomOutputDirectory = options.CustomOutputDirectory ?? "",
        OutputFormat = (int)options.OutputFormat,
        JpegQuality = options.JpegQuality,
        KeepMetadata = options.KeepMetadata,
        OpenOutputAfterExport = options.OpenOutputAfterExport
    };

    internal static void Apply(WatermarkOptionsWire? wire, WatermarkOptions options)
    {
        if (wire is null) return;
        options.ActivePresetId = ParseGuid(wire.ActivePresetId);
        options.Presets = (wire.Presets ?? []).Where(preset => preset is not null).Select(preset => ToPreset(preset)).ToList();
        options.UseCustomOutputDirectory = wire.UseCustomOutputDirectory;
        options.CustomOutputDirectory = wire.CustomOutputDirectory ?? "";
        options.OutputFormat = (OutputFormat)wire.OutputFormat;
        options.JpegQuality = wire.JpegQuality;
        options.KeepMetadata = wire.KeepMetadata;
        options.OpenOutputAfterExport = wire.OpenOutputAfterExport;
    }
}
