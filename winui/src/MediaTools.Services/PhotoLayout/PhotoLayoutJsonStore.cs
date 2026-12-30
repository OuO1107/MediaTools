#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using MediaTools.Services.Native;

namespace MediaTools.Services.PhotoLayout;

public static class PhotoLayoutJsonStore
{
    public static T? Load<T>(string path, long maximumBytes, JsonSerializerOptions options)
    {
        NativeJsonReadResponse response = PhotoNativeBridge.Execute<NativeJsonReadRequest, NativeJsonReadResponse>(
            "photo.layout.json.read", new NativeJsonReadRequest { Path = path, MaximumBytes = maximumBytes });
        if (response.State == "missing") return default;
        if (response.State == "tooLarge") throw new InvalidDataException(response.Error);
        if (response.State != "ok") throw new IOException(response.Error);
        string content = response.Content.TrimStart('\uFEFF');
        return JsonSerializer.Deserialize<T>(content, options);
    }

    public static void SaveAtomic<T>(string path, T value, JsonSerializerOptions options)
    {
        string content = JsonSerializer.Serialize(value, options);
        try
        {
            PhotoNativeBridge.Execute<NativeJsonSaveRequest, NativeEmptyResponse>(
                "photo.layout.json.save", new NativeJsonSaveRequest { Path = path, Content = content });
        }
        catch (PhotoNativeException error)
        {
            throw new IOException(error.Message, error);
        }
    }
}

public sealed class PhotoNativeException : Exception
{
    public bool Cancelled { get; }
    public PhotoNativeException(string message, bool cancelled = false) : base(message) { Cancelled = cancelled; }
}

internal static class PhotoNativeBridge
{
    internal static string D(double value) => value switch
    {
        double.NaN => "NaN",
        double.PositiveInfinity => "Infinity",
        double.NegativeInfinity => "-Infinity",
        _ => value.ToString("R", CultureInfo.InvariantCulture)
    };

    internal static double P(string? value) => value switch
    {
        null or "" => 0d,
        "NaN" => double.NaN,
        "Infinity" or "+Infinity" => double.PositiveInfinity,
        "-Infinity" => double.NegativeInfinity,
        _ => double.Parse(value, CultureInfo.InvariantCulture)
    };

    internal static TResponse Execute<TRequest, TResponse>(
        string operation, TRequest payload, CancellationToken token = default) where TResponse : class
    {
        Func<int>? cancellation = token.CanBeCanceled
            ? () => token.IsCancellationRequested ? 1 : 0
            : null;
        NativeResponse<TResponse> response = NativeBackendHost.Execute<TRequest, TResponse>(
            operation, payload, null, cancellation);
        if (response.Cancelled) throw new OperationCanceledException(token);
        if (!response.Success || response.Payload is null)
            throw new PhotoNativeException(response.Error ?? "照片服务返回失败。", response.Cancelled);
        return response.Payload;
    }
}

internal sealed class NativeJsonReadRequest
{
    public string Path { get; set; } = string.Empty;
    public long MaximumBytes { get; set; }
}

internal sealed class NativeJsonReadResponse
{
    public string State { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public string Error { get; set; } = string.Empty;
}

internal sealed class NativeJsonSaveRequest
{
    public string Path { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
}

internal sealed class NativeEmptyResponse { }

internal sealed class PhotoWire
{
    public string Id { get; set; } = string.Empty;
    public string SourcePath { get; set; } = string.Empty;
    public string X { get; set; } = "0";
    public string Y { get; set; } = "0";
    public string Width { get; set; } = "0";
    public string Height { get; set; } = "0";
    public int PixelWidth { get; set; }
    public int PixelHeight { get; set; }
    public string CropAspectRatio { get; set; } = "0";
    public string ImageScale { get; set; } = "1";
    public string ImageOffsetX { get; set; } = "0";
    public string ImageOffsetY { get; set; } = "0";
    public string RotationDegrees { get; set; } = "0";

