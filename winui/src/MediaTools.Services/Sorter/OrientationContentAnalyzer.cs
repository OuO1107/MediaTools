#nullable enable

using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using MediaTools.Services.Gpu;
#if MEDIATOOLS_BUNDLED_MEDIA
using MediaTools.Services.Orientation;
#endif

namespace MediaTools.Modules.Sorter
{
    internal sealed record OrientationContentResult(bool? Sideways, int Rotation, double Score, string Error, int FramesUsed = 0);

    internal sealed class OrientationContentAnalyzer : IDisposable
    {
        private readonly OrientationSortOptions _options;
        private readonly object _gate = new();
        private OnnxOrientationClassifier? _classifier;
        private bool _preflightDone;
        private string _preflightError = string.Empty;

        internal OrientationContentAnalyzer(OrientationSortOptions options) => _options = options;

        internal OrientationContentResult Detect(string path, double durationSeconds, Func<bool>? isCancelled)
        {
            int framesUsed = 0;
            try
            {
                if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
                lock (_gate)
                {
                    if (!_preflightDone)
                    {
                        try
                        {
                            string model = string.IsNullOrWhiteSpace(_options.OnnxModelPath)
                                ? Path.Combine(AppContext.BaseDirectory, "Assets", "Models", "orientation.onnx") : _options.OnnxModelPath;
                            _classifier = new OnnxOrientationClassifier(model, _options.EnableDirectMl, _options.Log);
                        }
                        catch (Exception error)
                        {
                            _preflightError = MediaTools.Core.AppPaths.IsTestIsolationEnabled ? error.GetBaseException().Message : error.Message;
                        }
                        _preflightDone = true;
                    }
                    if (_preflightError.Length > 0)
                    {
                        if (MediaTools.Core.AppPaths.IsTestIsolationEnabled)
                            throw new InvalidOperationException("隔离方向识别无法加载 ONNX 模型或运行库：" + _preflightError);
                        return Unavailable(_preflightError);
                    }
                }
                if (!double.IsFinite(durationSeconds) || durationSeconds <= 0)
                    durationSeconds = ProbeDuration(path, isCancelled);
                if (!double.IsFinite(durationSeconds) || durationSeconds <= 0)
                    return Unavailable("视频时长不可用，无法定位抽帧；请检查媒资容器和解码工具配置。");
                OrientationPrediction first = PredictFrame(path, durationSeconds, 0.5, isCancelled, ref framesUsed);
                OrientationPrediction prediction = first.Confidence >= 0.92 ? first
                    : OnnxOrientationClassifier.Vote(first,
                        PredictFrame(path, durationSeconds, 0.2, isCancelled, ref framesUsed),
                        PredictFrame(path, durationSeconds, 0.8, isCancelled, ref framesUsed));
                int rotation = Array.IndexOf(prediction.Probabilities, prediction.Probabilities.Max()) * 90;
                bool? sideways = prediction.Decision == OrientationDecision.Review ? null
                    : prediction.Decision == OrientationDecision.Vertical;
                return new OrientationContentResult(sideways, rotation, prediction.Confidence,
                    sideways.HasValue ? string.Empty : "ONNX 方向识别置信度不足，需人工确认。", framesUsed);
            }
            catch (OperationCanceledException) { throw; }
            catch (System.ComponentModel.Win32Exception error) when (MediaTools.Core.AppPaths.IsTestIsolationEnabled)
            {
                throw new IOException("无法启动隔离区内的 FFmpeg：" + error.Message, error);
            }
            catch (Exception error)
            {
                return Unavailable("媒资解码/分析失败：" + error.GetBaseException().Message) with { FramesUsed = framesUsed };
            }
        }

