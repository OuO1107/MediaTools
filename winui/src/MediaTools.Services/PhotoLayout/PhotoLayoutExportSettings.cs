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
    public PhotoLayoutExportFormat Format { get; set; } = PhotoLayoutExportFormat.Jpeg;
    public double MaximumFileSizeMegabytes { get; set; } = 3;
    public int Ppi { get; set; } = 300;
    public int OutputWidth { get; set; }
    public string BackgroundColorHex { get; set; } = "#000000";
    public bool TransparentBackground { get; set; }
    public string OutputDirectory { get; set; } = string.Empty;
    public bool OpenOutputFolder { get; set; }

    public long GetMaximumFileBytes() => checked((long)Math.Round(MaximumFileSizeMegabytes * 1024 * 1024));

    public (byte Blue, byte Green, byte Red) GetBackgroundColor()
    {
        Normalize();
        return (
            Convert.ToByte(BackgroundColorHex.Substring(5, 2), 16),
            Convert.ToByte(BackgroundColorHex.Substring(3, 2), 16),
            Convert.ToByte(BackgroundColorHex.Substring(1, 2), 16));
    }

    public void Normalize()
    {
        if (!Enum.IsDefined(Format)) Format = PhotoLayoutExportFormat.Jpeg;
        MaximumFileSizeMegabytes = double.IsFinite(MaximumFileSizeMegabytes)
            ? Math.Clamp(MaximumFileSizeMegabytes, 0.1, 100)
            : 3;
        Ppi = Math.Clamp(Ppi, 1, 2400);
        OutputWidth = Math.Clamp(OutputWidth, 0, 16000);
        BackgroundColorHex = IsHexColor(BackgroundColorHex) ? BackgroundColorHex.ToUpperInvariant() : "#000000";
        OutputDirectory = OutputDirectory?.Trim() ?? string.Empty;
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

    private static bool IsHexColor(string? value)
    {
        if (value is null || value.Length != 7 || value[0] != '#') return false;
        for (int index = 1; index < value.Length; index++)
            if (!Uri.IsHexDigit(value[index])) return false;
        return true;
    }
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
