#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Services.Watermark;
using MediaTools.Windows.Watermark;
using Windows.Foundation;
using Windows.Graphics.Imaging;

internal static class WatermarkWicSelfTest
{
    private const string Orientation = "/app1/ifd/{ushort=274}";
    private const string Make = "/app1/ifd/{ushort=271}";
    private const string Latitude = "/app1/ifd/gps/{ushort=2}";
    private const string DateTaken = "/app1/ifd/exif/{ushort=36867}";

    private static async Task CreateAsync(string path, bool logo = false, bool invisible = false, bool photo = false)
    {
        using var stream = File.Create(path).AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(path.EndsWith(".heic", StringComparison.OrdinalIgnoreCase)
            ? BitmapEncoder.HeifEncoderId : photo ? BitmapEncoder.JpegEncoderId : BitmapEncoder.PngEncoderId, stream);
        var pixels = new byte[40 * 20 * 4];
        for (int index = 0; index < pixels.Length; index += 4)
        {
            pixels[index + (logo ? 2 : 0)] = 255;
            pixels[index + 3] = (byte)(invisible || logo && index / 4 % 40 < 20 ? 0 : 255);
        }
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, 40, 20, 96, 96, pixels);
        if (photo) await encoder.BitmapProperties.SetPropertiesAsync(new BitmapPropertySet
        {
            [Orientation] = new BitmapTypedValue((ushort)6, PropertyType.UInt16),
            [Make] = new BitmapTypedValue("Camera", PropertyType.String),
            [DateTaken] = new BitmapTypedValue("2026:12:15 12:34:56", PropertyType.String),
            ["/app1/ifd/gps/{ushort=1}"] = new BitmapTypedValue("N", PropertyType.String),
            [Latitude] = new BitmapTypedValue(new ulong[] { 0x10000001A, 0x10000000B, 0x100000003 }, PropertyType.UInt64Array)
        });
        await encoder.FlushAsync();
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
        Console.WriteLine("通过 " + label);
    }

    private static async Task Main(string[] args)
    {
        if (args.Length >= 2 && args[0] == "stress")
        {
            Environment.ExitCode = await StressAsync(args).ConfigureAwait(false);
            return;
        }
        string folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "fixtures", Guid.NewGuid().ToString("N"))).FullName;
        string InFolder(string name) => Path.Combine(folder, name);
        string source = InFolder("底图.png"), png = InFolder("水印.png"), empty = InFolder("空白.png"), photo = InFolder("横拍.jpg");
        await CreateAsync(source);
        await CreateAsync(png, logo: true);
        await CreateAsync(empty, invisible: true);
        await CreateAsync(photo, photo: true);
        var original = File.ReadAllBytes(source);
        Check(await WicImageProbe.ValidatePngAsync(png, default) == (40, 20), "透明水印尺寸");
        foreach (string invalid in new[] { source, empty, photo })
        {
            bool rejected = false;
            try { await WicImageProbe.ValidatePngAsync(invalid, default); }
            catch (InvalidDataException) { rejected = true; }
            Check(rejected, "拒绝错误水印 " + Path.GetFileName(invalid));
        }
        var engine = new WicWatermarkProcessor();
        var decoders = BitmapDecoder.GetDecoderInformationEnumerator().ToArray();
        bool heif = decoders.Any(info => info.CodecId == BitmapDecoder.HeifDecoderId);
        if (heif && BitmapEncoder.GetEncoderInformationEnumerator().Any(info => info.CodecId == BitmapEncoder.HeifEncoderId))
        {
            string heic = InFolder("底图.heic");
            await CreateAsync(heic);
            string converted = InFolder("HEIC转换.png");
            await engine.RenderAsync(heic, png, converted, ".png", 95, false, 1, (0, 0, 40, 20), default);
            Check(await WicImageProbe.ReadAsync(converted, default) == (40, 20), "HEIC 转 PNG");
        }
        else Console.WriteLine("系统缺少 HEIC 编解码器，跳过 HEIC 测试");
        if (decoders.Any(info => info.CodecId == BitmapDecoder.WebpDecoderId))
        {
            string webp = InFolder("底图.webp");
            File.WriteAllBytes(webp, Convert.FromBase64String("UklGRhwAAABXRUJQVlA4TA8AAAAvJ8AEAAcQ0f/+ByKi/wEA"));
            await engine.RenderAsync(webp, png, InFolder("转换.png"), ".png", 95, false, 1, (0, 0, 40, 20), default);
            Check(await WicImageProbe.ReadAsync(InFolder("转换.png"), default) == (40, 20), "WebP 转 PNG");
        }
        else Console.WriteLine("系统 WebP 解码器未安装，跳过 WebP 测试");
        var fake = InFolder("伪装.jpg");
        File.Copy(source, fake);
        var dynamicPng = InFolder("动画.png");
        File.WriteAllBytes(dynamicPng, [.. original.AsSpan(0, 33), 0, 0, 0, 8, .. "acTL"u8, .. original.AsSpan(33)]);
        foreach (string invalid in new[] { fake, dynamicPng })
        {
            bool rejected = false;
            try { await WicImageProbe.ReadAsync(invalid, default); }
            catch (InvalidDataException) { rejected = true; }
            Check(rejected, "拒绝 " + Path.GetFileName(invalid));
        }
        string transparent = InFolder("透明底.png");
        await engine.RenderAsync(empty, png, transparent, ".png", 95, false, 0.5, (0, 0, 40, 20), default);
        using (var stream = File.OpenRead(transparent).AsRandomAccessStream())
        {
            var decoder = await BitmapDecoder.CreateAsync(stream);
            var pixels = (await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
                new BitmapTransform(), ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb)).DetachPixelData();
            Check(pixels[3] == 0 && pixels[^1] == 128 && pixels[^2] == 255, "透明底图 Alpha 保留");
        }
        foreach (var extension in new[] { ".png", ".bmp", ".tiff", ".jpg" })
        {
            string target = InFolder("效果" + extension);
            await engine.RenderAsync(source, png, target, extension, 95, false, 0.5, (-20, -10, 80, 40), default);
            using var stream = File.OpenRead(target).AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(stream);
            var pixels = (await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
                new BitmapTransform(), ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb)).DetachPixelData();
            int last = pixels.Length - 4;
            Check(pixels[0] > 245 && pixels[2] < 10 && Math.Abs(pixels[last] - 127) < 10 &&
                Math.Abs(pixels[last + 2] - 128) < 10 && pixels[last + 3] == 255, "透明、裁切、半透明合成 " + extension);
        }
        Check(original.SequenceEqual(File.ReadAllBytes(source)), "原图字节不变");
        Check(await WicImageProbe.ReadAsync(photo, default) == (20, 40), "EXIF 旋转后竖图识别");
        using (var preview = await WicWatermarkProcessor.PreviewAsync(photo, 10, default))
            Check(preview.PixelWidth == 5 && preview.PixelHeight == 10, "EXIF 正立缩略图");
        foreach (string extension in new[] { ".jpg", ".tiff" })
        foreach (bool keep in new[] { false, true })
        {
            string target = InFolder((keep ? "保留" : "清除") + extension);
            await engine.RenderAsync(photo, png, target, extension, 95, keep, 1, (0, 5, 20, 10), default);
            using var stream = File.OpenRead(target).AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(stream);
            string Query(string name) => extension == ".jpg" ? name : name[5..];
            var tags = await decoder.BitmapProperties.GetPropertiesAsync([Query(Orientation), Query(Make), Query(Latitude), Query(DateTaken)]);
            object? Read(string name) => tags.TryGetValue(Query(name), out var value) ? value.Value : null;
            Check(decoder.PixelWidth == 20 && decoder.PixelHeight == 40 && decoder.OrientedPixelWidth == 20 &&
                Read(Orientation) is null or (ushort)1, "导出无二次旋转");
            Check(keep ? Read(Make) as string == "Camera" && Read(Latitude) is ulong[] { Length: 3 } &&
                Read(DateTaken) as string == "2026:12:15 12:34:56" : Read(Make) is null && Read(Latitude) is null && Read(DateTaken) is null,
                (keep ? "保留 EXIF 与 GPS " : "清除 EXIF 与 GPS ") + extension);
        }
        string batchA = InFolder("批量A.png"), batchB = InFolder("批量B.png"), batchInvalid = InFolder("批量坏.png");
        IReadOnlyList<WatermarkRenderOutcome> batchOutcomes = await engine.RenderBatchAsync(
        [
            new WatermarkRenderItem(0, source, png, batchA, ".png", 95, false, 1, 0, 0, 40, 20),
            new WatermarkRenderItem(1, source, png, batchB, ".png", 95, false, 0.5, 0, 0, 40, 20),
            new WatermarkRenderItem(2, source, photo, batchInvalid, ".png", 95, false, 1, 0, 0, 40, 20)
        ], default);
        Check(batchOutcomes.Count == 3 && batchOutcomes[0].Ok && batchOutcomes[1].Ok
            && batchOutcomes[2] is { Ok: false, ValidationError: true }
            && File.Exists(batchA) && File.Exists(batchB) && !File.Exists(batchInvalid),
            "批量渲染复用同一 PNG 标章并逐项隔离校验失败");
        string batchCanceled = InFolder("批量取消.png");
        try
        {
            _ = await engine.RenderBatchAsync(
                [new WatermarkRenderItem(0, source, png, batchCanceled, ".png", 95, false, 1, 0, 0, 40, 20)],
                new CancellationToken(true));
            throw new InvalidOperationException("批量取消未生效");
        }
        catch (OperationCanceledException) { }
        Check(!File.Exists(batchCanceled), "批量渲染取消不出图");
        string canceled = InFolder("取消.part");
        try { await engine.RenderAsync(source, png, canceled, ".png", 95, false, 1, (0, 0, 40, 20), new CancellationToken(true)); }
        catch (OperationCanceledException) { }
        Check(!File.Exists(canceled), "取消不出图");
        Console.WriteLine(folder);
    }

    // 命令行可验的水印批量导入路径：目录展开 + 逐张探测 + WIC 缩略图（并发上限 2，与页面一致）。
    private static async Task<int> StressAsync(string[] args)
    {
        string directory = Path.GetFullPath(args[1]);
        int rounds = args.Length >= 3 ? int.Parse(args[2]) : 20;
        string[] files = Directory.GetFiles(directory, "*", SearchOption.TopDirectoryOnly)
            .Where(path => MediaTools.Services.Watermark.WatermarkOutputPlanner.Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
            .OrderBy(path => path, StringComparer.Ordinal).ToArray();
        if (files.Length < 15)
        {
            Console.Error.WriteLine($"需要至少 15 张自备测试图片，实际 {files.Length} 张：{directory}");
            return 2;
        }
        long totalBytes = files.Sum(path => new FileInfo(path).Length);
        int failures = 0;
        for (int round = 1; round <= rounds; round++)
        {
            using var cts = new CancellationTokenSource();
            try
            {
                string[] expanded = MediaTools.Services.Watermark.WatermarkOutputPlanner.Expand(new[] { directory }, cts.Token)
                    .Select(item => item.Path).ToArray();
                int probed = 0;
                foreach (string path in files)
                {
                    var size = await WicImageProbe.ReadAsync(path, cts.Token).ConfigureAwait(false);
                    if (size.Width <= 0 || size.Height <= 0) throw new InvalidDataException("探测尺寸无效：" + path);
                    probed++;
                }
                using var gate = new SemaphoreSlim(2);
                Task<(int Width, int Height)>[] thumbnails = files.Select(async path =>
                {
                    await gate.WaitAsync(cts.Token).ConfigureAwait(false);
                    try
                    {
                        using var bitmap = await WicImageProbe.ReadThumbnailAsync(path, 72, cts.Token).ConfigureAwait(false);
                        int width = bitmap.PixelWidth, height = bitmap.PixelHeight;
                        if (width is <= 0 or > 72 || height is <= 0 or > 72)
                            throw new InvalidDataException($"缩略图尺寸越界：{width}x{height} {path}");
                        return (width, height);
                    }
                    finally { gate.Release(); }
                }).ToArray();
                await Task.WhenAll(thumbnails).ConfigureAwait(false);
                bool ok = expanded.Length == files.Length && probed == files.Length && thumbnails.Length == files.Length;
                Console.WriteLine($"ROUND {round} planner={expanded.Length} probe={probed} thumbs={thumbnails.Length} maxEdge={thumbnails.Max(item => Math.Max(item.Result.Width, item.Result.Height))} pass={ok}");
                if (!ok) failures++;
            }
            catch (Exception error)
            {
                failures++;
                Console.WriteLine($"ROUND {round} FAIL {error.GetType().Name}: {error.Message}");
            }
        }
        Console.WriteLine($"WATERMARK_IMPORT_STRESS rounds={rounds} images={files.Length} bytes={totalBytes} failures={failures}");
        return failures == 0 ? 0 : 1;
    }
}
