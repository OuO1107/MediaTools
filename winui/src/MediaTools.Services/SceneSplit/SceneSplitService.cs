#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Services.Lut;

namespace MediaTools.Services.SceneSplit;

/// <summary>拆段学节奏后端服务：视频探测、抽帧加速防爆闪检测、封面抽帧、逐帧重编码导出与整段音频独立导出。</summary>
public static class SceneSplitService
{
    public static readonly string[] SupportedVideoExtensions =
    {
        ".mp4", ".mov", ".mkv", ".avi", ".webm", ".m4v", ".ts", ".mts", ".m2ts", ".flv", ".wmv"
    };

    public static bool IsSupportedVideoPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string ext = Path.GetExtension(path);
        for (int i = 0; i < SupportedVideoExtensions.Length; i++)
        {
            if (string.Equals(ext, SupportedVideoExtensions[i], StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static async Task<SceneSplitVideoInfo> ProbeVideoAsync(
        string? ffprobePath,
        string ffmpegPath,
        string videoPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
            throw new FileNotFoundException("找不到要拆段的视频文件。", videoPath);

        if (!string.IsNullOrWhiteSpace(ffprobePath) && File.Exists(ffprobePath))
        {
            SceneSplitVideoInfo? probed = await TryProbeWithFfprobeAsync(ffprobePath, videoPath, cancellationToken)
                .ConfigureAwait(false);
            if (probed is not null && probed.DurationSeconds > 0.0 && probed.Width > 0 && probed.Height > 0)
                return probed;
        }

        if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
            throw new FileNotFoundException("未找到可用的 ffmpeg / ffprobe，请在设置中配置外部工具路径。", ffmpegPath);

        LutVideoInfo fallback = await LutVideoPreview.ProbeAsync(ffmpegPath, videoPath, cancellationToken)
            .ConfigureAwait(false);
        double duration = fallback.DurationMs > 0 ? fallback.DurationMs / 1000.0 : 0.0;
        if (duration <= 0.0)
            throw new InvalidDataException("无法读取视频时长，请确认文件未损坏。");

        return new SceneSplitVideoInfo(
            VideoPath: Path.GetFullPath(videoPath),
            DurationSeconds: duration,
            Fps: fallback.Fps > 1.0 ? fallback.Fps : 30.0,
            Width: fallback.Width > 0 ? fallback.Width : 1920,
            Height: fallback.Height > 0 ? fallback.Height : 1080,
            HasAudio: fallback.HasAudio,
            VideoCodec: string.Empty,
            AudioCodec: string.Empty);
    }

    public static async Task<SceneDetectionResult> DetectScenesAsync(
        string ffmpegPath,
        SceneSplitVideoInfo video,
        SceneSplitSensitivity sensitivity,
        IProgress<SceneDetectionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
            throw new FileNotFoundException("未找到 ffmpeg，请在设置中检查工具路径。", ffmpegPath);
        if (!File.Exists(video.VideoPath))
            throw new FileNotFoundException("找不到源视频文件。", video.VideoPath);

        var (analysisW, analysisH, _, _, _, _, _, _) =
            SceneCutAnalysisEngine.ResolveAnalysisGeometry(video.Width, video.Height);
        double analysisFps = SceneCutAnalysisEngine.ResolveAnalysisFps(video.Fps, video.DurationSeconds);
        int estimatedFrames = Math.Max(1, (int)Math.Ceiling(video.DurationSeconds * analysisFps));

        progress?.Report(new SceneDetectionProgress(
            0.0,
            $"正在抽帧扫描（{analysisFps.ToString("0.##", CultureInfo.InvariantCulture)} fps）...",
            0, 0, estimatedFrames));

        string vf = string.Create(
            CultureInfo.InvariantCulture,
            $"fps={analysisFps:0.###},scale={analysisW}:{analysisH}:flags=fast_bilinear");

        var startInfo = new ProcessStartInfo(ffmpegPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-loglevel");
        startInfo.ArgumentList.Add("error");
        startInfo.ArgumentList.Add("-nostdin");
        startInfo.ArgumentList.Add("-flags2");
        startInfo.ArgumentList.Add("fast");
        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add(video.VideoPath);
        startInfo.ArgumentList.Add("-an");
        startInfo.ArgumentList.Add("-sn");
        startInfo.ArgumentList.Add("-dn");
        startInfo.ArgumentList.Add("-vf");
        startInfo.ArgumentList.Add(vf);
        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add("rawvideo");
        startInfo.ArgumentList.Add("-pix_fmt");
        startInfo.ArgumentList.Add("rgb24");
        startInfo.ArgumentList.Add("pipe:1");

        using var process = Process.Start(startInfo) ?? throw new IOException("无法启动 ffmpeg 进程。");
        using CancellationTokenRegistration killReg = cancellationToken.Register(() => TryKillProcess(process));

        Task<string> stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        Stream stdout = process.StandardOutput.BaseStream;

        int frameBytes = analysisW * analysisH * 3;
        byte[] buffer = new byte[frameBytes];
        var features = new List<SceneFrameFeature>(estimatedFrames + 16);
        int frameIndex = 0;
        int reportStride = Math.Max(1, estimatedFrames / 120);

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool gotFrame = await ReadExactAsync(stdout, buffer, frameBytes, cancellationToken).ConfigureAwait(false);
                if (!gotFrame) break;

                double timestamp = frameIndex / analysisFps;
                SceneFrameFeature feat = SceneCutAnalysisEngine.ExtractFeature(buffer, analysisW, analysisH, timestamp);
                features.Add(feat);
                frameIndex++;

                if (frameIndex % reportStride == 0)
                {
                    double pct = Math.Min(94.0, (double)frameIndex / estimatedFrames * 94.0);
                    progress?.Report(new SceneDetectionProgress(
                        pct,
                        $"正在分析画面结构 {pct:0}%（{frameIndex}/{estimatedFrames} 帧）",
                        0, frameIndex, estimatedFrames));
                }
            }

            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKillProcess(process);
            throw;
        }

        string stderr = await stderrTask.ConfigureAwait(false);
        if (process.ExitCode != 0 && features.Count == 0)
            throw new IOException("ffmpeg 解码视频失败：" + (string.IsNullOrWhiteSpace(stderr) ? $"退出码 {process.ExitCode}" : stderr.Trim()));

        progress?.Report(new SceneDetectionProgress(
            95.0,
            "正在执行防爆闪切点判定...",
            0, features.Count, Math.Max(estimatedFrames, features.Count)));

        cancellationToken.ThrowIfCancellationRequested();
        SceneCutAnalysisSummary summary = SceneCutAnalysisEngine.AnalyzeTimeline(
            features,
            video.DurationSeconds,
            video.Fps,
            sensitivity);

        progress?.Report(new SceneDetectionProgress(
            100.0,
            $"检测完成：共 {summary.Segments.Count} 段",
            summary.CutTimestamps.Count,
            features.Count,
            Math.Max(estimatedFrames, features.Count)));

        return new SceneDetectionResult(
            Video: video,
            Sensitivity: sensitivity,
            AnalysisFps: analysisFps,
            Segments: summary.Segments,
            RawCandidateCuts: summary.RawCandidateCuts,
            SuppressedFlashCuts: summary.SuppressedFlashCuts);
    }

    public static async Task ExtractThumbnailsAsync(
        string ffmpegPath,
        SceneSplitVideoInfo video,
        IReadOnlyList<SceneSegment> segments,
        string thumbnailDirectory,
        IProgress<SceneExportProgress>? progress = null,
        Action<int, string>? onThumbnailReady = null,
        CancellationToken cancellationToken = default)
    {
        if (segments.Count == 0) return;
        if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
            throw new FileNotFoundException("未找到 ffmpeg。", ffmpegPath);

        Directory.CreateDirectory(thumbnailDirectory);
        int total = segments.Count;
        int completed = 0;
        int maxConcurrency = Math.Clamp(Environment.ProcessorCount / 4, 1, 3);
        using var gate = new SemaphoreSlim(maxConcurrency, maxConcurrency);

        var tasks = new List<Task>(total);
        for (int i = 0; i < total; i++)
        {
            int idx = i;
            SceneSegment seg = segments[i];
            tasks.Add(Task.Run(async () =>
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    double sampleTime = seg.StartSeconds + Math.Min(0.12, seg.DurationSeconds * 0.35);
                    sampleTime = Math.Clamp(sampleTime, 0.0, Math.Max(0.0, video.DurationSeconds - 0.02));
                    string outFile = Path.Combine(thumbnailDirectory, $"seg_{seg.Index:D4}.jpg");

                    bool ok = await RunThumbnailFfmpegAsync(ffmpegPath, video.VideoPath, sampleTime, outFile, cancellationToken)
                        .ConfigureAwait(false);
                    if (ok && File.Exists(outFile))
                        onThumbnailReady?.Invoke(idx, outFile);

                    int done = Interlocked.Increment(ref completed);
                    progress?.Report(new SceneExportProgress(
                        (double)done / total * 100.0,
                        $"正在生成封面 {done}/{total}",
                        done,
                        total));
                }
                finally
                {
                    gate.Release();
                }
            }, cancellationToken));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    public static async Task<SceneExportResult> ExportAsync(
        string ffmpegPath,
        SceneSplitVideoInfo video,
        IReadOnlyList<SceneSegment> segments,
        SceneExportOptions options,
        IProgress<SceneExportProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
            throw new FileNotFoundException("未找到 ffmpeg，请在设置中检查工具路径。", ffmpegPath);
        if (!File.Exists(video.VideoPath))
            throw new FileNotFoundException("找不到源视频文件。", video.VideoPath);
        if (segments is null || segments.Count == 0)
            throw new InvalidOperationException("当前没有可导出的片段。");

        string outputFolder = SceneSplitNaming.ResolveOutputFolder(video.VideoPath, options.ExportRootDirectory);
        Directory.CreateDirectory(outputFolder);

        // 仅清理上次本工具生成的旧分段文件（NNN_0.00s.mp4），避免重导减少段数时残留尾段，绝不碰其他文件。
        CleanPreviousGeneratedSegments(outputFolder);

        int totalSteps = segments.Count + (video.HasAudio ? 1 : 0);
        int completed = 0;
        string[] exportedVideos = new string[segments.Count];
        bool needsEvenPad = (video.Width % 2 != 0) || (video.Height % 2 != 0);

        int maxConcurrency = Math.Clamp(Environment.ProcessorCount / 4, 1, 3);
        using var gate = new SemaphoreSlim(maxConcurrency, maxConcurrency);
        var tasks = new List<Task>(segments.Count);

        for (int i = 0; i < segments.Count; i++)
        {
            int idx = i;
            SceneSegment seg = segments[i];
            string fileName = SceneSplitNaming.FormatSegmentFileName(idx + 1, seg.DurationSeconds, segments.Count);
            string destPath = Path.Combine(outputFolder, fileName);

            tasks.Add(Task.Run(async () =>
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await ExportSegmentReencodedAsync(
                        ffmpegPath,
                        video.VideoPath,
                        seg.StartSeconds,
                        seg.DurationSeconds,
                        destPath,
                        needsEvenPad,
                        cancellationToken).ConfigureAwait(false);

                    exportedVideos[idx] = destPath;
                    int done = Interlocked.Increment(ref completed);
                    progress?.Report(new SceneExportProgress(
                        (double)done / totalSteps * 100.0,
                        $"已导出 {fileName}（{done}/{totalSteps}）",
                        done,
                        totalSteps));
                }
                finally
                {
                    gate.Release();
                }
            }, cancellationToken));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        string? audioFile = null;
        if (video.HasAudio)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string audioDest = Path.Combine(outputFolder, SceneSplitNaming.AudioFileName);
            progress?.Report(new SceneExportProgress(
                (double)completed / totalSteps * 100.0,
                $"正在导出整段音频 {SceneSplitNaming.AudioFileName}...",
                completed,
                totalSteps));

            await ExportWholeAudioAsync(ffmpegPath, video.VideoPath, audioDest, cancellationToken)
                .ConfigureAwait(false);
            audioFile = audioDest;
            completed++;
            progress?.Report(new SceneExportProgress(100.0, "导出完成", completed, totalSteps));
        }
        else
        {
            progress?.Report(new SceneExportProgress(100.0, "导出完成（原片无音频轨）", completed, totalSteps));
        }

        return new SceneExportResult(
            OutputFolder: outputFolder,
            VideoFiles: exportedVideos,
            AudioFile: audioFile,
            HasAudio: video.HasAudio);
    }

