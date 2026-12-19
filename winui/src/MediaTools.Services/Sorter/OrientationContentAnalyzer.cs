#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Services.Gpu;
#if MEDIATOOLS_BUNDLED_MEDIA
using MediaTools.Services.Orientation;
#endif

namespace MediaTools.Modules.Sorter
{
    internal sealed record OrientationContentResult(bool? Sideways, int Rotation, double Score, string Error, int FramesUsed = 0);

    internal sealed class OrientationContentAnalyzer : IDisposable
    {
        private const int MaxInferenceBatch = 8;
        private const int BatchCoalesceMilliseconds = 3;
        private readonly OrientationSortOptions _options;
        private readonly int _inferenceBatchSize;
        private readonly object _gate = new();
        private readonly object _pendingGate = new();
        private readonly Queue<PendingInference> _pending = new();
        private OnnxOrientationClassifier? _classifier;
        private Thread? _inferenceThread;
        private bool _preflightDone;
        private string _preflightError = string.Empty;
        private bool _disposeRequested;
        private int _batchesRun;
        private int _maxBatchSeen;
#if MEDIATOOLS_BUNDLED_MEDIA
        private FastKeyframeExtractor? _inProcessExtractor;
#endif

        internal OrientationContentAnalyzer(OrientationSortOptions options)
        {
            _options = options;
            _inferenceBatchSize = Math.Clamp(options.Workers, 1, MaxInferenceBatch);
        }

