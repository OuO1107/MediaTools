#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using MediaTools.Services.Native;
using System.Text;
using System.Text.Json;
using MediaTools.Modules.Lut;
using MediaTools.Services.Lut;

/// <summary>Rust 后端 ABI、并行图片处理与 C# LUT 服务接线自测。</summary>
internal static class LutRustBackendSelfTest
{
    private static int _checks;

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("FAIL " + label);
        _checks++;
        Console.WriteLine("PASS " + label);
    }

    public static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] is "bench" or "bench-single") return RunBenchmark(args);
        if (args.Length != 2) throw new ArgumentException("参数：仓库根、证据目录；或 bench <TestRoot> <LUT> <图片清单> <输出目录> <次数> <JSON>");

        string root = Path.GetFullPath(args[0]);
        string evidence = Path.GetFullPath(args[1]);
        // 短名 TEMP 指向受保护的 AppData，隔离根改用仓库自测目录。
        string temporary = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        if (evidence.StartsWith(temporary + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            evidence = Path.Combine(root, "evidence", "st-lrb-" + Guid.NewGuid().ToString("N"));
        if (Directory.Exists(evidence)) evidence = Path.Combine(evidence, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(evidence);
        Console.WriteLine("LUT TestRoot=" + evidence);
        Console.WriteLine($"LutRustBackendSelfTest 开始 {DateTimeOffset.Now:yyyy-MM-ddTHH:mm:sszzz}");

        string previousTestRoot = Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_ROOT") ?? string.Empty;
        Environment.SetEnvironmentVariable("MEDIATOOLS_TEST_ROOT", evidence);
        try
        {
            string cubePath = WriteIdentityCube(evidence);
            string[] images = Enumerable.Range(0, 3)
                .Select(index => WriteBmp(Path.Combine(evidence, $"input-{index}.bmp"), index))
                .ToArray();
            CubeLut cube = CubeLut.Load(cubePath);
            var batchItems = images.Select((image, index) =>
            {
                string outputDirectory = Path.Combine(evidence, $"batch-{index}");
                Directory.CreateDirectory(outputDirectory);
                return new LutPreviewBackendItem(
                    index, image, Path.Combine(outputDirectory, "original.png"), Path.Combine(outputDirectory, "preview.png"));
            }).ToArray();

            LutPreviewBackendBatchResult batch = RustBackendClient.ProcessLutPreviewBatch(cube, batchItems, static () => 0);
            IReadOnlyList<LutPreviewBackendResult> batchResults = batch.Items;
            Check(batchResults.Count == images.Length, "Rust 后端按输入顺序返回整批结果");
            Check(batch.WorkerThreads >= 1, "Rust 后端报告有效的 Rayon 工作线程数");
            Check(batchResults.All(result => result.Width == 4 && result.Height == 4), "WIC 解码与输出尺寸保留 4×4");
            Check(batchResults.All(result => result.OriginalBytes == result.PreviewBytes), "恒等 LUT 的原图与预览 PNG 字节数一致");
            for (int index = 0; index < batchItems.Length; index++)
            {
                byte[] original = File.ReadAllBytes(batchItems[index].OriginalPngPath);
                byte[] preview = File.ReadAllBytes(batchItems[index].PreviewPngPath);
                Check(original.SequenceEqual(preview), $"恒等 LUT 第 {index + 1} 张输出逐字节一致");
            }

            var cancelledItem = new LutPreviewBackendItem(
                0, images[0], Path.Combine(evidence, "cancelled-original.png"), Path.Combine(evidence, "cancelled-preview.png"));
            bool cancelled = false;
            try
            {
                RustBackendClient.ProcessLutPreviewBatch(cube, new[] { cancelledItem }, static () => 1);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }
            Check(cancelled && !File.Exists(cancelledItem.OriginalPngPath), "取消回调在写入前被 Rust 后端遵守");

            string serviceOutput = Path.Combine(evidence, "service");
            LutSplitResult serviceResult = new LutSplitService().Run(
                new LutSplitRequest("preview", cubePath, serviceOutput, "color", 100, 100, 0, false, images[0], true));
            Check(serviceResult.Success && serviceResult.Width == 4 && serviceResult.Height == 4, "现有 C# LUT 服务入口已接入 Rust 后端");
            Check(File.Exists(Path.Combine(serviceOutput, "original.png")) && File.Exists(Path.Combine(serviceOutput, "preview.png")),
                "C# 服务仍发布原图与预览两份 PNG");
            CheckBatchBoundaries(evidence, cubePath, images);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MEDIATOOLS_TEST_ROOT", string.IsNullOrEmpty(previousTestRoot) ? null : previousTestRoot);
        }

        string serviceFile = Path.Combine(root, "winui/src/MediaTools.Services/Lut/LutSplitService.cs");
        string bridgeFile = Path.Combine(root, "winui/src/MediaTools.Services/Lut/RustBackendClient.cs");
        string serviceSource = File.ReadAllText(serviceFile);
        string bridgeSource = File.ReadAllText(bridgeFile);
        Check(serviceSource.Contains("RustBackendClient.ProcessLutPreviewBatch", StringComparison.Ordinal), "C# LUT 服务只经统一 Rust 后端派发预览像素任务");
        string host = File.ReadAllText(Path.Combine(root, "winui/src/MediaTools.Services/Native/NativeBackendHost.cs"));
        Check(bridgeSource.Contains("NativeBackendHost.Execute<", StringComparison.Ordinal)
            && host.Contains("mt_backend_execute_json", StringComparison.Ordinal)
            && host.Contains("apiVersion = ApiVersion", StringComparison.Ordinal),
            "C# 与 Rust 共用带版本号的通用 JSON/C ABI 对接面");

        Console.WriteLine($"LutRustBackendSelfTest：{_checks} checks PASS at {DateTimeOffset.Now:yyyy-MM-ddTHH:mm:sszzz}");
        return 0;
    }

    private static void CheckBatchBoundaries(string root, string cube, string[] images)
    {
        var service = new LutSplitService();
        LutPreviewBatchInput Input(string path, string target) => new(path, Path.Combine(root, target));
        var boundary = new[]
        {
            Input(WriteFixture(root, "16-bit.png", "rgb48be"), "rgb16"),
            Input(WriteFixture(root, "灰度.png", "gray"), "gray"),
            Input(WriteFixture(root, "半透明.png", "rgba"), "rgba"),
            Input(WriteFixture(root, "方向6.jpg", "yuvj444p"), "exif")
        };
        LutPreviewBatchResult good = service.RunPreviewBatch(cube, boundary);
        Check(good.Success && good.Items.Count == 4, "生产批量接口一次处理四种图片。" + good.Message);
        foreach (LutPreviewBatchItemResult item in good.Items)
        {
            var input = boundary[item.Index];
            Check(item.Ok && item.Published && item.Width == 120 && item.Height == 80
                && File.Exists(Path.Combine(input.OutputDirectory, "original.png"))
                && File.Exists(Path.Combine(input.OutputDirectory, "preview.png")),
                Path.GetFileName(input.ImagePath) + " 按旧版原始像素方向发布 120×80 两张 PNG");
        }

        string bad = Path.Combine(root, "截断.jpg");
        File.WriteAllBytes(bad, File.ReadAllBytes(boundary[3].ImagePath)[..80]);
        string empty = Path.Combine(root, "空.jpg");
        File.WriteAllBytes(empty, []);
        foreach (string path in new[] { bad, empty })
        {
            string output = Path.Combine(root, "broken");
            LutSplitResult failed = service.Run(new LutSplitRequest("preview", cube, output, ImagePath: path));
            Check(!failed.Success && !failed.Cancelled && failed.Message.Contains(Path.GetFileName(path))
                && !Directory.EnumerateFileSystemEntries(output).Any(), Path.GetFileName(path) + " 如实报错并清理暂存");
        }
        var mixed = new[] { Input(images[0], "test0"), Input(images[1], "test1"), Input(bad, "test2"), Input(images[2], "test3") };
        var rejected = service.RunPreviewBatch(cube, mixed);
        Check(!rejected.Success && !rejected.Cancelled && !rejected.TimedOut
            && rejected.Items.Select(x => x.Ok).SequenceEqual([true, true, false, true])
            && rejected.Items[2].Error?.Contains("截断.jpg") == true && rejected.Items.All(x => !x.Published),
            "第 3 项损坏，完整回报 4 项计算状态，整批未发布");
        Check(mixed.All(x => !Directory.EnumerateFileSystemEntries(x.OutputDirectory).Any()), "混批失败无残留 PNG 或暂存目录");
        mixed[2] = Input(images[2], "test2");
        string previous = Path.Combine(mixed[0].OutputDirectory, "original.png");
        File.WriteAllText(previous, "旧件");
        bool moved = false;
        var stopped = service.RunPreviewBatch(cube, mixed, overwrite: true, isCancelled: () =>
        {
            if (File.Exists(Path.Combine(mixed[0].OutputDirectory, "preview.png"))) moved = true;
            return moved;
        });
        Check(moved && stopped.Cancelled && !stopped.TimedOut && stopped.Items.All(x => x.Ok && !x.Published)
            && File.ReadAllText(previous) == "旧件" && mixed.Sum(x => Directory.EnumerateFileSystemEntries(x.OutputDirectory).Count()) == 1,
            "发布中途取消，撤回已发布文件并还原旧件");
        var conflict = service.RunPreviewBatch(cube, [mixed[0], mixed[0]], overwrite: true);
        Check(!conflict.Success && conflict.Items.Count == 2 && File.ReadAllText(previous) == "旧件", "拒绝重复目标");
        var again = service.RunPreviewBatch(cube, mixed, overwrite: true);
        Check(again.Success && again.Items.All(x => x.Published), "回滚后可向同一目标重试");
        Check(!Directory.EnumerateDirectories(root, ".lut-split-*", SearchOption.AllDirectories).Any(), "批处理后暂存全部清理");

        var unknown = NativeBackendHost.Execute<object, object>("unknown.operation", new { });
        Check(!unknown.Success && !unknown.Cancelled && !unknown.TimedOut && unknown.Error?.Contains("unknown.operation") == true,
            "无二进制数据的未知操作明确失败");
        var timedOut = NativeBackendHost.Execute<object, object>("unknown.operation", new { }, null, () => 2);
        Check(!timedOut.Success && !timedOut.Cancelled && timedOut.TimedOut, "超时与取消区分");
        var fault = new IOException("注入回调故障");
        bool faultObserved = false;
        try { NativeBackendHost.Execute<object, object>("unknown.operation", new { }, null, () => throw fault); }
        catch (InvalidOperationException error) { faultObserved = error.InnerException == fault && error.Message.Contains(fault.Message); }
        Check(faultObserved, "取消回调异常保留原始原因");
    }

    private static string WriteFixture(string root, string name, string format)
    {
        string path = Path.Combine(root, name);
        var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_FFMPEG") ?? "ffmpeg.exe")
        {
            UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "-v", "error", "-nostdin", "-f", "lavfi", "-i", "color=red@0.5:size=120x80,format=rgba",
                "-frames:v", "1", "-threads", "1", "-pix_fmt", format, path }
        };
        using var process = Process.Start(info) ?? throw new IOException("无法启动夹具生成程序。");
        if (!process.WaitForExit(15000))
        {
            process.Kill(true);
            throw new TimeoutException("生成图片夹具超时。");
        }
        if (process.ExitCode != 0) throw new IOException("生成夹具失败：" + name);
        byte[] data = File.ReadAllBytes(path);
        if (format == "yuvj444p")
        {
            // JPEG APP1，单个小端 TIFF Orientation=6 标签。
            byte[] exif = Convert.FromHexString("FFE1002245786966000049492A0008000000010012010300010000000600000000000000");
            File.WriteAllBytes(path, [.. data.AsSpan(0, 2), .. exif, .. data.AsSpan(2)]);
        }
        else
        {
            (int depth, int type) = format switch { "gray" => (8, 0), "rgba" => (8, 6), _ => (16, 2) };
            Check(data[24] == depth && data[25] == type, "核实 PNG 位深和色彩类型 " + format);
        }
        return path;
    }

    private static int RunBenchmark(string[] args)
    {
        if (args.Length != 7) throw new ArgumentException("bench/bench-single 参数：TestRoot、LUT、图片清单、输出目录、次数、JSON");
        bool single = args[0] == "bench-single";
        string testRoot = Path.GetFullPath(args[1]);
        string lutPath = Path.GetFullPath(args[2]);
        string outputRoot = Path.GetFullPath(args[4]);
        int runs = int.Parse(args[5], System.Globalization.CultureInfo.InvariantCulture);
        string reportPath = Path.GetFullPath(args[6]);
        string[] images = File.ReadAllLines(args[3]).Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => Path.GetFullPath(line.Trim())).ToArray();
        if (runs < 1 || images.Length == 0) throw new ArgumentException("次数和图片数量都必须大于零。");
        Environment.SetEnvironmentVariable("MEDIATOOLS_TEST_ROOT", testRoot);
        var service = new LutSplitService();
        var warm = service.Run(new LutSplitRequest("preview", lutPath, Path.Combine(outputRoot, "_warmup"), ImagePath: images[0], Overwrite: true));
        if (!warm.Success) throw new IOException(warm.Details);
        var runReports = new List<object>();
        for (int run = 1; run <= runs; run++)
        {
            var timer = Stopwatch.StartNew();
            var inputs = images.Select((path, index) => new LutPreviewBatchInput(path,
                Path.Combine(outputRoot, $"run{run}", $"img{index:D2}"))).ToArray();
            LutPreviewBatchResult? batch = single ? null : service.RunPreviewBatch(lutPath, inputs, overwrite: true);
            if (batch is { Success: false }) throw new IOException(batch.Details);
            var perImage = new List<object>();
            long totalOriginal = 0, totalPreview = 0;
            for (int i = 0; i < inputs.Length; i++)
            {
                string dir = inputs[i].OutputDirectory;
                var itemTimer = Stopwatch.StartNew();
                LutSplitResult? item = single ? service.Run(new LutSplitRequest("preview", lutPath, dir, ImagePath: images[i], Overwrite: true)) : null;
                itemTimer.Stop();
                bool ok = item?.Success ?? (batch!.Items[i].Ok && batch.Items[i].Published);
                if (!ok) throw new IOException(item?.Details ?? batch!.Items[i].Error);
                long original = new FileInfo(Path.Combine(dir, "original.png")).Length;
                long preview = new FileInfo(Path.Combine(dir, "preview.png")).Length;
                totalOriginal += original;
                totalPreview += preview;
                perImage.Add(new { index = i, image = images[i], ok, original, preview,
                    ms = single ? itemTimer.Elapsed.TotalMilliseconds : (double?)null });
            }
            timer.Stop();
            runReports.Add(new { run, images = images.Length, allOk = true, totalMs = timer.Elapsed.TotalMilliseconds,
                perImageMeanMs = timer.Elapsed.TotalMilliseconds / images.Length,
                totalOriginalPngBytes = totalOriginal, totalPreviewPngBytes = totalPreview, perImage });
            Console.WriteLine($"run={run} images={images.Length} total={timer.Elapsed.TotalMilliseconds:F2}ms");
        }
        var report = new { capturedAt = DateTimeOffset.Now, testRoot, lutPath, outputRoot, imageCount = images.Length,
            execution = single ? "LutSplitService.Run" : "LutSplitService.RunPreviewBatch", runs = runReports };
        Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
        File.WriteAllText(reportPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static string WriteIdentityCube(string root)
    {
        string path = Path.Combine(root, "identity.cube");
        var text = new StringBuilder("TITLE \"Identity\"\nLUT_3D_SIZE 2\n");
        for (int blue = 0; blue < 2; blue++)
            for (int green = 0; green < 2; green++)
                for (int red = 0; red < 2; red++)
                    text.Append(red).Append(' ').Append(green).Append(' ').Append(blue).Append('\n');
        File.WriteAllText(path, text.ToString(), new UTF8Encoding(false));
        return path;
    }

    private static string WriteBmp(string path, int variant)
    {
        const int width = 4;
        const int height = 4;
        const int stride = width * 3;
        const int pixelDataSize = stride * height;
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: false);
        writer.Write((ushort)0x4d42);
        writer.Write((uint)(54 + pixelDataSize));
        writer.Write((ushort)0);
        writer.Write((ushort)0);
        writer.Write((uint)54);
        writer.Write((uint)40);
        writer.Write(width);
        writer.Write(height);
        writer.Write((ushort)1);
        writer.Write((ushort)24);
        writer.Write((uint)0);
        writer.Write((uint)pixelDataSize);
        writer.Write(0);
        writer.Write(0);
        writer.Write((uint)0);
        writer.Write((uint)0);
        for (int y = height - 1; y >= 0; y--)
        {
            for (int x = 0; x < width; x++)
            {
                writer.Write((byte)(30 + variant * 7 + x * 9));
                writer.Write((byte)(50 + y * 11));
                writer.Write((byte)(80 + variant * 13 + y * 5));
            }
        }
        return path;
    }
}
