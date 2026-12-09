#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using MediaTools.Modules.Sorter;
using MediaTools.Modules.Sorter.Probing;
using MediaTools.Services.Gpu;

namespace MediaTools.Services.Orientation;

public sealed class AiOrientationSorterEngine : IDisposable
{
    private readonly string _model;
    private readonly bool _enableDirectMl;
    private readonly string? _ffprobe;
    private readonly LosslessRotationFixer _fixer;
    private readonly FastKeyframeExtractor _extractor;
    private readonly Action<string>? _log;
    private OnnxOrientationClassifier? _classifier;

    public AiOrientationSorterEngine(string? modelPath = null, string? ffmpegPath = null,
        string? ffprobePath = null, bool enableDirectMl = true, Action<string>? log = null)
    {
        _model = string.IsNullOrWhiteSpace(modelPath)
            ? Path.Combine(AppContext.BaseDirectory, "Assets", "Models", "orientation.onnx") : Path.GetFullPath(modelPath);
        _enableDirectMl = enableDirectMl;
        // 外部 exe 一律可选：干净电脑没有 ffprobe/ffmpeg 也必须能整理，
        // 元数据读取优先走进程内（ContainerHeaderProbe → avformat），不再强制起进程。
        _ffprobe = ResolveOptional(ffprobePath, "ffprobe.exe");
        string? ffmpeg = ResolveOptional(ffmpegPath, "ffmpeg.exe");
        _fixer = new LosslessRotationFixer(ffmpeg);
        _extractor = new FastKeyframeExtractor(log: log, ffmpegPath: ffmpeg, ffprobePath: _ffprobe);
        _log = log;
    }

    /// <summary>环境预检结果：缺件时给出直接可读的中文原因，绝不退化成逐文件刷屏。</summary>
    public sealed record EnvironmentReport(bool Ready, string Message);

    /// <summary>
    /// 整理前先确认“这台机器现在能不能跑准确模式”。缺模型或缺 FFmpeg 运行库时返回明确原因，
    /// 由调用方在**首屏**展示，而不是把 89 个文件全标成待确认再甩一句“请核对日志”。
    /// </summary>
    public EnvironmentReport CheckEnvironment()
    {
        if (!File.Exists(_model))
        {
            // 固定写出程序目录里的规范相对路径（主人能直接照着找），再补上实际查找的绝对路径。
            string canonical = Path.Combine("Assets", "Models", "orientation.onnx");
            return new EnvironmentReport(false,
                "未找到 AI 方向模型 " + canonical + "（实际查找：" + _model + "），"
                + "可切回快速模式，或按 Assets\\Models\\SHA256SUMS.txt 校验后把 orientation.onnx 补放到程序目录。");
        }
        if (!_extractor.IsAvailable)
            return new EnvironmentReport(false,
                "缺少 FFmpeg 运行库，无法在进程内抽帧；可切回快速模式，"
                + "或补齐 ffmpeg-shared 下的 avcodec-62 / avformat-62 / avutil-60 / swscale-9 / swresample-6 五个 DLL。");
        return new EnvironmentReport(true, string.Empty);
    }

