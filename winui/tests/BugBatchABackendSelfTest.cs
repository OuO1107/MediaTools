#nullable enable

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using MediaTools.Core.Settings;
using MediaTools.Modules.Sorter;
using MediaTools.Services.Gpu;
using MediaTools.Services.Orientation;
using MediaTools.WinUI.Ingest;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

internal static partial class BugBatchABackendSelfTest
{
    private sealed class ScanRun
    {
        public int Run { get; set; }
        public double ElapsedMs { get; set; }
        public double SumIdentifyMs { get; set; }
        public double SumVisualMs { get; set; }
        public int FramesUsed { get; set; }
        public int Files { get; set; }
        public int Review { get; set; }
        public int Errors { get; set; }
        public Dictionary<string, int> Categories { get; set; } = new();
        public List<FileDiagnostic> FileDetails { get; set; } = new();
        public string AdapterLog { get; set; } = string.Empty;
    }

    private sealed class FileDiagnostic
    {
        public string Path { get; set; } = string.Empty;
        public long Bytes { get; set; }
        public string Category { get; set; } = string.Empty;
        public int FramesUsed { get; set; }
        public bool Review { get; set; }
        public string Error { get; set; } = string.Empty;
        public double IdentifyMs { get; set; }
        public double VisualMs { get; set; }
    }

