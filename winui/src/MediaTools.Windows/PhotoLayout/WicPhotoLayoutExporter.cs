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
    private const long MaximumPixels = 40_000_000;
    private const int MaximumDimension = 16_000;

    public async Task<PhotoLayoutExportResult> ExportJpegAsync(PhotoLayoutGroup group, string destination,
        CancellationToken cancellationToken = default)
        => await ExportAsync(group, destination, new PhotoLayoutExportSettings(), null, cancellationToken);

    public async Task<PhotoLayoutExportResult> ExportJpegAsync(PhotoLayoutGroup group, string destination,
        PhotoLayoutWatermark? watermark, CancellationToken cancellationToken = default)
        => await ExportAsync(group, destination, new PhotoLayoutExportSettings(), watermark, cancellationToken);

    public Task<PhotoLayoutExportResult> ExportAsync(PhotoLayoutGroup group, string destination,
        PhotoLayoutExportSettings settings, PhotoLayoutWatermark? watermark = null,
        CancellationToken cancellationToken = default)
        => Task.Run(() => ExportCoreAsync(group, destination, settings, watermark, cancellationToken), cancellationToken);

    private static async Task<PhotoLayoutExportResult> ExportCoreAsync(PhotoLayoutGroup group, string destination,
        PhotoLayoutExportSettings settings, PhotoLayoutWatermark? watermark, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(settings);
        settings.Normalize();
        if (File.Exists(destination)) throw new IOException("目标文件已存在，已取消以免覆盖。 ");
        string? directory = Path.GetDirectoryName(destination);
        if (string.IsNullOrWhiteSpace(directory)) throw new ArgumentException("导出路径无效。", nameof(destination));
        Directory.CreateDirectory(directory);

        PhotoLayoutBounds bounds = group.Bounds;
        double naturalWidth = bounds.Width * group.PixelsPerUnit;
        double naturalHeight = bounds.Height * group.PixelsPerUnit;
        if (!double.IsFinite(naturalWidth) || !double.IsFinite(naturalHeight) || naturalWidth <= 0 || naturalHeight <= 0)
            throw new InvalidDataException("拼版像素尺寸无效。 ");
        double scale = settings.OutputWidth > 0 ? settings.OutputWidth / naturalWidth : 1;
        scale = Math.Min(scale, Math.Min(MaximumDimension / naturalWidth, MaximumDimension / naturalHeight));
        scale = Math.Min(scale, Math.Sqrt(MaximumPixels / (naturalWidth * naturalHeight)));
        if (!double.IsFinite(scale) || scale <= 0) throw new InvalidDataException("拼版像素尺寸超出安全范围。 ");
        string temporary = Path.Combine(directory, $".{Path.GetFileName(destination)}.{Guid.NewGuid():N}.tmp");
        try
        {
            if (settings.Format == PhotoLayoutExportFormat.Png)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int width = Math.Max(1, (int)Math.Round(naturalWidth * scale));
                int height = Math.Max(1, (int)Math.Round(naturalHeight * scale));
                byte[] pixels = await RenderAsync(group, width, height, scale, settings, watermark, cancellationToken);
                await EncodePngAsync(temporary, pixels, width, height, settings.Ppi, cancellationToken);
                long bytes = new FileInfo(temporary).Length;
                if (bytes > settings.GetMaximumFileBytes())
                    throw new PhotoLayoutExportLimitException(PhotoLayoutExportFormat.Png, bytes, settings.GetMaximumFileBytes());
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(temporary, destination, false);
                return new(width, height, bytes, 100);
            }

            for (int attempt = 0; attempt < 12; attempt++, scale *= 0.82)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int width = Math.Max(1, (int)Math.Round(naturalWidth * scale));
                int height = Math.Max(1, (int)Math.Round(naturalHeight * scale));
                byte[] pixels = await RenderAsync(group, width, height, scale, settings, watermark, cancellationToken);
                for (int quality = 92; quality >= 48; quality -= 8)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (File.Exists(temporary)) File.Delete(temporary);
                    await EncodeJpegAsync(temporary, pixels, width, height, quality, settings.Ppi, cancellationToken);
                    long bytes = new FileInfo(temporary).Length;
                    if (bytes > settings.GetMaximumFileBytes()) continue;
                    cancellationToken.ThrowIfCancellationRequested();
                    File.Move(temporary, destination, false);
                    return new(width, height, bytes, quality);
                }
            }
            throw new InvalidDataException($"这组成品仍超过 {settings.MaximumFileSizeMegabytes:0.##}MB 上限，未生成超限文件。 ");
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static async Task<byte[]> RenderAsync(PhotoLayoutGroup group, int width, int height,
        double scale, PhotoLayoutExportSettings settings,
        PhotoLayoutWatermark? watermark, CancellationToken cancellationToken)
    {
        long byteCount = checked((long)width * height * 4);
        if (byteCount > int.MaxValue) throw new InvalidDataException("成品像素尺寸超出安全范围。 ");
        var canvas = new byte[(int)byteCount];
        bool transparent = settings.Format == PhotoLayoutExportFormat.Png && settings.TransparentBackground;
        (byte blue, byte green, byte red) = settings.GetBackgroundColor();
        for (int offset = 0; offset < canvas.Length; offset += 4)
        {
            canvas[offset] = transparent ? (byte)0 : blue;
            canvas[offset + 1] = transparent ? (byte)0 : green;
            canvas[offset + 2] = transparent ? (byte)0 : red;
            canvas[offset + 3] = transparent ? (byte)0 : (byte)255;
        }

        PhotoLayoutBounds bounds = group.Bounds;
        double pixelsPerUnit = group.PixelsPerUnit * scale;
        foreach (PhotoLayoutPhoto photo in group.Photos)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // 相邻图块共用同一个取整边界，避免单独取整宽高产生裂缝。
            int left = Math.Clamp((int)Math.Round((photo.X - bounds.Left) * pixelsPerUnit), 0, width);
            int top = Math.Clamp((int)Math.Round((photo.Y - bounds.Top) * pixelsPerUnit), 0, height);
            int right = Math.Clamp((int)Math.Round((photo.X + photo.Width - bounds.Left) * pixelsPerUnit), 0, width);
            int bottom = Math.Clamp((int)Math.Round((photo.Y + photo.Height - bounds.Top) * pixelsPerUnit), 0, height);
            int tileWidth = right - left;
            int tileHeight = bottom - top;
            if (tileWidth <= 0 || tileHeight <= 0) continue;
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
            RotatePixels(tilePixels, tileWidth, tileHeight, photo.RotationDegrees);
            CompositePixels(canvas, width, tilePixels, left, top, tileWidth, tileHeight);
        }
        if (watermark is not null && (watermark.TopEnabled || watermark.BottomEnabled))
            await ApplyWatermarkAsync(canvas, width, height, watermark, cancellationToken);
        return canvas;
    }

    private static void CompositePixels(byte[] canvas, int canvasWidth, byte[] source, int left, int top,
        int width, int height)
    {
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int sourceOffset = (y * width + x) * 4;
            int targetOffset = ((top + y) * canvasWidth + left + x) * 4;
            int sourceAlpha = source[sourceOffset + 3];
            if (sourceAlpha == 0) continue;
            if (sourceAlpha == 255)
            {
                Array.Copy(source, sourceOffset, canvas, targetOffset, 4);
                continue;
            }
            int inverseAlpha = 255 - sourceAlpha;
            for (int channel = 0; channel < 3; channel++)
                canvas[targetOffset + channel] = (byte)Math.Clamp(source[sourceOffset + channel]
                    + (canvas[targetOffset + channel] * inverseAlpha + 127) / 255, 0, 255);
            canvas[targetOffset + 3] = (byte)Math.Clamp(sourceAlpha
                + (canvas[targetOffset + 3] * inverseAlpha + 127) / 255, 0, 255);
        }
    }

    private static void RotatePixels(byte[] pixels, int width, int height, double angleDegrees)
    {
        if (!double.IsFinite(angleDegrees) || Math.Abs(angleDegrees % 360) < 0.001) return;
        byte[] source = (byte[])pixels.Clone();
        double radians = angleDegrees * Math.PI / 180;
        double cosine = Math.Cos(radians);
        double sine = Math.Sin(radians);
        double centerX = (width - 1) / 2.0;
        double centerY = (height - 1) / 2.0;
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            double dx = x - centerX;
            double dy = y - centerY;
            double sourceX = cosine * dx + sine * dy + centerX;
            double sourceY = -sine * dx + cosine * dy + centerY;
            int targetOffset = (y * width + x) * 4;
            if (sourceX < 0 || sourceY < 0 || sourceX >= width || sourceY >= height)
            {
                pixels[targetOffset] = pixels[targetOffset + 1] = pixels[targetOffset + 2] = pixels[targetOffset + 3] = 0;
                continue;
            }
            int x0 = (int)sourceX;
            int y0 = (int)sourceY;
            int x1 = Math.Min(width - 1, x0 + 1);
            int y1 = Math.Min(height - 1, y0 + 1);
            double fx = sourceX - x0;
            double fy = sourceY - y0;
            for (int channel = 0; channel < 4; channel++)
            {
                double top = source[(y0 * width + x0) * 4 + channel] * (1 - fx)
                    + source[(y0 * width + x1) * 4 + channel] * fx;
                double bottom = source[(y1 * width + x0) * 4 + channel] * (1 - fx)
                    + source[(y1 * width + x1) * 4 + channel] * fx;
                pixels[targetOffset + channel] = (byte)Math.Clamp((int)Math.Round(top * (1 - fy) + bottom * fy), 0, 255);
            }
        }
    }

    private static async Task ApplyWatermarkAsync(byte[] canvas, int width, int height,
        PhotoLayoutWatermark watermark, CancellationToken cancellationToken)
    {
        watermark.Normalize();
        if (!File.Exists(watermark.SourcePath))
            throw new FileNotFoundException("拼版水印来源不可用，请重新选择水印。", watermark.SourcePath);
        using var input = File.OpenRead(watermark.SourcePath).AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(input);
        int sourceWidth = checked((int)decoder.OrientedPixelWidth);
        int sourceHeight = checked((int)decoder.OrientedPixelHeight);
        if (sourceWidth <= 0 || sourceHeight < 2 || (long)sourceWidth * sourceHeight > MaximumPixels)
            throw new InvalidDataException("水印图片尺寸超出安全范围。");
        var sourceData = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            new BitmapTransform(), ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        byte[] source = sourceData.DetachPixelData();
        if (source.Length != checked(sourceWidth * sourceHeight * 4))
            throw new InvalidDataException("无法读取水印图片像素。");

        int splitY = Math.Clamp((int)Math.Round(sourceHeight * watermark.SplitRatio), 1, sourceHeight - 1);
        if (watermark.TopEnabled)
            BlendWatermarkPart(canvas, width, height, source, sourceWidth, 0, splitY,
                watermark.WidthPercent / 100, watermark.TopXPercent / 100, watermark.TopYPercent / 100,
                watermark.Opacity, cancellationToken);
        if (watermark.BottomEnabled)
            BlendWatermarkPart(canvas, width, height, source, sourceWidth, splitY, sourceHeight - splitY,
                watermark.WidthPercent / 100, watermark.BottomXPercent / 100, watermark.BottomYPercent / 100,
                watermark.Opacity, cancellationToken);
    }

    private static void BlendWatermarkPart(byte[] canvas, int width, int height, byte[] source,
        int sourceWidth, int sourceY, int sourceHeight, double widthRatio, double xPosition,
        double yPosition, double opacity, CancellationToken cancellationToken)
    {
        int markWidth = Math.Clamp((int)Math.Round(width * widthRatio), 1, width);
        int markHeight = Math.Max(1, (int)Math.Round(sourceHeight * (double)markWidth / sourceWidth));
        int left = (int)Math.Round((width - markWidth) * Math.Clamp(xPosition, 0, 1));
        int top = (int)Math.Round((height - markHeight) * Math.Clamp(yPosition, 0, 1));
        int visibleTop = Math.Max(0, top);
        int visibleBottom = Math.Min(height, top + markHeight);
        int visibleLeft = Math.Max(0, left);
        int visibleRight = Math.Min(width, left + markWidth);
        for (int y = visibleTop; y < visibleBottom; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int sourceRow = sourceY + Math.Clamp((int)((long)(y - top) * sourceHeight / markHeight), 0, sourceHeight - 1);
            for (int x = visibleLeft; x < visibleRight; x++)
            {
                int sourceColumn = Math.Clamp((int)((long)(x - left) * sourceWidth / markWidth), 0, sourceWidth - 1);
                int sourceOffset = (sourceRow * sourceWidth + sourceColumn) * 4;
                int targetOffset = (y * width + x) * 4;
                double alpha = source[sourceOffset + 3] / 255.0 * opacity;
                if (alpha <= 0) continue;
                double inverse = 1 - alpha;
                for (int channel = 0; channel < 3; channel++)
                    canvas[targetOffset + channel] = (byte)Math.Clamp((int)Math.Round(source[sourceOffset + channel] * opacity
                        + canvas[targetOffset + channel] * inverse), 0, 255);
                canvas[targetOffset + 3] = (byte)Math.Clamp((int)Math.Round(alpha * 255
                    + canvas[targetOffset + 3] * inverse), 0, 255);
            }
        }
    }

    private static async Task EncodeJpegAsync(string path, byte[] pixels, int width, int height, int quality, int ppi,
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
            (uint)width, (uint)height, ppi, ppi, pixels);
        cancellationToken.ThrowIfCancellationRequested();
        await encoder.FlushAsync();
    }

    private static async Task EncodePngAsync(string path, byte[] pixels, int width, int height, int ppi,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        using IRandomAccessStream output = file.AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            (uint)width, (uint)height, ppi, ppi, pixels);
        cancellationToken.ThrowIfCancellationRequested();
        await encoder.FlushAsync();
    }
}

public readonly record struct PhotoLayoutExportResult(int Width, int Height, long Bytes, int Quality);

public sealed class PhotoLayoutExportLimitException(PhotoLayoutExportFormat format, long bytes, long maximumBytes)
    : IOException($"PNG 成品为 {bytes / 1024d / 1024d:0.##}MB，超过 {maximumBytes / 1024d / 1024d:0.##}MB 上限；未写出成品。")
{
    public PhotoLayoutExportFormat Format { get; } = format;
    public long Bytes { get; } = bytes;
    public long MaximumBytes { get; } = maximumBytes;
}
