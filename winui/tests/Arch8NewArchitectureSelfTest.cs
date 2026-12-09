using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Numerics;
using System.Text;
using MediaTools.Modules.Sorter;
using MediaTools.Modules.Sorter.Probing;
using MediaTools.Core.Platform;
using MediaTools.Core.Settings;
using MediaTools.Services.Gpu;
using MediaTools.Services.Orientation;
using MediaTools.Services.Lut;
using MediaTools.Services.Ingest;
using MediaTools.WinUI.Ingest;
using System.Threading;
using System.Threading.Tasks;

internal static class Arch8NewArchitectureSelfTest
{
    private static int _assertions;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static int Main(string[] args)
    {
        string repository = FindRepository();
        if (args.Length > 0 && args[0] == "--b3")
        {
            RunB3(ffmpeg: null).GetAwaiter().GetResult();
            return 0;
        }
        if (args.Length > 0 && args[0] == "--b2")
        {
            RunB2(repository, args.Length > 1 ? args[1] : null);
            return 0;
        }
        string model = args.Length > 0 ? Path.GetFullPath(args[0]) : Path.Combine(repository, "winui/src/MediaTools.WinUI/Assets/Models/orientation.onnx");
        string ffmpeg = args.Length > 1 ? Path.GetFullPath(args[1]) : AiOrientationSorterEngine.ResolveTool(null, "ffmpeg.exe");
        string ffprobe = AiOrientationSorterEngine.ResolveTool(null, "ffprobe.exe");
        string git = Path.GetFullPath(Run("git", "rev-parse", "--path-format=absolute", "--git-common-dir").Trim());
        string evidence = args.Length > 2 ? Path.GetFullPath(args[2]) : Path.Combine(git, "studio-arch8-b1");
        if (!evidence.StartsWith(git + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new Exception("测试素材必须位于本仓库 .git 下。");
        evidence = Path.Combine(evidence, "e2e-" + DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(evidence);
        UseEvidenceStateRoot(evidence);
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
        var extractor = new FastKeyframeExtractor(log: Log, ffmpegPath: ffmpeg, ffprobePath: ffprobe);
        Check(extractor.IsAvailable && Path.GetFullPath(extractor.RuntimeDirectory!) == Path.Combine(AppContext.BaseDirectory, "ffmpeg-shared"), "应用输出目录 shared 运行库真实加载");
        Check(AiOrientationSorterEngine.DesiredRotation(960, 540, 90, MediaOrientation.Horizontal) == 0, "横像素横画面→0");
        Check(AiOrientationSorterEngine.DesiredRotation(960, 540, 0, MediaOrientation.Vertical) == 90, "横像素竖画面→90");
        Check(AiOrientationSorterEngine.DesiredRotation(540, 960, 90, MediaOrientation.Vertical) == 0, "竖像素竖画面→0");
        Check(AiOrientationSorterEngine.DesiredRotation(540, 960, 0, MediaOrientation.Horizontal) == 90, "竖像素横画面→90");
        var inferenceReadings = new List<object>();
        foreach (string path in new[] { landscape, portrait, review })
        {
            var extraction = Stopwatch.StartNew();
            KeyframeResult frame = extractor.Extract(path, .50);
            extraction.Stop();
            Check(frame.Decoder.StartsWith("FFmpeg.AutoGen", StringComparison.Ordinal), "进程内 FFmpeg.AutoGen 抽帧真实生效");
            float[] input = AiOrientationSorterEngine.Normalize(frame);
            Check(input.Any(value => value != 0), "真实非零张量");
            var timer = Stopwatch.StartNew();
            OrientationPrediction prediction = classifier.Predict(input);
            timer.Stop();
            Log($"single-frame {Path.GetFileName(path)} backend={(prediction.UsedDirectMl ? "DirectML" : "CPU")}; probabilities=[{string.Join(',', prediction.Probabilities.Select(value => value.ToString("F6", CultureInfo.InvariantCulture)))}]; confidence={prediction.Confidence:F6}; inference_ms={timer.Elapsed.TotalMilliseconds:F2}; extraction_ms={extraction.Elapsed.TotalMilliseconds:F2}");
            inferenceReadings.Add(new { File = path, prediction, InferenceMilliseconds = timer.Elapsed.TotalMilliseconds, ExtractionMilliseconds = extraction.Elapsed.TotalMilliseconds, frame.Decoder });
            Check(prediction.UsedDirectMl, "真模型 DirectML 推理");
        }
        KeyframeResult plainFrame = extractor.Extract(landscape, .50);
        Check(plainFrame.Rgb.SequenceEqual(extractor.Extract(landscape, .50, applySlog: false).Rgb), "普通视频默认关闭 S-Log");
        byte[] lookup = extractor.CreateSLogLookupTable();
        KeyframeResult slogFrame = extractor.Extract(landscape, .50, applySlog: true);
        Check(slogFrame.Rgb.SequenceEqual(plainFrame.Rgb.Select(value => lookup[value]))
            && !slogFrame.Rgb.SequenceEqual(plainFrame.Rgb), "显式 S-Log 开关才应用 1D LUT");
        string fullRange = Path.Combine(evidence, "full-range-mjpeg.avi");
        Run(ffmpeg, "-nostdin", "-v", "error", "-i", landscape, "-c:v", "mjpeg", "-pix_fmt", "yuvj420p", "-n", fullRange);
        KeyframeResult fullRangeFrame = extractor.Extract(fullRange, .80);
        Check(fullRangeFrame.Decoder.StartsWith("FFmpeg.AutoGen", StringComparison.Ordinal)
            && fullRangeFrame.Rgb.Length == 384 * 384 * 3 && fullRangeFrame.Rgb.Any(value => value != 0), "YUVJ420P 全范围帧进程内缩放成功");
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
        Check(preview.RotationFixPlannedCount == 1, "仅错误旋转文件需要修正");
        Check(!preview.Files.Single(file => file.Path == portrait).RotationFixPlanned, "正立竖片不计划修正");
        Check(preview.Files.Single(file => file.Path == wrong).RotationFixPlanned, "错误旋转明确计划修正");
        Check(preview.Files.Single(file => file.Path == wrong).Rotation == 90, "容器头旋转方向与 ffprobe 一致");
        using (var headerOnly = new AiOrientationSorterEngine(model, ffmpeg, model, log: Log))
        {
            SortResult headerPreview = headerOnly.Run(root, new[] { new MediaFile
            {
                Path = landscape, IsVideo = true, Group = "素材", GroupFolder = root, RelativePath = "landscape.mp4"
            } }, dryRun: true);
            Check(headerPreview.Success && headerPreview.HorizontalCount == 1, "ffprobe 配置为不可执行文件时常规容器仍在进程内完成识别");
        }
        foreach (string path in originals) Check(Hash(path) == before[path], "DryRun 原件不变");
        SortResult result = service.Run(Request(false), Log);
        File.WriteAllText(Path.Combine(evidence, "actual.json"), JsonSerializer.Serialize(result, JsonOptions));
        Check(result.Success && result.Copied == 6 && result.ReviewCount == 1, "实际准确模式复制六份，人工项留原位");
        Check(result.RotationFixedCount == preview.RotationFixPlannedCount && result.RotationFixedFiles.Count == result.RotationFixedCount, "实际修正数和清单准确");
        MediaFile wrongFile = result.Files.Single(file => file.Path == wrong);
        Check(wrongFile.RotationFixPlanned && result.RotationFixedFiles.Contains(wrongFile.TargetPath), "错误旋转副本列入实际修正清单");
        MediaFile portraitFile = result.Files.Single(file => file.Path == portrait);
        Check(!portraitFile.RotationFixPlanned && !result.RotationFixedFiles.Contains(portraitFile.TargetPath)
            && Hash(portraitFile.TargetPath) == before[portrait], "正立竖片未修正且副本字节一致");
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
            // 定版命名：图片只按小写后缀一夹到底，不再套“图片RAW/后缀”两层。
            Check(File.Exists(Path.Combine(root, "素材jpg", "photo.jpg")), "图片归类夹 = 批次名 + 小写后缀");
            Check(!Directory.Exists(Path.Combine(root, "图片RAW")), "绝不创建 图片RAW 夹");
            using var manifest = JsonDocument.Parse(File.ReadAllText(imageCopy.ManifestPath));
            Check(manifest.RootElement.GetProperty("SchemaVersion").GetInt32() == 3, "清单升到 v3 并带 RootKey");
            Check(manifest.RootElement.GetProperty("RootKey").GetString() == SorterStatePaths.RootKey(root), "清单 RootKey 与素材根一致");
            Check(Path.GetFullPath(imageCopy.ManifestPath).StartsWith(
                Path.GetFullPath(SorterStatePaths.ForRoot(root)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
                "清理单落在 sorter-state，不在素材根");
            Check(!Directory.EnumerateDirectories(root).Any(name => Path.GetFileName(name).StartsWith("_")),
                "素材根内 0 个 _xxx 内部夹");
            Check(new SortUndoService().Undo(imageCopy.ManifestPath, Log, null).Success, "v3 清单安全撤销兼容");
            Check(!File.Exists(Path.Combine(root, "素材jpg", "photo.jpg")), "撤销删净图片副本");
        }

        // ---------------- 快速模式：容器元数据判横/竖/方 + 定版命名 + 原件不动 + 可撤销 ----------------
        string fastRoot = Path.Combine(evidence, "快速模式", "261207");
        Directory.CreateDirectory(fastRoot);
        string fastLandscape = Path.Combine(fastRoot, "landscape.mp4");
        string fastPortrait = Path.Combine(fastRoot, "portrait.mp4");
        string fastSquare = Path.Combine(fastRoot, "square.mp4");
        string fastJpg = Path.Combine(fastRoot, "photo.jpg");
        File.Copy(landscape, fastLandscape);
        File.Copy(portrait, fastPortrait);
        File.Copy(square, fastSquare);
        File.Copy(photo, fastJpg);
        File.WriteAllBytes(Path.Combine(fastRoot, "photo.ARW"), "快速模式 RAW 夹具"u8.ToArray());
        string[] fastOriginals = Directory.GetFiles(fastRoot);
        var fastBefore = fastOriginals.ToDictionary(path => path, Hash);

        // 纯托管容器头先兜住最常见的三类容器（这也是“没装 ffprobe 也能分横竖方”的底气）。
        Check(ContainerHeaderProbe.TryProbe(fastLandscape, out var headerProbe) && headerProbe.Ok
            && headerProbe.Width == 960 && headerProbe.Height == 540, "快速模式容器头读出横版像素尺寸");
        Check(ContainerHeaderProbe.TryProbe(fastPortrait, out var portraitProbe) && portraitProbe.Ok
            && portraitProbe.Width == 540 && portraitProbe.Height == 960, "快速模式容器头读出竖版像素尺寸");

        // ffprobe 指向不存在的文件：证明快速模式压根不依赖外部 ffprobe.exe。
        var fastOptionsProbe = new SortRequest
        {
            Root = fastRoot, Mode = SortMode.Fast, DryRun = true, GroupMode = 1,
            FfprobePath = Path.Combine(evidence, "no-such-ffprobe.exe"),
            FfmpegPath = Path.Combine(evidence, "no-such-ffmpeg.exe")
        };
        SortResult fastPreview = service.Run(fastOptionsProbe, Log);
        Check(fastPreview.Copied == 0 && fastOriginals.All(File.Exists), "快速预览不写副本、不动原件");
        Check(fastPreview.HorizontalCount == 1 && fastPreview.VerticalCount == 1 && fastPreview.SquareCount == 1
            && fastPreview.ImageRawCount == 2 && fastPreview.ReviewCount == 0,
            "无 ffprobe 时快速模式仍分出 横1/竖1/方1/图片2");
        Check(fastOriginals.All(path => Hash(path) == fastBefore[path]), "快速预览后原件字节不变");

        SortResult fast = service.Run(fastRoot, new SorterOptions { GroupMode = 1 }, null, new ToolStatus(), null, Log, null);
        Check(fast.Success && fast.Copied == 5, "快速模式写入 5 份分类副本");
        Check(File.Exists(Path.Combine(fastRoot, "261207横版素材", "landscape.mp4")), "261207横版素材");
        Check(File.Exists(Path.Combine(fastRoot, "261207竖版素材", "portrait.mp4")), "261207竖版素材");
        Check(File.Exists(Path.Combine(fastRoot, "261207方版素材", "square.mp4")), "261207方版素材");
        Check(File.Exists(Path.Combine(fastRoot, "261207jpg", "photo.jpg")), "261207jpg");
        Check(File.Exists(Path.Combine(fastRoot, "261207arw", "photo.ARW")), "261207arw");
        Check(fastOriginals.All(path => File.Exists(path) && Hash(path) == fastBefore[path]), "快速模式原件 100% 原位不动");
        Check(!Directory.EnumerateDirectories(fastRoot, "*", SearchOption.AllDirectories)
                .Any(dir => Path.GetFileName(dir).StartsWith('_')), "快速模式素材目录内 0 个 _xxx 内部夹");
        Check(!Directory.EnumerateDirectories(fastRoot, "*", SearchOption.AllDirectories)
                .Any(dir => Path.GetFileName(dir) == "图片RAW"), "快速模式 0 个 图片RAW");
        Check(!Directory.EnumerateDirectories(fastRoot).Any(dir => Path.GetFileName(dir).Contains(' ')),
            "归类夹名不含空格");
        Check(fast.ManifestPath.Length > 0 && File.Exists(fast.ManifestPath)
            && Path.GetFullPath(fast.ManifestPath).StartsWith(
                Path.GetFullPath(SorterStatePaths.ForRoot(fastRoot)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
            "快速模式清单落在 sorter-state 并可撤销");
        SortUndoResult fastUndo = new SortUndoService().Undo(fast.ManifestPath, Log, null);
        Check(fastUndo.Success && fastUndo.RestoredCount == 0, "快速模式一键撤销成功");
        Check(Directory.GetFiles(fastRoot, "*", SearchOption.AllDirectories).All(path => fastBefore.ContainsKey(path)),
            "快速模式撤销删净全部副本");
        Check(fastOriginals.All(path => File.Exists(path) && Hash(path) == fastBefore[path]), "快速模式撤销后原件 100% 一致");

        // “261207 - 副本”这类资源管理器重名尾巴必须被剥掉，归类夹仍然叫 261207横版素材。
        string dirtyRoot = Path.Combine(evidence, "快速模式副本", "261207 - 副本");
        Directory.CreateDirectory(dirtyRoot);
        File.Copy(landscape, Path.Combine(dirtyRoot, "landscape.mp4"));
        File.Copy(photo, Path.Combine(dirtyRoot, "photo.jpg"));
        SortResult dirty = service.Run(dirtyRoot, new SorterOptions { GroupMode = 1 }, null, new ToolStatus(), null, Log, null);
        Check(dirty.Success && dirty.Copied == 2, "脏批次名也能整理");
        Check(Directory.Exists(Path.Combine(dirtyRoot, "261207横版素材")) && Directory.Exists(Path.Combine(dirtyRoot, "261207jpg")),
            "批次名 - 副本 被剥掉，归类夹仍是 261207横版素材 / 261207jpg");
        Check(!Directory.EnumerateDirectories(dirtyRoot).Any(dir => Path.GetFileName(dir).Contains("副本")),
            "归类夹名绝不带 - 副本");

        // ---------------- 旧版三个内部夹：预览不动，正式整理一次性搬出素材根 ----------------
        string legacyRoot = Path.Combine(evidence, "旧版内部夹", "261207");
        Directory.CreateDirectory(Path.Combine(legacyRoot, "_orientation_sort_reports"));
        File.WriteAllText(Path.Combine(legacyRoot, "_orientation_sort_reports", "old-report.csv"), "legacy-report");
        Directory.CreateDirectory(Path.Combine(legacyRoot, "_extension_sort_results"));
        File.WriteAllText(Path.Combine(legacyRoot, "_extension_sort_results", "results-old.json"), "{}");
        Directory.CreateDirectory(Path.Combine(legacyRoot, "_orientation_sort_batches", "20260101-000000-" + new string('a', 32)));
        File.Copy(photo, Path.Combine(legacyRoot, "a.jpg"));
        service.Run(new SortRequest { Root = legacyRoot, Mode = SortMode.Fast, DryRun = true, GroupMode = 1 }, Log);
        Check(Directory.Exists(Path.Combine(legacyRoot, "_orientation_sort_reports")),
            "预览不迁移、不移动任何旧内部夹");
        SortResult legacy = service.Run(legacyRoot, new SorterOptions { GroupMode = 1 }, null, new ToolStatus(), null, Log, null);
        Check(legacy.Success && legacy.Copied == 1, "带旧内部夹的批次仍能正常整理");
        Check(!SorterStatePaths.LegacyFolders.Any(name => Directory.Exists(Path.Combine(legacyRoot, name))),
            "正式整理把三个旧内部夹全部搬出素材根");
        Check(File.Exists(Path.Combine(SorterStatePaths.Reports(legacyRoot), "old-report.csv"))
            && File.Exists(Path.Combine(SorterStatePaths.Locations(legacyRoot), "results-old.json"))
            && Directory.Exists(Path.Combine(SorterStatePaths.Batches(legacyRoot),
                "20260101-000000-" + new string('a', 32))),
            "旧报告/位置记录/批次清单完整迁入 sorter-state（内容不改写）");

        // ---------------- 准确模式缺模型：必须给明确人话原因，不许默默吞成 89 个待确认 ----------------
        string brokenRoot = Path.Combine(evidence, "缺模型素材");
        Directory.CreateDirectory(brokenRoot);
        File.Copy(landscape, Path.Combine(brokenRoot, "landscape.mp4"));
        File.Copy(photo, Path.Combine(brokenRoot, "photo.jpg"));
        using (var missing = new AiOrientationSorterEngine(Path.Combine(evidence, "no-such-model.onnx"), ffmpeg, null, log: Log))
        {
            AiOrientationSorterEngine.EnvironmentReport report = missing.CheckEnvironment();
            Check(!report.Ready && report.Message.Contains("orientation.onnx") && report.Message.Contains("快速模式"),
                "缺模型的环境预检给出可执行的人话原因");
            SortResult broken = missing.Run(brokenRoot, new[]
            {
                new MediaFile { Path = Path.Combine(brokenRoot, "landscape.mp4"), IsVideo = true, Group = "缺模型素材", GroupFolder = brokenRoot, RelativePath = "landscape.mp4" },
                new MediaFile { Path = Path.Combine(brokenRoot, "photo.jpg"), IsVideo = false, Group = "缺模型素材", GroupFolder = brokenRoot, RelativePath = "photo.jpg" }
            }, dryRun: true);
            Check(!broken.Success && broken.Copied == 0, "缺模型时不复制任何文件");
            Check(broken.Message.Contains("未找到 AI 方向模型"), "缺模型的首行原因直接说明缺什么");
            Check(broken.ReviewCount == 1 && broken.ImageRawCount == 1, "缺模型仍照实统计图片 1 / 待确认 1");
            Check(broken.Files.Single(file => file.IsVideo).ProbeSource == "environment-missing"
                && broken.Files.Single(file => file.IsVideo).Category == MediaOrientation.Review,
                "视频条目按环境缺失标记为待确认，原因集中在首屏一条");
        }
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
        int b1Assertions = _assertions;
        // 返工线 3 新增：定版命名 / 快速模式按容器元数据 / 0 个 _xxx 内部夹 / 0 个 图片RAW /
        // 快速模式可撤销 / 旧内部夹迁移 / 缺模型给出人话原因，故基线从 69 提到 104。
        if (b1Assertions != 104) throw new Exception("B1 基线断言数量变化。");
        RunB2(repository, args.Length > 3 ? args[3] : null);
        int b2Assertions = _assertions - b1Assertions;
        if (b2Assertions != 38) throw new Exception("B2 基线断言数量变化。");
        RunB3(ffmpeg).GetAwaiter().GetResult();
        Log($"PASS B1={b1Assertions}; B2={b2Assertions}; B3={_assertions - b1Assertions - b2Assertions}; total={_assertions}; timestamp={DateTimeOffset.Now:o}");
        return 0;
    }

    private static async Task RunB3(string? ffmpeg)
    {
        ffmpeg ??= AiOrientationSorterEngine.ResolveTool(null, "ffmpeg.exe");
        string git = Path.GetFullPath(Run("git", "rev-parse", "--path-format=absolute", "--git-common-dir").Trim());
        string evidence = Path.Combine(git, "studio-arch8-b3", "e2e-" + DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(evidence);
        UseEvidenceStateRoot(evidence);
        using var log = new StreamWriter(Path.Combine(evidence, "selftest.log")) { AutoFlush = true };
        int beforeAssertions = _assertions;
        void Assert(bool condition, string message)
        {
            Check(condition, message);
            string line = $"PASS B3 {_assertions - beforeAssertions}: {message}";
            Console.WriteLine(line);
            log.WriteLine(line);
        }
        void Save(string name, object value) => File.WriteAllText(Path.Combine(evidence, name), JsonSerializer.Serialize(value, JsonOptions));
        string source = Path.Combine(evidence, "源卡");
        string destination = Path.Combine(evidence, "落盘");
        Directory.CreateDirectory(source);
        foreach (var item in new[] { ("DCIM/a.ARW", 120001), ("PRIVATE/b.MP4", 230003), ("DCIM/c.JPG", 330007), ("PRIVATE/d.XML", 17011) })
        {
            string path = Path.Combine(source, item.Item1);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            byte[] bytes = new byte[item.Item2];
            new Random(item.Item2).NextBytes(bytes);
            File.WriteAllBytes(path, bytes);
        }
        // 快速模式已改成“按容器元数据判方向”：随机字节的假 mp4 会被正确地留在原地待确认，
        // 于是“媒体已整理到最终位置”这条断言会失去意义。这里换成一段真实可解析的 mp4，
        // 让收卡台仍然验证“整理后最终落点 ≠ 纯拷落点”这条链路。
        // 用 -y 覆盖刚写的占位字节（-n 时 ffmpeg 只打印“已存在”却返回 0，坑过一次）。
        Run(ffmpeg, "-nostdin", "-v", "error", "-f", "lavfi", "-i", "color=c=0x2f6fb2:s=320x240:r=25:d=1",
            "-c:v", "libx264", "-g", "5", "-pix_fmt", "yuv420p", "-y", Path.Combine(source, "PRIVATE/b.MP4"));
        foreach (string path in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            File.SetAttributes(path, FileAttributes.ReadOnly);
        var before = Directory.GetFiles(source, "*", SearchOption.AllDirectories).ToDictionary(path => path, Hash);
        var sourceTimes = before.Keys.ToDictionary(path => path, File.GetLastWriteTimeUtc);
        Save("source-before.json", before);
        var progress = new List<IngestProgress>();
        int sourceOpens = 0;
        var service = new CardIngestService(destination, readSourceIdentity: _ => "synthetic-card-b3",
            openReadStream: path =>
            {
                Interlocked.Increment(ref sourceOpens);
                return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1048576, FileOptions.Asynchronous | FileOptions.SequentialScan);
            }, dataDirectory: Path.Combine(evidence, "app-data"));
        IngestSession session = await service.StartAsync(source, destination, progress.Add, CancellationToken.None,
            destination, new IngestOptions(CopyXml: true, CopyAndSort: true));
        Assert(session.AllCopied && session.Files.Count == 4, "阶段一真实纯拷全部四文件");
        Assert(sourceOpens == 4 && session.Files.All(file => file.SourceSha256.Length == 0), "纯拷每源只读一次且没有预填哈希");
        Assert(!session.AllVerified && session.VerificationState == IngestVerificationState.NotStarted, "纯拷完成不冒充校验通过");
        Assert(!IngestResultPresentation.IsSuccessful(session), "尚未执行哈希时页面成功判定必须拒绝通过");
        var tasks = new IngestTaskCoordinator();
        await new IngestBatchProcessor(service, tasks).CompleteAsync(session, new SorterOptions(), progress.Add, CancellationToken.None);
        Assert(session.AllVerified && session.VerificationState == IngestVerificationState.Passed,
            "阶段二整理后 SHA-256 真通过（状态 " + session.VerificationState
            + "；投影错误：" + session.SortProjectionError + "；清单错误：" + session.ManifestError + "）");
        Assert(session.SortProjectionError.Length == 0 && session.ManifestError.Length == 0, "整理最终落点和清单可确认");
        Assert(session.Files.Where(file => Path.GetExtension(file.Source) != ".XML")
            .All(file => file.SortHandled && file.FinalPaths.Any(path =>
                !string.Equals(path, file.CopyDestination, StringComparison.OrdinalIgnoreCase))),
            "媒体已按定版命名写入分类副本，原件仍在原位");
        Assert(session.Files.Any(file => file.FinalPaths.Any(path =>
                Path.GetFileName(Path.GetDirectoryName(path)!) == "落盘横版素材")),
            "快速模式视频落点夹名 = 批次名 + 横版素材");
        Assert(session.Files.Single(file => Path.GetExtension(file.Source) == ".XML").Destination == Path.Combine(destination, "d.XML"), "XML 附件按选项保留");
        foreach (IngestFile file in session.Files)
        {
            Assert(file.FinalPaths.Count > 0 && file.FinalPaths.All(path => Hash(path) == before[file.Source]), "所有最终落点逐一匹配源 SHA-256：" + file.RelativePath);
            Assert(file.State == IngestState.Verified && file.SourceSha256.Length == 64 && file.SourceSha256 == file.DestinationSha256, "生产逐项状态有真实一致哈希：" + file.RelativePath);
        }
        Assert(before.All(pair => Hash(pair.Key) == pair.Value), "正常两阶段源卡零修改");
        Save("normal.json", session);
        IngestSession loaded = await service.LoadManifestAsync(session.ManifestPaths.Single());
        Assert(loaded.AllVerified && loaded.Files.Count == 4, "新版 SHA-256 清单可重开");
        IngestFile bad = session.Files.Single(file => Path.GetExtension(file.Source) == ".ARW");
        string badPath = bad.FinalPaths.First();
        Sha256VerificationResult leaseResult;
        await using (FileStream sourceLease = File.OpenRead(bad.Source))
            leaseResult = await Sha256IngestVerifier.VerifyAsync(sourceLease, bad.Source, badPath);
        Assert(leaseResult.Passed, "生产复用显式只读源流进行真实哈希核验");
        var healthy = session.Files.SelectMany(file => file.FinalPaths).Where(path => path != badPath)
            .ToDictionary(path => path, path => new { Hash = Hash(path), Written = File.GetLastWriteTimeUtc(path) });
        using (var stream = new FileStream(badPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            stream.Position = stream.Length / 2;
            int value = stream.ReadByte();
            stream.Position--;
            stream.WriteByte((byte)(value ^ 0x5a));
            stream.Flush(true);
        }
        string corruptHash = Hash(badPath);
        Assert(corruptHash != before[bad.Source] && new FileInfo(badPath).Length == new FileInfo(bad.Source).Length, "真实篡改单字节且长度完全相同");
        await service.VerifyAsync(session, progress.Add, CancellationToken.None);
        Assert(bad.State == IngestState.Corrupt && bad.CanRetry && bad.Destination == badPath, "重验此前通过的副本明确检出坏项");
        Assert(!session.AllVerified && session.VerificationState == IngestVerificationState.Failed && session.VerificationError.Length > 0, "单坏项阻止整批通过");
        Assert(session.Files.Count(file => file.State == IngestState.Corrupt) == 1, "只标记真实坏项");
        Save("tampered.json", session);
        int beforeRetry = sourceOpens;
        await service.RetryAsync(session, bad, progress.Add, CancellationToken.None);
        Assert(sourceOpens == beforeRetry + 1 && bad.State == IngestState.Copied, "单坏项只重读重拷一个源文件");
        Assert(File.Exists(bad.CorruptBackup) && Hash(bad.CorruptBackup) == corruptHash, "坏副本完整留存备份");
        Assert(bad.Destination == badPath && Hash(badPath) == before[bad.Source], "重拷准确回到原最终位置");
        Assert(!session.AllVerified, "重拷完成必须等待复验");
        await tasks.VerifyAsync(service, session, progress.Add, CancellationToken.None);
        Assert(session.AllVerified && session.VerificationState == IngestVerificationState.Passed, "单坏项重拷后真实复验通过");
        Assert(healthy.All(pair => File.Exists(pair.Key) && Hash(pair.Key) == pair.Value.Hash && File.GetLastWriteTimeUtc(pair.Key) == pair.Value.Written), "其他完好最终文件哈希和修改时间均不变");
        Assert((await service.LoadLatestAsync())!.AllVerified, "修复结果持久化后重开仍一致");
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            bool refused = false;
            try { await service.VerifyAsync(session, progress.Add, cancelled.Token); }
            catch (OperationCanceledException) { refused = true; }
            Assert(refused, "预取消令牌拒绝开始校验");
        }
        string conflictDestination = Path.Combine(evidence, "冲突落盘");
        Directory.CreateDirectory(conflictDestination);
        string conflict = Path.Combine(conflictDestination, Path.GetFileName(bad.Source));
        File.WriteAllText(conflict, "existing-target-must-stay");
        string conflictHash = Hash(conflict);
        IngestSession blocked = await service.StartAsync(source, conflictDestination, progress.Add, CancellationToken.None,
            conflictDestination, new IngestOptions(true, false));
        IngestFile blockedFile = blocked.Files.Single(file => file.Source == bad.Source);
        Assert(blockedFile.State == IngestState.Conflict && !blocked.AllVerified, "同名目标明确冲突且不通过");
        await service.RetryAsync(blocked, blockedFile, progress.Add, CancellationToken.None);
        Assert(blockedFile.State == IngestState.Conflict && Hash(conflict) == conflictHash, "冲突单项重试仍拒绝静默覆盖");
        string xmlPath = session.Files.Single(file => Path.GetExtension(file.Source) == ".XML").Destination;
        File.Delete(xmlPath);
        await service.VerifyAsync(session, progress.Add, CancellationToken.None);
        Assert(session.VerificationState == IngestVerificationState.Failed && session.Files.Single(file => file.Destination == xmlPath).State == IngestState.Corrupt, "缺失副本必须明确失败");
        await service.RetryAsync(session, session.Files.Single(file => file.Destination == xmlPath), progress.Add, CancellationToken.None);
        await service.VerifyAsync(session, progress.Add, CancellationToken.None);
        Assert(session.AllVerified && Hash(xmlPath) == before[session.Files.Single(file => file.Destination == xmlPath).Source], "未整理附件缺失也能单项修复复验");
        var after = before.Keys.ToDictionary(path => path, Hash);
        Assert(before.All(pair => after[pair.Key] == pair.Value && File.GetLastWriteTimeUtc(pair.Key) == sourceTimes[pair.Key]
            && (File.GetAttributes(pair.Key) & FileAttributes.ReadOnly) != 0), "全部流程源卡哈希、修改时间与只读属性零改动");
        Assert(Directory.GetFiles(source, "*", SearchOption.AllDirectories).Length == before.Count, "源卡零新增零删除");
        string copyOnlyDestination = Path.Combine(evidence, "仅拷贝落盘");
        IngestSession copyOnly = await service.StartAsync(source, copyOnlyDestination, progress.Add, CancellationToken.None,
            copyOnlyDestination, new IngestOptions(CopyXml: true, CopyAndSort: false));
        await new IngestBatchProcessor(service, new IngestTaskCoordinator()).CompleteAsync(copyOnly, new SorterOptions(), progress.Add, CancellationToken.None);
        Assert(copyOnly.AllVerified && IngestResultPresentation.IsSuccessful(copyOnly), "关闭整理时仍通过页面同一后台入口真实校验");
        Assert(copyOnly.Files.All(file => file.Destination == file.CopyDestination && file.FinalPaths.All(path => Hash(path) == before[file.Source])), "仅拷贝模式最终落点无须整理且逐项哈希通过");
        Assert(before.All(pair => Hash(pair.Key) == pair.Value && File.GetLastWriteTimeUtc(pair.Key) == sourceTimes[pair.Key]
            && (File.GetAttributes(pair.Key) & FileAttributes.ReadOnly) != 0), "附加仅拷贝批次后源卡仍零改动");
        Sha256VerificationResult direct = await Sha256IngestVerifier.VerifyAsync(bad.Source, badPath);
        Assert(direct.Passed && direct.SourceHash.Length == 64 && direct.SourceHash == direct.DestinationHash, "独立 SHA-256 服务真实核验同一最终文件");
        Save("source-after.json", after);
        Save("repaired.json", session);
        Save("progress.json", progress);
        Save("summary.json", new { Timestamp = DateTimeOffset.Now, Assertions = _assertions - beforeAssertions, Outcome = "passed", SourceCount = before.Count,
            SourceChanges = 0, SingleByteTamperDetected = true, SingleBadItemRepaired = true, HealthyTargetsUnchanged = true, ConflictRejected = true, Evidence = evidence });
        string summary = $"PASS B3 assertions={_assertions - beforeAssertions}; source_changes=0; timestamp={DateTimeOffset.Now:o}; evidence={evidence}";
        Console.WriteLine(summary);
        log.WriteLine(summary);
    }

    private static void RunB2(string repository, string? python)
    {
        string git = Path.GetFullPath(Run("git", "rev-parse", "--path-format=absolute", "--git-common-dir").Trim());
        string evidence = Path.Combine(git, "studio-arch8-b2", "e2e-" + DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(evidence);
        UseEvidenceStateRoot(evidence);
        using var logFile = new StreamWriter(Path.Combine(evidence, "selftest.log")) { AutoFlush = true };
        void Log(string text) { Console.WriteLine(text); logFile.WriteLine(text); }
        int beforeAssertions = _assertions;
        Log($"timestamp={DateTimeOffset.Now:o}; evidence={evidence}");
        const int width = 1920, height = 1080, size = 33;
        byte[] frame = new byte[width * height * 4];
        for (int row = 0; row < height; row++)
            for (int column = 0; column < width; column++)
            {
                int offset = (row * width + column) * 4;
                frame[offset] = (byte)(column * 255 / (width - 1));
                frame[offset + 1] = (byte)(row * 255 / (height - 1));
                frame[offset + 2] = (byte)(((column / 73 + row / 61) % 16) * 17);
                frame[offset + 3] = (byte)((column + row * 7) % 256);
            }
        File.WriteAllBytes(Path.Combine(evidence, "input-1920x1080.rgba"), frame);
        string inputPath = Path.Combine(evidence, "source-33.cube");
        using (var writer = new StreamWriter(inputPath, false, new UTF8Encoding(false)))
        {
            writer.WriteLine("TITLE \"真实 GPU 测试 33 网格\"\nLUT_3D_SIZE 33\nDOMAIN_MIN 0 0 0\nDOMAIN_MAX 1 1 1");
            for (int blue = 0; blue < size; blue++)
                for (int green = 0; green < size; green++)
                    for (int red = 0; red < size; red++)
                    {
                        double sourceR = red / 32d, sourceG = green / 32d, sourceB = blue / 32d;
                        writer.WriteLine(FormattableString.Invariant($"{Math.Pow(sourceR, .82) * .86 + sourceG * .09 + sourceB * .03:F9} {sourceG * sourceG * .85 + sourceR * .11 + .025:F9} {Math.Sqrt(sourceB) * .88 + sourceG * sourceR * .08 + .015:F9}"));
                    }
        }
        CubeLut sourceLut = CubeLut.Load(inputPath);
        Check(sourceLut.Size == 33 && sourceLut.Values.Length == 35937, "真实 33³ CUBE 已加载");
        string script = Path.Combine(repository, "winui/tests/Arch8LutPythonGolden.py");
        string pipeline = Path.Combine(repository, "src/MediaTools.Modules/Scripts/lut_split_pipeline.py");
        string pythonOutput = Run(python ?? Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_PYTHON") ?? "python", script, pipeline, inputPath, evidence);
        File.WriteAllText(Path.Combine(evidence, "python-golden.log"), pythonOutput);
        using var golden = JsonDocument.Parse(File.ReadAllText(Path.Combine(evidence, "python-golden.json")));
        Check(golden.RootElement.GetProperty("MaximumError").GetDouble() <= 1e-6, "Python 金标导出误差 ≤1e-6");
        Check(golden.RootElement.GetProperty("Utf8NoBom").GetBoolean(), "Python 导出 UTF-8 无 BOM，中文 TITLE 保真");
        Check(golden.RootElement.GetProperty("SixDecimals").GetBoolean(), "Python 导出全部数值六位小数");
        Check(golden.RootElement.GetProperty("CollisionRejected").GetBoolean(), "Python 导出同名拒绝覆盖");
        Check(golden.RootElement.GetProperty("SourceUnchanged").GetBoolean(), "Python 导出原件 SHA-256 不变");
        string separatedPath = golden.RootElement.GetProperty("PreviewLut").GetString()!;
        CubeLut lut = CubeLut.Load(separatedPath);
        var gpuMessages = new List<string>();
        using var gpu = new GpuLutPreviewEngine(gpuMessages.Add);
        Check(gpu.ActiveBackend.StartsWith("D3D11-GPU (", StringComparison.Ordinal), "真实 D3D11 硬件设备，禁止以 CPU 冒充");
        Check(gpu.LastFallbackReason is null, "GPU 初始化未触发回退");
        var timer = Stopwatch.StartNew();
        byte[] first = gpu.RenderAsync(frame, width, height, lut).GetAwaiter().GetResult();
        timer.Stop();
        double coldMilliseconds = timer.Elapsed.TotalMilliseconds;
        Check(gpu.ActiveBackend.StartsWith("D3D11-GPU (", StringComparison.Ordinal) && gpu.LastFallbackReason is null, "1080p 真 GPU 渲染和 staging 读回成功");
        var readings = new List<double>();
        byte[] actual = first;
        for (int index = 0; index < 5; index++)
        {
            timer.Restart();
            actual = gpu.RenderAsync(frame, width, height, lut).GetAwaiter().GetResult();
            timer.Stop();
            readings.Add(timer.Elapsed.TotalMilliseconds);
            Check(actual.SequenceEqual(first), "复用设备/LUT/帧纹理结果稳定");
        }
        var cpuMessages = new List<string>();
        using var cpu = new GpuLutPreviewEngine(cpuMessages.Add, enableGpu: false);
        timer.Restart();
        byte[] expected = cpu.RenderAsync(frame, width, height, lut).GetAwaiter().GetResult();
        timer.Stop();
        double cpuMilliseconds = timer.Elapsed.TotalMilliseconds;
        Check(cpu.ActiveBackend == "CPU-SIMD" && !string.IsNullOrWhiteSpace(cpu.LastFallbackReason), "强制 CPU SIMD 回退有后端及原因");
        int maximumError = MaximumError(actual, expected);
        Check(maximumError <= 2, "GPU/CPU 全部 RGBA 最大字节误差 ≤2");
        Check(actual.Where((value, index) => index % 4 == 3).SequenceEqual(frame.Where((value, index) => index % 4 == 3)), "GPU alpha 逐字节保留");
        Check(!actual.SequenceEqual(frame), "分离 LUT 对非零画面确实产生调色效果");
        Check(File.ReadAllBytes(Path.Combine(evidence, "input-1920x1080.rgba")).SequenceEqual(frame), "GPU/CPU 不修改输入帧");
        Check(cpu.RenderAsync(frame, width, height, lut).GetAwaiter().GetResult().SequenceEqual(expected)
            && cpuMessages.Count == 1 && gpuMessages.Count == 0, "CPU 回退稳定且日志仅一行；正常 GPU 静默");
        byte[] small = frame[..(17 * 19 * 4)];
        for (int index = 0; index < small.Length; index++) small[index] = (byte)((index * 73 + index / 4) % 256);
        foreach (float strength in new[] { 0f, .37f, 1f })
        {
            byte[] gpuSmall = gpu.RenderAsync(small, 17, 19, lut, strength).GetAwaiter().GetResult();
            byte[] cpuSmall = cpu.RenderAsync(small, 17, 19, lut, strength).GetAwaiter().GetResult();
            Check(MaximumError(gpuSmall, cpuSmall) <= 2, "非整线程组尺寸及强度 GPU/CPU 一致");
            if (strength == 0) Check(gpuSmall.SequenceEqual(small), "零强度逐字节恒等");
        }
        CubeLut domainLut = lut with { DomainMin = new Vector3(.1f, -.1f, .2f), DomainMax = new Vector3(.9f, 1.2f, .8f) };
        Check(MaximumError(gpu.RenderAsync(small, 17, 19, domainLut, .63f).GetAwaiter().GetResult(),
            cpu.RenderAsync(small, 17, 19, domainLut, .63f).GetAwaiter().GetResult()) <= 2, "非默认定义域和边界 clamp 一致");
        var mutable = new CubeLut(2, Enumerable.Repeat(Vector3.Zero, 8).ToArray(), "mutable", Vector3.Zero, Vector3.One);
        byte[] black = gpu.RenderAsync(small, 17, 19, mutable).GetAwaiter().GetResult();
        Array.Fill(mutable.Values, Vector3.One);
        byte[] white = gpu.RenderAsync(small, 17, 19, mutable).GetAwaiter().GetResult();
        Check(black[0] == 0 && white[0] == 255, "修改 LUT 数组和网格尺寸后真实重新上传");
        var outOfRange = mutable with { Values = Enumerable.Repeat(new Vector3(2, -1, .5f), 8).ToArray() };
        Check(MaximumError(gpu.RenderAsync(small, 17, 19, outOfRange, .5f).GetAwaiter().GetResult(),
            cpu.RenderAsync(small, 17, 19, outOfRange, .5f).GetAwaiter().GetResult()) <= 1, "越界 LUT 先裁剪后混合，CPU/GPU 一致");
        bool invalid = false;
        try { gpu.RenderAsync(small, 17, 19, lut, float.NaN).GetAwaiter().GetResult(); }
        catch (ArgumentOutOfRangeException) { invalid = true; }
        Check(invalid && gpu.LastFallbackReason is null, "无效强度拒绝且不污染后端状态");
        var concurrent = new[] { gpu.RenderAsync(small, 17, 19, lut), gpu.RenderAsync(small, 17, 19, domainLut, .63f) };
        System.Threading.Tasks.Task.WaitAll(concurrent);
        Check(MaximumError(concurrent[0].Result, cpu.RenderAsync(small, 17, 19, lut).GetAwaiter().GetResult()) <= 2
            && MaximumError(concurrent[1].Result, cpu.RenderAsync(small, 17, 19, domainLut, .63f).GetAwaiter().GetResult()) <= 2,
            "并发请求串行复用即时上下文，无串帧");
        Check(gpu.ActiveBackend.StartsWith("D3D11-GPU (", StringComparison.Ordinal) && gpu.LastFallbackReason is null,
            "尺寸/强度/定义域/网格变化及并发全过程均保留真实 GPU");
        using (var gpuDisposed = new GpuLutPreviewEngine())
        {
            Check(gpuDisposed.ActiveBackend.StartsWith("D3D11-GPU (", StringComparison.Ordinal), "释放测试是真实 GPU 设备");
            gpuDisposed.RenderAsync(small, 17, 19, lut).GetAwaiter().GetResult();
            gpuDisposed.Dispose();
            gpuDisposed.Dispose();
            bool refused = false;
            try { gpuDisposed.RenderAsync(small, 17, 19, lut).GetAwaiter().GetResult(); }
            catch (ObjectDisposedException) { refused = true; }
            Check(refused, "GPU 资源释放后拒绝渲染，重复 Dispose 安全");
        }
        using (var disposed = new GpuLutPreviewEngine(enableGpu: false))
        {
            disposed.Dispose();
            disposed.Dispose();
            bool refused = false;
            try { disposed.RenderAsync(small, 17, 19, lut).GetAwaiter().GetResult(); }
            catch (ObjectDisposedException) { refused = true; }
            Check(refused, "释放后拒绝渲染，重复 Dispose 安全");
        }
        var fallbackMessages = new List<string>();
        using var fallback = new GpuLutPreviewEngine(fallbackMessages.Add);
        Check(fallback.ActiveBackend.StartsWith("D3D11-GPU (", StringComparison.Ordinal), "故障测试先确认硬件 GPU 可用");
        byte[] oversized = frame[..(16385 * 4)];
        byte[] fallbackOutput = fallback.RenderAsync(oversized, 16385, 1, lut).GetAwaiter().GetResult();
        Check(fallback.ActiveBackend == "CPU-SIMD" && !string.IsNullOrWhiteSpace(fallback.LastFallbackReason), "真实 D3D11 超尺寸资源失败自动切 CPU，不崩溃");
        Check(fallbackOutput.SequenceEqual(cpu.RenderAsync(oversized, 16385, 1, lut).GetAwaiter().GetResult()), "真实 GPU 故障当前帧在 CPU 完整重渲染");
        Check(fallback.RenderAsync(small, 17, 19, lut).GetAwaiter().GetResult().SequenceEqual(cpu.RenderAsync(small, 17, 19, lut).GetAwaiter().GetResult())
            && fallbackMessages.Count == 1, "故障后下一帧 CPU 可用，不重复刷日志");
        using (var throwingLog = new GpuLutPreviewEngine(_ => throw new InvalidOperationException("日志设施失效"), enableGpu: false))
            Check(throwingLog.RenderAsync(small, 17, 19, lut).GetAwaiter().GetResult().Length == small.Length, "日志回调异常不破坏 CPU 回退");
        File.WriteAllBytes(Path.Combine(evidence, "gpu-1920x1080.rgba"), actual);
        File.WriteAllBytes(Path.Combine(evidence, "cpu-1920x1080.rgba"), expected);
        string backend = gpu.ActiveBackend;
        double medianMilliseconds = readings.Order().ElementAt(readings.Count / 2);
        File.WriteAllText(Path.Combine(evidence, "summary.json"), JsonSerializer.Serialize(new
        {
            Timestamp = DateTimeOffset.Now, Assertions = _assertions - beforeAssertions, Outcome = "passed",
            Backend = backend, Width = width, Height = height, LutSize = size,
            ColdFrameMilliseconds = coldMilliseconds, WarmFrameMilliseconds = readings, MedianFrameMilliseconds = medianMilliseconds,
            CpuFrameMilliseconds = cpuMilliseconds, MaximumByteError = maximumError, NormalizedMaximumError = maximumError / 255d,
            PythonGolden = golden.RootElement.Clone(), HardwareFailureReason = fallback.LastFallbackReason,
            FrameHash = Convert.ToHexString(SHA256.HashData(frame)), GpuHash = Convert.ToHexString(SHA256.HashData(actual)),
            CpuHash = Convert.ToHexString(SHA256.HashData(expected)), DesktopWindowStarted = false
        }, JsonOptions));
        Log($"PASS B2 assertions={_assertions - beforeAssertions}; backend={backend}; 1080p_cold_ms={coldMilliseconds:F3}; 1080p_warm_median_ms={medianMilliseconds:F3}; cpu_ms={cpuMilliseconds:F3}; max_byte_error={maximumError}; python_max_error={golden.RootElement.GetProperty("MaximumError").GetDouble():G17}; timestamp={DateTimeOffset.Now:o}");
    }

    private static int MaximumError(byte[] first, byte[] second)
    {
        if (first.Length != second.Length) throw new Exception("输出帧尺寸不同。");
        int maximum = 0;
        for (int index = 0; index < first.Length; index++) maximum = Math.Max(maximum, Math.Abs(first[index] - second[index]));
        return maximum;
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new Exception("断言失败：" + description);
        _assertions++;
    }

    /// <summary>
    /// 自测把整理状态根固定在本次证据目录下：既能验证“记录不落素材盘”，
    /// 也不受本机 %LOCALAPPDATA%\MediaTools 的 ACL 影响。
    /// 真实运行不设该变量，走的是定版默认路径 %LOCALAPPDATA%\MediaTools\sorter-state。
    /// </summary>
    private static void UseEvidenceStateRoot(string evidence)
        => Environment.SetEnvironmentVariable("MEDIATOOLS_SORTER_STATE", Path.Combine(evidence, "sorter-state"));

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
