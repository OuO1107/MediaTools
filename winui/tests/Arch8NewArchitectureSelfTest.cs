using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using MediaTools.Modules.Sorter;
using MediaTools.Core.Platform;
using MediaTools.Core.Settings;
using MediaTools.Services.Gpu;
using MediaTools.Services.Orientation;

internal static class Arch8NewArchitectureSelfTest
{
    private static int _assertions;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static int Main(string[] args)
    {
        string repository = FindRepository();
        string model = args.Length > 0 ? Path.GetFullPath(args[0]) : Path.Combine(repository, "winui/src/MediaTools.WinUI/Assets/Models/orientation.onnx");
        string ffmpeg = args.Length > 1 ? Path.GetFullPath(args[1]) : AiOrientationSorterEngine.ResolveTool(null, "ffmpeg.exe");
        string ffprobe = AiOrientationSorterEngine.ResolveTool(null, "ffprobe.exe");
        string git = Path.GetFullPath(Run("git", "rev-parse", "--path-format=absolute", "--git-common-dir").Trim());
        string evidence = args.Length > 2 ? Path.GetFullPath(args[2]) : Path.Combine(git, "studio-arch8-b1");
        if (!evidence.StartsWith(git + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new Exception("测试素材必须位于本仓库 .git 下。");
        evidence = Path.Combine(evidence, "e2e-" + DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(evidence);
        using var logFile = new StreamWriter(Path.Combine(evidence, "selftest.log")) { AutoFlush = true };
        void Log(string text) { Console.WriteLine(text); logFile.WriteLine(text); }
        Log("timestamp=" + DateTimeOffset.Now.ToString("o"));
        Log("evidence=" + evidence);
        string root = Path.Combine(evidence, "素材");
        Directory.CreateDirectory(root);
        string landscape = Path.Combine(root, "landscape.mp4");
        string portrait = Path.Combine(root, "portrait.mp4");
        string wrong = Path.Combine(root, "wrong-rotation.mp4");
        string square = Path.Combine(root, "square.mp4");
        string review = Path.Combine(root, "ambiguous.mp4");
        string photo = Path.Combine(root, "photo.jpg");
        string raw = Path.Combine(root, "photo.ARW");
        string font = "fontfile='C\\:/Windows/Fonts/arialbd.ttf'";
        string scene = "drawbox=x=0:y=240:w=960:h=300:color=0x203018:t=fill," +
            "drawbox=x=90:y=180:w=180:h=180:color=0xd3c5ac:t=fill," +
            "drawbox=x=135:y=140:w=90:h=40:color=0x303030:t=fill," +
            "drawbox=x=680:y=90:w=15:h=270:color=0x6b4a2d:t=fill," +
            "drawbox=x=620:y=60:w=140:h=120:color=0x1f8b2d:t=fill," +
            "drawbox=x=800:y=40:w=60:h=60:color=yellow:t=fill," +
            "drawtext=" + font + ":text='SKY  UP':fontsize=70:fontcolor=white:x=(w-tw)/2:y=25," +
            "drawtext=" + font + ":text='GROUND':fontsize=90:fontcolor=white:x=(w-tw)/2:y=400";
        Generate(ffmpeg, landscape, "color=c=0x4a9ddd:s=960x540:r=25:d=2", scene);
        Run(ffmpeg, "-nostdin", "-v", "error", "-i", landscape, "-vf", "transpose=1", "-c:v", "libx264", "-g", "10", "-pix_fmt", "yuv420p", "-n", portrait);
        Run(ffmpeg, "-nostdin", "-v", "error", "-display_rotation:v:0", "90", "-i", landscape, "-map", "0", "-c", "copy", "-n", wrong);
        Generate(ffmpeg, square, "color=c=0x4a9ddd:s=540x540:r=25:d=2", "drawtext=" + font + ":text='SQUARE':fontsize=64:fontcolor=white:x=(w-tw)/2:y=(h-th)/2");
        Generate(ffmpeg, review, "color=c=black:s=960x540:r=25:d=2", "null");
        Run(ffmpeg, "-nostdin", "-v", "error", "-i", landscape, "-frames:v", "1", "-n", photo);
        File.WriteAllBytes(raw, "RAW extension bucket fixture"u8.ToArray());
        string[] originals = Directory.GetFiles(root);
        var before = originals.ToDictionary(path => path, Hash);
        File.WriteAllText(Path.Combine(evidence, "originals-before.json"), JsonSerializer.Serialize(before, JsonOptions));
        var gpu = new GpuAccelerationService { OnnxModelPath = model };
        GpuAccelerationStatus status = gpu.Probe();
        Log($"GPU adapter={status.AdapterName}; DirectML={status.DirectMlAvailable}; D3D11={status.D3D11Available}");
        using var classifier = new OnnxOrientationClassifier(model, log: Log);
        var extractor = new FastKeyframeExtractor(ffmpegPath: ffmpeg, ffprobePath: ffprobe);
        var inferenceReadings = new List<object>();
        foreach (string path in new[] { landscape, portrait, review })
        {
            var extraction = Stopwatch.StartNew();
            KeyframeResult frame = extractor.Extract(path, .50);
            extraction.Stop();
            float[] input = AiOrientationSorterEngine.Normalize(frame);
            Check(input.Any(value => value != 0), "真实非零张量");
            var timer = Stopwatch.StartNew();
            OrientationPrediction prediction = classifier.Predict(input);
            timer.Stop();
            Log($"single-frame {Path.GetFileName(path)} backend={(prediction.UsedDirectMl ? "DirectML" : "CPU")}; probabilities=[{string.Join(',', prediction.Probabilities.Select(value => value.ToString("F6", CultureInfo.InvariantCulture)))}]; confidence={prediction.Confidence:F6}; inference_ms={timer.Elapsed.TotalMilliseconds:F2}; extraction_ms={extraction.Elapsed.TotalMilliseconds:F2}");
            inferenceReadings.Add(new { File = path, prediction, InferenceMilliseconds = timer.Elapsed.TotalMilliseconds, ExtractionMilliseconds = extraction.Elapsed.TotalMilliseconds, frame.Decoder });
            Check(prediction.UsedDirectMl, "真模型 DirectML 推理");
        }
        using (var cpu = new OnnxOrientationClassifier(model, enableDirectMl: false, log: Log))
        {
            var timer = Stopwatch.StartNew();
            OrientationPrediction cpuPrediction = cpu.Predict(AiOrientationSorterEngine.Normalize(extractor.Extract(landscape, .50)));
            Log($"CPU backend actual; confidence={cpuPrediction.Confidence:F6}; extraction_and_inference_ms={timer.Elapsed.TotalMilliseconds:F2}");
            Check(!cpuPrediction.UsedDirectMl && cpuPrediction.Decision == OrientationDecision.Horizontal, "CPU 后备路径真模型非零推理");
        }
        SortRequest Request(bool dryRun, IReadOnlyCollection<string>? onlyFiles = null) => new()
        {
            Root = root, Mode = SortMode.Accurate, DryRun = dryRun, FixWrongRotation = true,
            ModelPath = model, FfmpegPath = ffmpeg, FfprobePath = ffprobe, GroupMode = 1, OnlyFiles = onlyFiles
        };
        var service = new SorterService();
        string[] beforePaths = Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories);
        SortResult preview = service.Run(Request(true), Log);
        File.WriteAllText(Path.Combine(evidence, "dryrun.json"), JsonSerializer.Serialize(preview, JsonOptions));
        Log(preview.Message);
        foreach (MediaFile file in preview.Files)
            Log($"classified {Path.GetFileName(file.Path)} category={file.Category}; frames={file.FramesUsed}; confidence={file.AiConfidence:F6}; rotation={file.Rotation}; desired={file.DesiredRotation}; fix={file.RotationFixPlanned}; error={file.Error}");
        Check(preview.Success, "DryRun 成功");
        Check(Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories).Order().SequenceEqual(beforePaths.Order()), "DryRun 零文件写入");
        Check(preview.ManifestPath.Length == 0 && preview.Copied == 0 && preview.RotationFixedCount == 0, "DryRun 不生成清单或副本");
        Check(preview.HorizontalCount == 2 && preview.VerticalCount == 1 && preview.SquareCount == 1 && preview.ImageRawCount == 2 && preview.ReviewCount == 1, "真实五分类计数 2/1/1/2/1");
        Check(preview.Files.Single(file => file.Path == landscape).FramesUsed == 1, "0.92 智能早停真分支");
        Check(preview.Files.Single(file => file.Path == review).FramesUsed == 3, "低置信三帧投票真分支");
        Check(preview.RotationFixPlannedCount >= 1 && preview.Files.Single(file => file.Path == wrong).RotationFixPlanned, "预判错误旋转修正数");
        foreach (string path in originals) Check(Hash(path) == before[path], "DryRun 原件不变");
        SortResult result = service.Run(Request(false), Log);
        File.WriteAllText(Path.Combine(evidence, "actual.json"), JsonSerializer.Serialize(result, JsonOptions));
        Check(result.Success && result.Copied == 6 && result.ReviewCount == 1, "实际准确模式复制六份，人工项留原位");
        Check(result.RotationFixedCount == preview.RotationFixPlannedCount && result.RotationFixedFiles.Count == result.RotationFixedCount, "实际修正数和清单准确");
        MediaFile wrongFile = result.Files.Single(file => file.Path == wrong);
        string originalProbe = Run(ffprobe, "-v", "error", "-show_streams", "-of", "json", wrong);
        string correctedProbe = Run(ffprobe, "-v", "error", "-show_streams", "-of", "json", wrongFile.TargetPath);
        File.WriteAllText(Path.Combine(evidence, "wrong-before.ffprobe.json"), originalProbe);
        File.WriteAllText(Path.Combine(evidence, "wrong-copy-after.ffprobe.json"), correctedProbe);
        Check(Rotation(originalProbe) == 90 && Rotation(correctedProbe) == 0, "ffprobe 证实错误旋转 90→0");
        string sourceStreamHash = Run(ffmpeg, "-nostdin", "-v", "error", "-noautorotate", "-i", wrong, "-map", "0:v:0", "-c", "copy", "-f", "hash", "-hash", "sha256", "-").Trim();
        string copyStreamHash = Run(ffmpeg, "-nostdin", "-v", "error", "-noautorotate", "-i", wrongFile.TargetPath, "-map", "0:v:0", "-c", "copy", "-f", "hash", "-hash", "sha256", "-").Trim();
        Log("source_encoded_stream=" + sourceStreamHash);
        Log("copy_encoded_stream=" + copyStreamHash);
        Check(sourceStreamHash == copyStreamHash, "编码流 SHA-256 一致，无重编码");
        Check(File.Exists(review) && result.Files.Single(file => file.Path == review).TargetPath.Length == 0, "低置信不移动不复制");
        foreach (string path in originals) Check(Hash(path) == before[path], "整理后全部原件 SHA-256 不变");
        var targetHashes = result.Files.Where(file => file.TargetPath.Length > 0).ToDictionary(file => file.TargetPath, file => Hash(file.TargetPath));
        SortResult collision = service.Run(Request(false), Log);
        Check(!collision.Success && collision.Copied == 0, "同名冲突不覆盖");
        foreach (var pair in targetHashes) Check(Hash(pair.Key) == pair.Value, "冲突后副本字节不变");
        Check(File.Exists(result.ManifestPath), "可撤销清单落盘");
        File.Copy(result.ManifestPath, Path.Combine(evidence, "manifest-before-undo.json"));
        string tamper = wrongFile.TargetPath;
        byte[] correctBytes = File.ReadAllBytes(tamper);
        File.WriteAllBytes(tamper, "tampered target"u8.ToArray());
        SortUndoResult blocked = new SortUndoService().Undo(result.ManifestPath, Log, null);
        Check(!blocked.Success && targetHashes.Keys.All(File.Exists), "篡改修正副本时撤销预检拒绝，无其他副本删除");
        File.WriteAllBytes(tamper, correctBytes);
        SortUndoResult undone = new SortUndoService().Undo(result.ManifestPath, Log, null);
        Check(undone.Success && targetHashes.Keys.All(path => !File.Exists(path)), "按清单安全撤销全部分类副本");
        Check(new SortUndoService().Undo(result.ManifestPath, Log, null).Success, "重复撤销幂等");
        var after = originals.ToDictionary(path => path, Hash);
        Check(after.All(pair => before[pair.Key] == pair.Value), "撤销后原件 100% 字节一致");
        File.WriteAllText(Path.Combine(evidence, "originals-after.json"), JsonSerializer.Serialize(after, JsonOptions));
        SortResult empty = service.Run(Request(false, Array.Empty<string>()), Log);
        Check(empty.Success && empty.Files.Count == 0 && empty.ManifestPath.Length == 0, "空 OnlyFiles 不退化全量");
        using (var direct = new AiOrientationSorterEngine(model, ffmpeg, ffprobe, log: Log))
        {
            SortResult imageCopy = direct.Run(root, new[] { new MediaFile
            {
                Path = photo, IsVideo = false, Group = "素材", GroupFolder = root, RelativePath = "photo.jpg"
            } });
            Check(imageCopy.Success && imageCopy.Copied == 1, "引擎直接入口复制图片");
            using var manifest = JsonDocument.Parse(File.ReadAllText(imageCopy.ManifestPath));
            Check(manifest.RootElement.GetProperty("SchemaVersion").GetInt32() == 1, "未修正副本保留旧版清单");
            Check(new SortUndoService().Undo(imageCopy.ManifestPath, Log, null).Success, "旧版清单安全撤销兼容");
        }
        string fastRoot = Path.Combine(evidence, "快速模式");
        Directory.CreateDirectory(fastRoot);
        string fastSource = Path.Combine(fastRoot, "sample.jpg");
        File.Copy(photo, fastSource);
        SortResult fastPreview = service.Run(new SortRequest { Root = fastRoot, Mode = SortMode.Fast, DryRun = true }, Log);
        Check(File.Exists(fastSource) && fastPreview.Copied == 0, "快速预览保留原文件");
        SortResult fast = service.Run(fastRoot, new SorterOptions(), null, new ToolStatus(), null, Log, null);
        Check(fast.Success && fast.Copied == 1 && !File.Exists(fastSource)
            && File.Exists(Path.Combine(fastRoot, "快速模式jpg", "sample.jpg")) && fast.ManifestPath.Length == 0, "旧公开签名快速模式仍按后缀移动，不改变撤销口径");
        string modelHash = Hash(model);
        Check(modelHash == "cffe911c1dff47fbfbbd90110aaab9c07134645c460d35b3ae8832079bea91ba", "官方模型 SHA-256");
        File.WriteAllText(Path.Combine(evidence, "summary.json"), JsonSerializer.Serialize(new
        {
            Timestamp = DateTimeOffset.Now, Assertions = _assertions, Outcome = "passed", ModelHash = modelHash,
            ModelBytes = new FileInfo(model).Length, Gpu = status, AdapterName = classifier.AdapterName,
            DirectMlDeviceId = classifier.DirectMlDeviceId, Inference = inferenceReadings,
            preview.HorizontalCount, preview.VerticalCount, preview.SquareCount, preview.ImageRawCount, preview.ReviewCount,
            result.Copied, result.RotationFixedCount, result.RotationFixedFiles, result.ManifestPath,
            OriginalHashesMatch = true, OriginalCount = originals.Length, SourceStream = sourceStreamHash, CopyStream = copyStreamHash
        }, JsonOptions));
        Log($"PASS assertions={_assertions}; originals={originals.Length}/{originals.Length}; timestamp={DateTimeOffset.Now:o}");
        return 0;
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new Exception("断言失败：" + description);
        _assertions++;
    }

    private static void Generate(string ffmpeg, string output, string source, string filter)
        => Run(ffmpeg, "-nostdin", "-v", "error", "-f", "lavfi", "-i", source, "-vf", filter,
            "-c:v", "libx264", "-g", "10", "-pix_fmt", "yuv420p", "-n", output);

    private static string Run(string executable, params string[] arguments)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new Exception("进程启动失败：" + executable);
        var stderr = process.StandardError.ReadToEndAsync();
        string stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new Exception($"{executable} exit={process.ExitCode}: {stderr.GetAwaiter().GetResult()}");
        return stdout;
    }

    private static int Rotation(string json)
    {
        using var document = JsonDocument.Parse(json);
        JsonElement stream = document.RootElement.GetProperty("streams")[0];
        if (stream.TryGetProperty("side_data_list", out var side))
            foreach (JsonElement value in side.EnumerateArray())
                if (value.TryGetProperty("rotation", out var rotation)) return (rotation.GetInt32() % 360 + 360) % 360;
        return 0;
    }

    private static string Hash(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
    }

    private static string FindRepository()
    {
        for (string? directory = AppContext.BaseDirectory; directory is not null; directory = Path.GetDirectoryName(directory))
            if (File.Exists(Path.Combine(directory, "winui/MediaTools.WinUI.sln"))) return directory;
        throw new Exception("找不到仓库根目录。");
    }
}