    public static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length > 0 && args[0] == "selftest")
            return SelfTestAsync(args).GetAwaiter().GetResult();
        if (args.Length > 0 && args[0] == "crash-selftest")
        {
            MediaTools.Core.Logging.AppLog.InstallUnhandledHooks();
            MediaTools.Core.Logging.AppLog.Info("自测", "崩溃钩子自测开始（随后触发主线程未处理异常）");
            Console.WriteLine("CRASH_SELFTEST_BEGIN version=" + MediaTools.Core.Logging.AppLog.Version
                + " log=" + MediaTools.Core.Logging.AppLog.ActiveLogPath);
            Console.Out.Flush();
            throw new InvalidOperationException("崩溃钩子自测：主线程未处理异常（预期进程崩溃）");
        }
        if (args.Length > 0 && args[0] == "ingest-failure-selftest")
            return IngestFailureSelfTestAsync().GetAwaiter().GetResult();
        if (args.Length > 0 && args[0] == "ingest-report-selftest")
        {
            string parent = Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_ROOT") ?? string.Empty;
            if (parent.Length == 0)
            {
                parent = Path.Combine(Path.GetTempPath(), "mediatools-cardreport");
                Directory.CreateDirectory(parent);
                Environment.SetEnvironmentVariable("MEDIATOOLS_TEST_ROOT", parent);
            }
            return IngestReportSelfTestAsync().GetAwaiter().GetResult();
        }
        if (args.Length > 0 && args[0] == "task-crash-selftest")
        {
            MediaTools.Core.Logging.AppLog.InstallUnhandledHooks();
            MediaTools.Core.Logging.AppLog.Info("自测", "任务未观察异常钩子自测开始");
            _ = Task.Run(() => throw new InvalidOperationException("崩溃钩子自测：TaskScheduler 未观察任务异常"));
            for (int attempt = 0; attempt < 20; attempt++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                Thread.Sleep(50);
            }
            MediaTools.Core.Logging.AppLog.Flush();
            Console.WriteLine("TASK_CRASH_SELFTEST_DONE log=" + MediaTools.Core.Logging.AppLog.ActiveLogPath);
            return 0;
        }
        if (args.Length > 0 && args[0] == "report-path-probe")
        {
            Console.WriteLine(SorterReportPaths.Today);
            return 0;
        }
        if (args.Length > 0 && args[0] == "benchmark-scan")
            return BenchmarkScanAsync(args).GetAwaiter().GetResult();
        if (args.Length > 0 && args[0] == "benchmark-onnx")
            return BenchmarkOnnx(args);
        if (args.Length > 0 && args[0] == "make-ingest-fixture")
            return MakeIngestFixture(args);
        if (args.Length > 0 && args[0] == "benchmark-ingest")
            return BenchmarkIngestAsync(args).GetAwaiter().GetResult();
        if (args.Length > 0 && args[0] == "compare-frames")
            return CompareFrames(args);
        if (args.Length > 0 && args[0] == "inspect-onnx")
        {
            using var session = new InferenceSession(Path.GetFullPath(args[1]));
            foreach (var pair in session.InputMetadata)
                Console.WriteLine("input " + pair.Key + " dims=" + string.Join(",", pair.Value.Dimensions));
            foreach (var pair in session.OutputMetadata)
                Console.WriteLine("output " + pair.Key + " dims=" + string.Join(",", pair.Value.Dimensions));
            string inputName = session.InputMetadata.Keys.First();
            for (int batch = 1; batch <= 8; batch *= 2)
            {
                try
                {
                    var tensor = new DenseTensor<float>(new float[batch * 3 * 384 * 384], new[] { batch, 3, 384, 384 });
                    using var output = session.Run(new[] { NamedOnnxValue.CreateFromTensor(inputName, tensor) });
                    Console.WriteLine($"batch={batch} ok shape={string.Join(",", output[0].AsTensor<float>().Dimensions.ToArray())}");
                }
                catch (Exception error)
                {
                    Console.WriteLine($"batch={batch} failed: {error.GetBaseException().Message}");
                }
            }
            return 0;
        }
        Console.Error.WriteLine("用法：benchmark-scan <root> <model> <ffmpeg> <ffprobe> <workers> <runs> <output.json>");
        return 2;
    }

    private static async Task<int> IngestFailureSelfTestAsync()
    {
        string root = MediaTools.Core.AppPaths.TestRoot;
        if (string.IsNullOrEmpty(root))
        {
            Console.Error.WriteLine("ingest-failure-selftest 需要 MEDIATOOLS_TEST_ROOT。");
            return 2;
        }
        Directory.CreateDirectory(root);
        string present = Path.Combine(root, "present-source");
        Directory.CreateDirectory(present);
        File.WriteAllBytes(Path.Combine(present, "sample.bin"), new byte[1024]);
        string destinationRoot = Path.Combine(root, "dest");
        string dataRoot = Path.Combine(root, "data");
        Directory.CreateDirectory(destinationRoot);
        Directory.CreateDirectory(dataRoot);
        var clock = new DateTimeOffset(2026, 12, 26, 8, 0, 0, TimeSpan.FromHours(8));
        var service = new CardIngestService(destinationRoot, () => clock, _ => "card-selftest", dataDirectory: dataRoot)
        {
            LargeFileParallelism = 2
        };
        string missingSource = Path.Combine(root, "源目录不存在-" + new string('长', 100));
        IngestSession session = await service.StartAsync(missingSource, service.GetDestination(clock), _ => { },
            CancellationToken.None, options: new IngestOptions(CopyAndSort: false)).ConfigureAwait(false);
        MediaTools.Core.Logging.AppLog.Flush();
        Console.WriteLine("INGEST_FAILURE_SELFTEST error=" + session.Error + " manifest=" + session.ManifestError
            + " log=" + MediaTools.Core.Logging.AppLog.ActiveLogPath);
        return session.Error.Length > 0 ? 0 : 1;
    }

    private static int MakeIngestFixture(string[] args)
    {
        if (args.Length != 4) throw new ArgumentException("用法：make-ingest-fixture <dir> <files> <sizeMiB>");
        string directory = Path.GetFullPath(args[1]);
        int files = int.Parse(args[2], CultureInfo.InvariantCulture);
        long size = long.Parse(args[3], CultureInfo.InvariantCulture) * 1024 * 1024;
        Directory.CreateDirectory(directory);
        byte[] buffer = new byte[4 * 1024 * 1024];
        new Random(20261220).NextBytes(buffer);
        var timer = Stopwatch.StartNew();
        for (int index = 0; index < files; index++)
        {
            string path = Path.Combine(directory, $"C20261220_{index + 1:0000}.MP4");
            if (File.Exists(path) && new FileInfo(path).Length == size) continue;
            using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4 * 1024 * 1024, FileOptions.SequentialScan);
            long remaining = size;
            while (remaining > 0)
            {
                int count = (int)Math.Min(buffer.Length, remaining);
                output.Write(buffer, 0, count);
                remaining -= count;
            }
        }
        timer.Stop();
        Console.WriteLine($"fixture files={files} size={size / (1024 * 1024)}MiB elapsed={timer.ElapsedMilliseconds}ms dir={directory}");
        return 0;
    }

    private sealed class IngestFileTiming
    {
        public string Name { get; set; } = string.Empty;
        public double OpenMs { get; set; }
        public double CompleteMs { get; set; }
        public double DurationMs { get; set; }
    }

    private sealed class IngestBenchmarkRun
    {
        public int Run { get; set; }
        public double ElapsedMs { get; set; }
        public double FlushMs { get; set; }
        public double DurableTotalMs { get; set; }
        public double CopySpanMs { get; set; }
        public double ThroughputMiBps { get; set; }
        public double DurableThroughputMiBps { get; set; }
        public double CopySpanThroughputMiBps { get; set; }
        public double MergedGapMs { get; set; }
        public double MergedGapPercent { get; set; }
        public double MaxFileStartGapMs { get; set; }
        public double AvgFileStartGapMs { get; set; }
        public int MaxConcurrent { get; set; }
        public bool Ok { get; set; }
        public string Error { get; set; } = string.Empty;
        public List<IngestFileTiming> Files { get; set; } = new();
    }

    private static async Task<int> BenchmarkIngestAsync(string[] args)
    {
        if (args.Length is not (8 or 9)) throw new ArgumentException("用法：benchmark-ingest <source> <destRoot> <dataRoot> <parallelism> <chunkMiB> <runs> <output.json> [cached|writethrough]");
        string source = Path.GetFullPath(args[1]);
        string destinationRoot = Path.GetFullPath(args[2]);
        string dataRoot = Path.GetFullPath(args[3]);
        int parallelism = int.Parse(args[4], CultureInfo.InvariantCulture);
        int chunkMiB = int.Parse(args[5], CultureInfo.InvariantCulture);
        int runs = int.Parse(args[6], CultureInfo.InvariantCulture);
        string output = Path.GetFullPath(args[7]);
        string mode = args.Length == 9 ? args[8] : "cached";
        bool writeThrough = string.Equals(mode, "writethrough", StringComparison.OrdinalIgnoreCase);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        string[] sourceFiles = Directory.GetFiles(source).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        long totalBytes = sourceFiles.Sum(path => new FileInfo(path).Length);
        var report = new
        {
            Schema = "bugbatch-a-ingest-bench-v1",
            CapturedAt = DateTimeOffset.Now,
            Machine = Environment.MachineName,
            ProcessorCount = Environment.ProcessorCount,
            Runtime = Environment.Version.ToString(),
            Source = source,
            DestinationRoot = destinationRoot,
            FileCount = sourceFiles.Length,
            TotalBytes = totalBytes,
            Parallelism = parallelism,
            ChunkBytes = chunkMiB * 1024 * 1024,
            Mode = mode,
            Runs = new List<IngestBenchmarkRun>()
        };
        var runList = (List<IngestBenchmarkRun>)report.GetType().GetProperty("Runs")!.GetValue(report)!;
        var clock = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.FromHours(8));
        for (int run = 1; run <= runs; run++)
        {
            if (Directory.Exists(destinationRoot)) Directory.Delete(destinationRoot, true);
            Directory.CreateDirectory(destinationRoot);
            if (Directory.Exists(dataRoot)) Directory.Delete(dataRoot, true);
            Directory.CreateDirectory(dataRoot);
            var events = new List<(long Tick, string Name, bool Complete)>();
            long startTick = Stopwatch.GetTimestamp();
            long uniformSize = sourceFiles.Length > 0 ? new FileInfo(sourceFiles[0]).Length : 0;
            var service = new CardIngestService(destinationRoot, () => clock, _ => "bench-card", path =>
            {
                lock (events) events.Add((Stopwatch.GetTimestamp(), Path.GetFileName(path), false));
                return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
            }, dataDirectory: dataRoot, createStagingStream: writeThrough ? (Func<string, FileStream>)(path => new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 0,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.WriteThrough,
                PreallocationSize = uniformSize
            })) : null)
            {
                LargeFileParallelism = parallelism,
                CopyChunkBytes = chunkMiB * 1024 * 1024
            };
            var timer = Stopwatch.StartNew();
            IngestSession session = await service.StartAsync(source, service.GetDestination(clock), progress =>
            {
                if (progress.Phase == "拷贝" && progress.FileCompleted)
                    lock (events) events.Add((Stopwatch.GetTimestamp(), progress.RelativePath, true));
            }, CancellationToken.None, options: new IngestOptions(CopyAndSort: false)).ConfigureAwait(false);
            timer.Stop();
            var flushTimer = Stopwatch.StartNew();
            foreach (string file in sourceFiles)
            {
                string destination = Path.Combine(session.Directories[^1], Path.GetFileName(file));
                if (!File.Exists(destination)) continue;
                using var handle = File.OpenHandle(destination, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                RandomAccess.FlushToDisk(handle);
            }
            flushTimer.Stop();
            var initial = new IngestBenchmarkRun
            {
                Run = run,
                ElapsedMs = Math.Round(timer.Elapsed.TotalMilliseconds, 2),
                FlushMs = Math.Round(flushTimer.Elapsed.TotalMilliseconds, 2),
                DurableTotalMs = Math.Round(timer.Elapsed.TotalMilliseconds + flushTimer.Elapsed.TotalMilliseconds, 2),
                Ok = session.AllCopied && !session.Cancelled && session.Error.Length == 0
                    && session.Files.Count == sourceFiles.Length && session.Files.All(file => File.Exists(file.Destination)),
                Error = session.Error
            };
            var openByFile = events.Where(item => !item.Complete).GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Min(item => item.Tick), StringComparer.OrdinalIgnoreCase);
            var completeByFile = events.Where(item => item.Complete).GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Max(item => item.Tick), StringComparer.OrdinalIgnoreCase);
            var intervals = new List<(long Start, long End, string Name)>();
            foreach (string file in sourceFiles)
            {
                string name = Path.GetFileName(file);
                if (!openByFile.TryGetValue(name, out long openTick) || !completeByFile.TryGetValue(name, out long completeTick))
                {
                    initial.Ok = false;
                    initial.Error += " 缺少时间点：" + name;
                    continue;
                }
                intervals.Add((openTick, completeTick, name));
                initial.Files.Add(new IngestFileTiming
                {
                    Name = name,
                    OpenMs = Math.Round((openTick - startTick) * 1000.0 / Stopwatch.Frequency, 2),
                    CompleteMs = Math.Round((completeTick - startTick) * 1000.0 / Stopwatch.Frequency, 2),
                    DurationMs = Math.Round((completeTick - openTick) * 1000.0 / Stopwatch.Frequency, 2)
                });
            }
            if (intervals.Count > 0)
            {
                intervals.Sort((left, right) => left.Start.CompareTo(right.Start));
                long firstOpen = intervals[0].Start;
                long lastComplete = intervals.Max(item => item.End);
                double spanMs = (lastComplete - firstOpen) * 1000.0 / Stopwatch.Frequency;
                long covered = 0, cursor = firstOpen, maxEnd = firstOpen;
                int active = 0, maxActive = 0;
                var sweep = intervals.SelectMany(item => new[] { (item.Start, 1), (item.End, -1) })
                    .OrderBy(item => item.Item1).ThenBy(item => item.Item2);
                foreach (var point in sweep) { active += point.Item2; maxActive = Math.Max(maxActive, active); }
                foreach (var interval in intervals)
                {
                    long start = Math.Max(interval.Start, cursor);
                    if (interval.End > start)
                    {
                        covered += interval.End - start;
                        cursor = interval.End;
                    }
                }
                initial.CopySpanMs = Math.Round(spanMs, 2);
                initial.MergedGapMs = Math.Round(spanMs - covered * 1000.0 / Stopwatch.Frequency, 2);
                initial.MergedGapPercent = Math.Round(100.0 * initial.MergedGapMs / Math.Max(spanMs, 0.001), 2);
                initial.ThroughputMiBps = Math.Round(totalBytes / (1024.0 * 1024.0) / Math.Max(timer.Elapsed.TotalSeconds, 0.001), 2);
                initial.DurableThroughputMiBps = Math.Round(totalBytes / (1024.0 * 1024.0) / Math.Max((timer.Elapsed.TotalMilliseconds + flushTimer.Elapsed.TotalMilliseconds) / 1000.0, 0.001), 2);
                initial.CopySpanThroughputMiBps = Math.Round(totalBytes / (1024.0 * 1024.0) / Math.Max(spanMs / 1000.0, 0.001), 2);
                initial.MaxConcurrent = maxActive;
                var completionTicks = intervals.Select(item => item.End).OrderBy(value => value).ToArray();
                var startGaps = new List<double>();
                foreach (var interval in intervals)
                {
                    long latestCompletion = 0;
                    foreach (long completion in completionTicks)
                    {
                        if (completion > interval.Start) break;
                        latestCompletion = completion;
                    }
                    if (latestCompletion > 0)
                        startGaps.Add((interval.Start - latestCompletion) * 1000.0 / Stopwatch.Frequency);
                }
                initial.MaxFileStartGapMs = startGaps.Count > 0 ? Math.Round(startGaps.Max(), 2) : 0;
                initial.AvgFileStartGapMs = startGaps.Count > 0 ? Math.Round(startGaps.Average(), 2) : 0;
            }
            runList.Add(initial);
            Console.WriteLine($"run={run} elapsed={initial.ElapsedMs:F0}ms flush={initial.FlushMs:F0}ms durable={initial.DurableTotalMs:F0}ms copySpan={initial.CopySpanMs:F0}ms "
                + $"throughput={initial.ThroughputMiBps:F1}MiB/s copySpanMiBps={initial.CopySpanThroughputMiBps:F1}MiB/s "
                + $"durableMiBps={initial.DurableThroughputMiBps:F1}MiB/s "
                + $"gap={initial.MergedGapMs:F0}ms({initial.MergedGapPercent:F2}%) maxStartGap={initial.MaxFileStartGapMs:F1}ms "
                + $"maxConcurrent={initial.MaxConcurrent} ok={initial.Ok}");
        }
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine("WROTE " + output);
        return 0;
    }

    private static int CompareFrames(string[] args)
    {
        string file = Path.GetFullPath(args[1]);
        string model = Path.GetFullPath(args[2]);
        string ffmpeg = Path.GetFullPath(args[3]);
        InspectNative(file);
        using var classifier = new OnnxOrientationClassifier(model, true, line => Console.WriteLine("onnx: " + line));
        var extractor = new FastKeyframeExtractor();
        Console.WriteLine($"inprocess available={extractor.IsAvailable}");
        foreach (double fraction in new[] { 0.2, 0.5, 0.8 })
        {
            KeyframeResult fastResult = extractor.Extract(file, fraction);
            byte[] fast = fastResult.Rgb;
            double externalSeconds = 4.004 * fraction;
            byte[] external = ExtractExternalFrame(ffmpeg, file, externalSeconds);
            long diff = 0;
            for (int index = 0; index < fast.Length; index++)
                diff += Math.Abs(fast[index] - external[index]);
            OrientationPrediction fastPrediction = classifier.Predict(Normalize(fast));
            OrientationPrediction externalPrediction = classifier.Predict(Normalize(external));
            Console.WriteLine($"fraction={fraction:F1} diffMean={diff / (double)fast.Length:F2} "
                + $"fastTimestamp={fastResult.TimestampSeconds:F3}s externalTimestamp={externalSeconds:F3}s "
                + $"fast={fastPrediction.Decision}/{fastPrediction.Confidence:F3} "
                + $"external={externalPrediction.Decision}/{externalPrediction.Confidence:F3} "
                + $"fastMeanRgb={MeanRgb(fast)} externalMeanRgb={MeanRgb(external)}");
        }
        return 0;
    }

    private static unsafe void InspectNative(string file)
    {
        string? runtime = FastKeyframeExtractor.LocateRuntime();
        if (runtime is null) { Console.WriteLine("native runtime missing"); return; }
        FFmpeg.AutoGen.ffmpeg.RootPath = runtime;
        FFmpeg.AutoGen.AVFormatContext* format = null;
        int status = FFmpeg.AutoGen.ffmpeg.avformat_open_input(&format, file, null, null);
        Console.WriteLine($"native open={status} runtime={runtime}");
        if (status < 0 || format == null) return;
        try
        {
            int find = FFmpeg.AutoGen.ffmpeg.avformat_find_stream_info(format, null);
            Console.WriteLine($"native find={find} fmtStart={format->start_time} fmtDuration={format->duration}");
            for (int index = 0; index < format->nb_streams; index++)
            {
                var stream = format->streams[index];
                Console.WriteLine($"native stream[{index}] type={stream->codecpar->codec_type} start={stream->start_time} "
                    + $"duration={stream->duration} tb={stream->time_base.num}/{stream->time_base.den} nbFrames={stream->nb_frames}");
            }
        }
        finally
        {
            var probePacket = FFmpeg.AutoGen.ffmpeg.av_packet_alloc();
            int seek = FFmpeg.AutoGen.ffmpeg.av_seek_frame(format, 0, 120120, FFmpeg.AutoGen.ffmpeg.AVSEEK_FLAG_BACKWARD);
            Console.WriteLine($"native seek(120120)={seek}");
            int videoPackets = 0;
            for (int index = 0; index < 200 && videoPackets < 4; index++)
            {
                int read = FFmpeg.AutoGen.ffmpeg.av_read_frame(format, probePacket);
                if (read < 0) { Console.WriteLine($"native read={read}"); break; }
                if (probePacket->stream_index == 0)
                {
                    Console.WriteLine($"native videoPacket[{videoPackets}] pts={probePacket->pts} dts={probePacket->dts} flags={probePacket->flags}");
                    videoPackets++;
                }
                FFmpeg.AutoGen.ffmpeg.av_packet_unref(probePacket);
            }
            FFmpeg.AutoGen.ffmpeg.av_packet_free(&probePacket);
            FFmpeg.AutoGen.ffmpeg.avformat_close_input(&format);
        }
    }

    private static byte[] ExtractExternalFrame(string ffmpeg, string file, double seconds)
    {
        var start = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string argument in new[] { "-hide_banner", "-v", "error", "-nostdin", "-ss",
            seconds.ToString("0.######", CultureInfo.InvariantCulture), "-noautorotate", "-i", file,
            "-map", "0:v:0", "-an", "-sn", "-dn", "-frames:v", "1", "-vf", "scale=416:416:flags=bilinear,crop=384:384",
            "-threads", "2", "-pix_fmt", "rgb24", "-f", "rawvideo", "pipe:1" })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        byte[] rgb = new byte[3 * 384 * 384];
        process.StandardOutput.BaseStream.ReadExactly(rgb);
        string error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException(error);
        return rgb;
    }

    private static float[] Normalize(byte[] rgb)
    {
        var normalized = new float[rgb.Length];
        float[] means = { 0.485f, 0.456f, 0.406f };
        float[] deviations = { 0.229f, 0.224f, 0.225f };
        for (int pixel = 0; pixel < 384 * 384; pixel++)
            for (int channel = 0; channel < 3; channel++)
                normalized[channel * 384 * 384 + pixel] = (rgb[pixel * 3 + channel] / 255f - means[channel]) / deviations[channel];
        return normalized;
    }

    private static string MeanRgb(byte[] rgb)
    {
        double r = 0, g = 0, b = 0;
        for (int index = 0; index < rgb.Length; index += 3) { r += rgb[index]; g += rgb[index + 1]; b += rgb[index + 2]; }
        int pixels = rgb.Length / 3;
        return $"{r / pixels:F1},{g / pixels:F1},{b / pixels:F1}";
    }

    private static int BenchmarkOnnx(string[] args)
    {
        string model = Path.GetFullPath(args[1]);
        int sessions = int.Parse(args[2], CultureInfo.InvariantCulture);
        int calls = int.Parse(args[3], CultureInfo.InvariantCulture);
        string output = Path.GetFullPath(args[4]);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var logs = new List<string>();
        var createTimer = Stopwatch.StartNew();
        var classifiers = new List<OnnxOrientationClassifier>();
        for (int i = 0; i < sessions; i++)
            classifiers.Add(new OnnxOrientationClassifier(model, true, line => { lock (logs) logs.Add(line); }));
        createTimer.Stop();
        float[] input = new float[3 * 384 * 384];
        var runTimer = Stopwatch.StartNew();
        if (sessions == 1)
        {
            for (int i = 0; i < calls; i++) classifiers[0].Predict(input);
        }
        else
        {
            Parallel.For(0, calls, new ParallelOptions { MaxDegreeOfParallelism = sessions },
                i => classifiers[i % classifiers.Count].Predict(input));
        }
        runTimer.Stop();
        foreach (var classifier in classifiers) classifier.Dispose();
        var result = new
        {
            Schema = "bugbatch-a-onnx-bench-v1",
            CapturedAt = DateTimeOffset.Now,
            Model = model,
            Sessions = sessions,
            Calls = calls,
            CreateMs = Math.Round(createTimer.Elapsed.TotalMilliseconds, 2),
            RunMs = Math.Round(runTimer.Elapsed.TotalMilliseconds, 2),
            PerCallMs = Math.Round(runTimer.Elapsed.TotalMilliseconds / calls, 3),
            DirectMl = classifiers.Count > 0 && classifiers[0].UsedDirectMl,
            Adapter = classifiers.Count > 0 ? classifiers[0].AdapterName : string.Empty,
            Logs = logs.ToArray()
        };
        File.WriteAllText(output, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"sessions={sessions} create={result.CreateMs}ms run={result.RunMs}ms per={result.PerCallMs}ms directml={result.DirectMl} adapter={result.Adapter}");
        return 0;
    }

    private static async Task<int> BenchmarkScanAsync(string[] args)
    {
        if (args.Length != 8) throw new ArgumentException("参数数量不正确。");
        string root = Path.GetFullPath(args[1]);
        string model = Path.GetFullPath(args[2]);
        string ffmpeg = Path.GetFullPath(args[3]);
        string ffprobe = Path.GetFullPath(args[4]);
        int workers = int.Parse(args[5], CultureInfo.InvariantCulture);
        int runs = int.Parse(args[6], CultureInfo.InvariantCulture);
        string output = Path.GetFullPath(args[7]);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        string[] inputs = Directory.GetFiles(root).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        long totalBytes = inputs.Sum(path => new FileInfo(path).Length);
        var report = new
        {
            Schema = "bugbatch-a-accurate-scan-v1",
            CapturedAt = DateTimeOffset.Now,
            Machine = Environment.MachineName,
            ProcessorCount = Environment.ProcessorCount,
            Runtime = Environment.Version.ToString(),
            Root = root,
            InputFiles = inputs.Length,
            InputBytes = totalBytes,
            Model = model,
            ModelBytes = new FileInfo(model).Length,
            Workers = workers,
            Runs = new List<ScanRun>()
        };
        var runList = (List<ScanRun>)report.GetType().GetProperty("Runs")!.GetValue(report)!;
        for (int run = 1; run <= runs; run++)
        {
            var logs = new List<string>();
            var options = new SorterOptions
            {
                SortByOrientation = true,
                OrientationMode = 1,
                GroupMode = 1,
                Workers = workers,
                OnnxModelPath = model,
                FfmpegPath = ffmpeg,
                FfprobePath = ffprobe,
                EnableDirectMl = true
            };
            var service = new SorterService();
            var timer = Stopwatch.StartNew();
            ScanSummary summary = service.Scan(root, options, line => { lock (logs) logs.Add(line); });
            timer.Stop();
            var item = new ScanRun
            {
                Run = run,
                ElapsedMs = Math.Round(timer.Elapsed.TotalMilliseconds, 2),
                SumIdentifyMs = Math.Round(summary.Files.Sum(file => file.IdentifyMilliseconds), 2),
                SumVisualMs = Math.Round(summary.Files.Sum(file => file.VisualMilliseconds), 2),
                FramesUsed = summary.Files.Sum(file => file.FramesUsed),
                Files = summary.TotalFiles,
                Review = summary.ReviewCount,
                Errors = summary.Files.Count(file => file.Error.Length > 0),
                Categories = summary.Files.GroupBy(file => file.Category.ToString()).OrderBy(group => group.Key)
                    .ToDictionary(group => group.Key, group => group.Count()),
                FileDetails = summary.Files.Select(file => new FileDiagnostic
                {
                    Path = file.Path,
                    Bytes = file.SourceLength,
                    Category = file.Category.ToString(),
                    FramesUsed = file.FramesUsed,
                    Review = file.Review,
                    Error = file.Error,
                    IdentifyMs = Math.Round(file.IdentifyMilliseconds, 2),
                    VisualMs = Math.Round(file.VisualMilliseconds, 2)
                }).ToList(),
                AdapterLog = string.Join(" | ", logs.Where(line => line.Contains("DirectML", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("ONNX", StringComparison.OrdinalIgnoreCase) || line.Contains("回退 CPU", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("方向识别", StringComparison.Ordinal)))
            };
            runList.Add(item);
            Console.WriteLine($"run={run} elapsed={item.ElapsedMs:F0}ms visual={item.SumVisualMs:F0}ms frames={item.FramesUsed} files={item.Files} review={item.Review} errors={item.Errors}");
            foreach (FileDiagnostic detail in item.FileDetails.Where(detail => detail.Review || detail.Error.Length > 0 || detail.FramesUsed != 1))
                Console.WriteLine($"  file={Path.GetFileName(detail.Path)} bytes={detail.Bytes} category={detail.Category} frames={detail.FramesUsed} review={detail.Review} identify={detail.IdentifyMs}ms visual={detail.VisualMs}ms error={detail.Error}");
        }
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine("WROTE " + output);
        return 0;
    }
}