    internal static PhotoWire From(PhotoLayoutPhoto? photo) => photo is null ? null! : new PhotoWire
    {
        Id = photo.Id.ToString(),
        SourcePath = photo.SourcePath,
        X = PhotoNativeBridge.D(photo.X),
        Y = PhotoNativeBridge.D(photo.Y),
        Width = PhotoNativeBridge.D(photo.Width),
        Height = PhotoNativeBridge.D(photo.Height),
        PixelWidth = photo.PixelWidth,
        PixelHeight = photo.PixelHeight,
        CropAspectRatio = PhotoNativeBridge.D(photo.CropAspectRatio),
        ImageScale = PhotoNativeBridge.D(photo.ImageScale),
        ImageOffsetX = PhotoNativeBridge.D(photo.ImageOffsetX),
        ImageOffsetY = PhotoNativeBridge.D(photo.ImageOffsetY),
        RotationDegrees = PhotoNativeBridge.D(photo.RotationDegrees)
    };
}

internal sealed class PhotoResult
{
    public string Id { get; set; } = string.Empty;
    public string SourcePath { get; set; } = string.Empty;
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public int PixelWidth { get; set; }
    public int PixelHeight { get; set; }
    public double CropAspectRatio { get; set; }
    public double ImageScale { get; set; } = 1;
    public double ImageOffsetX { get; set; }
    public double ImageOffsetY { get; set; }
    public double RotationDegrees { get; set; }

    internal static PhotoLayoutPhoto ToPhoto(PhotoResult result)
    {
        var photo = new PhotoLayoutPhoto();
        Apply(result, photo);
        return photo;
    }

    internal static void Apply(PhotoResult result, PhotoLayoutPhoto photo)
    {
        photo.Id = string.IsNullOrEmpty(result.Id) ? Guid.Empty : Guid.Parse(result.Id);
        photo.SourcePath = result.SourcePath ?? string.Empty;
        photo.X = result.X;
        photo.Y = result.Y;
        photo.Width = result.Width;
        photo.Height = result.Height;
        photo.PixelWidth = result.PixelWidth;
        photo.PixelHeight = result.PixelHeight;
        photo.CropAspectRatio = result.CropAspectRatio;
        photo.ImageScale = result.ImageScale;
        photo.ImageOffsetX = result.ImageOffsetX;
        photo.ImageOffsetY = result.ImageOffsetY;
        photo.RotationDegrees = result.RotationDegrees;
    }
}

internal sealed class BoundsResult
{
    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public PhotoLayoutBounds ToBounds() => new(Left, Top, Width, Height);
}

internal sealed class BoundsWire
{
    public string Left { get; set; } = "0";
    public string Top { get; set; } = "0";
    public string Width { get; set; } = "0";
    public string Height { get; set; } = "0";

    internal static BoundsWire From(PhotoLayoutBounds bounds) => new()
    {
        Left = PhotoNativeBridge.D(bounds.Left),
        Top = PhotoNativeBridge.D(bounds.Top),
        Width = PhotoNativeBridge.D(bounds.Width),
        Height = PhotoNativeBridge.D(bounds.Height)
    };
}

internal sealed class ModeStateWire
{
    public int Mode { get; set; }
    public bool Portrait { get; set; }
    public int Gap { get; set; }
    public int Rows { get; set; }
    public int Columns { get; set; }

    internal static ModeStateWire From(PhotoLayoutModeState state) => new()
    {
        Mode = (int)state.Mode,
        Portrait = state.Portrait,
        Gap = state.Gap,
        Rows = state.Rows,
        Columns = state.Columns
    };

    internal PhotoLayoutModeState ToState() => new((PhotoLayoutOrientation)Mode, Portrait, Gap, Rows, Columns);
}

internal sealed class PhotoWatermarkWire
{
    public string SourcePath { get; set; } = string.Empty;
    public string SplitRatio { get; set; } = "0.5";
    public bool TopEnabled { get; set; }
    public bool BottomEnabled { get; set; }
    public string WidthPercent { get; set; } = "100";
    public string TopXPercent { get; set; } = "50";
    public string TopYPercent { get; set; } = "0";
    public string BottomXPercent { get; set; } = "50";
    public string BottomYPercent { get; set; } = "100";
    public string Opacity { get; set; } = "1";

