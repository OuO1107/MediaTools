#nullable enable
using System;

namespace MediaTools.Services.PhotoLayout;

public enum PhotoLayoutExportFormat
{
    Jpeg,
    Png
}

public sealed class PhotoLayoutExportSettings
{
    private sealed class MaxBytesRequest { public string Megabytes { get; set; } = "0"; }
    private sealed class MaxBytesResponse { public long Bytes { get; set; } }

    public PhotoLayoutExportFormat Format { get; set; } = PhotoLayoutExportFormat.Jpeg;
    public double MaximumFileSizeMegabytes { get; set; } = 3;
    public int Ppi { get; set; } = 300;
    public int OutputWidth { get; set; }
    public string BackgroundColorHex { get; set; } = "#000000";
    public bool TransparentBackground { get; set; }
    public string OutputDirectory { get; set; } = string.Empty;
    public bool OpenOutputFolder { get; set; }

    public long GetMaximumFileBytes()
    {
        MaxBytesResponse response = PhotoNativeBridge.Execute<MaxBytesRequest, MaxBytesResponse>(
            "photo.layout.settings.max-bytes",
            new MaxBytesRequest { Megabytes = PhotoNativeBridge.D(MaximumFileSizeMegabytes) });
        return response.Bytes;
    }

    public (byte Blue, byte Green, byte Red) GetBackgroundColor()
    {
        ExportSettingsResult normalized = NormalizeCore();
        return (normalized.BackgroundB, normalized.BackgroundG, normalized.BackgroundR);
    }

    public void Normalize()
    {
        NormalizeCore();
    }

    private ExportSettingsResult NormalizeCore()
    {
        ExportSettingsResult result = PhotoNativeBridge.Execute<ExportSettingsWire, ExportSettingsResult>(
            "photo.layout.settings.normalize", ExportSettingsWire.From(this));
        result.ApplyTo(this);
        return result;
    }

    public PhotoLayoutExportSettings Copy() => new()
    {
        Format = Format,
        MaximumFileSizeMegabytes = MaximumFileSizeMegabytes,
        Ppi = Ppi,
        OutputWidth = OutputWidth,
        BackgroundColorHex = BackgroundColorHex,
        TransparentBackground = TransparentBackground,
        OutputDirectory = OutputDirectory,
        OpenOutputFolder = OpenOutputFolder
    };
}

public sealed record PhotoLayoutBackendBounds(double Left, double Top, double Width, double Height);

public sealed record PhotoLayoutBackendPhoto(
    string SourcePath,
    double X,
    double Y,
    double Width,
    double Height,
    double ImageScale,
    double ImageOffsetX,
    double ImageOffsetY,
    double RotationDegrees);

public sealed record PhotoLayoutBackendWatermark(
    string SourcePath,
    double SplitRatio,
    bool TopEnabled,
    bool BottomEnabled,
    double WidthPercent,
    double TopXPercent,
    double TopYPercent,
    double BottomXPercent,
    double BottomYPercent,
    double Opacity);

public sealed record PhotoLayoutBackendItem(
    int Index,
    string OutputPath,
    string Format,
    long MaximumFileBytes,
    int Ppi,
    int OutputWidth,
    byte BackgroundB,
    byte BackgroundG,
    byte BackgroundR,
    bool TransparentBackground,
    PhotoLayoutBackendBounds Bounds,
    double PixelsPerUnit,
    PhotoLayoutBackendPhoto[] Photos,
    PhotoLayoutBackendWatermark? Watermark);

public sealed record PhotoLayoutBackendRequest(PhotoLayoutBackendItem[] Items);

public sealed record PhotoLayoutBackendData(int Index, int Width, int Height, long Bytes, int Quality);
