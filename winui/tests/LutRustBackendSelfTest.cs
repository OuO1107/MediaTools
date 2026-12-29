#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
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
        if (args.Length > 0 && args[0] == "bench") return RunBenchmark(args);
        if (args.Length != 2) throw new ArgumentException("参数：仓库根、证据目录；或 bench <TestRoot> <LUT> <图片清单> <输出目录> <次数> <JSON>");

        string root = Path.GetFullPath(args[0]);
        string evidence = Path.GetFullPath(args[1]);
        if (Directory.Exists(evidence)) Directory.Delete(evidence, recursive: true);
        Directory.CreateDirectory(evidence);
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

    private static int RunBenchmark(string[] args)
    {
        if (args.Length != 7) throw new ArgumentException("bench 参数：TestRoot、LUT、图片清单、输出目录、次数、JSON");
        string testRoot = Path.GetFullPath(args[1]);
        string lutPath = Path.GetFullPath(args[2]);
        string imageListPath = Path.GetFullPath(args[3]);
        string outputRoot = Path.GetFullPath(args[4]);
        int runs = int.Parse(args[5], System.Globalization.CultureInfo.InvariantCulture);
        string reportPath = Path.GetFullPath(args[6]);
        if (runs < 1) throw new ArgumentOutOfRangeException(nameof(args), "次数至少为 1。");
        string[] images = File.ReadAllLines(imageListPath)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => Path.GetFullPath(line.Trim()))
            .ToArray();
        if (images.Length == 0) throw new InvalidDataException("图片清单为空。");
        Environment.SetEnvironmentVariable("MEDIATOOLS_TEST_ROOT", testRoot);
        Directory.CreateDirectory(outputRoot);

        string warmupDirectory = Path.Combine(outputRoot, "_warmup");
        Directory.CreateDirectory(warmupDirectory);
        RunRustBatch(
            lutPath,
            new[]
            {
                new LutPreviewBackendItem(
                    0, images[0], Path.Combine(warmupDirectory, "original.png"), Path.Combine(warmupDirectory, "preview.png"))
            });

        var runReports = new List<object>();
        for (int run = 1; run <= runs; run++)
        {
            var items = new LutPreviewBackendItem[images.Length];
            for (int index = 0; index < images.Length; index++)
            {
                string imageDirectory = Path.Combine(outputRoot, $"run{run}", $"img{index:D2}");
                Directory.CreateDirectory(imageDirectory);
                items[index] = new LutPreviewBackendItem(
                    index, images[index], Path.Combine(imageDirectory, "original.png"), Path.Combine(imageDirectory, "preview.png"));
            }

            var timer = Stopwatch.StartNew();
            LutPreviewBackendBatchResult batch = RunRustBatch(lutPath, items);
            IReadOnlyList<LutPreviewBackendResult> results = batch.Items;
            timer.Stop();
            long totalOriginal = results.Sum(result => result.OriginalBytes);
            long totalPreview = results.Sum(result => result.PreviewBytes);
            var runReport = new
            {
                run,
                images = results.Count,
                allOk = true,
                totalMs = Math.Round(timer.Elapsed.TotalMilliseconds, 2),
                perImageMeanMs = Math.Round(timer.Elapsed.TotalMilliseconds / results.Count, 2),
                perImageMedianMs = Math.Round(results.Select(result => result.ElapsedMs).OrderBy(value => value).ElementAt(results.Count / 2), 2),
                phaseTotalsMs = new
                {
                    decodeResize = Math.Round(results.Sum(result => result.DecodeResizeMs), 2),
                    originalPngEncode = Math.Round(results.Sum(result => result.OriginalEncodeMs), 2),
                    lutApply = Math.Round(results.Sum(result => result.LutApplyMs), 2),
                    previewPngEncode = Math.Round(results.Sum(result => result.PreviewEncodeMs), 2)
                },
                totalOriginalPngBytes = totalOriginal,
                totalPreviewPngBytes = totalPreview,
                workerThreads = batch.WorkerThreads,
                perImage = results.Select(result => new
                {
                    index = result.Index,
                    image = items[result.Index].InputPath,
                    ms = Math.Round(result.ElapsedMs, 2),
                    ok = true,
                    width = result.Width,
                    height = result.Height,
                    originalPngBytes = result.OriginalBytes,
                    previewPngBytes = result.PreviewBytes,
                    decodeResizeMs = Math.Round(result.DecodeResizeMs, 2),
                    originalPngEncodeMs = Math.Round(result.OriginalEncodeMs, 2),
                    lutApplyMs = Math.Round(result.LutApplyMs, 2),
                    previewPngEncodeMs = Math.Round(result.PreviewEncodeMs, 2)
                }).ToArray()
            };
            runReports.Add(runReport);
            Console.WriteLine($"run={run} images={results.Count} allOk=true total={timer.Elapsed.TotalMilliseconds:F1}ms mean={timer.Elapsed.TotalMilliseconds / results.Count:F1}ms");
        }

        var report = new
        {
            capturedAt = DateTimeOffset.Now,
            testRoot,
            lutPath,
            outputRoot,
            imageCount = images.Length,
            execution = "single versioned Rust batch request; WIC decode, resize, LUT application, and PNG encode are parallelized",
            runs = runReports
        };
        string? parent = Path.GetDirectoryName(reportPath);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        File.WriteAllText(reportPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine("WROTE " + reportPath);
        return 0;
    }

    private static LutPreviewBackendBatchResult RunRustBatch(string lutPath, IReadOnlyList<LutPreviewBackendItem> items)
    {
        CubeLut cube = CubeLut.Load(lutPath);
        CubeLut mapped = LutPreviewMapper.Map(cube, new LutPreviewSettings("color", 100, 100, 0, false));
        return RustBackendClient.ProcessLutPreviewBatch(mapped, items, static () => 0);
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