        private sealed class PendingInference
        {
            internal PendingInference(float[] input) => Input = input;
            internal float[] Input { get; }
            internal TaskCompletionSource<OrientationPrediction> Completion { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        internal OrientationContentResult Detect(string path, double durationSeconds, Func<bool>? isCancelled)
        {
            int framesUsed = 0;
            try
            {
                if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
                EnsurePreflight();
                if (_preflightError.Length > 0)
                {
                    if (MediaTools.Core.AppPaths.IsTestIsolationEnabled)
                        throw new InvalidOperationException("隔离方向识别无法加载 ONNX 模型或运行库：" + _preflightError);
                    return Unavailable(_preflightError);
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

        private string ModelPath() => string.IsNullOrWhiteSpace(_options.OnnxModelPath)
            ? Path.Combine(AppContext.BaseDirectory, "Assets", "Models", "orientation.onnx") : _options.OnnxModelPath;

        private void EnsurePreflight()
        {
            lock (_gate)
            {
                if (_preflightDone) return;
                _preflightDone = true;
                int workers = Math.Clamp(_options.Workers, 1, 32);
                try
                {
                    _classifier = new OnnxOrientationClassifier(ModelPath(), _options.EnableDirectMl, _options.Log);
#if MEDIATOOLS_BUNDLED_MEDIA
                    int decoderThreads = Math.Clamp(Environment.ProcessorCount / workers, 1, 4);
                    if (FastKeyframeExtractor.LocateRuntime() is not null && InProcessMediaProbe.IsAvailable)
                        _inProcessExtractor = new FastKeyframeExtractor(decoderThreads);
                    _options.Log?.Invoke($"方向识别并发：workers={workers}; mode=single-session-batch; "
                        + $"batch_size={_inferenceBatchSize}; directml={_classifier.UsedDirectMl}; "
                        + $"inprocess_extract={_inProcessExtractor is not null}; decoder_threads={decoderThreads}");
#else
                    _options.Log?.Invoke($"方向识别并发：workers={workers}; mode=single-session-batch; "
                        + $"batch_size={_inferenceBatchSize}; directml={_classifier.UsedDirectMl}; inprocess_extract=false");
#endif
                    if (_inferenceBatchSize > 1)
                    {
                        _inferenceThread = new Thread(InferenceLoop)
                        {
                            IsBackground = true,
                            Name = "MediaTools-OrientationBatch"
                        };
                        _inferenceThread.Start();
                    }
                }
                catch (Exception error)
                {
                    _preflightError = MediaTools.Core.AppPaths.IsTestIsolationEnabled ? error.GetBaseException().Message : error.Message;
                }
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
            byte[] rgb = ExtractFrame(path, duration, fraction, isCancelled);
            framesUsed++; // 只统计实际取到的完整帧；后续投票失败也保留已完成的抽帧数。
            var normalized = new float[rgb.Length];
            float[] means = { 0.485f, 0.456f, 0.406f };
            float[] deviations = { 0.229f, 0.224f, 0.225f };
            for (int pixel = 0; pixel < 384 * 384; pixel++)
                for (int channel = 0; channel < 3; channel++)
                    normalized[channel * 384 * 384 + pixel] = (rgb[pixel * 3 + channel] / 255f - means[channel]) / deviations[channel];
            if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
            return PredictNormalized(normalized, isCancelled);
        }

        private OrientationPrediction PredictNormalized(float[] normalized, Func<bool>? isCancelled)
        {
            OnnxOrientationClassifier? classifier;
            lock (_gate) classifier = _classifier;
            if (classifier is null)
                throw new InvalidOperationException(_preflightError.Length > 0 ? _preflightError : "方向识别会话尚未就绪。");
            if (_inferenceBatchSize <= 1) return classifier.Predict(normalized);
            var pending = new PendingInference(normalized);
            lock (_pendingGate)
            {
                if (_disposeRequested) throw new ObjectDisposedException(nameof(OrientationContentAnalyzer));
                _pending.Enqueue(pending);
                Monitor.Pulse(_pendingGate);
            }
            Task<OrientationPrediction> task = pending.Completion.Task;
            while (!task.IsCompleted)
            {
                if (isCancelled?.Invoke() == true)
                {
                    pending.Completion.TrySetCanceled();
                    throw new OperationCanceledException();
                }
                try { task.Wait(25); }
                catch (AggregateException error) when (error.InnerExceptions.Count == 1)
                {
                    ExceptionDispatchInfo.Capture(error.InnerExceptions[0]).Throw();
                    throw;
                }
            }
            return task.GetAwaiter().GetResult();
        }

        private void InferenceLoop()
        {
            var batch = new List<PendingInference>(_inferenceBatchSize);
            while (true)
            {
                batch.Clear();
                lock (_pendingGate)
                {
                    while (_pending.Count == 0 && !_disposeRequested)
                        Monitor.Wait(_pendingGate);
                    if (_pending.Count == 0 && _disposeRequested) return;
                    long deadline = Stopwatch.GetTimestamp() + BatchCoalesceMilliseconds * Stopwatch.Frequency / 1000;
                    while (_pending.Count < _inferenceBatchSize && !_disposeRequested)
                    {
                        double remainingMs = (deadline - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency;
                        if (remainingMs <= 0) break;
                        Monitor.Wait(_pendingGate, Math.Max(1, (int)Math.Ceiling(remainingMs)));
                    }
                    while (batch.Count < _inferenceBatchSize && _pending.Count > 0)
                    {
                        PendingInference next = _pending.Dequeue();
                        if (!next.Completion.Task.IsCompleted) batch.Add(next);
                    }
                }
                if (batch.Count == 0) continue;
                OnnxOrientationClassifier? classifier;
                lock (_gate) classifier = _classifier;
                if (classifier is null)
                {
                    foreach (PendingInference item in batch)
                        item.Completion.TrySetException(new ObjectDisposedException(nameof(OrientationContentAnalyzer)));
                    continue;
                }
                int batchCount = batch.Count;
                Interlocked.Increment(ref _batchesRun);
                UpdateMaxBatch(batchCount);
                try
                {
                    OrientationPrediction[] predictions = batchCount == 1
                        ? new[] { classifier.Predict(batch[0].Input) }
                        : classifier.PredictBatch(batch.Select(item => item.Input).ToArray());
                    for (int index = 0; index < batchCount; index++)
                        batch[index].Completion.TrySetResult(predictions[index]);
                }
                catch (Exception error)
                {
                    foreach (PendingInference item in batch) item.Completion.TrySetException(error);
                }
            }
        }

        private void UpdateMaxBatch(int batchCount)
        {
            int observed = Volatile.Read(ref _maxBatchSeen);
            while (batchCount > observed)
            {
                int previous = Interlocked.CompareExchange(ref _maxBatchSeen, batchCount, observed);
                if (previous == observed) return;
                observed = previous;
            }
        }

        private byte[] ExtractFrame(string path, double duration, double fraction, Func<bool>? isCancelled)
        {
#if MEDIATOOLS_BUNDLED_MEDIA
            FastKeyframeExtractor? extractor = _inProcessExtractor;
            if (extractor is not null)
            {
                try { return extractor.Extract(path, fraction, isCancelled).Rgb; }
                catch (OperationCanceledException) { throw; }
                catch (Exception error) when (File.Exists(_options.FfmpegPath))
                {
                    _options.Log?.Invoke("进程内抽帧失败，回退 FFmpeg：" + error.GetBaseException().Message);
                }
            }
#endif
            return ReadFrame(path, duration * fraction, isCancelled);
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

        public void Dispose()
        {
            Thread? inferenceThread;
            lock (_pendingGate)
            {
                _disposeRequested = true;
                Monitor.PulseAll(_pendingGate);
            }
            lock (_gate) inferenceThread = _inferenceThread;
            inferenceThread?.Join(5000);
            lock (_pendingGate)
                while (_pending.Count > 0) _pending.Dequeue().Completion.TrySetCanceled();
            OnnxOrientationClassifier? classifier;
            lock (_gate)
            {
                _options.Log?.Invoke($"方向识别会话统计：mode=single-session-batch; batches={_batchesRun}; max_batch={_maxBatchSeen}");
                classifier = _classifier;
                _classifier = null;
                _inferenceThread = null;
            }
            classifier?.Dispose();
        }
    }
}
