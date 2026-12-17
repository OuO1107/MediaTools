#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Services.PhotoLayout;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MediaTools.Windows.PhotoLayout;

public sealed class WicPhotoLayoutExporter
{
    public const long MaximumFileBytes = 3L * 1024 * 1024;
    private const double SourcePixelsPerUnit = 10;
    private const long MaximumPixels = 40_000_000;
    private const int MaximumDimension = 16_000;

    public async Task<PhotoLayoutExportResult> ExportJpegAsync(PhotoLayoutGroup group, string destination,
        CancellationToken cancellationToken = default)
    {
        if (File.Exists(destination)) throw new IOException("目标文件已存在，已取消以免覆盖。 ");
        string? directory = Path.GetDirectoryName(destination);
        if (string.IsNullOrWhiteSpace(directory)) throw new ArgumentException("导出路径无效。", nameof(destination));
        Directory.CreateDirectory(directory);

        PhotoLayoutBounds bounds = group.Bounds;
        double naturalWidth = bounds.Width * SourcePixelsPerUnit;
        double naturalHeight = bounds.Height * SourcePixelsPerUnit;
        double scale = Math.Min(1, Math.Min(MaximumDimension / naturalWidth, MaximumDimension / naturalHeight));
        scale = Math.Min(scale, Math.Sqrt(MaximumPixels / (naturalWidth * naturalHeight)));
        string temporary = Path.Combine(directory, $".{Path.GetFileName(destination)}.{Guid.NewGuid():N}.tmp");
        try
        {
            for (int attempt = 0; attempt < 12 && scale >= 0.04; attempt++, scale *= 0.82)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int width = Math.Max(1, (int)Math.Round(naturalWidth * scale));
                int height = Math.Max(1, (int)Math.Round(naturalHeight * scale));
                byte[] pixels = await RenderAsync(group.Photos, bounds, width, height, scale, cancellationToken);
                for (int quality = 92; quality >= 48; quality -= 8)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (File.Exists(temporary)) File.Delete(temporary);
                    await EncodeJpegAsync(temporary, pixels, width, height, quality, cancellationToken);
                    long bytes = new FileInfo(temporary).Length;
                    if (bytes > MaximumFileBytes) continue;
                    cancellationToken.ThrowIfCancellationRequested();
                    File.Move(temporary, destination, false);
                    return new(width, height, bytes, quality);
                }
            }
            throw new InvalidDataException("这组成品在最低尺寸下仍超过 3MB，未生成超限文件。 ");
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static async Task<byte[]> RenderAsync(System.Collections.Generic.IReadOnlyList<PhotoLayoutPhoto> photos,
        PhotoLayoutBounds bounds, int width, int height, double scale, CancellationToken cancellationToken)
    {
        long byteCount = checked((long)width * height * 4);
        if (byteCount > int.MaxValue) throw new InvalidDataException("成品像素尺寸超出安全范围。 ");
        var canvas = new byte[(int)byteCount];
        for (int alpha = 3; alpha < canvas.Length; alpha += 4) canvas[alpha] = 255;

        foreach (PhotoLayoutPhoto photo in photos)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int left = Math.Clamp((int)Math.Round((photo.X - bounds.Left) * SourcePixelsPerUnit * scale), 0, width - 1);
            int top = Math.Clamp((int)Math.Round((photo.Y - bounds.Top) * SourcePixelsPerUnit * scale), 0, height - 1);
            int tileWidth = Math.Clamp((int)Math.Round(photo.Width * SourcePixelsPerUnit * scale), 1, width - left);
            int tileHeight = Math.Clamp((int)Math.Round(photo.Height * SourcePixelsPerUnit * scale), 1, height - top);
            using var input = File.OpenRead(photo.SourcePath).AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(input);
            int sourceWidth = (int)decoder.OrientedPixelWidth;
            int sourceHeight = (int)decoder.OrientedPixelHeight;
            if (sourceWidth <= 0 || sourceHeight <= 0) throw new InvalidDataException("无法读取原图尺寸：" + Path.GetFileName(photo.SourcePath));

            double fit = Math.Max((double)tileWidth / sourceWidth, (double)tileHeight / sourceHeight);
            double imageScale = Math.Clamp(photo.ImageScale, 1, 6);
            int scaledWidth = Math.Max(tileWidth, (int)Math.Ceiling(sourceWidth * fit * imageScale));
            int scaledHeight = Math.Max(tileHeight, (int)Math.Ceiling(sourceHeight * fit * imageScale));
            int maxLeft = scaledWidth - tileWidth;
            int maxTop = scaledHeight - tileHeight;
            int cropLeft = (int)Math.Round(maxLeft * (0.5 + Math.Clamp(photo.ImageOffsetX, -1, 1) / 2));
            int cropTop = (int)Math.Round(maxTop * (0.5 + Math.Clamp(photo.ImageOffsetY, -1, 1) / 2));
            var transform = new BitmapTransform
            {
                ScaledWidth = (uint)scaledWidth,
                ScaledHeight = (uint)scaledHeight,
                Bounds = new BitmapBounds { X = (uint)cropLeft, Y = (uint)cropTop, Width = (uint)tileWidth, Height = (uint)tileHeight },
                InterpolationMode = BitmapInterpolationMode.Fant
            };
            var pixelData = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
            byte[] tilePixels = pixelData.DetachPixelData();
            if (tilePixels.Length != checked(tileWidth * tileHeight * 4))
                throw new InvalidDataException("原图解码尺寸与拼版格框不一致：" + Path.GetFileName(photo.SourcePath));
            int rowBytes = checked(tileWidth * 4);
            for (int row = 0; row < tileHeight; row++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Array.Copy(tilePixels, row * rowBytes, canvas, ((top + row) * width + left) * 4, rowBytes);
            }
        }
        return canvas;
    }

    private static async Task EncodeJpegAsync(string path, byte[] pixels, int width, int height, int quality,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        using IRandomAccessStream output = file.AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output, new BitmapPropertySet
        {
            ["ImageQuality"] = new BitmapTypedValue(quality / 100f, PropertyType.Single)
        });
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            (uint)width, (uint)height, 300, 300, pixels);
        cancellationToken.ThrowIfCancellationRequested();
        await encoder.FlushAsync();
    }
}

public readonly record struct PhotoLayoutExportResult(int Width, int Height, long Bytes, int Quality);
