#nullable enable
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Graphics.Imaging;

namespace MediaTools.Windows.Watermark;

public sealed class WicWatermarkProcessor
{
    private sealed record Overlay(string Path, DateTime Modified, int Width, int Height, BitmapBounds Bounds, byte[] Pixels);
    private Overlay? _cached;

    public static async Task<SoftwareBitmap> PreviewAsync(string path, int maxEdge, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var stream = WicImageProbe.Open(path);
        var decoder = await WicImageProbe.DecodeAsync(stream, Path.GetExtension(path), token);
        double ratio = Math.Min(1, (double)Math.Max(1, maxEdge) / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
        var transform = new BitmapTransform
        {
            ScaledWidth = (uint)Math.Max(1, Math.Round(decoder.PixelWidth * ratio)),
            ScaledHeight = (uint)Math.Max(1, Math.Round(decoder.PixelHeight * ratio)),
            InterpolationMode = BitmapInterpolationMode.Fant
        };
        var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        if (token.IsCancellationRequested) bitmap.Dispose();
        token.ThrowIfCancellationRequested();
        return bitmap;
    }

    public async Task RenderAsync(string source, string png, string tempPath, string extension, int quality,
        bool keepMetadata, double opacity, (int X, int Y, int Width, int Height) rect, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var input = WicImageProbe.Open(source);
        var decoder = await WicImageProbe.DecodeAsync(input, Path.GetExtension(source), token);
        int width = (int)decoder.OrientedPixelWidth, height = (int)decoder.OrientedPixelHeight;
        int left = Math.Max(0, rect.X), top = Math.Max(0, rect.Y);
        int visibleWidth = (int)Math.Min(width, (long)rect.X + rect.Width) - left;
        int visibleHeight = (int)Math.Min(height, (long)rect.Y + rect.Height) - top;
        if (visibleWidth <= 0 || visibleHeight <= 0 || !(opacity > 0 && opacity <= 1))
            throw new InvalidDataException("水印不可见，请调整位置和不透明度。");
        if (rect.Width > 65535 || rect.Height > 65535 || (long)rect.Width * rect.Height > 160_000_000)
            throw new InvalidDataException("水印铺满后尺寸过大，请改用等比居中或更换水印。");
        var bounds = new BitmapBounds
        {
            X = (uint)(left - rect.X), Y = (uint)(top - rect.Y),
            Width = (uint)visibleWidth, Height = (uint)visibleHeight
        };
        var overlay = await ScaleAsync(png, rect.Width, rect.Height, bounds, token);
        var image = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            new BitmapTransform(), ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        token.ThrowIfCancellationRequested();
        var pixels = image.DetachPixelData();
        Composite(pixels, width, left, top, overlay, (int)Math.Round(255 * opacity), token);

        Guid codec = extension.ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => BitmapEncoder.JpegEncoderId,
            ".png" => BitmapEncoder.PngEncoderId,
            ".bmp" => BitmapEncoder.BmpEncoderId,
            ".tif" or ".tiff" => BitmapEncoder.TiffEncoderId,
            _ => throw new InvalidDataException("不支持该输出格式。")
        };
        token.ThrowIfCancellationRequested();
        using var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None).AsRandomAccessStream();
        var encoder = codec == BitmapEncoder.JpegEncoderId
            ? await BitmapEncoder.CreateAsync(codec, output, new BitmapPropertySet
            {
                ["ImageQuality"] = new BitmapTypedValue(Math.Clamp(quality, 60, 100) / 100f, PropertyType.Single)
            })
            : await BitmapEncoder.CreateAsync(codec, output);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)width, (uint)height,
            decoder.DpiX, decoder.DpiY, pixels);
        if (keepMetadata) await WicPhotoMetadata.CopyAsync(decoder, encoder, codec);
        token.ThrowIfCancellationRequested();
        await encoder.FlushAsync();
        token.ThrowIfCancellationRequested();
    }

    private async Task<Overlay> ScaleAsync(string png, int width, int height, BitmapBounds bounds, CancellationToken token)
    {
        var modified = File.GetLastWriteTimeUtc(png);
        if (_cached is { } cached && cached.Path == png && cached.Modified == modified && cached.Width == width &&
            cached.Height == height && cached.Bounds.Equals(bounds)) return cached;
        _cached = null;
        using var stream = WicImageProbe.Open(png);
        var decoder = await WicImageProbe.DecodeAsync(stream, ".png", token);
        var transform = new BitmapTransform
        {
            ScaledWidth = (uint)width, ScaledHeight = (uint)height, Bounds = bounds,
            InterpolationMode = BitmapInterpolationMode.Fant
        };
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        token.ThrowIfCancellationRequested();
        return _cached = new Overlay(png, modified, width, height, bounds, data.DetachPixelData());
    }

    private static void Composite(byte[] pixels, int width, int left, int top, Overlay overlay, int opacity, CancellationToken token)
    {
        int offset = 0;
        bool visible = false;
        for (int row = 0; row < overlay.Bounds.Height; row++)
        {
            token.ThrowIfCancellationRequested();
            int target = ((top + row) * width + left) * 4;
            for (int column = 0; column < overlay.Bounds.Width; column++, target += 4, offset += 4)
            {
                int alpha = (overlay.Pixels[offset + 3] * opacity + 127) / 255;
                if (alpha == 0) continue;
                visible = true;
                for (int channel = 0; channel < 4; channel++)
                {
                    int value = overlay.Pixels[offset + channel] * opacity + pixels[target + channel] * (255 - alpha);
                    pixels[target + channel] = (byte)((value + 127) / 255);
                }
            }
        }
        if (!visible) throw new InvalidDataException("当前可见区域内的水印完全透明，请调整位置或适配方式。");
    }
}
