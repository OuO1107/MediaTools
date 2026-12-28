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
    internal sealed record OrientationContentResult(bool? Sideways, int Rotation, double Score, string Error,
        int FramesUsed = 0, bool ThreeFramesAgree = false);

    internal sealed partial class OrientationContentAnalyzer : IDisposable
    {
        private const int FrameBytes = 3 * 384 * 384;
        private const int MaxInferenceBatch = 8;
        private const int BatchCoalesceMilliseconds = 3;
        private static readonly object SharedSessionGate = new();
        private static SharedSessionHolder? _sharedSession;
        private static Timer? _sharedSessionIdleTimer;

        /// <summary>共享 ONNX 会话闲置自动释放时长（默认 3 分钟，处于 2–5 分钟治理区间，自测可改小验证）。</summary>
        internal static TimeSpan SharedSessionIdleTimeout { get; set; } = TimeSpan.FromMinutes(3);

        /// <summary>诊断/自测：当前进程是否仍驻留共享 ONNX 会话。</summary>
        internal static bool HasActiveSharedSession
        {
            get { lock (SharedSessionGate) return _sharedSession is not null; }
        }

        private sealed class SharedSessionHolder
        {
            internal SharedSessionHolder(OnnxOrientationClassifier classifier, string modelPath, long modelLength, long modelMtimeTicks, bool directMl)
            {
                Classifier = classifier;
                ModelPath = modelPath;
                ModelLength = modelLength;
                ModelMtimeTicks = modelMtimeTicks;
                DirectMl = directMl;
            }
            internal OnnxOrientationClassifier Classifier { get; }
            internal string ModelPath { get; }
            internal long ModelLength { get; }
            internal long ModelMtimeTicks { get; }
            internal bool DirectMl { get; }
            internal int ActiveBorrowers;
            internal bool Retired;
            internal long LastReleasedTick;
        }

        private readonly OrientationSortOptions _options;
        private int _inferenceBatchSize;
        private readonly SemaphoreSlim _extractThrottle;
        private readonly int _decodeWorkers;
        private readonly SorterPool _inferencePool = new(1);
        private readonly object _gate = new();
        private readonly object _pendingGate = new();
        private readonly Queue<PendingInference> _pending = new();
        private OnnxOrientationClassifier? _classifier;
        private SharedSessionHolder? _sharedLease;
        private bool _ownsClassifier;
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
            int workers = Math.Clamp(options.Workers, 1, 32);
            // 实测 16 路内并发抽帧甜点在 4..16，避免用户配 32 时在机械盘上寻道踩踏与线程争抢。
            int decodeWorkers = Math.Min(workers, Math.Clamp(Environment.ProcessorCount, 4, 16));
            _decodeWorkers = decodeWorkers;
            _extractThrottle = new SemaphoreSlim(decodeWorkers, decodeWorkers);
            _inferenceBatchSize = Math.Clamp(workers, 1, MaxInferenceBatch);
        }

        private sealed class PendingInference
        {
            internal PendingInference(float[] input) => Input = input;
            internal float[] Input { get; }
            internal TaskCompletionSource<OrientationPrediction> Completion { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        internal OrientationContentResult Detect(string path, double durationSeconds, Func<bool>? isCancelled,
            bool? expectedRawSideways = null, int? widthHint = null, int? heightHint = null)
        {
            int framesUsed = 0;
            bool threeFramesAgree = false;
            try
            {
                if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
                byte[]? prefetched = null;
                if (!_preflightReady && double.IsFinite(durationSeconds) && durationSeconds > 0)
                    prefetched = PrefetchDuringPreflight(path, durationSeconds, SelectDecoderThreads(widthHint, heightHint), isCancelled);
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
                int decoderThreads = SelectDecoderThreads(widthHint, heightHint);
                OrientationPrediction first = PredictFrame(path, durationSeconds, 0.5, decoderThreads, isCancelled, ref framesUsed, prefetched);
                bool firstSideways = first.Decision == OrientationDecision.Vertical;
                bool conflictsMetadata = expectedRawSideways.HasValue
                    && first.Decision is OrientationDecision.Horizontal or OrientationDecision.Vertical
                    && firstSideways != expectedRawSideways.Value;
                bool needsDeepCheck = first.Confidence < 0.92 || conflictsMetadata;
                OrientationPrediction prediction;
                if (!needsDeepCheck)
                {
                    prediction = first;
                }
                else
                {
                    var (second, third) = PredictDeepFrames(path, durationSeconds, decoderThreads, isCancelled, ref framesUsed);
                    prediction = OnnxOrientationClassifier.Vote(first, second, third, forceVote: conflictsMetadata);
                    threeFramesAgree = prediction.Decision is OrientationDecision.Horizontal or OrientationDecision.Vertical
                        && first.Decision == prediction.Decision
                        && second.Decision == prediction.Decision
                        && third.Decision == prediction.Decision
                        && framesUsed >= 3;
                }
                int rotation = Array.IndexOf(prediction.Probabilities, prediction.Probabilities.Max()) * 90;
                bool? sideways = prediction.Decision == OrientationDecision.Review ? null
                    : prediction.Decision == OrientationDecision.Vertical;
                return new OrientationContentResult(sideways, rotation, prediction.Confidence,
                    sideways.HasValue ? string.Empty : "ONNX 方向识别置信度不足，需人工确认。", framesUsed, threeFramesAgree);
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
                    string modelPath = ModelPath();
                    long sessionStart = SorterPerfTrace.Start();
                    var (classifier, sharedLease, reused) = AcquireClassifier(modelPath, _options.EnableDirectMl, _options.Log, out bool owns);
                    SorterPerfTrace.Stop("onnx_session", sessionStart);
                    _classifier = classifier;
                    _sharedLease = sharedLease;
                    _ownsClassifier = owns;
                    // 实测 DirectML 动态批处理（EnableMemoryPattern=false）batch=2..8 反而比 batch=1 慢 1.6x–4.4x，
                    // 因此 DirectML 下固定单帧 batch=1（12.75ms/帧）；仅 CPU 回退启用小批合并。
                    _inferenceBatchSize = _classifier.UsedDirectMl ? 1 : Math.Clamp(workers, 1, MaxInferenceBatch);
                    ConfigureHardwareDecode();
                    _options.Log?.Invoke($"识别分池：decode={_decodeWorkers}; hw_decode={_hardwarePool?.Capacity ?? 0}; hw_batch={(_hardwarePool is null ? 0 : HardwareBatchSize)}; infer={_inferencePool.Capacity}");
#if MEDIATOOLS_BUNDLED_MEDIA
                    int decoderThreads = Math.Clamp(Environment.ProcessorCount / workers, 1, 4);
                    if (FastKeyframeExtractor.LocateRuntime() is not null && InProcessMediaProbe.IsAvailable)
                        _inProcessExtractor = new FastKeyframeExtractor(decoderThreads);
                    _options.Log?.Invoke($"方向识别并发：workers={workers}; mode={(_inferenceBatchSize == 1 ? "single-session-b1" : "single-session-batch")}; "
                        + $"batch_size={_inferenceBatchSize}; session_reused={reused}; directml={_classifier.UsedDirectMl}; "
                        + $"inprocess_extract={_inProcessExtractor is not null}; decoder_threads={decoderThreads}");
#else
                    _options.Log?.Invoke($"方向识别并发：workers={workers}; mode={(_inferenceBatchSize == 1 ? "single-session-b1" : "single-session-batch")}; "
                        + $"batch_size={_inferenceBatchSize}; session_reused={reused}; directml={_classifier.UsedDirectMl}; inprocess_extract=false");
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
                _preflightReady = true;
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
                    bool exited = process.WaitForExit(3000);
                    ObserveQuietly(output);
                    ObserveQuietly(error);
                    if (!exited) throw new IOException("ffprobe 停止后未能确认退出。");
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

        internal static int SelectDecoderThreads(int? widthHint, int? heightHint)
        {
            bool isLarge = (widthHint ?? 0) >= 2560 || (heightHint ?? 0) >= 2560;
            return Math.Clamp(isLarge ? 4 : 2, 1, Environment.ProcessorCount);
        }

        private volatile bool _preflightReady;
#if !MEDIATOOLS_BUNDLED_MEDIA
        private Task? _preflightTask;
#endif

        // 首批抽帧与 ONNX 会话创建并行；会话创建未成功时丢弃预取帧，结果仍按原有顺序判定。
        private byte[]? PrefetchDuringPreflight(string path, double duration, int decoderThreads, Func<bool>? isCancelled)
        {
#if MEDIATOOLS_BUNDLED_MEDIA
            return null;
#else
            Task preflight;
            lock (_preflightStartGate) preflight = _preflightTask ??= Task.Factory.StartNew(EnsurePreflight,
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            if (preflight.IsCompleted) return null;
            try { return ReadFrame(path, duration * 0.5, decoderThreads, isCancelled); }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { return null; }
#endif
        }

        private readonly object _preflightStartGate = new();

        private OrientationPrediction PredictFrame(string path, double duration, double fraction, int decoderThreads,
            Func<bool>? isCancelled, ref int framesUsed, byte[]? prefetched = null)
        {
            byte[] rgb = prefetched ?? ExtractFrame(path, duration, fraction, decoderThreads, isCancelled);
            framesUsed++; // 只统计实际取到的完整帧；后续投票失败也保留已完成的抽帧数。
            float[] normalized = NormalizeRgb(rgb);
            if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
            return PredictNormalized(normalized, isCancelled);
        }

        private (OrientationPrediction Second, OrientationPrediction Third) PredictDeepFrames(
            string path, double duration, int decoderThreads, Func<bool>? isCancelled, ref int framesUsed)
        {
#if MEDIATOOLS_BUNDLED_MEDIA
            if (_inProcessExtractor is not null)
            {
                return (PredictFrame(path, duration, 0.2, decoderThreads, isCancelled, ref framesUsed),
                    PredictFrame(path, duration, 0.8, decoderThreads, isCancelled, ref framesUsed));
            }
#endif
            if ((UseHardware(path) && TryReadHardwarePair(path, duration * 0.2, duration * 0.8, isCancelled, out byte[] pairRgb))
                || TryReadTwoFrames(path, duration * 0.2, duration * 0.8, decoderThreads, isCancelled, out pairRgb))
            {
                framesUsed += 2;
                float[] normA = NormalizeRgb(pairRgb.AsSpan(0, FrameBytes));
                if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
                OrientationPrediction second = PredictNormalized(normA, isCancelled);
                float[] normB = NormalizeRgb(pairRgb.AsSpan(FrameBytes, FrameBytes));
                if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
                OrientationPrediction third = PredictNormalized(normB, isCancelled);
                return (second, third);
            }
            return (PredictFrame(path, duration, 0.2, decoderThreads, isCancelled, ref framesUsed),
                PredictFrame(path, duration, 0.8, decoderThreads, isCancelled, ref framesUsed));
        }

        private static readonly float[] NormalizeTable = BuildNormalizeTable();

        private static float[] BuildNormalizeTable()
        {
            float[] means = { 0.485f, 0.456f, 0.406f };
            float[] deviations = { 0.229f, 0.224f, 0.225f };
            var table = new float[3 * 256];
            for (int channel = 0; channel < 3; channel++)
                for (int value = 0; value < 256; value++)
                    table[channel * 256 + value] = ((byte)value / 255f - means[channel]) / deviations[channel];
            return table;
        }

        private static float[] NormalizeRgb(ReadOnlySpan<byte> rgb)
        {
            long normalizeStart = SorterPerfTrace.Start();
            const int plane = 384 * 384;
            var normalized = new float[rgb.Length];
            ReadOnlySpan<float> red = NormalizeTable.AsSpan(0, 256);
            ReadOnlySpan<float> green = NormalizeTable.AsSpan(256, 256);
            ReadOnlySpan<float> blue = NormalizeTable.AsSpan(512, 256);
            Span<float> r = normalized.AsSpan(0, plane);
            Span<float> g = normalized.AsSpan(plane, plane);
            Span<float> b = normalized.AsSpan(2 * plane, plane);
            rgb = rgb.Slice(0, plane * 3);
            for (int pixel = 0, offset = 0; pixel < plane; pixel++, offset += 3)
            {
                r[pixel] = red[rgb[offset]];
                g[pixel] = green[rgb[offset + 1]];
                b[pixel] = blue[rgb[offset + 2]];
            }
            SorterPerfTrace.Stop("normalize", normalizeStart);
            return normalized;
        }

        private OrientationPrediction PredictNormalized(float[] normalized, Func<bool>? isCancelled)
        {
            OnnxOrientationClassifier? classifier;
            lock (_gate) classifier = _classifier;
            if (classifier is null)
                throw new InvalidOperationException(_preflightError.Length > 0 ? _preflightError : "方向识别会话尚未就绪。");
            if (_inferenceBatchSize <= 1)
            {
                long waitStart = SorterPerfTrace.Start();
                using (_inferencePool.Enter(isCancelled))
                {
                    SorterPerfTrace.Stop("infer_wait", waitStart);
                    return classifier.Predict(normalized);
                }
            }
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

        private byte[] ExtractFrame(string path, double duration, double fraction, int decoderThreads, Func<bool>? isCancelled)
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
            return ReadFrame(path, duration * fraction, decoderThreads, isCancelled);
        }

        private static (OnnxOrientationClassifier Classifier, SharedSessionHolder? Lease, bool Reused) AcquireClassifier(
            string modelPath, bool enableDirectMl, Action<string>? log, out bool owns)
        {
            if (MediaTools.Core.AppPaths.IsTestIsolationEnabled)
            {
                owns = true;
                return (new OnnxOrientationClassifier(modelPath, enableDirectMl, log), null, false);
            }
            bool stamped = MediaTools.Services.Sorter.OrientationResultCache.TryGetModelStamp(
                modelPath, out string fullPath, out long modelLen, out long modelTicks);
            if (!stamped)
            {
                owns = true;
                return (new OnnxOrientationClassifier(modelPath, enableDirectMl, log), null, false);
            }
            SharedSessionHolder? disposeNow = null;
            try
            {
                lock (SharedSessionGate)
                {
                    if (_sharedSession is not null
                        && string.Equals(_sharedSession.ModelPath, fullPath, StringComparison.OrdinalIgnoreCase)
                        && _sharedSession.ModelLength == modelLen
                        && _sharedSession.ModelMtimeTicks == modelTicks
                        && _sharedSession.DirectMl == enableDirectMl)
                    {
                        _sharedSession.ActiveBorrowers++;
                        _sharedSessionIdleTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                        owns = false;
                        return (_sharedSession.Classifier, _sharedSession, true);
                    }
                    var created = new OnnxOrientationClassifier(fullPath, enableDirectMl, log);
                    if (_sharedSession is not null)
                    {
                        _sharedSession.Retired = true;
                        if (_sharedSession.ActiveBorrowers == 0) disposeNow = _sharedSession;
                    }
                    var next = new SharedSessionHolder(created, fullPath, modelLen, modelTicks, enableDirectMl)
                    {
                        ActiveBorrowers = 1
                    };
                    _sharedSession = next;
                    _sharedSessionIdleTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                    owns = false;
                    return (created, next, false);
                }
            }
            finally
            {
                disposeNow?.Classifier.Dispose();
            }
        }

        private static void ReleaseSharedLease(SharedSessionHolder? lease)
        {
            if (lease is null) return;
            OnnxOrientationClassifier? disposeNow = null;
            lock (SharedSessionGate)
            {
                if (lease.ActiveBorrowers > 0) lease.ActiveBorrowers--;
                if (lease.Retired && lease.ActiveBorrowers == 0)
                {
                    disposeNow = lease.Classifier;
                }
                else if (ReferenceEquals(lease, _sharedSession) && lease.ActiveBorrowers == 0)
                {
                    lease.LastReleasedTick = Stopwatch.GetTimestamp();
                    TimeSpan timeout = SharedSessionIdleTimeout;
                    if (timeout <= TimeSpan.Zero)
                    {
                        disposeNow = _sharedSession.Classifier;
                        _sharedSession = null;
                        _sharedSessionIdleTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                    }
                    else
                    {
                        _sharedSessionIdleTimer ??= new Timer(OnSharedSessionIdleTick, null, Timeout.Infinite, Timeout.Infinite);
                        _sharedSessionIdleTimer.Change(timeout, Timeout.InfiniteTimeSpan);
                    }
                }
            }
            disposeNow?.Dispose();
        }

        private static void OnSharedSessionIdleTick(object? state)
        {
            OnnxOrientationClassifier? disposeNow = null;
            lock (SharedSessionGate)
            {
                if (_sharedSession is null || _sharedSession.ActiveBorrowers > 0) return;
                TimeSpan timeout = SharedSessionIdleTimeout;
                TimeSpan elapsed = Stopwatch.GetElapsedTime(_sharedSession.LastReleasedTick);
                if (elapsed < timeout)
                {
                    TimeSpan remaining = timeout - elapsed;
                    _sharedSessionIdleTimer?.Change(remaining < TimeSpan.FromMilliseconds(20) ? TimeSpan.FromMilliseconds(20) : remaining, Timeout.InfiniteTimeSpan);
                    return;
                }
                disposeNow = _sharedSession.Classifier;
                _sharedSession = null;
            }
            if (disposeNow is not null)
            {
                disposeNow.Dispose();
                MediaTools.Core.Logging.AppLog.Info("Sorter", "方向识别共享 ONNX 会话闲置超时，已自动释放以回收内存。");
            }
        }

        /// <summary>立即释放当前无借用方的共享 ONNX 会话（供应用退出、最小化托盘修剪与自测使用）。</summary>
        internal static void ReleaseIdleSharedSessionNow()
        {
            OnnxOrientationClassifier? disposeNow = null;
            lock (SharedSessionGate)
            {
                _sharedSessionIdleTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                if (_sharedSession is not null && _sharedSession.ActiveBorrowers == 0)
                {
                    disposeNow = _sharedSession.Classifier;
                    _sharedSession = null;
                }
            }
            disposeNow?.Dispose();
        }

        private static void ObserveQuietly(Task task)
        {
            if (task.IsCompleted)
            {
                _ = task.Exception;
                return;
            }
            _ = task.ContinueWith(static t => { _ = t.Exception; },
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        private byte[] ReadFrame(string path, double seconds, int decoderThreads, Func<bool>? isCancelled)
        {
            if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
            // 支持的 4:2:0 编码优先合批走 D3D11 硬解；不支持的编码、关闭 GPU 加速或硬解未出帧时走下方软件解码。
            if (UseHardware(path) && TryReadHardwareFrame(path, seconds, isCancelled, out byte[] hardware)) return hardware;
            Interlocked.Increment(ref _softwareFrames);
            long waitStart = SorterPerfTrace.Start();
            while (!_extractThrottle.Wait(50))
                if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
            SorterPerfTrace.Stop("decode_wait", waitStart);
            long decodeStart = SorterPerfTrace.Start();
            try
            {
                // 快路：-noaccurate_seek + -thread_type slice + 输入端 -threads + -fps_mode passthrough，
                // 避免默认 CFR dup 触发多解下一关键帧及帧级线程排队。12.32GB 10bit 4:2:2 真片实测 4K 1025->346ms、1080p 241->122ms。
                // 不启用 -discard nokey（实测反慢 +56..+339ms）。
                if (TryReadFrameCore(path, seconds, fastFlags: true, decoderThreads, isCancelled, out byte[] rgb, out _))
                    return rgb;
                // 若极端编码/旧版 FFmpeg（<5.1 无 -fps_mode）未取到帧，自动回退原有安全参数，不降低兼容性。
                if (TryReadFrameCore(path, seconds, fastFlags: false, decoderThreads, isCancelled, out rgb, out string error))
                    return rgb;
                throw new IOException("FFmpeg 抽帧失败：" + error);
            }
            finally
            {
                SorterPerfTrace.Stop("decode", decodeStart);
                _extractThrottle.Release();
            }
        }

        private bool TryReadTwoFrames(string path, double firstSeconds, double secondSeconds, int decoderThreads,
            Func<bool>? isCancelled, out byte[] pairRgb)
        {
            pairRgb = new byte[FrameBytes * 2];
            if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
            long waitStart = SorterPerfTrace.Start();
            while (!_extractThrottle.Wait(50))
                if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
            SorterPerfTrace.Stop("decode_wait", waitStart);
            long decodeStart = SorterPerfTrace.Start();
            try
            {
                var start = new ProcessStartInfo(_options.FfmpegPath)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true
                };
                OrientationFileSafety.RestrictIsolatedProcess(start);
                start.ArgumentList.Add("-hide_banner");
                start.ArgumentList.Add("-v");
                start.ArgumentList.Add("error");
                start.ArgumentList.Add("-nostdin");
                foreach (double seconds in new[] { firstSeconds, secondSeconds })
                {
                    AppendFastInputArgs(start.ArgumentList, decoderThreads);
                    start.ArgumentList.Add("-ss");
                    start.ArgumentList.Add(seconds.ToString("0.######", CultureInfo.InvariantCulture));
                    start.ArgumentList.Add("-noautorotate");
                    start.ArgumentList.Add("-i");
                    start.ArgumentList.Add(path);
                }
                start.ArgumentList.Add("-filter_complex");
                start.ArgumentList.Add("[0:v:0]trim=end_frame=1,setpts=PTS-STARTPTS,scale=416:416:flags=fast_bilinear,crop=384:384[a];"
                    + "[1:v:0]trim=end_frame=1,setpts=PTS-STARTPTS,scale=416:416:flags=fast_bilinear,crop=384:384[b];[a][b]concat=n=2:v=1:a=0");
                start.ArgumentList.Add("-an"); start.ArgumentList.Add("-sn"); start.ArgumentList.Add("-dn");
                start.ArgumentList.Add("-fps_mode"); start.ArgumentList.Add("passthrough");
                start.ArgumentList.Add("-frames:v"); start.ArgumentList.Add("2");
                start.ArgumentList.Add("-pix_fmt"); start.ArgumentList.Add("rgb24");
                start.ArgumentList.Add("-f"); start.ArgumentList.Add("rawvideo");
                start.ArgumentList.Add("pipe:1");
                using var process = Process.Start(start) ?? throw new IOException("无法启动 FFmpeg。");
                var output = process.StandardOutput.BaseStream.ReadExactlyAsync(pairRgb).AsTask();
                var errorTask = process.StandardError.ReadToEndAsync();
                var timer = Stopwatch.StartNew();
                while (!process.WaitForExit(50))
                {
                    bool cancelled = isCancelled?.Invoke() == true;
                    if (!cancelled && timer.ElapsedMilliseconds < 20000) continue;
                    try { process.Kill(true); } catch (InvalidOperationException) { }
                    bool exited = process.WaitForExit(3000);
                    ObserveQuietly(output);
                    ObserveQuietly(errorTask);
                    if (!exited) throw new IOException("FFmpeg 停止后未能确认退出。");
                    if (cancelled) throw new OperationCanceledException();
                    return false;
                }
                _ = errorTask.GetAwaiter().GetResult();
                if (process.ExitCode != 0)
                {
                    ObserveQuietly(output);
                    return false;
                }
                try { output.GetAwaiter().GetResult(); Interlocked.Add(ref _softwareFrames, 2); return true; }
                catch (EndOfStreamException) { return false; }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) when (!MediaTools.Core.AppPaths.IsTestIsolationEnabled)
            {
                return false;
            }
            finally
            {
                SorterPerfTrace.Stop("decode_pair", decodeStart);
                _extractThrottle.Release();
            }
        }

        internal static void AppendFastInputArgs(IList<string> args, int decoderThreads)
        {
            args.Add("-probesize"); args.Add("32768");
            args.Add("-analyzeduration"); args.Add("0");
            args.Add("-noaccurate_seek");
            args.Add("-threads"); args.Add(Math.Max(1, decoderThreads).ToString(CultureInfo.InvariantCulture));
            args.Add("-thread_type"); args.Add("slice");
            args.Add("-flags2"); args.Add("fast");
            args.Add("-skip_loop_filter"); args.Add("all");
            args.Add("-skip_frame"); args.Add("nokey");
        }

        private bool TryReadFrameCore(string path, double seconds, bool fastFlags, int decoderThreads, Func<bool>? isCancelled,
            out byte[] rgb, out string stderr)
        {
            rgb = new byte[FrameBytes];
            stderr = string.Empty;
            if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
            var start = new ProcessStartInfo(_options.FfmpegPath)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            OrientationFileSafety.RestrictIsolatedProcess(start);
            start.ArgumentList.Add("-hide_banner");
            start.ArgumentList.Add("-v");
            start.ArgumentList.Add("error");
            start.ArgumentList.Add("-nostdin");
            if (fastFlags) AppendFastInputArgs(start.ArgumentList, decoderThreads);
            start.ArgumentList.Add("-ss");
            start.ArgumentList.Add(seconds.ToString("0.######", CultureInfo.InvariantCulture));
            start.ArgumentList.Add("-noautorotate");
            start.ArgumentList.Add("-i");
            start.ArgumentList.Add(path);
            start.ArgumentList.Add("-map"); start.ArgumentList.Add("0:v:0");
            start.ArgumentList.Add("-an"); start.ArgumentList.Add("-sn"); start.ArgumentList.Add("-dn");
            if (fastFlags) { start.ArgumentList.Add("-fps_mode"); start.ArgumentList.Add("passthrough"); }
            start.ArgumentList.Add("-frames:v"); start.ArgumentList.Add("1");
            start.ArgumentList.Add("-vf");
            start.ArgumentList.Add(fastFlags
                ? "scale=416:416:flags=fast_bilinear,crop=384:384"
                : "scale=416:416:flags=bilinear,crop=384:384");
            start.ArgumentList.Add("-threads"); start.ArgumentList.Add(fastFlags ? "1" : "2");
            start.ArgumentList.Add("-pix_fmt"); start.ArgumentList.Add("rgb24");
            start.ArgumentList.Add("-f"); start.ArgumentList.Add("rawvideo");
            start.ArgumentList.Add("pipe:1");
            using var process = Process.Start(start) ?? throw new IOException("无法启动 FFmpeg。");
            var output = process.StandardOutput.BaseStream.ReadExactlyAsync(rgb).AsTask();
            var errorTask = process.StandardError.ReadToEndAsync();
            var timer = Stopwatch.StartNew();
            while (!process.WaitForExit(50))
            {
                bool cancelled = isCancelled?.Invoke() == true;
                if (!cancelled && timer.ElapsedMilliseconds < 15000) continue;
                try { process.Kill(true); } catch (InvalidOperationException) { }
                bool exited = process.WaitForExit(3000);
                ObserveQuietly(output);
                ObserveQuietly(errorTask);
                if (!exited) throw new IOException("FFmpeg 停止后未能确认退出。");
                if (cancelled) throw new OperationCanceledException();
                stderr = "FFmpeg 抽帧超过 15 秒。";
                return false;
            }
            stderr = errorTask.GetAwaiter().GetResult().Trim();
            if (process.ExitCode != 0)
            {
                ObserveQuietly(output);
                return false;
            }
            try { output.GetAwaiter().GetResult(); return true; }
            catch (EndOfStreamException) { if (stderr.Length == 0) stderr = "未解出完整帧"; return false; }
        }

        private static OrientationContentResult Unavailable(string message) => new(null, 0, 0, "accurate mode unavailable: " + message);

        public void Dispose()
        {
#if !MEDIATOOLS_BUNDLED_MEDIA
            Task? preflight;
            lock (_preflightStartGate) preflight = _preflightTask;
            preflight?.Wait();
#endif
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
            SharedSessionHolder? sharedLease;
            bool ownsClassifier;
            lock (_gate)
            {
                _options.Log?.Invoke($"方向识别会话统计：mode={(_inferenceBatchSize == 1 ? "single-session-b1" : "single-session-batch")}; batches={_batchesRun}; max_batch={_maxBatchSeen}");
                if (_hardwareFrames + _softwareFrames > 0)
                    _options.Log?.Invoke($"抽帧解码统计：d3d11va={_hardwareFrames}; software={_softwareFrames}");
                classifier = _classifier;
                sharedLease = _sharedLease;
                ownsClassifier = _ownsClassifier;
                _classifier = null;
                _sharedLease = null;
                _inferenceThread = null;
            }
            if (ownsClassifier) classifier?.Dispose();
            else ReleaseSharedLease(sharedLease);
            _extractThrottle.Dispose();
            _hardwarePool?.Dispose();
            _inferencePool.Dispose();
        }
    }
}
