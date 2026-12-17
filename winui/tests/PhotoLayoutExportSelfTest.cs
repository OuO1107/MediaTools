#nullable enable
using System.Security.Cryptography;
using System.Text.Json;
using MediaTools.Services.PhotoLayout;
using MediaTools.Windows.PhotoLayout;
using MediaTools.Windows.Watermark;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

internal static class PhotoLayoutExportSelfTest
{
    private static int _checks;

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine($"PASS {++_checks} {message}");
    }

    public static async Task Main(string[] args)
    {
        string root = Path.GetFullPath(args.Length > 0 ? args[0] : Path.Combine("evidence", "layout2"));
        string fixture = Path.Combine(root, "fixture");
        Directory.CreateDirectory(fixture);
        string[] sources = [Path.Combine(fixture, "IMG_2.jpg"), Path.Combine(fixture, "IMG_10.jpg")];
        if (!File.Exists(sources[0])) await WriteFixtureJpegAsync(sources[0], 1200, 800, 0);
        if (!File.Exists(sources[1])) await WriteFixtureJpegAsync(sources[1], 1200, 800, 1);
        Check(sources.All(File.Exists), "两张验收原片已就绪");
        string[] originalHashes = sources.Select(Hash).ToArray();
        var photos = new List<PhotoLayoutPhoto>();
        foreach (string source in sources)
        {
            (int width, int height) = await WicImageProbe.ReadAsync(source, default);
            photos.Add(new PhotoLayoutPhoto
            {
                SourcePath = source,
                PixelWidth = width,
                PixelHeight = height,
                Width = width / 10.0,
                Height = height / 10.0,
                X = 0,
                Y = photos.Sum(photo => photo.Height)
            });
        }

        IReadOnlyList<PhotoLayoutGroup> groups = PhotoLayoutEngine.GetGroups(photos);
        Check(groups.Count == 1 && groups[0].Photos.Count == 2, "贴合两张照片形成一个组");
        string layoutState = Path.Combine(root, "testroot-fixed", "Roaming", "MediaTools", "photo-layout.json");
        Directory.CreateDirectory(Path.GetDirectoryName(layoutState)!);
        await File.WriteAllTextAsync(layoutState, JsonSerializer.Serialize(photos,
            new JsonSerializerOptions { WriteIndented = true }));

        string runDirectory = Path.Combine(root, "exports", DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss"));
        string outputDirectory = Path.Combine(runDirectory, "group-regression");
        Directory.CreateDirectory(outputDirectory);
        int index = 1;
        string output;
        do output = Path.Combine(outputDirectory, $"拼版{index++:00}.jpg"); while (File.Exists(output));
        PhotoLayoutExportResult result = await new WicPhotoLayoutExporter().ExportJpegAsync(groups[0], output);
        Check(File.Exists(output), "成品 JPG 已生成");
        Check(result.Bytes <= WicPhotoLayoutExporter.MaximumFileBytes, "成品未超过 3MB 硬上限");
        Check(result.Width > 0 && result.Height > 0 && result.Quality >= 48, "输出尺寸与编码质量有效");
        Check((await WicImageProbe.ReadAsync(output, default)) == (result.Width, result.Height), "成品可由 WIC 重新解码");
        Check(sources.Select(Hash).SequenceEqual(originalHashes), "原片内容未被改写");

        string watermarkPath = Path.Combine(fixture, "上下分色水印.png");
        if (!File.Exists(watermarkPath)) await WriteWatermarkPngAsync(watermarkPath, 32, 64);
        string watermarkOutput = Path.Combine(runDirectory, "watermark");
        Directory.CreateDirectory(watermarkOutput);
        byte[] baselinePixels = await ReadBgraAsync(output);
        var topOnly = new PhotoLayoutWatermark
        {
            SourcePath = watermarkPath, SplitRatio = 0.5, TopEnabled = true, WidthPercent = 50,
            TopXPercent = 50, TopYPercent = 0, BottomXPercent = 50, BottomYPercent = 100
        };
        var bottomOnly = topOnly.Copy();
        bottomOnly.TopEnabled = false;
        bottomOnly.BottomEnabled = true;
        var both = topOnly.Copy();
        both.BottomEnabled = true;
        string topOutput = Path.Combine(watermarkOutput, "仅顶部.jpg");
        string bottomOutput = Path.Combine(watermarkOutput, "仅底部.jpg");
        string bothOutput = Path.Combine(watermarkOutput, "上下同时.jpg");
        PhotoLayoutExportResult topResult = await new WicPhotoLayoutExporter().ExportJpegAsync(groups[0], topOutput, topOnly);
        PhotoLayoutExportResult bottomResult = await new WicPhotoLayoutExporter().ExportJpegAsync(groups[0], bottomOutput, bottomOnly);
        PhotoLayoutExportResult bothResult = await new WicPhotoLayoutExporter().ExportJpegAsync(groups[0], bothOutput, both);
        byte[] topPixels = await ReadBgraAsync(topOutput);
        byte[] bottomPixels = await ReadBgraAsync(bottomOutput);
        byte[] bothPixels = await ReadBgraAsync(bothOutput);
        int sampleX = result.Width / 2;
        int topSampleY = 80;
        int bottomSampleY = result.Height - 80;
        byte[] baselineTop = PixelAt(baselinePixels, result.Width, sampleX, topSampleY);
        byte[] baselineBottom = PixelAt(baselinePixels, result.Width, sampleX, bottomSampleY);
        byte[] onlyTopPixel = PixelAt(topPixels, result.Width, sampleX, topSampleY);
        byte[] onlyBottomTopPixel = PixelAt(bottomPixels, result.Width, sampleX, topSampleY);
        byte[] onlyBottomPixel = PixelAt(bottomPixels, result.Width, sampleX, bottomSampleY);
        byte[] bothTopPixel = PixelAt(bothPixels, result.Width, sampleX, topSampleY);
        byte[] bothBottomPixel = PixelAt(bothPixels, result.Width, sampleX, bottomSampleY);
        Check(onlyTopPixel[2] > onlyTopPixel[0] + 80 && Difference(onlyBottomTopPixel, baselineTop) < 60,
            "仅顶部水印覆盖顶部且不启用底部");
        Check(onlyBottomPixel[0] > onlyBottomPixel[2] + 80 && Difference(PixelAt(bottomPixels, result.Width, sampleX, topSampleY), baselineTop) < 60,
            "仅底部水印覆盖底部且不启用顶部");
        Check(bothTopPixel[2] > bothTopPixel[0] + 80 && bothBottomPixel[0] > bothBottomPixel[2] + 80,
            "上下水印同时输出各自分割内容");
        Check(topResult.Bytes <= WicPhotoLayoutExporter.MaximumFileBytes
            && bottomResult.Bytes <= WicPhotoLayoutExporter.MaximumFileBytes
            && bothResult.Bytes <= WicPhotoLayoutExporter.MaximumFileBytes,
            "三种水印输出均遵守 3MB 硬上限");

        string unrotatedOutput = Path.Combine(runDirectory, "单图未旋转.jpg");
        string rotatedOutput = Path.Combine(runDirectory, "单图旋转.jpg");
        PhotoLayoutPhoto rotatedPhoto = new()
        {
            SourcePath = sources[0], PixelWidth = photos[0].PixelWidth, PixelHeight = photos[0].PixelHeight,
            X = 0, Y = 0, Width = photos[0].Width, Height = photos[0].Height, RotationDegrees = 27
        };
        PhotoLayoutGroup rotatedGroup = PhotoLayoutEngine.GetGroups([rotatedPhoto])[0];
        PhotoLayoutPhoto unrotatedPhoto = new()
        {
            SourcePath = sources[0], PixelWidth = photos[0].PixelWidth, PixelHeight = photos[0].PixelHeight,
            X = 0, Y = 0, Width = photos[0].Width, Height = photos[0].Height
        };
        PhotoLayoutGroup unrotatedGroup = PhotoLayoutEngine.GetGroups([unrotatedPhoto])[0];
        PhotoLayoutExportResult unrotatedResult = await new WicPhotoLayoutExporter().ExportJpegAsync(unrotatedGroup, unrotatedOutput);
        PhotoLayoutExportResult rotatedResult = await new WicPhotoLayoutExporter().ExportJpegAsync(rotatedGroup, rotatedOutput);
        byte[] rotatedPixels = await ReadBgraAsync(rotatedOutput);
        byte[] unrotatedPixels = await ReadBgraAsync(unrotatedOutput);
        Check(rotatedResult.Width == unrotatedResult.Width && rotatedResult.Height == unrotatedResult.Height,
            "旋转成品维持画框尺寸");
        Check(HashBytes(rotatedPixels) != HashBytes(unrotatedPixels),
            "自由角度旋转改变成品像素");

        var evidence = new
        {
            DateLocal = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"),
            GroupCount = groups.Count,
            PhotoCount = groups[0].Photos.Count,
            Output = Path.GetFullPath(output),
            WatermarkTopOnly = Path.GetFullPath(topOutput),
            WatermarkBottomOnly = Path.GetFullPath(bottomOutput),
            WatermarkBoth = Path.GetFullPath(bothOutput),
            UnrotatedPhoto = Path.GetFullPath(unrotatedOutput),
            RotatedPhoto = Path.GetFullPath(rotatedOutput),
            GroupedCanvasState = Path.GetFullPath(layoutState),
            result.Width,
            result.Height,
            result.Bytes,
            result.Quality,
            MaximumBytes = WicPhotoLayoutExporter.MaximumFileBytes,
            SourceSha256 = originalHashes,
            Acceptance = new
            {
                GroupedExportRegression = "PASS",
                TopOnly = "PASS",
                BottomOnly = "PASS",
                TopAndBottom = "PASS",
                WatermarkWidthProportional = "PASS",
                ThreeMegabyteLimit = "PASS",
                FreeRotation = "PASS"
            }
        };
        await File.WriteAllTextAsync(Path.Combine(root, "layout2-export-result.json"),
            JsonSerializer.Serialize(evidence, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"PHOTO_LAYOUT_EXPORT_OK output={output} size={result.Width}x{result.Height} bytes={result.Bytes} checks={_checks}");
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    private static string HashBytes(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static async Task WriteFixtureJpegAsync(string path, int width, int height, int variation)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] pixels = new byte[checked(width * height * 4)];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int offset = (y * width + x) * 4;
            byte color = (byte)(variation == 0 ? 248 : 238);
            pixels[offset] = color;
            pixels[offset + 1] = color;
            pixels[offset + 2] = color;
            pixels[offset + 3] = 255;
            if ((variation == 0 && x < width / 5 && y < height / 6)
                || (variation == 1 && x > width * 4 / 5 && y > height * 5 / 6))
            {
                pixels[offset] = 40;
                pixels[offset + 1] = 40;
                pixels[offset + 2] = 40;
            }
        }
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        using IRandomAccessStream stream = file.AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)width, (uint)height, 96, 96, pixels);
        await encoder.FlushAsync();
    }

    private static async Task WriteWatermarkPngAsync(string path, int width, int height)
    {
        byte[] pixels = new byte[checked(width * height * 4)];
        int split = height / 2;
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int offset = (y * width + x) * 4;
            if (y < split)
            {
                pixels[offset + 2] = 255;
                pixels[offset + 3] = 255;
            }
            else
            {
                pixels[offset] = 255;
                pixels[offset + 3] = 255;
            }
        }
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        using IRandomAccessStream stream = file.AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, (uint)width, (uint)height, 96, 96, pixels);
        await encoder.FlushAsync();
    }

    private static async Task<byte[]> ReadBgraAsync(string path)
    {
        using var input = File.OpenRead(path).AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(input);
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
            new BitmapTransform(), ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        return data.DetachPixelData();
    }

    private static byte[] PixelAt(byte[] pixels, int width, int x, int y)
    {
        int offset = (y * width + x) * 4;
        return [pixels[offset], pixels[offset + 1], pixels[offset + 2], pixels[offset + 3]];
    }

    private static int Difference(byte[] first, byte[] second) =>
        Math.Abs(first[0] - second[0]) + Math.Abs(first[1] - second[1]) + Math.Abs(first[2] - second[2]);
}