    internal static PhotoWatermarkWire From(PhotoLayoutWatermark watermark) => new()
    {
        SourcePath = watermark.SourcePath,
        SplitRatio = PhotoNativeBridge.D(watermark.SplitRatio),
        TopEnabled = watermark.TopEnabled,
        BottomEnabled = watermark.BottomEnabled,
        WidthPercent = PhotoNativeBridge.D(watermark.WidthPercent),
        TopXPercent = PhotoNativeBridge.D(watermark.TopXPercent),
        TopYPercent = PhotoNativeBridge.D(watermark.TopYPercent),
        BottomXPercent = PhotoNativeBridge.D(watermark.BottomXPercent),
        BottomYPercent = PhotoNativeBridge.D(watermark.BottomYPercent),
        Opacity = PhotoNativeBridge.D(watermark.Opacity)
    };
}

internal sealed class PhotoWatermarkResult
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

    internal static PhotoLayoutWatermark ToWatermark(PhotoWatermarkResult result)
    {
        var watermark = new PhotoLayoutWatermark();
        Apply(result, watermark);
        return watermark;
    }

    internal static void Apply(PhotoWatermarkResult result, PhotoLayoutWatermark watermark)
    {
        watermark.SourcePath = result.SourcePath ?? string.Empty;
        watermark.SplitRatio = result.SplitRatio;
        watermark.TopEnabled = result.TopEnabled;
        watermark.BottomEnabled = result.BottomEnabled;
        watermark.WidthPercent = result.WidthPercent;
        watermark.TopXPercent = result.TopXPercent;
        watermark.TopYPercent = result.TopYPercent;
        watermark.BottomXPercent = result.BottomXPercent;
        watermark.BottomYPercent = result.BottomYPercent;
        watermark.Opacity = result.Opacity;
    }
}

internal sealed class ExportSettingsWire
{
    public int Format { get; set; }
    public string MaximumFileSizeMegabytes { get; set; } = "3";
    public int Ppi { get; set; } = 300;
    public int OutputWidth { get; set; }
    public string BackgroundColorHex { get; set; } = "#000000";
    public bool TransparentBackground { get; set; }
    public string OutputDirectory { get; set; } = string.Empty;
    public bool OpenOutputFolder { get; set; }

    internal static ExportSettingsWire From(PhotoLayoutExportSettings settings) => new()
    {
        Format = (int)settings.Format,
        MaximumFileSizeMegabytes = PhotoNativeBridge.D(settings.MaximumFileSizeMegabytes),
        Ppi = settings.Ppi,
        OutputWidth = settings.OutputWidth,
        BackgroundColorHex = settings.BackgroundColorHex,
        TransparentBackground = settings.TransparentBackground,
        OutputDirectory = settings.OutputDirectory,
        OpenOutputFolder = settings.OpenOutputFolder
    };
}

internal sealed class ExportSettingsResult
{
    public int Format { get; set; }
    public double MaximumFileSizeMegabytes { get; set; } = 3;
    public int Ppi { get; set; } = 300;
    public int OutputWidth { get; set; }
    public string BackgroundColorHex { get; set; } = "#000000";
    public bool TransparentBackground { get; set; }
    public string OutputDirectory { get; set; } = string.Empty;
    public bool OpenOutputFolder { get; set; }
    public long MaxBytes { get; set; }
    public byte BackgroundB { get; set; }
    public byte BackgroundG { get; set; }
    public byte BackgroundR { get; set; }

    internal void ApplyTo(PhotoLayoutExportSettings settings)
    {
        settings.Format = (PhotoLayoutExportFormat)Format;
        settings.MaximumFileSizeMegabytes = MaximumFileSizeMegabytes;
        settings.Ppi = Ppi;
        settings.OutputWidth = OutputWidth;
        settings.BackgroundColorHex = BackgroundColorHex ?? "#000000";
        settings.TransparentBackground = TransparentBackground;
        settings.OutputDirectory = OutputDirectory ?? string.Empty;
        settings.OpenOutputFolder = OpenOutputFolder;
    }
}
