#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Services.FormatConvert.EncryptedMusic;

namespace MediaTools.Services.FormatConvert;

/// <summary>
/// 聚合格式转换核心执行服务：
/// - 音频无损互转（FLAC ↔ WAV）与常用有损转换（MP3/AAC/OGG）
/// - 视频换封装优先无损流复制（-c copy），仅在编解码不兼容时自动降级转码并如实标记 UsedTranscode=true
/// - 视频提取音频（无损 FLAC/WAV 与 MP3/AAC/OGG）
/// - 图片转换（PNG/WebP 无损优先 + WebP/JPG 有损）
/// - 加密音乐无损原样还原（不依赖 FFmpeg），支持改选目标格式后的二次转换
/// - 绝不改动原文件、同名自动追加后缀、无显卡型号硬编码、支持单项和全局实时取消
/// </summary>
public sealed class FormatConversionService
{
    private static readonly Regex DurationRegex = new(@"Duration:\s*(\d{2}):(\d{2}):(\d{2})(?:\.(\d+))?", RegexOptions.Compiled);

    public async Task<MediaStreamInfo> ProbeMediaAsync(string sourcePath, string? ffprobePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath)
            || string.IsNullOrWhiteSpace(ffprobePath) || !File.Exists(ffprobePath))
            return MediaStreamInfo.Empty;

        try
        {
            var start = new ProcessStartInfo(ffprobePath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.ArgumentList.Add("-v");
            start.ArgumentList.Add("error");
            start.ArgumentList.Add("-print_format");
            start.ArgumentList.Add("json");
            start.ArgumentList.Add("-show_format");
            start.ArgumentList.Add("-show_streams");
            start.ArgumentList.Add(sourcePath);

            using var process = Process.Start(start);
            if (process is null) return MediaStreamInfo.Empty;

            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                TryKillProcessTree(process);
                return MediaStreamInfo.Empty;
            }

            string json = await stdoutTask.ConfigureAwait(false);
            _ = await stderrTask.ConfigureAwait(false);
            if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(json))
                return MediaStreamInfo.Empty;

            return ParseFfprobeJson(json);
        }
        catch
        {
            return MediaStreamInfo.Empty;
        }
    }

    internal static MediaStreamInfo ParseFfprobeJson(string json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            double duration = 0;
            if (doc.RootElement.TryGetProperty("format", out JsonElement formatEl)
                && formatEl.TryGetProperty("duration", out JsonElement durEl)
                && double.TryParse(durEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double d)
                && double.IsFinite(d) && d > 0)
            {
                duration = d;
            }

            string videoCodec = string.Empty;
            string audioCodec = string.Empty;
            bool hasVideo = false;
            bool hasAudio = false;
            int audioBits = 0;
            int width = 0;
            int height = 0;

            if (doc.RootElement.TryGetProperty("streams", out JsonElement streamsEl)
                && streamsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement stream in streamsEl.EnumerateArray())
                {
                    string codecType = stream.TryGetProperty("codec_type", out JsonElement ct) ? (ct.GetString() ?? string.Empty) : string.Empty;
                    string codecName = stream.TryGetProperty("codec_name", out JsonElement cn) ? (cn.GetString() ?? string.Empty) : string.Empty;
                    if (codecType == "video" && !hasVideo)
                    {
                        // 忽略 MP3 附带封面图（attached_pic=1）
                        bool attachedPic = stream.TryGetProperty("disposition", out JsonElement disp)
                            && disp.TryGetProperty("attached_pic", out JsonElement ap)
                            && ap.ValueKind == JsonValueKind.Number && ap.GetInt32() == 1;
                        if (attachedPic) continue;

                        hasVideo = true;
                        videoCodec = codecName;
                        if (stream.TryGetProperty("width", out JsonElement w) && w.ValueKind == JsonValueKind.Number) width = w.GetInt32();
                        if (stream.TryGetProperty("height", out JsonElement h) && h.ValueKind == JsonValueKind.Number) height = h.GetInt32();
                    }
                    else if (codecType == "audio" && !hasAudio)
                    {
                        hasAudio = true;
                        audioCodec = codecName;
                        if (stream.TryGetProperty("bits_per_raw_sample", out JsonElement bprs)
                            && int.TryParse(bprs.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int bits) && bits > 0)
                        {
                            audioBits = bits;
                        }
                        else if (stream.TryGetProperty("sample_fmt", out JsonElement sf))
                        {
                            string sampleFmt = sf.GetString() ?? string.Empty;
                            if (sampleFmt.Contains("32", StringComparison.Ordinal) || sampleFmt.Contains("24", StringComparison.Ordinal))
                                audioBits = 24;
                        }
                    }

                    if (duration <= 0 && stream.TryGetProperty("duration", out JsonElement sd)
                        && double.TryParse(sd.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double sDur)
                        && double.IsFinite(sDur) && sDur > 0)
                    {
                        duration = sDur;
                    }
                }
            }

            return new MediaStreamInfo(true, duration, videoCodec, audioCodec, hasVideo, hasAudio, audioBits, width, height);
        }
        catch
        {
            return MediaStreamInfo.Empty;
        }
    }

    public async Task<FormatConvertResult> ConvertAsync(
        FormatConvertRequest request,
        FormatOutputPathResolver pathResolver,
        IProgress<FormatConvertProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.SourcePath) || !File.Exists(request.SourcePath))
            return FormatConvertResult.Fail("源文件不存在或已被移动。");

        FormatTargetOption? target = FormatConvertCatalog.FindTarget(request.Category, request.TargetId);
        if (target is null)
            return FormatConvertResult.Fail($"不支持的目标格式：{request.TargetId}");

        string outputDir = pathResolver.ResolveOutputDirectory(request.SourcePath, request.OutputDirectory);
        try
        {
            Directory.CreateDirectory(outputDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return FormatConvertResult.Fail("无法创建输出目录：" + ex.Message);
        }

        if (request.Category == FormatMediaCategory.EncryptedMusic)
        {
            return await ConvertEncryptedMusicAsync(request, target, pathResolver, outputDir, progress, cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(request.FfmpegPath) || !File.Exists(request.FfmpegPath))
            return FormatConvertResult.Fail("未找到 FFmpeg，请在“设置 → 外部工具”中下载或指定路径。");

        MediaStreamInfo streamInfo = request.StreamInfo ?? MediaStreamInfo.Empty;
        if (!streamInfo.Probed && request.Category is FormatMediaCategory.Video or FormatMediaCategory.Audio
            && !string.IsNullOrWhiteSpace(request.FfprobePath) && File.Exists(request.FfprobePath))
        {
            streamInfo = await ProbeMediaAsync(request.SourcePath, request.FfprobePath, cancellationToken).ConfigureAwait(false);
        }

        return request.Category switch
        {
            FormatMediaCategory.Audio => await ConvertAudioAsync(request, target, streamInfo, pathResolver, progress, cancellationToken).ConfigureAwait(false),
            FormatMediaCategory.Video when target.IsAudioExtraction => await ExtractVideoAudioAsync(request, target, streamInfo, pathResolver, progress, cancellationToken).ConfigureAwait(false),
            FormatMediaCategory.Video => await ConvertVideoContainerAsync(request, target, streamInfo, pathResolver, progress, cancellationToken).ConfigureAwait(false),
            FormatMediaCategory.Image => await ConvertImageAsync(request, target, pathResolver, progress, cancellationToken).ConfigureAwait(false),
            _ => FormatConvertResult.Fail("暂不支持的媒体分类。")
        };
    }

    private async Task<FormatConvertResult> ConvertEncryptedMusicAsync(
        FormatConvertRequest request,
        FormatTargetOption target,
        FormatOutputPathResolver pathResolver,
        string outputDir,
        IProgress<FormatConvertProgress>? progress,
        CancellationToken cancellationToken)
    {
        string decryptTemp = Path.Combine(outputDir, $".mtdec_{Guid.NewGuid():N}.tmp");
        string? finalPath = null;
        string? convertTemp = null;
        try
        {
            progress?.Report(new FormatConvertProgress(0, "正在还原加密音乐", false));
            bool needsFollowupConvert = !target.IsOriginalRestore;
            var decryptProgress = new Progress<double>(pct =>
            {
                double scaled = needsFollowupConvert ? pct * 0.5 : pct;
                progress?.Report(new FormatConvertProgress(scaled, "正在还原加密音乐", false));
            });

            EncryptedDecryptOutcome dec = await EncryptedMusicDecryptor.DecryptToTempFileAsync(
                request.SourcePath, decryptTemp, request.DecryptOptions, decryptProgress, cancellationToken).ConfigureAwait(false);

            if (!dec.Success)
            {
                TryDeleteQuietly(decryptTemp);
                return FormatConvertResult.Fail(dec.ErrorMessage);
            }

            string innerExt = dec.DetectedExtension;
            // 原样还原，或者解密出的真实格式已经等于目标格式 → 零转码直接落盘！
            if (target.IsOriginalRestore || innerExt.Equals(target.Extension, StringComparison.OrdinalIgnoreCase))
            {
                finalPath = pathResolver.ReserveUniquePath(request.SourcePath, request.OutputDirectory, innerExt);
                File.Move(decryptTemp, finalPath, overwrite: false);
                progress?.Report(new FormatConvertProgress(100, "已完成", false));
                return FormatConvertResult.Ok(finalPath, innerExt, false, $"无损还原 · {innerExt.TrimStart('.').ToUpperInvariant()}");
            }

            // 用户显式指定转为其他音频格式：需要 FFmpeg
            if (string.IsNullOrWhiteSpace(request.FfmpegPath) || !File.Exists(request.FfmpegPath))
            {
                TryDeleteQuietly(decryptTemp);
                return FormatConvertResult.Fail($"已还原为 {innerExt}，转为 {target.ShortName} 需要 FFmpeg（可在“设置 → 外部工具”下载）。");
            }

            // 重命名临时文件带真实扩展名以便 FFmpeg 准确识别
            string decryptWithExt = decryptTemp + innerExt;
            File.Move(decryptTemp, decryptWithExt, overwrite: true);
            decryptTemp = decryptWithExt;

            MediaStreamInfo streamInfo = await ProbeMediaAsync(decryptTemp, request.FfprobePath, cancellationToken).ConfigureAwait(false);
            finalPath = pathResolver.ReserveUniquePath(request.SourcePath, request.OutputDirectory, target.Extension);
            convertTemp = FormatOutputPathResolver.CreateSiblingTempPath(finalPath, target.Extension);

            List<string> args = BuildAudioFfmpegArgs(decryptTemp, convertTemp, target.Id, streamInfo);
            var convProgress = new Progress<double>(pct =>
                progress?.Report(new FormatConvertProgress(50.0 + pct * 0.5, $"正在转为 {target.ShortName}", !target.IsLossless)));

            var run = await RunFfmpegAsync(request.FfmpegPath, args, streamInfo.DurationSeconds, convProgress, cancellationToken).ConfigureAwait(false);
            if (run.Cancelled)
            {
                pathResolver.Release(finalPath);
                return FormatConvertResult.Canceled();
            }
            if (!run.Success)
            {
                pathResolver.Release(finalPath);
                return FormatConvertResult.Fail(run.ErrorMessage);
            }

            File.Move(convertTemp, finalPath, overwrite: false);
            progress?.Report(new FormatConvertProgress(100, "已完成", !target.IsLossless));
            return FormatConvertResult.Ok(finalPath, target.Extension, !target.IsLossless,
                target.IsLossless ? $"无损 · {target.ShortName}" : $"已完成 · {target.ShortName}");
        }
        catch (OperationCanceledException)
        {
            if (finalPath is not null) pathResolver.Release(finalPath);
            return FormatConvertResult.Canceled();
        }
        catch (Exception ex)
        {
            if (finalPath is not null) pathResolver.Release(finalPath);
            return FormatConvertResult.Fail("转换失败：" + ex.Message);
        }
        finally
        {
            TryDeleteQuietly(decryptTemp);
            if (convertTemp is not null) TryDeleteQuietly(convertTemp);
        }
    }

    private async Task<FormatConvertResult> ConvertAudioAsync(
        FormatConvertRequest request,
        FormatTargetOption target,
        MediaStreamInfo streamInfo,
        FormatOutputPathResolver pathResolver,
        IProgress<FormatConvertProgress>? progress,
        CancellationToken cancellationToken)
    {
        string finalPath = pathResolver.ReserveUniquePath(request.SourcePath, request.OutputDirectory, target.Extension);
        string tempPath = FormatOutputPathResolver.CreateSiblingTempPath(finalPath, target.Extension);
        try
        {
            progress?.Report(new FormatConvertProgress(0, $"正在转为 {target.ShortName}", false));
            List<string> args = BuildAudioFfmpegArgs(request.SourcePath, tempPath, target.Id, streamInfo);
            var innerProgress = new Progress<double>(pct =>
                progress?.Report(new FormatConvertProgress(pct, $"正在转为 {target.ShortName}", false)));

            var run = await RunFfmpegAsync(request.FfmpegPath!, args, streamInfo.DurationSeconds, innerProgress, cancellationToken).ConfigureAwait(false);
            if (run.Cancelled)
            {
                pathResolver.Release(finalPath);
                return FormatConvertResult.Canceled();
            }
            if (!run.Success)
            {
                pathResolver.Release(finalPath);
                return FormatConvertResult.Fail(run.ErrorMessage);
            }

            File.Move(tempPath, finalPath, overwrite: false);
            progress?.Report(new FormatConvertProgress(100, "已完成", false));
            return FormatConvertResult.Ok(finalPath, target.Extension, false,
                target.IsLossless ? $"无损 · {target.ShortName}" : $"已完成 · {target.ShortName}");
        }
        catch (OperationCanceledException)
        {
            pathResolver.Release(finalPath);
            return FormatConvertResult.Canceled();
        }
        catch (Exception ex)
        {
            pathResolver.Release(finalPath);
            return FormatConvertResult.Fail("音频转换失败：" + ex.Message);
        }
        finally
        {
            TryDeleteQuietly(tempPath);
        }
    }

    private async Task<FormatConvertResult> ExtractVideoAudioAsync(
        FormatConvertRequest request,
        FormatTargetOption target,
        MediaStreamInfo streamInfo,
        FormatOutputPathResolver pathResolver,
        IProgress<FormatConvertProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (streamInfo.Probed && !streamInfo.HasAudio)
            return FormatConvertResult.Fail("该视频不包含音轨，无法提取音频。");

        string audioTargetId = target.Id.StartsWith("extract:", StringComparison.OrdinalIgnoreCase)
            ? target.Id["extract:".Length..]
            : target.Id;

        string finalPath = pathResolver.ReserveUniquePath(request.SourcePath, request.OutputDirectory, target.Extension);
        string tempPath = FormatOutputPathResolver.CreateSiblingTempPath(finalPath, target.Extension);
        try
        {
            progress?.Report(new FormatConvertProgress(0, $"正在提取 {target.ShortName}", false));
            List<string> args = BuildAudioFfmpegArgs(request.SourcePath, tempPath, audioTargetId, streamInfo, explicitAudioMap: true);
            var innerProgress = new Progress<double>(pct =>
                progress?.Report(new FormatConvertProgress(pct, $"正在提取 {target.ShortName}", false)));

            var run = await RunFfmpegAsync(request.FfmpegPath!, args, streamInfo.DurationSeconds, innerProgress, cancellationToken).ConfigureAwait(false);
            if (run.Cancelled)
            {
                pathResolver.Release(finalPath);
                return FormatConvertResult.Canceled();
            }
            if (!run.Success)
            {
                pathResolver.Release(finalPath);
                if (run.RawStderr.Contains("matches no streams", StringComparison.OrdinalIgnoreCase)
                    || run.RawStderr.Contains("does not contain any stream", StringComparison.OrdinalIgnoreCase))
                    return FormatConvertResult.Fail("该视频不包含音轨，无法提取音频。");
                return FormatConvertResult.Fail(run.ErrorMessage);
            }

            File.Move(tempPath, finalPath, overwrite: false);
            progress?.Report(new FormatConvertProgress(100, "已完成", false));
            return FormatConvertResult.Ok(finalPath, target.Extension, false,
                target.IsLossless ? $"已提取无损 · {target.ShortName}" : $"已提取 · {target.ShortName}");
        }
        catch (OperationCanceledException)
        {
            pathResolver.Release(finalPath);
            return FormatConvertResult.Canceled();
        }
        catch (Exception ex)
        {
            pathResolver.Release(finalPath);
            return FormatConvertResult.Fail("音频提取失败：" + ex.Message);
        }
        finally
        {
            TryDeleteQuietly(tempPath);
        }
    }

    private async Task<FormatConvertResult> ConvertVideoContainerAsync(
        FormatConvertRequest request,
        FormatTargetOption target,
        MediaStreamInfo streamInfo,
        FormatOutputPathResolver pathResolver,
        IProgress<FormatConvertProgress>? progress,
        CancellationToken cancellationToken)
    {
        string container = target.Id.ToLowerInvariant();
        string finalPath = pathResolver.ReserveUniquePath(request.SourcePath, request.OutputDirectory, target.Extension);
        string tempPath = FormatOutputPathResolver.CreateSiblingTempPath(finalPath, target.Extension);

        try
        {
            bool tryStreamCopyFirst = !streamInfo.Probed
                ? container != "webm" || Path.GetExtension(request.SourcePath).Equals(".webm", StringComparison.OrdinalIgnoreCase)
                : FormatConvertCatalog.CanRemuxStreams(streamInfo.VideoCodec, streamInfo.AudioCodec, streamInfo.HasVideo, streamInfo.HasAudio, container);

            if (tryStreamCopyFirst)
            {
                progress?.Report(new FormatConvertProgress(0, $"正在无损换封装 ({target.ShortName})", false));
                List<string> remuxArgs = BuildVideoRemuxArgs(request.SourcePath, tempPath, container);
                var remuxProgress = new Progress<double>(pct =>
                    progress?.Report(new FormatConvertProgress(pct, $"正在无损换封装 ({target.ShortName})", false)));

                var remuxRun = await RunFfmpegAsync(request.FfmpegPath!, remuxArgs, streamInfo.DurationSeconds, remuxProgress, cancellationToken).ConfigureAwait(false);
                if (remuxRun.Cancelled)
                {
                    pathResolver.Release(finalPath);
                    return FormatConvertResult.Canceled();
                }
                if (remuxRun.Success && File.Exists(tempPath) && new FileInfo(tempPath).Length > 0)
                {
                    File.Move(tempPath, finalPath, overwrite: false);
                    progress?.Report(new FormatConvertProgress(100, "已完成", false));
                    return FormatConvertResult.Ok(finalPath, target.Extension, usedTranscode: false, $"无损换封装 · {target.ShortName}");
                }
                TryDeleteQuietly(tempPath);
            }

            // 必须重编码时如实标记 UsedTranscode = true
            progress?.Report(new FormatConvertProgress(0, $"正在转码 ({target.ShortName})", true));
            List<string> transcodeArgs = BuildVideoTranscodeArgs(request.SourcePath, tempPath, container, streamInfo);
            var transcodeProgress = new Progress<double>(pct =>
                progress?.Report(new FormatConvertProgress(pct, $"正在转码 ({target.ShortName})", true)));

            var run = await RunFfmpegAsync(request.FfmpegPath!, transcodeArgs, streamInfo.DurationSeconds, transcodeProgress, cancellationToken).ConfigureAwait(false);
            if (run.Cancelled)
            {
                pathResolver.Release(finalPath);
                return FormatConvertResult.Canceled();
            }
            if (!run.Success)
            {
                pathResolver.Release(finalPath);
                return FormatConvertResult.Fail(run.ErrorMessage);
            }

            File.Move(tempPath, finalPath, overwrite: false);
            progress?.Report(new FormatConvertProgress(100, "已完成", true));
            return FormatConvertResult.Ok(finalPath, target.Extension, usedTranscode: true, $"转码完成 · {target.ShortName}");
        }
        catch (OperationCanceledException)
        {
            pathResolver.Release(finalPath);
            return FormatConvertResult.Canceled();
        }
        catch (Exception ex)
        {
            pathResolver.Release(finalPath);
            return FormatConvertResult.Fail("视频转换失败：" + ex.Message);
        }
        finally
        {
            TryDeleteQuietly(tempPath);
        }
    }

    private async Task<FormatConvertResult> ConvertImageAsync(
        FormatConvertRequest request,
        FormatTargetOption target,
        FormatOutputPathResolver pathResolver,
        IProgress<FormatConvertProgress>? progress,
        CancellationToken cancellationToken)
    {
        string finalPath = pathResolver.ReserveUniquePath(request.SourcePath, request.OutputDirectory, target.Extension);
        string tempPath = FormatOutputPathResolver.CreateSiblingTempPath(finalPath, target.Extension);
        try
        {
            progress?.Report(new FormatConvertProgress(15, $"正在转为 {target.ShortName}", false));
            List<string> args = BuildImageFfmpegArgs(request.SourcePath, tempPath, target.Id);
            var run = await RunFfmpegAsync(request.FfmpegPath!, args, 0, null, cancellationToken).ConfigureAwait(false);
            if (run.Cancelled)
            {
                pathResolver.Release(finalPath);
                return FormatConvertResult.Canceled();
            }
            if (!run.Success)
            {
                pathResolver.Release(finalPath);
                return FormatConvertResult.Fail(run.ErrorMessage);
            }

            File.Move(tempPath, finalPath, overwrite: false);
            progress?.Report(new FormatConvertProgress(100, "已完成", false));
            return FormatConvertResult.Ok(finalPath, target.Extension, false,
                target.IsLossless ? $"无损 · {target.ShortName}" : $"已完成 · {target.ShortName}");
        }
        catch (OperationCanceledException)
        {
            pathResolver.Release(finalPath);
            return FormatConvertResult.Canceled();
        }
        catch (Exception ex)
        {
            pathResolver.Release(finalPath);
            return FormatConvertResult.Fail("图片转换失败：" + ex.Message);
        }
        finally
        {
            TryDeleteQuietly(tempPath);
        }
    }

    internal static List<string> BuildAudioFfmpegArgs(
        string inputPath,
        string outputPath,
        string audioTargetId,
        MediaStreamInfo streamInfo,
        bool explicitAudioMap = false)
    {
        var args = new List<string>
        {
            "-hide_banner", "-nostdin", "-y",
            "-loglevel", "info",
            "-progress", "pipe:1", "-nostats",
            "-i", inputPath,
            "-vn",
            "-map_metadata", "0"
        };
        if (explicitAudioMap)
        {
            args.Add("-map");
            args.Add("0:a:0");
        }

        switch (audioTargetId.ToLowerInvariant())
        {
            case "flac":
                args.AddRange(new[] { "-c:a", "flac", "-compression_level", "5" });
                break;
            case "wav":
                string pcmCodec = streamInfo.AudioBitsPerSample >= 24 ? "pcm_s24le" : "pcm_s16le";
                args.AddRange(new[] { "-c:a", pcmCodec });
                break;
            case "mp3":
                args.AddRange(new[] { "-c:a", "libmp3lame", "-b:a", "320k" });
                break;
            case "aac":
                args.AddRange(new[] { "-c:a", "aac", "-b:a", "256k" });
                break;
            case "ogg":
                args.AddRange(new[] { "-c:a", "libvorbis", "-q:a", "6" });
                break;
            default:
                args.AddRange(new[] { "-c:a", "flac" });
                break;
        }

        args.Add(outputPath);
        return args;
    }

    internal static List<string> BuildVideoRemuxArgs(string inputPath, string outputPath, string container)
    {
        var args = new List<string>
        {
            "-hide_banner", "-nostdin", "-y",
            "-loglevel", "info",
            "-progress", "pipe:1", "-nostats",
            "-i", inputPath,
            "-map", "0:v:0?",
            "-map", "0:a?",
            "-map_metadata", "0",
            "-c", "copy"
        };
        if (container is "mp4" or "mov")
        {
            args.Add("-movflags");
            args.Add("+faststart");
        }
        args.Add(outputPath);
        return args;
    }

    internal static List<string> BuildVideoTranscodeArgs(
        string inputPath,
        string outputPath,
        string container,
        MediaStreamInfo streamInfo)
    {
        var args = new List<string>
        {
            "-hide_banner", "-nostdin", "-y",
            "-loglevel", "info",
            "-progress", "pipe:1", "-nostats",
            "-i", inputPath,
            "-map", "0:v:0?",
            "-map", "0:a?",
            "-map_metadata", "0"
        };

        bool canCopyVideo = streamInfo.Probed && streamInfo.HasVideo
            && !string.IsNullOrEmpty(streamInfo.VideoCodec)
            && FormatConvertCatalog.IsVideoCodecCompatible(streamInfo.VideoCodec, container);

        switch (container)
        {
            case "webm":
                if (canCopyVideo)
                    args.AddRange(new[] { "-c:v", "copy" });
                else
                    args.AddRange(new[] { "-c:v", "libvpx-vp9", "-crf", "28", "-b:v", "0", "-deadline", "good", "-cpu-used", "2", "-row-mt", "1" });
                args.AddRange(new[] { "-c:a", "libopus", "-b:a", "192k" });
                break;

            case "mkv":
                if (canCopyVideo)
                    args.AddRange(new[] { "-c:v", "copy" });
                else
                    args.AddRange(new[] { "-c:v", "libx264", "-crf", "18", "-preset", "medium", "-pix_fmt", "yuv420p" });
                args.AddRange(new[] { "-c:a", "flac" });
                break;

            default: // mp4 / mov
                if (canCopyVideo)
                    args.AddRange(new[] { "-c:v", "copy" });
                else
                    args.AddRange(new[] { "-c:v", "libx264", "-crf", "18", "-preset", "medium", "-pix_fmt", "yuv420p" });
                args.AddRange(new[] { "-c:a", "aac", "-b:a", "256k", "-movflags", "+faststart" });
                break;
        }

        args.Add(outputPath);
        return args;
    }

    internal static List<string> BuildImageFfmpegArgs(string inputPath, string outputPath, string imageTargetId)
    {
        var args = new List<string>
        {
            "-hide_banner", "-nostdin", "-y",
            "-loglevel", "error",
            "-i", inputPath,
            "-frames:v", "1",
            "-update", "1"
        };

        switch (imageTargetId.ToLowerInvariant())
        {
            case "png":
                args.AddRange(new[] { "-c:v", "png", "-compression_level", "6" });
                break;
            case "webp-lossless":
                args.AddRange(new[] { "-c:v", "libwebp", "-lossless", "1", "-compression_level", "4" });
                break;
            case "webp":
                args.AddRange(new[] { "-c:v", "libwebp", "-quality", "90" });
                break;
            case "jpg":
                args.AddRange(new[] { "-q:v", "2" });
                break;
            default:
                args.AddRange(new[] { "-c:v", "png" });
                break;
        }

        args.Add(outputPath);
        return args;
    }

    private sealed record FfmpegRunOutcome(bool Success, bool Cancelled, string ErrorMessage, string RawStderr);

    private static async Task<FfmpegRunOutcome> RunFfmpegAsync(
        string ffmpegPath,
        IReadOnlyList<string> arguments,
        double knownDurationSeconds,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(ffmpegPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string arg in arguments) start.ArgumentList.Add(arg);

        using var process = Process.Start(start);
        if (process is null)
            return new FfmpegRunOutcome(false, false, "无法启动 FFmpeg 进程。", string.Empty);

        double durationSeconds = knownDurationSeconds;
        var stderrLines = new List<string>(32);

        using CancellationTokenRegistration cancelReg = cancellationToken.Register(() => TryKillProcessTree(process));

        Task readStderr = Task.Run(async () =>
        {
            try
            {
                string? line;
                while ((line = await process.StandardError.ReadLineAsync().ConfigureAwait(false)) is not null)
                {
                    if (durationSeconds <= 0)
                    {
                        Match m = DurationRegex.Match(line);
                        if (m.Success)
                        {
                            double h = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                            double min = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                            double sec = double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
                            double frac = m.Groups[4].Success ? double.Parse("0." + m.Groups[4].Value, CultureInfo.InvariantCulture) : 0;
                            double parsed = h * 3600 + min * 60 + sec + frac;
                            if (parsed > 0) Volatile.Write(ref durationSeconds, parsed);
                        }
                    }

                    lock (stderrLines)
                    {
                        if (stderrLines.Count >= 40) stderrLines.RemoveAt(0);
                        stderrLines.Add(line);
                    }
                }
            }
            catch { }
        });

        Task readStdout = Task.Run(async () =>
        {
            try
            {
                string? line;
                while ((line = await process.StandardOutput.ReadLineAsync().ConfigureAwait(false)) is not null)
                {
                    if (progress is null) continue;
                    if (line.StartsWith("out_time_us=", StringComparison.Ordinal))
                    {
                        if (long.TryParse(line.AsSpan("out_time_us=".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out long us) && us >= 0)
                        {
                            double dur = Volatile.Read(ref durationSeconds);
                            if (dur > 0)
                            {
                                double pct = Math.Clamp(us / 1_000_000.0 / dur * 100.0, 0.0, 99.0);
                                progress.Report(pct);
                            }
                        }
                    }
                    else if (line.Equals("progress=end", StringComparison.Ordinal))
                    {
                        progress.Report(100.0);
                    }
                }
            }
            catch { }
        });

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            await Task.WhenAll(readStdout, readStderr).ConfigureAwait(false);
            return new FfmpegRunOutcome(false, true, "已取消", string.Empty);
        }

        await Task.WhenAll(readStdout, readStderr).ConfigureAwait(false);
        if (cancellationToken.IsCancellationRequested)
            return new FfmpegRunOutcome(false, true, "已取消", string.Empty);

        string rawStderr;
        lock (stderrLines) rawStderr = string.Join("\n", stderrLines);
        if (process.ExitCode == 0)
            return new FfmpegRunOutcome(true, false, string.Empty, rawStderr);

        string concise = ExtractConciseFfmpegError(stderrLines);
        return new FfmpegRunOutcome(false, false, concise, rawStderr);
    }

    private static string ExtractConciseFfmpegError(List<string> lines)
    {
        lock (lines)
        {
            for (int i = lines.Count - 1; i >= 0; i--)
            {
                string trimmed = lines[i].Trim();
                if (trimmed.Length == 0) continue;
                if (trimmed.StartsWith("frame=", StringComparison.OrdinalIgnoreCase)) continue;
                if (trimmed.Contains("Invalid data found", StringComparison.OrdinalIgnoreCase))
                    return "源文件数据损坏或不是有效的媒体格式。";
                if (trimmed.Contains("No such file", StringComparison.OrdinalIgnoreCase))
                    return "无法访问源文件或输出路径。";
                if (trimmed.Contains("Permission denied", StringComparison.OrdinalIgnoreCase))
                    return "输出目录权限不足，无法写入文件。";
                if (trimmed.Contains("No space left", StringComparison.OrdinalIgnoreCase))
                    return "磁盘空间不足，无法写入输出文件。";
                if (trimmed.Length > 110) trimmed = trimmed[..110] + "…";
                return "FFmpeg 转换失败：" + trimmed;
            }
        }
        return "FFmpeg 转换失败（返回非零退出码）。";
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch { }
    }

    private static void TryDeleteQuietly(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }
}