        private double ProbeDuration(string path, Func<bool>? isCancelled)
        {
            if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
#if MEDIATOOLS_BUNDLED_MEDIA
            if (InProcessMediaProbe.TryProbe(path, out var media) && media.DurationSeconds > 0)
                return media.DurationSeconds;
#endif
            try
            {
                var start = new ProcessStartInfo(_options.FfprobePath)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8
                };
                OrientationFileSafety.RestrictIsolatedProcess(start);
                foreach (string argument in new[] { "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=duration:format=duration", "-of", "json", path })
                    start.ArgumentList.Add(argument);
                using var process = Process.Start(start) ?? throw new IOException("无法启动 ffprobe 查询准确模式抽帧时长。");
                var output = process.StandardOutput.ReadToEndAsync();
                var error = process.StandardError.ReadToEndAsync();
                var timer = Stopwatch.StartNew();
                while (!process.WaitForExit(100))
                {
                    bool cancelled = isCancelled?.Invoke() == true;
                    if (!cancelled && timer.ElapsedMilliseconds < 15000) continue;
                    try { process.Kill(true); } catch (InvalidOperationException) { }
                    if (!process.WaitForExit(3000)) throw new IOException("ffprobe 停止后未能确认退出。");
                    if (cancelled) throw new OperationCanceledException();
                    throw new IOException("ffprobe 查询准确模式抽帧时长超过 15 秒。");
                }
                string json = output.GetAwaiter().GetResult();
                string stderr = error.GetAwaiter().GetResult().Trim();
                if (process.ExitCode != 0) throw new IOException("ffprobe 无法读取准确模式抽帧时长：" + stderr);
                using JsonDocument document = JsonDocument.Parse(json);
                if (document.RootElement.TryGetProperty("streams", out JsonElement streams)
                    && streams.ValueKind == JsonValueKind.Array && streams.GetArrayLength() > 0
                    && TryDuration(streams[0], out double streamDuration)) return streamDuration;
                if (document.RootElement.TryGetProperty("format", out JsonElement format)
                    && TryDuration(format, out double formatDuration)) return formatDuration;
                throw new IOException(stderr.Length > 0 ? "ffprobe 未返回有效的视频时长：" + stderr : "ffprobe 未返回有效的视频时长。");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException
                or JsonException or InvalidOperationException or UnauthorizedAccessException)
            {
                throw new IOException("准确模式无法定位视频抽帧位置：" + error.Message, error);
            }
        }

        private static bool TryDuration(JsonElement element, out double duration)
        {
            duration = 0;
            return element.ValueKind == JsonValueKind.Object
                && element.TryGetProperty("duration", out JsonElement value)
                && double.TryParse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out duration)
                && double.IsFinite(duration) && duration > 0;
        }

        private OrientationPrediction PredictFrame(string path, double duration, double fraction, Func<bool>? isCancelled, ref int framesUsed)
        {
            byte[] rgb =
#if MEDIATOOLS_BUNDLED_MEDIA
                !File.Exists(_options.FfmpegPath) && InProcessMediaProbe.IsAvailable
                ? new FastKeyframeExtractor().Extract(path, fraction, isCancelled).Rgb
                :
#endif
                ReadFrame(path, duration * fraction, isCancelled);
            framesUsed++; // 只统计实际取到的完整帧；后续投票失败也保留已完成的抽帧数。
            var normalized = new float[rgb.Length];
            float[] means = { 0.485f, 0.456f, 0.406f };
            float[] deviations = { 0.229f, 0.224f, 0.225f };
            for (int pixel = 0; pixel < 384 * 384; pixel++)
                for (int channel = 0; channel < 3; channel++)
                    normalized[channel * 384 * 384 + pixel] = (rgb[pixel * 3 + channel] / 255f - means[channel]) / deviations[channel];
            if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
            return _classifier!.Predict(normalized);
        }

        private byte[] ReadFrame(string path, double seconds, Func<bool>? isCancelled)
        {
            if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
            var start = new ProcessStartInfo(_options.FfmpegPath)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            OrientationFileSafety.RestrictIsolatedProcess(start);
            foreach (string argument in new[] { "-hide_banner", "-v", "error", "-nostdin", "-ss",
                seconds.ToString("0.######", CultureInfo.InvariantCulture), "-noautorotate", "-i", path,
                "-map", "0:v:0", "-an", "-sn", "-dn", "-frames:v", "1", "-vf", "scale=416:416:flags=bilinear,crop=384:384",
                "-threads", "2", "-pix_fmt", "rgb24", "-f", "rawvideo", "pipe:1" }) start.ArgumentList.Add(argument);
            using var process = Process.Start(start) ?? throw new IOException("无法启动 FFmpeg。");
            var rgb = new byte[3 * 384 * 384];
            var output = process.StandardOutput.BaseStream.ReadExactlyAsync(rgb).AsTask();
            var error = process.StandardError.ReadToEndAsync();
            var timer = Stopwatch.StartNew();
            while (!process.WaitForExit(100))
            {
                bool cancelled = isCancelled?.Invoke() == true;
                if (!cancelled && timer.ElapsedMilliseconds < 15000) continue;
                try { process.Kill(true); } catch (InvalidOperationException) { }
                if (!process.WaitForExit(3000)) throw new IOException("FFmpeg 停止后未能确认退出。");
                if (cancelled) throw new OperationCanceledException();
                throw new IOException("FFmpeg 抽帧超过 15 秒。");
            }
            string stderr = error.GetAwaiter().GetResult().Trim();
            if (process.ExitCode != 0) throw new IOException("FFmpeg 抽帧失败：" + stderr);
            output.GetAwaiter().GetResult();
            return rgb;
        }

        private static OrientationContentResult Unavailable(string message) => new(null, 0, 0, "accurate mode unavailable: " + message);

        public void Dispose() => _classifier?.Dispose();
    }
}
