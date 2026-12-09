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
    private readonly string _ffprobe;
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
        _ffprobe = ResolveTool(ffprobePath, "ffprobe.exe");
        string ffmpeg = ResolveTool(ffmpegPath, "ffmpeg.exe");
        _fixer = new LosslessRotationFixer(ffmpeg);
        _extractor = new FastKeyframeExtractor(log: log, ffmpegPath: ffmpeg, ffprobePath: _ffprobe);
        _log = log;
    }

    public SortResult Run(string root, IReadOnlyList<MediaFile> files, bool dryRun = false,
        bool fixWrongRotation = false, Action<SortProgress>? progress = null, Func<bool>? isCancelled = null)
    {
        root = SortManifestStore.CanonicalRoot(root);
        var result = new SortResult { DryRun = dryRun };
        result.Files.AddRange(files);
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
                    string bucket = file.Category == MediaOrientation.Image
                        ? "图片RAW" : MediaOrientationText.FolderName(file.Category);
                    string relative = file.Category == MediaOrientation.Image
                        ? Path.Combine(Path.GetExtension(file.Path).TrimStart('.').ToLowerInvariant(), file.RelativePath)
                        : file.RelativePath;
                    file.TargetPath = SortManifestStore.CheckPath(root, Path.Combine(file.GroupFolder, bucket, relative));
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
            progress?.Invoke(new SortProgress { Percent = ++identified * 50 / Math.Max(1, files.Count), Message = $"AI 识别 {identified}/{files.Count}" });
        }

        result.HorizontalCount = files.Count(file => file.Category == MediaOrientation.Horizontal);
        result.VerticalCount = files.Count(file => file.Category == MediaOrientation.Vertical);
        result.SquareCount = files.Count(file => file.Category == MediaOrientation.Square);
        result.ImageRawCount = files.Count(file => file.Category == MediaOrientation.Image);
        result.Review = result.ReviewCount = files.Count(file => file.Category == MediaOrientation.Review);
        result.RotationFixPlannedCount = files.Count(file => file.RotationFixPlanned && file.Error.Length == 0);
        result.Skipped = files.Count(file => file.Review || file.Error.Length > 0);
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
                    progress?.Invoke(new SortProgress { Percent = 50 + ++completed * 50 / Math.Max(1, files.Count), Message = $"分类副本已写入 {completed}" });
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
        string summary = $"{(dryRun ? "预览" : "准确模式")}：横版 {result.HorizontalCount}，竖版 {result.VerticalCount}，方版 {result.SquareCount}，图片RAW {result.ImageRawCount}，待人工确认 {result.ReviewCount}；复制 {result.Copied}，计划修正 {result.RotationFixPlannedCount}，实际修正 {result.RotationFixedCount}。";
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

    private (int Width, int Height, int Rotation) ReadMetadata(string path)
    {
        if (ContainerHeaderProbe.TryProbe(path, out MediaProbeResult metadata)
            && metadata.Ok && !metadata.Review && metadata.Width > 0 && metadata.Height > 0)
            return (metadata.Width, metadata.Height, (360 - metadata.Rotation % 360) % 360);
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
        if (!string.IsNullOrWhiteSpace(configured))
            return File.Exists(configured) ? Path.GetFullPath(configured) : throw new FileNotFoundException("配置的工具不存在。", configured);
        foreach (string candidate in new[] { Path.Combine(AppContext.BaseDirectory, name), Path.Combine(AppContext.BaseDirectory, "tools", name) }
            .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Select(directory => Path.Combine(directory, name))))
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        throw new FileNotFoundException("找不到媒体工具。", name);
    }

    public void Dispose() { _classifier?.Dispose(); _extractor.Dispose(); }
}