    public SortResult Run(string root, IReadOnlyList<MediaFile> files, bool dryRun = false,
        bool fixWrongRotation = false, Action<SortProgress>? progress = null, Func<bool>? isCancelled = null)
    {
        root = SortManifestStore.CanonicalRoot(root);
        var result = new SortResult { DryRun = dryRun };
        result.Files.AddRange(files);

        // 环境预检前置：缺模型/缺运行库时**不进入逐文件循环**。
        // 否则每个视频都会抛同一个异常、被吞成“待确认”，89 个文件刷 89 条同样的错，
        // 而页面只看到“待确认 89 + 请核对日志”。这里改成一次性给出可读原因。
        EnvironmentReport environment = CheckEnvironment();
        if (!environment.Ready)
        {
            // 图片不需要模型，仍然照实计数；视频一律标待确认但**不复制任何文件**。
            foreach (MediaFile file in files)
            {
                if (file.IsVideo)
                {
                    file.Category = MediaOrientation.Review;
                    file.Review = true;
                    // 只在标记里留痕，不把同一条原因复制到每个文件（否则 89 条重复提示把首屏刷满）。
                    file.ProbeSource = "environment-missing";
                }
                else { file.Category = MediaOrientation.Image; file.ProbeSource = "extension"; }
            }
            FillCounts(result, files);
            result.Success = false;
            result.Message = environment.Message;
            _log?.Invoke(result.Message);
            return result;
        }

        int identified = 0;
        foreach (MediaFile file in files)
        {
            if (isCancelled?.Invoke() == true) { result.Message = "准确模式已取消，未写入分类副本。"; return result; }
            try
            {
                SortManifestStore.CheckPath(root, file.Path);
                if (file.Error.Length > 0) throw new IOException(file.Error);
                if (file.IsVideo) Classify(file, isCancelled);
                else { file.Category = MediaOrientation.Image; file.ProbeSource = "extension"; }
                file.Review = file.Category == MediaOrientation.Review;
                if (!file.Review)
                {
                    // 定版命名：批次名 + 归类名，直接相连；图片只按小写后缀，不建“图片RAW”。
                    string folder = file.IsVideo
                        ? SortBatchNaming.CategoryFolderName(file.GroupFolder, file.Category)
                        : SortBatchNaming.ExtensionFolderName(file.GroupFolder, file.Path);
                    string relative = string.IsNullOrWhiteSpace(file.RelativePath)
                        ? Path.GetFileName(file.Path) : file.RelativePath;
                    file.TargetPath = SortManifestStore.CheckPath(root, Path.Combine(file.GroupFolder, folder, relative));
                    SortManifestStore.RequireAbsent(file.TargetPath);
                    file.RotationFixPlanned = fixWrongRotation && file.IsVideo
                        && Path.GetExtension(file.Path).Equals(".mp4", StringComparison.OrdinalIgnoreCase)
                        && file.Category != MediaOrientation.Square && file.Rotation != file.DesiredRotation;
                }
            }
            catch (OperationCanceledException) { result.Message = "准确模式已取消，未写入分类副本。"; return result; }
            catch (Exception error)
            {
                file.Error = error.Message;
                if (file.Category == MediaOrientation.Unknown) file.Category = MediaOrientation.Review;
                file.Review = file.Category == MediaOrientation.Review;
                _log?.Invoke("准确识别/预检失败：" + file.Path + "：" + error.Message);
            }
            int done = ++identified;
            var live = new int[5];
            foreach (MediaFile counted in files) live[CategoryIndex(counted)]++;
            progress?.Invoke(new SortProgress
            {
                Percent = done * 50 / Math.Max(1, files.Count),
                Message = $"AI 识别 {done}/{files.Count}",
                Counts = live
            });
        }

        FillCounts(result, files);
        result.RotationFixPlannedCount = files.Count(file => file.RotationFixPlanned && file.Error.Length == 0);
        result.Success = files.All(file => file.Error.Length == 0);
        if (!dryRun && files.Any(file => !file.Review && file.Error.Length == 0))
        {
            using var session = SortManifestSession.Create(root);
            result.ManifestPath = session.ManifestPath;
            try
            {
                int completed = 0;
                foreach (MediaFile file in files.Where(file => !file.Review && file.Error.Length == 0))
                {
                    if (isCancelled?.Invoke() == true) throw new OperationCanceledException("整理已取消，原件未动；已写入副本可按清单撤销。");
                    if (file.RotationFixPlanned)
                    {
                        session.CopyTransformedFile(file.Path, file.TargetPath, (copy, target) =>
                        {
                            RotationFixResult fix = _fixer.FixCopyAsync(copy, target, default, file.DesiredRotation).GetAwaiter().GetResult();
                            if (!fix.Success) throw new IOException(fix.Message);
                        });
                        result.RotationFixedFiles.Add(file.TargetPath);
                        result.RotationFixedCount++;
                    }
                    else session.CopyFile(file.Path, file.TargetPath);
                    result.Copied++;
                    int copied = ++completed;
                    var live = new int[5];
                    foreach (MediaFile counted in files) live[CategoryIndex(counted)]++;
                    progress?.Invoke(new SortProgress
                    {
                        Percent = 50 + copied * 50 / Math.Max(1, files.Count),
                        Message = $"分类副本已写入 {copied}",
                        Counts = live
                    });
                }
                session.Finish(result.Success);
            }
            catch (Exception error)
            {
                result.Success = false;
                result.Message = error.Message;
                try { session.Finish(false); }
                catch (Exception manifestError) { result.Message += " 清单停止状态：" + manifestError.Message; }
            }
        }
        string summary = $"{(dryRun ? "预览" : "准确模式")}：横版 {result.HorizontalCount}，竖版 {result.VerticalCount}，方版 {result.SquareCount}，图片 {result.ImageRawCount}，待人工确认 {result.ReviewCount}；复制 {result.Copied}，计划修正 {result.RotationFixPlannedCount}，实际修正 {result.RotationFixedCount}。";
        result.Message = summary + result.Message;
        if (!dryRun && result.ManifestPath.Length > 0)
        {
            result.ReportPath = Path.Combine(Path.GetDirectoryName(result.ManifestPath)!, "result.json");
            using var report = new FileStream(result.ReportPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            JsonSerializer.Serialize(report, new { RecordedAt = DateTimeOffset.Now, Result = result }, new JsonSerializerOptions { WriteIndented = true });
        }
        _log?.Invoke(result.Message);
        return result;
    }

    private void Classify(MediaFile file, Func<bool>? isCancelled)
    {
        var timer = Stopwatch.StartNew();
        (int width, int height, int rotation) = ReadMetadata(file.Path);
        file.Width = width; file.Height = height; file.Rotation = rotation;
        file.DisplayWidth = rotation % 180 == 0 ? width : height;
        file.DisplayHeight = rotation % 180 == 0 ? height : width;
        file.ProbeSource = "ONNX raw pixels (-noautorotate)";
        if (width / (double)height is >= 0.92 and <= 1.08)
        {
            file.Category = MediaOrientation.Square;
            file.IdentifyMilliseconds = timer.Elapsed.TotalMilliseconds;
            return;
        }
        _classifier ??= new OnnxOrientationClassifier(_model, _enableDirectMl, _log);
        OrientationPrediction Predict(double fraction)
        {
            if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
            KeyframeResult frame = _extractor.Extract(file.Path, fraction);
            var inference = Stopwatch.StartNew();
            OrientationPrediction prediction = _classifier.Predict(Normalize(frame));
            file.VisualMilliseconds += inference.Elapsed.TotalMilliseconds;
            file.FramesUsed++;
            _log?.Invoke($"{Path.GetFileName(file.Path)} fraction={fraction:F2}; inference_ms={inference.Elapsed.TotalMilliseconds:F2}; probabilities=[{string.Join(',', prediction.Probabilities.Select(value => value.ToString("F6", CultureInfo.InvariantCulture)))}]; DirectML={prediction.UsedDirectMl}");
            return prediction;
        }
        OrientationPrediction first = Predict(.50);
        OrientationPrediction voted = first.Confidence >= .92 ? first
            : OnnxOrientationClassifier.Vote(first, Predict(.20), Predict(.80));
        file.AiConfidence = voted.Confidence;
        file.OrientationProbabilities = voted.Probabilities;
        file.Category = voted.Confidence < .70 ? MediaOrientation.Review
            : voted.HorizontalScore >= voted.VerticalScore ? MediaOrientation.Horizontal : MediaOrientation.Vertical;
        file.DesiredRotation = DesiredRotation(width, height, rotation, file.Category);
        file.IdentifyMilliseconds = timer.Elapsed.TotalMilliseconds;
    }

    public static int DesiredRotation(int width, int height, int rotation, MediaOrientation category)
    {
        bool pixelsPortrait = height > width;
        bool wantPortrait = category == MediaOrientation.Vertical;
        int parity = pixelsPortrait == wantPortrait ? 0 : 90;
        return rotation % 180 == parity ? rotation : parity;
    }

    public static float[] Normalize(KeyframeResult frame)
    {
        if (frame.Width != 384 || frame.Height != 384 || frame.Rgb.Length != 3 * 384 * 384)
            throw new ArgumentException("模型要求 384×384 RGB 输入。", nameof(frame));
        float[] mean = { .485f, .456f, .406f };
        float[] deviation = { .229f, .224f, .225f };
        var normalized = new float[frame.Rgb.Length];
        int plane = frame.Width * frame.Height;
        for (int pixel = 0; pixel < plane; pixel++)
            for (int channel = 0; channel < 3; channel++)
                normalized[channel * plane + pixel] = (frame.Rgb[pixel * 3 + channel] / 255f - mean[channel]) / deviation[channel];
        return normalized;
    }

    /// <summary>五项分类计数统一口径：横 / 竖 / 方 / 图片 / 待确认。页面与汇总都读同一函数。</summary>
    public static int CategoryIndex(MediaFile file) => file.Category switch
    {
        MediaOrientation.Image => 3,
        MediaOrientation.Horizontal => 0,
        MediaOrientation.Vertical => 1,
        MediaOrientation.Square => 2,
        MediaOrientation.Review => 4,
        _ => file.IsVideo ? 4 : 3
    };

    /// <summary>把真实五项计数写进结果；失败分支也必须调用，页面才能显示真数字而不是 000。</summary>
    public static void FillCounts(SortResult result, IReadOnlyList<MediaFile> files)
    {
        result.HorizontalCount = files.Count(file => file.Category == MediaOrientation.Horizontal);
        result.VerticalCount = files.Count(file => file.Category == MediaOrientation.Vertical);
        result.SquareCount = files.Count(file => file.Category == MediaOrientation.Square);
        result.ImageRawCount = files.Count(file => !file.IsVideo && file.Category != MediaOrientation.Review);
        result.Review = result.ReviewCount = files.Count(file => file.Review || file.Category == MediaOrientation.Review);
        result.Skipped = files.Count(file => file.Review || file.Error.Length > 0);
    }

    private (int Width, int Height, int Rotation) ReadMetadata(string path)
    {
        // 1) 纯托管容器头（mp4/mov/m4v/3gp/mkv/webm/avi）。
        if (ContainerHeaderProbe.TryProbe(path, out MediaProbeResult metadata)
            && metadata.Ok && !metadata.Review && metadata.Width > 0 && metadata.Height > 0)
            return (metadata.Width, metadata.Height, (360 - metadata.Rotation % 360) % 360);
        // 2) 进程内 avformat（随包的 avformat-62/avutil-60），彻底摆脱外部 ffprobe.exe。
        if (InProcessMediaProbe.TryProbe(path, out MediaProbeResult inproc)
            && inproc.Ok && inproc.Width > 0 && inproc.Height > 0)
            return (inproc.Width, inproc.Height, (360 - inproc.Rotation % 360) % 360);
        // 3) 只有前三步都判不出、且本机确实配置了 ffprobe 时，才起一次外部进程兜底。
        if (string.IsNullOrWhiteSpace(_ffprobe))
            throw new IOException("无法在进程内读取视频画面尺寸（容器头与 avformat 均失败），请核对该文件是否损坏。");
        var start = new ProcessStartInfo(_ffprobe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in new[] { "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height:stream_tags=rotate:stream_side_data=rotation", "-of", "json", path }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("无法启动 ffprobe。");
        var stderr = process.StandardError.ReadToEndAsync();
        string json = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new IOException("视频元数据读取失败：" + stderr.GetAwaiter().GetResult());
        using var document = JsonDocument.Parse(json);
        JsonElement stream = document.RootElement.GetProperty("streams")[0];
        int width = stream.GetProperty("width").GetInt32(), height = stream.GetProperty("height").GetInt32();
        if (width <= 0 || height <= 0) throw new IOException("视频像素尺寸无效。");
        int rotation = 0;
        if (stream.TryGetProperty("tags", out var tags) && tags.TryGetProperty("rotate", out var rotate))
            int.TryParse(rotate.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out rotation);
        if (stream.TryGetProperty("side_data_list", out var sideData))
            foreach (JsonElement side in sideData.EnumerateArray())
                if (side.TryGetProperty("rotation", out var value)) rotation = (int)Math.Round(value.GetDouble());
        return (width, height, ((rotation % 360) + 360) % 360);
    }

    public static string ResolveTool(string? configured, string name)
    {
        string? resolved = ResolveOptional(configured, name);
        return resolved ?? throw new FileNotFoundException("找不到媒体工具。", name);
    }

    /// <summary>
    /// 可选工具定位：找不到就返回 null，绝不抛。整理主流程不再依赖任何外部 exe。
    /// </summary>
    public static string? ResolveOptional(string? configured, string name)
    {
        if (!string.IsNullOrWhiteSpace(configured))
            return File.Exists(configured) ? Path.GetFullPath(configured) : null;
        foreach (string candidate in new[] { Path.Combine(AppContext.BaseDirectory, name), Path.Combine(AppContext.BaseDirectory, "tools", name) }
            .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Select(directory => Path.Combine(directory, name))))
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        return null;
    }

    public void Dispose() { _classifier?.Dispose(); _extractor.Dispose(); }
}
