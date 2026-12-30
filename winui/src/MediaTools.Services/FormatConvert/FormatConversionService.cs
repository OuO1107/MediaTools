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
using MediaTools.Services.Native;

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
            return await Task.Run(() => FormatNative.Probe(sourcePath, ffprobePath, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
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
            return FormatNative.ParseFfprobeJson(json);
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
            FormatMediaCategory.Audio or FormatMediaCategory.Video =>
                await ConvertOrdinaryAsync(request, target, streamInfo, pathResolver, progress, cancellationToken).ConfigureAwait(false),
            FormatMediaCategory.Image => await ConvertImageAsync(request, pathResolver, progress, cancellationToken).ConfigureAwait(false),
            _ => FormatConvertResult.Fail("暂不支持的媒体分类。")
        };
    }

    private async Task<FormatConvertResult> ConvertOrdinaryAsync(
        FormatConvertRequest request,
        FormatTargetOption target,
        MediaStreamInfo streamInfo,
        FormatOutputPathResolver pathResolver,
        IProgress<FormatConvertProgress>? progress,
        CancellationToken cancellationToken)
    {
        string finalPath = pathResolver.ReserveUniquePath(request.SourcePath, request.OutputDirectory, target.Extension);
        bool published = false;
        try
        {
            var payload = new ConvertPayload
            {
                SourcePath = request.SourcePath,
                Category = FormatNative.CategoryKey(request.Category),
                Target = new ConvertTargetPayload
                {
                    Id = target.Id,
                    Extension = target.Extension,
                    ShortName = target.ShortName,
                    IsLossless = target.IsLossless,
                    IsAudioExtraction = target.IsAudioExtraction
                },
                FinalPath = finalPath,
                FfmpegPath = request.FfmpegPath!,
                StreamInfo = new MediaStreamInfoDto
                {
                    Probed = streamInfo.Probed,
                    DurationSeconds = streamInfo.DurationSeconds,
                    VideoCodec = streamInfo.VideoCodec,
                    AudioCodec = streamInfo.AudioCodec,
                    HasVideo = streamInfo.HasVideo,
                    HasAudio = streamInfo.HasAudio,
                    AudioBitsPerSample = streamInfo.AudioBitsPerSample,
                    Width = streamInfo.Width,
                    Height = streamInfo.Height
                }
            };
            NativeResponse<ConvertResponsePayload> response = await Task.Run(() =>
                FormatNative.Convert(payload, item =>
                {
                    progress?.Report(new FormatConvertProgress(item.Percent, item.StageText, item.UsedTranscode));
                }, () => cancellationToken.IsCancellationRequested ? 1 : 0), cancellationToken).ConfigureAwait(false);
            ConvertResultDto? result = response.Payload?.Result;
            if (result is not null)
            {
                published = result.Published;
                if (result.Success && result.Published)
                {
                    published = true;
                    return FormatConvertResult.Ok(result.OutputPath, result.OutputExtension,
                        result.UsedTranscode, result.SummaryText);
                }
                if (result.Cancelled) return FormatConvertResult.Canceled();
                return FormatConvertResult.Fail(result.ErrorMessage);
            }
            if (response.Cancelled) return FormatConvertResult.Canceled();
            if (response.TimedOut) return FormatConvertResult.Fail("操作超时。");
            return FormatConvertResult.Fail(response.Error ?? "格式转换失败。");
        }
        catch (OperationCanceledException)
        {
            return FormatConvertResult.Canceled();
        }
        catch (Exception ex)
        {
            if (cancellationToken.IsCancellationRequested) return FormatConvertResult.Canceled();
            return FormatConvertResult.Fail("转换失败：" + ex.Message);
        }
        finally
        {
            if (!published) pathResolver.Release(finalPath);
        }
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

    /// <summary>
    /// Converts image-only requests in one native batch (one Rust request for
    /// the whole batch). Each item keeps its own cancellation token, output
    /// reservation, private staging file and independent commit/failure result.
    /// </summary>
    public Task<IReadOnlyList<FormatConvertResult>> ConvertImagesBatchAsync(
        IReadOnlyList<FormatConvertRequest> requests,
        FormatOutputPathResolver pathResolver,
        Action<int, FormatConvertProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requests);
        var items = new FormatConvertBatchItem[requests.Count];
        for (int index = 0; index < requests.Count; index++)
            items[index] = new FormatConvertBatchItem(requests[index]);
        return ConvertImagesBatchAsync(items, pathResolver, progress, cancellationToken);
    }

    public async Task<IReadOnlyList<FormatConvertResult>> ConvertImagesBatchAsync(
        IReadOnlyList<FormatConvertBatchItem> items,
        FormatOutputPathResolver pathResolver,
        Action<int, FormatConvertProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(pathResolver);
        var results = new FormatConvertResult?[items.Count];
        var reserved = new List<(int Index, string FinalPath)>();
        var published = new HashSet<int>();
        var rustItems = new List<ImageBatchRustItem>();
        var activeTokens = new Dictionary<int, CancellationToken>();
        try
        {
            for (int index = 0; index < items.Count; index++)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    results[index] = FormatConvertResult.Canceled();
                    continue;
                }
                FormatConvertBatchItem? batchItem = items[index];
                if (batchItem?.Request is null)
                {
                    results[index] = FormatConvertResult.Fail("批量转换任务无效。");
                    continue;
                }
                FormatConvertRequest request = batchItem.Request;
                if (request.Category != FormatMediaCategory.Image)
                {
                    results[index] = FormatConvertResult.Fail("暂不支持的媒体分类。");
                    continue;
                }
                if (string.IsNullOrWhiteSpace(request.SourcePath) || !File.Exists(request.SourcePath))
                {
                    results[index] = FormatConvertResult.Fail("源文件不存在或已被移动。");
                    continue;
                }
                FormatTargetOption? target = FormatConvertCatalog.FindTarget(request.Category, request.TargetId);
                if (target is null)
                {
                    results[index] = FormatConvertResult.Fail($"不支持的目标格式：{request.TargetId}");
                    continue;
                }
                string outputDir;
                try
                {
                    outputDir = pathResolver.ResolveOutputDirectory(request.SourcePath, request.OutputDirectory);
                    Directory.CreateDirectory(outputDir);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    results[index] = FormatConvertResult.Fail("无法创建输出目录：" + ex.Message);
                    continue;
                }
                if (string.IsNullOrWhiteSpace(request.FfmpegPath) || !File.Exists(request.FfmpegPath))
                {
                    results[index] = FormatConvertResult.Fail("未找到 FFmpeg，请在“设置 → 外部工具”中下载或指定路径。");
                    continue;
                }
                if (batchItem.CancellationToken.IsCancellationRequested)
                {
                    results[index] = FormatConvertResult.Canceled();
                    continue;
                }

                string finalPath;
                try
                {
                    finalPath = pathResolver.ReserveUniquePath(request.SourcePath, request.OutputDirectory, target.Extension);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    results[index] = FormatConvertResult.Fail("图片转换失败：" + ex.Message);
                    continue;
                }
                reserved.Add((index, finalPath));
                activeTokens[index] = batchItem.CancellationToken;
                rustItems.Add(new ImageBatchRustItem
                {
                    Index = index,
                    SourcePath = request.SourcePath,
                    TargetId = target.Id,
                    TargetExtension = target.Extension,
                    ShortName = target.ShortName,
                    IsLossless = target.IsLossless,
                    FinalPath = finalPath,
                    FfmpegPath = request.FfmpegPath!
                });
            }

            var pending = new List<ImageBatchRustItem>(rustItems);
            int maximumPasses = rustItems.Count + 1;
            for (int pass = 0; pending.Count > 0 && pass < maximumPasses; pass++)
            {
                var passItems = new List<ImageBatchRustItem>(pending);
                bool hasResponse = false;
                NativeResponse<ImageBatchResponsePayload> response = null!;
                try
                {
                    response = await Task.Run(() => FormatNative.ConvertImages(
                        new ImageBatchPayload { Items = passItems },
                        item => progress?.Invoke(item.Index, new FormatConvertProgress(item.Percent, item.StageText, item.UsedTranscode)),
                        () =>
                        {
                            if (cancellationToken.IsCancellationRequested) return 1;
                            foreach (ImageBatchRustItem item in passItems)
                            {
                                if (activeTokens[item.Index].IsCancellationRequested) return 1;
                            }
                            return 0;
                        })).ConfigureAwait(false);
                    hasResponse = true;
                }
                catch (Exception ex)
                {
                    bool cancelled = cancellationToken.IsCancellationRequested;
                    foreach (ImageBatchRustItem item in passItems)
                    {
                        results[item.Index] = cancelled
                            ? FormatConvertResult.Canceled()
                            : FormatConvertResult.Fail("图片转换失败：" + ex.Message);
                    }
                    pending.Clear();
                    break;
                }
                if (!hasResponse) continue;

                List<ImageBatchResultDto>? outcomes = response.Payload?.Results;
                if (outcomes is not null)
                {
                    var byIndex = new Dictionary<int, ImageBatchResultDto>();
                    bool invalid = false;
                    foreach (ImageBatchResultDto outcome in outcomes)
                    {
                        if (outcome is null || !byIndex.TryAdd(outcome.Index, outcome))
                        {
                            invalid = true;
                            break;
                        }
                    }
                    if (invalid)
                    {
                        foreach (ImageBatchRustItem item in passItems)
                            results[item.Index] = FormatConvertResult.Fail("图片转换失败：图片转换后端返回的结果无效。");
                        pending.Clear();
                        break;
                    }
                    var retry = new List<ImageBatchRustItem>();
                    foreach (ImageBatchRustItem item in passItems)
                    {
                        if (!byIndex.TryGetValue(item.Index, out ImageBatchResultDto? outcome))
                        {
                            results[item.Index] = FormatConvertResult.Fail("图片转换失败：图片转换后端返回的结果无效。");
                            continue;
                        }
                        if (outcome.Cancelled)
                        {
                            if (cancellationToken.IsCancellationRequested || activeTokens[item.Index].IsCancellationRequested)
                                results[item.Index] = FormatConvertResult.Canceled();
                            else
                                retry.Add(item);
                            continue;
                        }
                        if (outcome.Success)
                        {
                            published.Add(item.Index);
                            results[item.Index] = FormatConvertResult.Ok(outcome.OutputPath, outcome.OutputExtension,
                                outcome.UsedTranscode, outcome.SummaryText);
                        }
                        else
                        {
                            results[item.Index] = FormatConvertResult.Fail(outcome.ErrorMessage);
                        }
                    }
                    pending = retry;
                }
                else if (response.Cancelled)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        foreach (ImageBatchRustItem item in passItems)
                            results[item.Index] = FormatConvertResult.Canceled();
                        pending.Clear();
                        break;
                    }
                    var retry = new List<ImageBatchRustItem>();
                    foreach (ImageBatchRustItem item in passItems)
                    {
                        if (activeTokens[item.Index].IsCancellationRequested)
                            results[item.Index] = FormatConvertResult.Canceled();
                        else
                            retry.Add(item);
                    }
                    pending = retry;
                }
                else
                {
                    string message = "图片转换失败：" + (response.TimedOut
                        ? "图片转换超时。"
                        : response.Error ?? "图片转换后端没有返回结果。");
                    foreach (ImageBatchRustItem item in passItems)
                        results[item.Index] = FormatConvertResult.Fail(message);
                    pending.Clear();
                    break;
                }
            }
            if (pending.Count > 0)
            {
                foreach (ImageBatchRustItem item in pending)
                {
                    if (results[item.Index] is null)
                        results[item.Index] = FormatConvertResult.Fail("图片转换失败：图片转换后端返回的结果无效。");
                }
            }
        }
        finally
        {
            foreach ((int index, string finalPath) in reserved)
            {
                if (!published.Contains(index))
                    pathResolver.Release(finalPath);
            }
        }

        for (int index = 0; index < results.Length; index++)
        {
            if (results[index] is null)
                results[index] = FormatConvertResult.Fail("图片转换失败：未返回结果。");
        }
        return Array.ConvertAll(results, result => result!);
    }

    private async Task<FormatConvertResult> ConvertImageAsync(
        FormatConvertRequest request,
        FormatOutputPathResolver pathResolver,
        IProgress<FormatConvertProgress>? progress,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<FormatConvertResult> results = await ConvertImagesBatchAsync(
            [new FormatConvertBatchItem(request, cancellationToken)], pathResolver,
            (_, itemProgress) => progress?.Report(itemProgress), CancellationToken.None).ConfigureAwait(false);
        return results[0];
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

    private static void TryDeleteDirectoryQuietly(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { }
    }
}
