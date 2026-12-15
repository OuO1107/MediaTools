#nullable enable
using System.Diagnostics;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using MediaTools.Services.Watermark;
using MediaTools.Windows.Watermark;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Streams;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static async Task<int> Main(string[] args)
    {
        if (args.Length is < 2 or > 3) throw new ArgumentException("usage: watermark perf <fixtureRoot> <result.json>");
        string fixture = Path.GetFullPath(args[0]);
        string resultPath = Path.GetFullPath(args[1]);
        if (!Directory.Exists(fixture) || !MediaTools.Core.AppPaths.IsPathWithinTestRoot(fixture))
            throw new InvalidOperationException("fixtureRoot must exist under MEDIATOOLS_TEST_ROOT");
        string output = Path.GetDirectoryName(resultPath)!;
        if (!MediaTools.Core.AppPaths.IsPathWithinTestRoot(output)) throw new InvalidOperationException("report must stay under MEDIATOOLS_TEST_ROOT");
        string[] photos = Directory.GetFiles(Path.Combine(fixture, "photos"), "*.jpg", SearchOption.TopDirectoryOnly)
            .OrderBy(path => path, StringComparer.Ordinal).ToArray();
        if (photos.Length != 100) throw new InvalidOperationException($"Expected exactly 100 input photos, got {photos.Length}.");

        var measurements = new List<Measurement>();
        var sourceRoot = Path.Combine(fixture, "photos");
#if PERF_BEFORE
        const int degree = 1;
#else
        const int degree = 2;
#endif
        {
            for (int repetition = 1; repetition <= 3; repetition++)
                measurements.Add(await MeasureExportAsync(fixture, photos, degree, repetition));
        }
        measurements.Add(await MeasureQueueAsync(photos, sourceRoot, 1));
        measurements.Add(await MeasureQueueAsync(photos, sourceRoot, 2));
        measurements.Add(await MeasurePreviewAsync(photos[0]));
        measurements.Add(await MeasureThumbnailAsync(photos));
        measurements.Add(await MeasureSingleExportAsync(fixture, photos[0]));
        measurements.Add(await MeasureCancelAsync(fixture, photos[0]));
        measurements.Add(await MeasureCollisionAsync(fixture, photos[0]));
        measurements.Add(await MeasureMetadataAsync(fixture, photos[0]));
        measurements.Add(await MeasurePresetCacheAsync(fixture));
        measurements.Add(MeasurePresetSwitch());

        var summary = new
        {
            generated_at_local = DateTimeOffset.Now.ToString("O"),
            revision = Environment.GetEnvironmentVariable("MEDIATOOLS_PERF_REVISION") ?? "unknown",
#if PERF_BEFORE
            version = "before",
#else
            version = "after",
#endif
            environment = new
            {
                process_architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
                framework = Environment.Version.ToString(),
                processor_count = Environment.ProcessorCount,
                input_count = photos.Length,
                input_total_bytes = photos.Sum(FileSize),
                input_width = (await WicImageProbe.ReadAsync(photos[0], default)).Width,
                input_height = (await WicImageProbe.ReadAsync(photos[0], default)).Height,
                format = Path.GetExtension(photos[0]),
                output_format = "JPEG, quality 95, full-frame contain, opacity 1.0"
            },
            measurements,
            data = "Each value measured in process with Stopwatch; same generated 100-image fixture for both source revisions."
        };
        await File.WriteAllTextAsync(resultPath, JsonSerializer.Serialize(summary, JsonOptions));
        Console.WriteLine(JsonSerializer.Serialize(summary, JsonOptions));
        return 0;
    }

    private static long FileSize(string path) => new FileInfo(path).Length;

    private static async Task<Measurement> MeasureExportAsync(string fixture, string[] photos, int degree, int repetition)
    {
        string runId = Guid.NewGuid().ToString("N");
        string testRoot = MediaTools.Core.AppPaths.TestRoot;
        string logo = Path.Combine(fixture, "logo.png");
        var preset = new WatermarkPreset { Id = Guid.NewGuid(), Name = "bench", FullFrameFit = FullFrameFit.Contain };
        Directory.CreateDirectory(Path.Combine(testRoot, "Local", "MediaTools", "Watermarks", preset.Id.ToString("N")));
        string cachedLogo = Path.Combine(testRoot, "Local", "MediaTools", "Watermarks", preset.Id.ToString("N"), "11111111111111111111111111111111.png");
        File.Copy(logo, cachedLogo);
        preset.LandscapeSlot = new WatermarkSlot { CachedFileName = Path.GetFileName(cachedLogo), OriginalFileName = "fixture.png", Width = 320, Height = 180 };
        preset.PortraitSlot = preset.LandscapeSlot with { };
        var options = new WatermarkOptions { ActivePresetId = preset.Id, Presets = [preset], OutputFormat = OutputFormat.Jpeg, JpegQuality = 95, UseCustomOutputDirectory = true, CustomOutputDirectory = Path.Combine(testRoot, runId) };
        var items = photos.Select(path => new WatermarkQueueItem(path, null, 1920, 1080)).ToArray();
        var processor = new WicWatermarkProcessor();
        var durations = new ConcurrentBag<double>();
        var stopwatch = Stopwatch.StartNew();
        long workingSetBefore = Environment.WorkingSet;
        var outputs = await WatermarkOutputPlanner.ExportAsync(items, options,
            async (item, temp, ext, token) =>
            {
                long began = Stopwatch.GetTimestamp();
                string png = WatermarkPresetStore.FilePath(preset, item.Portrait);
                await processor.RenderAsync(item.SourcePath, png, temp, ext, options.JpegQuality, false, 1,
                    WatermarkLayoutCalculator.Calculate(item, preset), token);
                durations.Add(Stopwatch.GetElapsedTime(began).TotalMilliseconds);
            },
            (_, _) => { }, () => Task.CompletedTask, CancellationToken.None
#if !PERF_BEFORE
            , degree
#endif
            );
        stopwatch.Stop();
        var hashes = outputs.Values.OrderBy(path => Path.GetFileName(path), StringComparer.Ordinal)
            .Select(path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))).ToArray();
        string outputDirectory = Path.GetDirectoryName(outputs.Values.First())!;
        var report = new Measurement
        {
            scenario = "G70_export_100_jpeg",
            repetition = repetition,
            parallelism = degree,
            elapsed_ms = stopwatch.Elapsed.TotalMilliseconds,
            items_per_second = outputs.Count / stopwatch.Elapsed.TotalSeconds,
            bytes_per_second = outputs.Values.Sum(FileSize) / stopwatch.Elapsed.TotalSeconds,
            output_count = outputs.Count,
            output_bytes = outputs.Values.Sum(FileSize),
            render_p50_ms = Percentile(durations, 0.50),
            render_p95_ms = Percentile(durations, 0.95),
            working_set_before_bytes = workingSetBefore,
            working_set_after_bytes = Environment.WorkingSet,
            output_sha256_manifest = string.Join(";", hashes),
            run_id = runId
        };
        if (outputs.Count != photos.Length || Directory.EnumerateFiles(outputDirectory, "*.part").Any()) throw new IOException("批次发布不完整");
        return report;
    }

    private static async Task<Measurement> MeasureQueueAsync(string[] photos, string sourceRoot, int degree)
    {
        var stopwatch = Stopwatch.StartNew();
        var paths = WatermarkOutputPlanner.Expand([sourceRoot], CancellationToken.None).Select(item => item.Path).ToArray();
        var measurements = new ConcurrentBag<double>();
        await Parallel.ForEachAsync(paths, new ParallelOptions { MaxDegreeOfParallelism = degree }, async (path, token) =>
        {
            long start = Stopwatch.GetTimestamp();
            await WicImageProbe.ReadAsync(path, token);
            measurements.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        });
        stopwatch.Stop();
        return new Measurement
        {
            scenario = "G63_64_69_queue_expand_probe_100",
            parallelism = degree,
            elapsed_ms = stopwatch.Elapsed.TotalMilliseconds,
            items_per_second = paths.Length / stopwatch.Elapsed.TotalSeconds,
            output_count = paths.Length,
            render_p50_ms = Percentile(measurements, 0.50),
            render_p95_ms = Percentile(measurements, 0.95)
        };
    }

    private static async Task<Measurement> MeasurePreviewAsync(string path)
    {
        var stopwatch = Stopwatch.StartNew();
        using var bitmap = await WicWatermarkProcessor.PreviewAsync(path, 2048, CancellationToken.None);
        stopwatch.Stop();
        return new Measurement
        {
            scenario = "G64_full_resolution_preview_first_frame",
            elapsed_ms = stopwatch.Elapsed.TotalMilliseconds,
            output_count = 1,
            width = bitmap.PixelWidth,
            height = bitmap.PixelHeight,
            output_bytes = (long)bitmap.PixelWidth * bitmap.PixelHeight * 4
        };
    }

    private static async Task<Measurement> MeasureThumbnailAsync(string[] photos)
    {
        var first = new List<double>(photos.Length);
        var cached = new List<double>(photos.Length);
        foreach (string path in photos)
        {
            long start = Stopwatch.GetTimestamp();
            var file = await StorageFile.GetFileFromPathAsync(path);
            using var thumbnail = await file.GetThumbnailAsync(ThumbnailMode.SingleItem, 72, ThumbnailOptions.ResizeThumbnail);
            if (thumbnail is null || thumbnail.Type != ThumbnailType.Image) throw new InvalidDataException("No image thumbnail returned.");
            using var stream = thumbnail.AsStreamForRead();
            byte[] bytes = new byte[checked((int)stream.Length)];
            await stream.ReadExactlyAsync(bytes);
            first.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);

            start = Stopwatch.GetTimestamp();
            var cachedFile = await StorageFile.GetFileFromPathAsync(path);
            using var cachedThumbnail = await cachedFile.GetThumbnailAsync(ThumbnailMode.SingleItem, 72, ThumbnailOptions.ResizeThumbnail | ThumbnailOptions.ReturnOnlyIfCached);
            if (cachedThumbnail is null) throw new InvalidDataException("Expected cached image thumbnail.");
            using var cachedStream = cachedThumbnail.AsStreamForRead();
            byte[] cachedBytes = new byte[checked((int)cachedStream.Length)];
            await cachedStream.ReadExactlyAsync(cachedBytes);
            cached.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        return new Measurement
        {
            scenario = "G42_43_thumb_system_cache_first_vs_cached",
            output_count = photos.Length,
            render_p50_ms = Percentile(first, 0.50),
            render_p95_ms = Percentile(first, 0.95),
            thumbnail_cached_p50_ms = Percentile(cached, 0.50),
            thumbnail_cached_p95_ms = Percentile(cached, 0.95)
        };
    }

    private static async Task<Measurement> MeasureSingleExportAsync(string fixture, string path)
    {
        var times = new List<double>(3);
        for (int repetition = 0; repetition < 3; repetition++)
        {
            string folder = Path.Combine(MediaTools.Core.AppPaths.TestRoot, "single", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            string output = Path.Combine(folder, "single.jpg");
            var preset = await PreparePresetAsync(fixture);
            var item = new WatermarkQueueItem(path, null, 1920, 1080);
            var options = new WatermarkOptions { ActivePresetId = preset.Id, Presets = [preset], OutputFormat = OutputFormat.Jpeg };
            var processor = new WicWatermarkProcessor();
            var clock = Stopwatch.StartNew();
            await processor.RenderAsync(path, WatermarkPresetStore.FilePath(preset, false), output, ".jpg", 95, false, 1,
                WatermarkLayoutCalculator.Calculate(item, preset), CancellationToken.None);
            clock.Stop();
            times.Add(clock.Elapsed.TotalMilliseconds);
            WatermarkPresetStore.RemoveCache(preset);
        }
        return new Measurement { scenario = "G71_single_export", output_count = 1, elapsed_ms = Percentile(times, .50), render_p95_ms = Percentile(times, .95) };
    }

    private static async Task<Measurement> MeasureCancelAsync(string fixture, string path)
    {
        var times = new List<double>(3);
        for (int repetition = 0; repetition < 3; repetition++)
        {
            var preset = await PreparePresetAsync(fixture);
            var item = new WatermarkQueueItem(path, null, 1920, 1080);
            string output = Path.Combine(MediaTools.Core.AppPaths.TestRoot, "cancel-" + Guid.NewGuid().ToString("N") + ".jpg");
            using var cancellation = new CancellationTokenSource();
            var processor = new WicWatermarkProcessor();
            var task = processor.RenderAsync(path, WatermarkPresetStore.FilePath(preset, false), output, ".jpg", 95, false, 1,
                WatermarkLayoutCalculator.Calculate(item, preset), cancellation.Token);
            await Task.Delay(2);
            var clock = Stopwatch.StartNew();
            cancellation.Cancel();
            try { await task; throw new InvalidOperationException("未取消"); } catch (OperationCanceledException) { }
            clock.Stop();
            times.Add(clock.Elapsed.TotalMilliseconds);
            if (File.Exists(output)) File.Delete(output);
            WatermarkPresetStore.RemoveCache(preset);
        }
        return new Measurement { scenario = "G72_cancel_response", output_count = 0, elapsed_ms = Percentile(times, .50), render_p95_ms = Percentile(times, .95) };
    }

    private static async Task<Measurement> MeasureCollisionAsync(string fixture, string path)
    {
        var preset = await PreparePresetAsync(fixture);
        string folder = Path.Combine(MediaTools.Core.AppPaths.TestRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string target = Path.Combine(folder, Path.GetFileName(path));
        File.WriteAllText(target, "existing");
        var item = new WatermarkQueueItem(path, null, 1920, 1080);
        var options = new WatermarkOptions { ActivePresetId = preset.Id, Presets = [preset], OutputFormat = OutputFormat.Jpeg, UseCustomOutputDirectory = true, CustomOutputDirectory = folder };
        var clock = Stopwatch.StartNew();
        var outputs = await WatermarkOutputPlanner.ExportAsync([item], options,
            (entry, temp, ext, token) => File.WriteAllTextAsync(temp, "new", token), (_, _) => { }, () => Task.CompletedTask, CancellationToken.None
#if !PERF_BEFORE
            , 1
#endif
            );
        clock.Stop();
        string actual = outputs[path];
        var result = new Measurement { scenario = "G73_same_name_avoidance", output_count = File.Exists(actual) ? 1 : 0, elapsed_ms = clock.Elapsed.TotalMilliseconds, run_id = Path.GetFileName(actual) };
        if (!actual.EndsWith("_1.jpg") || File.ReadAllText(target) != "existing") throw new IOException("同名覆盖");
        WatermarkPresetStore.RemoveCache(preset);
        return result;
    }

    private static async Task<Measurement> MeasureMetadataAsync(string fixture, string path)
    {
        var times = new List<double>(3);
        foreach (bool keep in new[] { false, true })
        {
            var preset = await PreparePresetAsync(fixture);
            var item = new WatermarkQueueItem(path, null, 1920, 1080);
            var clock = Stopwatch.StartNew();
            string output = Path.Combine(MediaTools.Core.AppPaths.TestRoot, $"metadata-{keep}-{Guid.NewGuid():N}.jpg");
            await new WicWatermarkProcessor().RenderAsync(path, WatermarkPresetStore.FilePath(preset, false), output, ".jpg", 95, keep, 1,
                WatermarkLayoutCalculator.Calculate(item, preset), CancellationToken.None);
            clock.Stop();
            times.Add(clock.Elapsed.TotalMilliseconds);
            File.Delete(output);
            WatermarkPresetStore.RemoveCache(preset);
        }
        return new Measurement { scenario = "G74_exif_clear_vs_keep", output_count = 2, elapsed_ms = times[0], render_p95_ms = times[1] };
    }

    private static async Task<Measurement> MeasurePresetCacheAsync(string fixture)
    {
        var times = new List<double>(3);
        for (int index = 0; index < 3; index++)
        {
            var preset = await PreparePresetAsync(fixture);
            var clock = Stopwatch.StartNew();
            var cached = await WatermarkPresetStore.CacheCopyAsync(preset, "bench-copy", async (path, token) => await WicImageProbe.ValidatePngAsync(path, token), CancellationToken.None);
            clock.Stop();
            times.Add(clock.Elapsed.TotalMilliseconds);
            WatermarkPresetStore.RemoveCache(preset);
            WatermarkPresetStore.RemoveCache(cached);
        }
        return new Measurement { scenario = "G67_preset_save_cache_copy", output_count = 3, elapsed_ms = Percentile(times, .50), render_p95_ms = Percentile(times, .95) };
    }

    private static Measurement MeasurePresetSwitch()
    {
        var options = new WatermarkOptions();
        for (int index = 0; index < 100; index++) options.Presets.Add(new WatermarkPreset { Name = "p" + index });
        var clock = Stopwatch.StartNew();
        for (int iteration = 0; iteration < 10000; iteration++)
        {
            options.ActivePresetId = options.Presets[iteration % options.Presets.Count].Id;
            _ = options.Copy().ActivePreset;
        }
        clock.Stop();
        return new Measurement { scenario = "G68_preset_switch_10000", output_count = 10000, elapsed_ms = clock.Elapsed.TotalMilliseconds };
    }

    private static async Task<WatermarkPreset> PreparePresetAsync(string fixture)
    {
        string logo = Path.Combine(fixture, "logo.png");
        var preset = new WatermarkPreset { Id = Guid.NewGuid(), Name = "bench" };
        string folder = Path.Combine(MediaTools.Core.AppPaths.TestRoot, "Local", "MediaTools", "Watermarks", preset.Id.ToString("N"));
        Directory.CreateDirectory(folder);
        string cached = Path.Combine(folder, "11111111111111111111111111111111.png");
        File.Copy(logo, cached);
        var slot = new WatermarkSlot { CachedFileName = Path.GetFileName(cached), OriginalFileName = "logo.png", Width = 320, Height = 180 };
        preset.LandscapeSlot = slot;
        preset.PortraitSlot = slot with { };
        return await Task.FromResult(preset);
    }

    private static double Percentile(IEnumerable<double> values, double percentile)
    {
        double[] sorted = values.Order().ToArray();
        return sorted.Length == 0 ? 0 : sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(percentile * sorted.Length) - 1)];
    }

    private sealed class Measurement
    {
        public required string scenario { get; init; }
        public int repetition { get; init; }
        public int parallelism { get; init; }
        public double elapsed_ms { get; init; }
        public double items_per_second { get; init; }
        public double bytes_per_second { get; init; }
        public int output_count { get; init; }
        public long output_bytes { get; init; }
        public long working_set_before_bytes { get; init; }
        public long working_set_after_bytes { get; init; }
        public double render_p50_ms { get; init; }
        public double render_p95_ms { get; init; }
        public double thumbnail_cached_p50_ms { get; init; }
        public double thumbnail_cached_p95_ms { get; init; }
        public int width { get; init; }
        public int height { get; init; }
        public string? output_sha256_manifest { get; init; }
        public string? run_id { get; init; }
    }
}
