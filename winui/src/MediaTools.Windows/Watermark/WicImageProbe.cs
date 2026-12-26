#nullable enable
using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MediaTools.Windows.Watermark;

public static class WicImageProbe
{
    public static async Task<(int Width, int Height)> ReadAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var stream = Open(path);
        var decoder = await DecodeAsync(stream, Path.GetExtension(path), token);
        return ((int)decoder.OrientedPixelWidth, (int)decoder.OrientedPixelHeight);
    }

    /// <summary>用 WIC 在本进程内生成限定边长的缩略图，不依赖 WinRT StorageFile/系统缩略图服务。</summary>
    public static async Task<SoftwareBitmap> ReadThumbnailAsync(string path, int maxEdge, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (maxEdge <= 0) throw new ArgumentOutOfRangeException(nameof(maxEdge));
        using var stream = Open(path);
        var decoder = await DecodeAsync(stream, Path.GetExtension(path), token);
        token.ThrowIfCancellationRequested();
        double scale = Math.Min(1.0, maxEdge / (double)Math.Max(1, Math.Max(decoder.PixelWidth, decoder.PixelHeight)));
        var transform = new BitmapTransform
        {
            ScaledWidth = (uint)Math.Max(1, Math.Round(decoder.PixelWidth * scale)),
            ScaledHeight = (uint)Math.Max(1, Math.Round(decoder.PixelHeight * scale)),
            InterpolationMode = BitmapInterpolationMode.Fant
        };
        var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        token.ThrowIfCancellationRequested();
        return bitmap;
    }

    public static async Task<(int Width, int Height)> ValidatePngAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var stream = Open(path);
        var decoder = await DecodeAsync(stream, ".png", token);
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
            new BitmapTransform(), ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        var pixels = data.DetachPixelData();
        bool transparent = false, visible = false;
        for (int alpha = 3; alpha < pixels.Length; alpha += 4)
        {
            if ((alpha & 0xFFFFF) == 3) token.ThrowIfCancellationRequested();
            transparent |= pixels[alpha] < 255;
            visible |= pixels[alpha] > 0;
            if (transparent && visible) return ((int)decoder.OrientedPixelWidth, (int)decoder.OrientedPixelHeight);
        }
        throw new InvalidDataException(visible ? "水印必须是带透明区域的 PNG。" : "水印完全透明，请选择可见的 PNG。");
    }

    internal static IRandomAccessStream Open(string path) => File.OpenRead(path).AsRandomAccessStream();

    internal static async Task<BitmapDecoder> DecodeAsync(IRandomAccessStream stream, string extension, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var expected = extension.ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => BitmapDecoder.JpegDecoderId,
            ".png" => BitmapDecoder.PngDecoderId,
            ".webp" => BitmapDecoder.WebpDecoderId,
            ".bmp" => BitmapDecoder.BmpDecoderId,
            ".tif" or ".tiff" => BitmapDecoder.TiffDecoderId,
            ".heic" or ".heif" => BitmapDecoder.HeifDecoderId,
            _ => throw new InvalidDataException("不支持该图片格式。")
        };
        if (expected == BitmapDecoder.PngDecoderId || expected == BitmapDecoder.WebpDecoderId)
        {
            CheckAnimation(stream.AsStreamForRead(), expected == BitmapDecoder.PngDecoderId, token);
            stream.Seek(0);
        }
        var decoder = await BitmapDecoder.CreateAsync(stream);
        token.ThrowIfCancellationRequested();
        if (decoder.DecoderInformation.CodecId != expected)
            throw new InvalidDataException("图片内容与文件格式不符，请检查文件。");
        if (decoder.FrameCount != 1) throw new InvalidDataException("只支持单帧静态图片。");
        if (decoder.PixelWidth is 0 or > 65535 || decoder.PixelHeight is 0 or > 65535 ||
            (long)decoder.PixelWidth * decoder.PixelHeight > 128_000_000)
            throw new InvalidDataException("图片尺寸过大，单边最多 65535 像素，总像素最多 1.28 亿。");
        return decoder;
    }

    private static void CheckAnimation(Stream input, bool png, CancellationToken token)
    {
        Span<byte> header = stackalloc byte[21];
        if (!png)
        {
            input.ReadExactly(header);
            if (header[12..16].SequenceEqual("VP8X"u8) && (header[20] & 2) != 0)
                throw new InvalidDataException("不支持动态 WebP。");
            return;
        }

        long position = 8;
        while (position + 8 <= input.Length)
        {
            token.ThrowIfCancellationRequested();
            input.Position = position;
            input.ReadExactly(header[..8]);
            if (header[4..8].SequenceEqual("acTL"u8)) throw new InvalidDataException("不支持动态 PNG。");
            if (header[4..8].SequenceEqual("IDAT"u8)) break;
            position += 12L + BinaryPrimitives.ReadUInt32BigEndian(header);
        }
    }
}