    private static void CleanPreviousGeneratedSegments(string outputFolder)
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(outputFolder, "*.mp4", SearchOption.TopDirectoryOnly))
            {
                string name = Path.GetFileName(file);
                if (SceneSplitNaming.IsGeneratedSegmentFileName(name))
                {
                    try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static async Task ExportSegmentReencodedAsync(
        string ffmpegPath,
        string videoPath,
        double startSeconds,
        double durationSeconds,
        string outputPath,
        bool needsEvenPad,
        CancellationToken cancellationToken)
    {
        // 混合定位（前置粗跳 + 后置精跳）配合 libx264 重编码，确保长片秒跳且逐帧准切，绝不用 -c copy 无损快切。
        double preSeek = Math.Max(0.0, startSeconds - 2.0);
        double fineSeek = Math.Max(0.0, startSeconds - preSeek);
        double clampedDuration = Math.Max(0.04, durationSeconds);

        var startInfo = new ProcessStartInfo(ffmpegPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-loglevel");
        startInfo.ArgumentList.Add("error");
        startInfo.ArgumentList.Add("-nostdin");
        startInfo.ArgumentList.Add("-y");

        if (preSeek > 0.001)
        {
            startInfo.ArgumentList.Add("-ss");
            startInfo.ArgumentList.Add(preSeek.ToString("0.######", CultureInfo.InvariantCulture));
        }

        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add(videoPath);

        if (fineSeek > 0.0005)
        {
            startInfo.ArgumentList.Add("-ss");
            startInfo.ArgumentList.Add(fineSeek.ToString("0.######", CultureInfo.InvariantCulture));
        }

        startInfo.ArgumentList.Add("-t");
        startInfo.ArgumentList.Add(clampedDuration.ToString("0.######", CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("-map");
        startInfo.ArgumentList.Add("0:v:0");
        startInfo.ArgumentList.Add("-an");
        startInfo.ArgumentList.Add("-sn");
        startInfo.ArgumentList.Add("-dn");

        if (needsEvenPad)
        {
            startInfo.ArgumentList.Add("-vf");
            startInfo.ArgumentList.Add("pad=ceil(iw/2)*2:ceil(ih/2)*2");
        }

        startInfo.ArgumentList.Add("-c:v");
        startInfo.ArgumentList.Add("libx264");
        startInfo.ArgumentList.Add("-preset");
        startInfo.ArgumentList.Add("fast");
        startInfo.ArgumentList.Add("-crf");
        startInfo.ArgumentList.Add("18");
        startInfo.ArgumentList.Add("-pix_fmt");
        startInfo.ArgumentList.Add("yuv420p");
        startInfo.ArgumentList.Add("-threads");
        startInfo.ArgumentList.Add("2");
        startInfo.ArgumentList.Add("-movflags");
        startInfo.ArgumentList.Add("+faststart");
        startInfo.ArgumentList.Add(outputPath);

        await RunFfmpegCheckedAsync(startInfo, $"导出片段 {Path.GetFileName(outputPath)}", cancellationToken)
            .ConfigureAwait(false);

        var fi = new FileInfo(outputPath);
        if (!fi.Exists || fi.Length <= 0)
            throw new IOException($"片段导出结果为空：{outputPath}");
    }

    private static async Task ExportWholeAudioAsync(
        string ffmpegPath,
        string videoPath,
        string outputAudioPath,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(ffmpegPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-loglevel");
        startInfo.ArgumentList.Add("error");
        startInfo.ArgumentList.Add("-nostdin");
        startInfo.ArgumentList.Add("-y");
        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add(videoPath);
        startInfo.ArgumentList.Add("-map");
        startInfo.ArgumentList.Add("0:a:0");
        startInfo.ArgumentList.Add("-vn");
        startInfo.ArgumentList.Add("-sn");
        startInfo.ArgumentList.Add("-dn");
        startInfo.ArgumentList.Add("-c:a");
        startInfo.ArgumentList.Add("aac");
        startInfo.ArgumentList.Add("-b:a");
        startInfo.ArgumentList.Add("192k");
        startInfo.ArgumentList.Add("-movflags");
        startInfo.ArgumentList.Add("+faststart");
        startInfo.ArgumentList.Add(outputAudioPath);

        await RunFfmpegCheckedAsync(startInfo, $"导出整段音频 {Path.GetFileName(outputAudioPath)}", cancellationToken)
            .ConfigureAwait(false);

        var fi = new FileInfo(outputAudioPath);
        if (!fi.Exists || fi.Length <= 0)
            throw new IOException($"音频导出结果为空：{outputAudioPath}");
    }

    private static async Task<bool> RunThumbnailFfmpegAsync(
        string ffmpegPath,
        string videoPath,
        double timestampSeconds,
        string outputJpgPath,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(ffmpegPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-loglevel");
        startInfo.ArgumentList.Add("error");
        startInfo.ArgumentList.Add("-nostdin");
        startInfo.ArgumentList.Add("-y");
        startInfo.ArgumentList.Add("-ss");
        startInfo.ArgumentList.Add(timestampSeconds.ToString("0.######", CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add(videoPath);
        startInfo.ArgumentList.Add("-frames:v");
        startInfo.ArgumentList.Add("1");
        startInfo.ArgumentList.Add("-an");
        startInfo.ArgumentList.Add("-sn");
        startInfo.ArgumentList.Add("-dn");
        startInfo.ArgumentList.Add("-vf");
        startInfo.ArgumentList.Add("scale='min(320,iw)':-2");
        startInfo.ArgumentList.Add("-q:v");
        startInfo.ArgumentList.Add("5");
        startInfo.ArgumentList.Add(outputJpgPath);

        try
        {
            await RunFfmpegCheckedAsync(startInfo, "提取封面", cancellationToken).ConfigureAwait(false);
            return File.Exists(outputJpgPath) && new FileInfo(outputJpgPath).Length > 0;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<SceneSplitVideoInfo?> TryProbeWithFfprobeAsync(
        string ffprobePath,
        string videoPath,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(ffprobePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        startInfo.ArgumentList.Add("-v");
        startInfo.ArgumentList.Add("error");
        startInfo.ArgumentList.Add("-print_format");
        startInfo.ArgumentList.Add("json");
        startInfo.ArgumentList.Add("-show_format");
        startInfo.ArgumentList.Add("-show_streams");
        startInfo.ArgumentList.Add(videoPath);

        try
        {
            using var process = Process.Start(startInfo);
            if (process is null) return null;
            using CancellationTokenRegistration killReg = cancellationToken.Register(() => TryKillProcess(process));

            Task<string> outTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            Task<string> errTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            string json = await outTask.ConfigureAwait(false);
            _ = await errTask.ConfigureAwait(false);

            if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(json))
                return null;

            return ParseFfprobeJson(videoPath, json);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    internal static SceneSplitVideoInfo? ParseFfprobeJson(string videoPath, string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;

        double duration = 0.0;
        if (root.TryGetProperty("format", out JsonElement formatEl)
            && formatEl.TryGetProperty("duration", out JsonElement durEl)
            && TryParseDouble(durEl, out double formatDur))
        {
            duration = formatDur;
        }

        int width = 0;
        int height = 0;
        double fps = 0.0;
        int rotation = 0;
        string videoCodec = string.Empty;
        bool hasAudio = false;
        string audioCodec = string.Empty;
        double videoStreamDuration = 0.0;

        if (root.TryGetProperty("streams", out JsonElement streamsEl) && streamsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement stream in streamsEl.EnumerateArray())
            {
                string codecType = stream.TryGetProperty("codec_type", out JsonElement ct) ? ct.GetString() ?? "" : "";
                if (string.Equals(codecType, "video", StringComparison.OrdinalIgnoreCase) && width == 0)
                {
                    if (stream.TryGetProperty("width", out JsonElement wEl) && wEl.TryGetInt32(out int w)) width = w;
                    if (stream.TryGetProperty("height", out JsonElement hEl) && hEl.TryGetInt32(out int h)) height = h;
                    if (stream.TryGetProperty("codec_name", out JsonElement vcEl)) videoCodec = vcEl.GetString() ?? string.Empty;
                    if (stream.TryGetProperty("duration", out JsonElement sdEl) && TryParseDouble(sdEl, out double sd))
                        videoStreamDuration = sd;

                    if (stream.TryGetProperty("avg_frame_rate", out JsonElement afrEl)
                        && TryParseRational(afrEl.GetString(), out double parsedAfr) && parsedAfr > 1.0 && parsedAfr <= 240.0)
                    {
                        fps = parsedAfr;
                    }
                    else if (stream.TryGetProperty("r_frame_rate", out JsonElement rfrEl)
                        && TryParseRational(rfrEl.GetString(), out double parsedRfr) && parsedRfr > 1.0 && parsedRfr <= 240.0)
                    {
                        fps = parsedRfr;
                    }

                    rotation = ReadRotationDegrees(stream);
                }
                else if (string.Equals(codecType, "audio", StringComparison.OrdinalIgnoreCase) && !hasAudio)
                {
                    hasAudio = true;
                    if (stream.TryGetProperty("codec_name", out JsonElement acEl)) audioCodec = acEl.GetString() ?? string.Empty;
                }
            }
        }

        if (duration <= 0.0 && videoStreamDuration > 0.0)
            duration = videoStreamDuration;

        if (Math.Abs(rotation) % 180 == 90 && width > 0 && height > 0)
            (width, height) = (height, width);

        if (duration <= 0.0 || width <= 0 || height <= 0)
            return null;

        return new SceneSplitVideoInfo(
            VideoPath: Path.GetFullPath(videoPath),
            DurationSeconds: duration,
            Fps: fps > 1.0 ? fps : 30.0,
            Width: width,
            Height: height,
            HasAudio: hasAudio,
            VideoCodec: videoCodec,
            AudioCodec: audioCodec);
    }

    private static int ReadRotationDegrees(JsonElement stream)
    {
        if (stream.TryGetProperty("tags", out JsonElement tags)
            && tags.TryGetProperty("rotate", out JsonElement rotTag)
            && TryParseDouble(rotTag, out double tagDeg))
        {
            return (int)Math.Round(tagDeg);
        }

        if (stream.TryGetProperty("side_data_list", out JsonElement list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in list.EnumerateArray())
            {
                if (item.TryGetProperty("rotation", out JsonElement rot) && TryParseDouble(rot, out double deg))
                    return (int)Math.Round(deg);
            }
        }
        return 0;
    }

    private static bool TryParseDouble(JsonElement el, out double value)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out value)) return true;
        if (el.ValueKind == JsonValueKind.String
            && double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            return true;
        value = 0.0;
        return false;
    }

    private static bool TryParseRational(string? text, out double value)
    {
        value = 0.0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        int slash = text.IndexOf('/');
        if (slash < 0)
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

        if (double.TryParse(text.AsSpan(0, slash), NumberStyles.Float, CultureInfo.InvariantCulture, out double num)
            && double.TryParse(text.AsSpan(slash + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out double den)
            && den > 0.0)
        {
            value = num / den;
            return true;
        }
        return false;
    }

    private static async Task RunFfmpegCheckedAsync(
        ProcessStartInfo startInfo,
        string actionName,
        CancellationToken cancellationToken)
    {
        using var process = Process.Start(startInfo) ?? throw new IOException($"无法启动 ffmpeg（{actionName}）。");
        using CancellationTokenRegistration killReg = cancellationToken.Register(() => TryKillProcess(process));

        Task<string> outTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        Task<string> errTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKillProcess(process);
            throw;
        }

        _ = await outTask.ConfigureAwait(false);
        string stderr = await errTask.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            string msg = string.IsNullOrWhiteSpace(stderr) ? $"退出码 {process.ExitCode}" : stderr.Trim();
            throw new IOException($"{actionName}失败：{msg}");
        }
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, int count, CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < count)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
                return false;
            offset += read;
        }
        return true;
    }

    private static void TryKillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch { }
    }
}
