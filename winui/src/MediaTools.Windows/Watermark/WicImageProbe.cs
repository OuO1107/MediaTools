#nullable enable
using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Services.AssetParser;
using Windows.Graphics.Imaging;
using Windows.Security.Cryptography;
using Windows.Storage.Streams;

namespace MediaTools.Windows.Watermark;

public static class WicImageProbe
{
    public static async Task<(int Width, int Height)> ReadAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!File.Exists(path)) throw new FileNotFoundException("找不到图片文件。", path);
        return await Task.Run(() => LocalThumbnailBackend.ProbeImage(path, token), token).ConfigureAwait(false);
    }

    /// <summary>绕 Rust/WIC 原生后端生成限定边长的缩略图，不依赖 WinRT StorageFile/系统缩略图服务。</summary>
    public static async Task<SoftwareBitmap> ReadThumbnailAsync(string path, int maxEdge, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (maxEdge <= 0) throw new ArgumentOutOfRangeException(nameof(maxEdge));
        if (!File.Exists(path)) throw new FileNotFoundException("找不到图片文件。", path);
        LocalThumbnailPixels pixels = await Task.Run(
            () => LocalThumbnailBackend.ReadThumbnailBgra(path, maxEdge, token), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return CreateThumbnailBitmap(pixels);
    }

    public static SoftwareBitmap CreateThumbnailBitmap(LocalThumbnailPixels pixels)
    {
        var buffer = CryptographicBuffer.CreateFromByteArray(pixels.BgraPremultiplied);
        return SoftwareBitmap.CreateCopyFromBuffer(buffer, BitmapPixelFormat.Bgra8,
            pixels.Width, pixels.Height, BitmapAlphaMode.Premultiplied);
    }

    public static async Task<(int Width, int Height)> ValidatePngAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!File.Exists(path)) throw new FileNotFoundException("找不到图片文件。", path);
        return await Task.Run(() => LocalThumbnailBackend.ValidatePng(path, token), token).ConfigureAwait(false);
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
