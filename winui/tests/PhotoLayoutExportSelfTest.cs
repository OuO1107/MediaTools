#nullable enable
using System.Security.Cryptography;
using System.Text.Json;
using System.Diagnostics;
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
        if (args.FirstOrDefault() == "--crash-recovery-reader")
        {
            RunCrashRecoveryReader(args);
            return;
        }
        PhotoLayoutEngineSelfTest.Main();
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
        PhotoLayoutJsonStore.SaveAtomic(layoutState, photos, new JsonSerializerOptions { WriteIndented = true });

        string runDirectory = Path.Combine(root, "exports", DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss-fff"));
        string outputDirectory = Path.Combine(runDirectory, "group-regression");
        Directory.CreateDirectory(outputDirectory);
        int index = 1;
        string output;
        do output = Path.Combine(outputDirectory, $"拼版{index++:00}.jpg"); while (File.Exists(output));
        PhotoLayoutExportResult result = await new WicPhotoLayoutExporter().ExportJpegAsync(groups[0], output);
        Check(File.Exists(output), "成品 JPG 已生成");
        Check(result.Bytes <= WicPhotoLayoutExporter.MaximumFileBytes, "成品未超过 3MB 硬上限");
        Check(result.Width == 1200 && result.Height == 1600 && result.Quality >= 48,
            "旧画布的两张 120×80 图框按原比例输出 1200×1600");
        Check((await WicImageProbe.ReadAsync(output, default)) == (result.Width, result.Height), "成品可由 WIC 重新解码");
        Check(sources.Select(Hash).SequenceEqual(originalHashes), "原片内容未被改写");

        var defaultSettings = new PhotoLayoutExportSettings();
        Check(defaultSettings.Format == PhotoLayoutExportFormat.Jpeg
            && defaultSettings.MaximumFileSizeMegabytes == 3 && defaultSettings.Ppi == 300
            && defaultSettings.OutputWidth == 0 && defaultSettings.BackgroundColorHex == "#000000",
            "导出默认 JPG、3MB、300PPI、原图宽度和黑色空角");
        Check(result.Bytes == new FileInfo(output).Length, "JPG 返回字节数与成品文件一致");

        string ppiOutput = Path.Combine(runDirectory, "PPI-150.jpg");
        PhotoLayoutExportSettings ppiSettings = defaultSettings.Copy();
        ppiSettings.Ppi = 150;
        PhotoLayoutExportResult ppiResult = await new WicPhotoLayoutExporter().ExportAsync(groups[0], ppiOutput, ppiSettings);
        (double dpiX, double dpiY) = await ReadDpiAsync(ppiOutput);
        Check(ppiResult.Width == result.Width && ppiResult.Height == result.Height,
            "修改 PPI 不改变输出像素宽高");
        Check(Math.Abs(dpiX - 150) < 1 && Math.Abs(dpiY - 150) < 1,
            "JPEG 文件实际写入 150PPI 元数据");

        string widthOutput = Path.Combine(runDirectory, "宽度-640.jpg");
        PhotoLayoutExportSettings widthSettings = defaultSettings.Copy();
        widthSettings.OutputWidth = 640;
        PhotoLayoutExportResult widthResult = await new WicPhotoLayoutExporter().ExportAsync(groups[0], widthOutput, widthSettings);
        Check(widthResult.Width == 640 && widthResult.Height == 853
            && await WicImageProbe.ReadAsync(widthOutput, default) == (640, 853), "自定义宽度等比例导出 640×853");
        string tinyOutput = Path.Combine(runDirectory, "宽度-24.jpg");
        widthSettings.OutputWidth = 24;
        PhotoLayoutExportResult tiny = await new WicPhotoLayoutExporter().ExportAsync(groups[0], tinyOutput, widthSettings);
        Check(tiny.Width == 24 && tiny.Height == 32 && await WicImageProbe.ReadAsync(tinyOutput, default) == (24, 32),
            "缩至原宽 2% 的 JPG 可导出并回读 24×32");

        string preferencesPath = Path.Combine(root, "testroot-fixed", "Roaming", "MediaTools", "photo-layout-export-settings.json");
        PhotoLayoutExportSettings savedPreferences = new()
        {
            Format = PhotoLayoutExportFormat.Png,
            MaximumFileSizeMegabytes = 2.5,
            Ppi = 180,
            OutputWidth = 900,
            BackgroundColorHex = "#2A7FDB",
            TransparentBackground = true,
            OutputDirectory = outputDirectory,
            OpenOutputFolder = true
        };
        savedPreferences.Normalize();
        PhotoLayoutJsonStore.SaveAtomic(preferencesPath, savedPreferences, new JsonSerializerOptions { WriteIndented = true });
        PhotoLayoutExportSettings? loadedPreferences = PhotoLayoutJsonStore.Load<PhotoLayoutExportSettings>(
            preferencesPath, 1024 * 1024, new JsonSerializerOptions { WriteIndented = true });
        Check(loadedPreferences is not null && loadedPreferences.Format == savedPreferences.Format
            && loadedPreferences.MaximumFileSizeMegabytes == savedPreferences.MaximumFileSizeMegabytes
            && loadedPreferences.Ppi == savedPreferences.Ppi && loadedPreferences.OutputWidth == savedPreferences.OutputWidth
            && loadedPreferences.BackgroundColorHex == savedPreferences.BackgroundColorHex
            && loadedPreferences.TransparentBackground && loadedPreferences.OutputDirectory == outputDirectory
            && loadedPreferences.OpenOutputFolder,
            "格式、上限、PPI、宽度、背景、路径和打开开关均持久化");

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
        byte[] outside = PixelAt(topPixels, result.Width, 290, topSampleY);
        byte[] inside = PixelAt(topPixels, result.Width, 310, topSampleY);
        Check(Difference(outside, PixelAt(baselinePixels, result.Width, 290, topSampleY)) < 60
            && inside[2] > inside[0] + 80, "宽度 50% 的居中水印左边界在 x=290 和 x=310 之间");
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

        PhotoLayoutExportSettings transparentSettings = defaultSettings.Copy();
        transparentSettings.Format = PhotoLayoutExportFormat.Png;
        transparentSettings.TransparentBackground = true;
        string transparentOutput = Path.Combine(runDirectory, "透明空角.png");
        PhotoLayoutExportResult transparentResult = await new WicPhotoLayoutExporter().ExportAsync(
            rotatedGroup, transparentOutput, transparentSettings);
        byte[] transparentCorner = await PixelAtWithAlphaAsync(transparentOutput, 0, 0);
        (double pngDpiX, double pngDpiY) = await ReadDpiAsync(transparentOutput);
        Check(transparentResult.Bytes <= transparentSettings.GetMaximumFileBytes()
            && transparentCorner[3] == 0, "PNG 导出可选透明空角且遵守文件上限");
        Check(Math.Abs(pngDpiX - 300) < 1 && Math.Abs(pngDpiY - 300) < 1,
            "PNG 文件实际写入 300PPI 元数据");

        PhotoLayoutExportSettings colorSettings = transparentSettings.Copy();
        colorSettings.TransparentBackground = false;
        colorSettings.BackgroundColorHex = "#FF0000";
        string colorOutput = Path.Combine(runDirectory, "纯色空角.png");
        await new WicPhotoLayoutExporter().ExportAsync(rotatedGroup, colorOutput, colorSettings);
        byte[] colorCorner = await PixelAtWithAlphaAsync(colorOutput, 0, 0);
        Check(colorCorner[3] == 255 && colorCorner[2] > 240 && colorCorner[1] < 12 && colorCorner[0] < 12,
            "PNG 纯色空角按用户选择输出");

        PhotoLayoutExportSettings blackSettings = colorSettings.Copy();
        blackSettings.BackgroundColorHex = "#000000";
        string blackOutput = Path.Combine(runDirectory, "默认黑色空角.png");
        await new WicPhotoLayoutExporter().ExportAsync(rotatedGroup, blackOutput, blackSettings);
        byte[] blackCorner = await PixelAtWithAlphaAsync(blackOutput, 0, 0);
        Check(blackCorner[3] == 255 && blackCorner[0] < 12 && blackCorner[1] < 12 && blackCorner[2] < 12,
            "PNG 默认空角填黑色");

        string noisePath = Path.Combine(fixture, "噪点限额.png");
        if (!File.Exists(noisePath)) await WriteNoisePngAsync(noisePath, 500, 400);
        await CheckLayoutsAsync(runDirectory, sources[0], noisePath, watermarkPath);
        var noisePhoto = new PhotoLayoutPhoto
        {
            SourcePath = noisePath, PixelWidth = 500, PixelHeight = 400, X = 0, Y = 0, Width = 50, Height = 40
        };
        PhotoLayoutGroup noiseGroup = PhotoLayoutEngine.GetGroups([noisePhoto])[0];
        PhotoLayoutExportSettings strictPngLimit = new()
        {
            Format = PhotoLayoutExportFormat.Png,
            MaximumFileSizeMegabytes = 0.1,
            Ppi = 300
        };
        string limitedOutput = Path.Combine(runDirectory, "超限不得落盘.png");
        bool rejectedPng = false;
        try
        {
            await new WicPhotoLayoutExporter().ExportAsync(noiseGroup, limitedOutput, strictPngLimit);
        }
        catch (PhotoLayoutExportLimitException error)
        {
            rejectedPng = error.Bytes > error.MaximumBytes;
        }
        Check(rejectedPng && !File.Exists(limitedOutput), "PNG 超过可改硬上限时先拒绝落盘并返回提示条件");

        PhotoLayoutExportSettings strictJpegLimit = new()
        {
            Format = PhotoLayoutExportFormat.Jpeg,
            MaximumFileSizeMegabytes = 0.1,
            Ppi = 300
        };
        string strictJpegOutput = Path.Combine(runDirectory, "自定义JPG硬上限.jpg");
        PhotoLayoutExportResult strictJpegResult = await new WicPhotoLayoutExporter().ExportAsync(
            noiseGroup, strictJpegOutput, strictJpegLimit);
        Check(strictJpegResult.Bytes <= strictJpegLimit.GetMaximumFileBytes(),
            "修改 JPG 文件上限后单组成品仍不越限");

        string crashRoot = Path.Combine(root, "crash-recovery");
        Directory.CreateDirectory(crashRoot);
        string crashPhotosPath = Path.Combine(crashRoot, "photo-layout.json");
        string crashWatermarkPath = Path.Combine(crashRoot, "photo-layout-watermark.json");
        string crashSettingsPath = Path.Combine(crashRoot, "photo-layout-export-settings.json");
        string crashMarkerPath = Path.Combine(runDirectory, "restore-marker.txt");
        var crashPhoto = new PhotoLayoutPhoto
        {
            SourcePath = sources[0], X = 321, Y = 654, Width = 120, Height = 80,
            PixelWidth = photos[0].PixelWidth, PixelHeight = photos[0].PixelHeight,
            CropAspectRatio = 16d / 9, RotationDegrees = 27, ImageScale = 1.5,
            ImageOffsetX = 0.2, ImageOffsetY = -0.3
        };
        var crashWatermark = new PhotoLayoutWatermark
        {
            SourcePath = watermarkPath, SplitRatio = 0.37, TopEnabled = true, BottomEnabled = false,
            TopXPercent = 23, TopYPercent = 15, BottomXPercent = 70, BottomYPercent = 88
        };
        var crashSettings = new PhotoLayoutExportSettings
        {
            Format = PhotoLayoutExportFormat.Png, MaximumFileSizeMegabytes = 2.5, Ppi = 180,
            OutputWidth = 900, BackgroundColorHex = "#2A7FDB", TransparentBackground = true,
            OutputDirectory = outputDirectory, OpenOutputFolder = true
        };
        var crashJsonOptions = new JsonSerializerOptions { WriteIndented = true };
        PhotoLayoutJsonStore.SaveAtomic(crashPhotosPath, new[] { crashPhoto }, crashJsonOptions);
        PhotoLayoutJsonStore.SaveAtomic(crashWatermarkPath, crashWatermark, crashJsonOptions);
        PhotoLayoutJsonStore.SaveAtomic(crashSettingsPath, crashSettings, crashJsonOptions);
        var crashReader = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        crashReader.ArgumentList.Add("--crash-recovery-reader");
        crashReader.ArgumentList.Add(crashPhotosPath);
        crashReader.ArgumentList.Add(crashWatermarkPath);
        crashReader.ArgumentList.Add(crashSettingsPath);
        crashReader.ArgumentList.Add(crashMarkerPath);
        using Process child = Process.Start(crashReader) ?? throw new InvalidOperationException("无法启动崩溃恢复子进程。");
        await child.WaitForExitAsync();
        string marker = File.Exists(crashMarkerPath) ? await File.ReadAllTextAsync(crashMarkerPath) : string.Empty;
        Check(child.ExitCode != 0 && marker == "RESTORED_AFTER_FORCE_EXIT",
            "强制异常退出后恢复位置、分组成员、裁切、旋转及水印和导出设置");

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
            PngTransparent = Path.GetFullPath(transparentOutput),
            PngSolidColor = Path.GetFullPath(colorOutput),
            PngDefaultBlack = Path.GetFullPath(blackOutput),
            PngLimitRejected = rejectedPng,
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
                FreeRotation = "PASS",
                PngFormatAndLimit = "PASS",
                PpiDoesNotResample = "PASS",
                EmptyCornerBackground = "PASS",
                CrashRecovery = "PASS"
            }
        };
        string reportName = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            .Equals("layout2", StringComparison.OrdinalIgnoreCase)
            ? "layout2-export-result.json" : "layout3-selftest-report.json";
        await File.WriteAllTextAsync(Path.Combine(root, reportName),
            JsonSerializer.Serialize(evidence, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"PHOTO_LAYOUT_EXPORT_OK output={output} size={result.Width}x{result.Height} bytes={result.Bytes} checks={_checks}");
    }

    private static async Task CheckLayoutsAsync(string directory, string landscape, string noise, string split)
    {
        async Task<byte[]> Export(PhotoLayoutPhoto[] photos, PhotoLayoutOptions options, int width, int height)
        {
            PhotoLayoutBounds bounds = PhotoLayoutBatchPlanner.ApplyLayout(photos, options);
            var group = new PhotoLayoutGroup(photos[0].Id, photos, bounds) { PixelsPerUnit = 1 };
            var settings = new PhotoLayoutExportSettings { Format = PhotoLayoutExportFormat.Png, BackgroundColorHex = "#00FF00" };
            string path = Path.Combine(directory, options.Mode + ".png");
            PhotoLayoutExportResult actual = await new WicPhotoLayoutExporter().ExportAsync(group, path, settings);
            Check(actual.Width == width && actual.Height == height && await WicImageProbe.ReadAsync(path, default) == (width, height),
                $"{options.Mode} 成品回读 {width}×{height}，实际像素画布");
            return await ReadBgraAsync(path);
        }

        PhotoLayoutPhoto Landscape() => new() { SourcePath = landscape, PixelWidth = 1200, PixelHeight = 800 };
        var other = new PhotoLayoutPhoto { SourcePath = noise, PixelWidth = 500, PixelHeight = 400 };
        byte[] strip = await Export([Landscape(), Landscape(), Landscape()],
            new PhotoLayoutOptions(PhotoLayoutOrientation.Horizontal, 301), 301, 67);
        Check(Enumerable.Range(0, 301).All(x => PixelAt(strip, 301, x, 33)[2] > 220),
            "三等分 301 像素横拼逐列检查中线，含 x=200 的接缝无背景漏出");

        byte[] vertical = await Export([Landscape(), other], new PhotoLayoutOptions(PhotoLayoutOrientation.Vertical, 300, 5), 300, 445);
        Check(Enumerable.Range(200, 5).All(y => PixelAt(vertical, 300, 20, y)[1] == 255)
            && PixelAt(vertical, 300, 20, 199)[2] > 220 && PixelAt(vertical, 300, 20, 205)[1] < 255,
            "竖拼前 200 像素等宽缩放，随后 5 像素间距，再接 240 像素高的图");

        byte[] justified = await Export([Landscape(), other], new PhotoLayoutOptions(PhotoLayoutOrientation.Justified, 553, 3), 553, 200);
        Check(PixelAt(justified, 553, 299, 100)[2] > 220 && PixelAt(justified, 553, 301, 100)[1] == 255
            && PixelAt(justified, 553, 552, 100)[1] < 255, "等高行两张异尺寸照片铺满 553 像素，间距 3 像素");

        // 32×64 原图上红下蓝；裁到正方形后，分别取上半、下半和放大后偏下区域。
        PhotoLayoutPhoto Tile(double y, double zoom) => new()
        {
            SourcePath = split, PixelWidth = 32, PixelHeight = 64, ImageOffsetY = y, ImageScale = zoom
        };
        byte[] grid = await Export([Tile(-1, 1), Tile(1, 1), Tile(0.5, 2)],
            new PhotoLayoutOptions(PhotoLayoutOrientation.Grid, 207, 7, 2, 2), 207, 207);
        Check(PixelAt(grid, 207, 50, 85)[2] > 240 && PixelAt(grid, 207, 157, 15)[0] > 240
            && PixelAt(grid, 207, 50, 115)[0] > 240, "网格按各照片的偏移与缩放填格，三处取样分别为红、蓝、蓝");
        Check(PixelAt(grid, 207, 103, 50)[1] == 255 && PixelAt(grid, 207, 50, 103)[1] == 255
            && PixelAt(grid, 207, 157, 157)[1] == 255, "网格横纵间距和空格均显示设置的绿色背景");
    }

    private static void RunCrashRecoveryReader(string[] args)
    {
        try
        {
            if (args.Length != 5) Environment.Exit(90);
            var options = new JsonSerializerOptions { WriteIndented = true };
            List<PhotoLayoutPhoto>? photos = PhotoLayoutJsonStore.Load<List<PhotoLayoutPhoto>>(args[1], 32 * 1024 * 1024, options);
            PhotoLayoutWatermark? watermark = PhotoLayoutJsonStore.Load<PhotoLayoutWatermark>(args[2], 1024 * 1024, options);
            PhotoLayoutExportSettings? settings = PhotoLayoutJsonStore.Load<PhotoLayoutExportSettings>(args[3], 1024 * 1024, options);
            if (photos is not { Count: 1 } || photos[0].X != 321 || photos[0].Y != 654
                || photos[0].CropAspectRatio != 16d / 9 || photos[0].RotationDegrees != 27
                || watermark is null || !watermark.TopEnabled || watermark.BottomEnabled
                || watermark.SplitRatio != 0.37 || watermark.TopXPercent != 23
                || settings is null || settings.Format != PhotoLayoutExportFormat.Png
                || settings.Ppi != 180 || settings.OutputWidth != 900
                || !settings.OpenOutputFolder || !settings.TransparentBackground)
                Environment.Exit(91);
            File.WriteAllText(args[4], "RESTORED_AFTER_FORCE_EXIT");
            Process.GetCurrentProcess().Kill();
        }
        catch
        {
            Environment.Exit(92);
        }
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

    private static async Task<(double X, double Y)> ReadDpiAsync(string path)
    {
        using var input = File.OpenRead(path).AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(input);
        return (decoder.DpiX, decoder.DpiY);
    }

    private static async Task<byte[]> PixelAtWithAlphaAsync(string path, int x, int y)
    {
        using var input = File.OpenRead(path).AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(input);
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            new BitmapTransform(), ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        byte[] pixels = data.DetachPixelData();
        int offset = checked((y * (int)decoder.PixelWidth + x) * 4);
        return [pixels[offset], pixels[offset + 1], pixels[offset + 2], pixels[offset + 3]];
    }

    private static async Task WriteNoisePngAsync(string path, int width, int height)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] pixels = new byte[checked(width * height * 4)];
        new Random(241217).NextBytes(pixels);
        for (int alpha = 3; alpha < pixels.Length; alpha += 4) pixels[alpha] = 255;
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        using IRandomAccessStream stream = file.AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
            (uint)width, (uint)height, 96, 96, pixels);
        await encoder.FlushAsync();
    }

    private static byte[] PixelAt(byte[] pixels, int width, int x, int y)
    {
        int offset = (y * width + x) * 4;
        return [pixels[offset], pixels[offset + 1], pixels[offset + 2], pixels[offset + 3]];
    }

    private static int Difference(byte[] first, byte[] second) =>
        Math.Abs(first[0] - second[0]) + Math.Abs(first[1] - second[1]) + Math.Abs(first[2] - second[2]);
}
