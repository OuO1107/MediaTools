#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Services.Gpu;

namespace MediaTools.Modules.Sorter
{
    internal sealed record OrientationContentResult(bool? Sideways, int Rotation, double Score, string Error,
        int FramesUsed = 0, bool ThreeFramesAgree = false);

    internal sealed record OrientationAnalyzeItem(string Path, double DurationSeconds, bool? ExpectedRawSideways,
        int? WidthHint, int? HeightHint);

    internal sealed class OrientationContentAnalyzer : IDisposable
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

        internal OrientationContentAnalyzer(OrientationSortOptions options)
        {
            _options = options;
            int workers = Math.Clamp(options.Workers, 1, 32);
            // 实测 16 路内并发抽帧甜点在 4..16，避免用户配 32 时在机械盘上寻道踩踏与线程争抢。
            int decodeWorkers = Math.Min(workers, Math.Clamp(Environment.ProcessorCount, 4, 16));
            _decodeWorkers = decodeWorkers;
            _inferenceBatchSize = Math.Clamp(workers, 1, MaxInferenceBatch);
        }

        private sealed class PendingInference
        {
            internal PendingInference(float[] input) => Input = input;
            internal float[] Input { get; }
            internal TaskCompletionSource<OrientationPrediction> Completion { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private sealed class CancellationCallbackException : Exception
        {
            internal CancellationCallbackException(Exception inner) : base("取消回调发生内部异常。", inner) { }
        }

        private static Func<bool>? WrapCallback(Func<bool>? isCancelled)
        {
            if (isCancelled is null) return null;
            return () =>
            {
                try { return isCancelled(); }
                catch (Exception error) { throw new CancellationCallbackException(error); }
            };
        }

        private static Exception? FindCallbackException(Exception error)
        {
            if (error is CancellationCallbackException callback)
                return callback.InnerException ?? callback;
            if (error is AggregateException aggregate)
            {
                foreach (Exception inner in aggregate.Flatten().InnerExceptions)
                {
                    Exception? found = FindCallbackException(inner);
                    if (found is not null) return found;
                }
            }
            if (error.InnerException is not null)
                return FindCallbackException(error.InnerException);
            return null;
        }

        private static void RunParallelPredictions(int count, int workers, Action<int> body)
        {
            try
            {
                Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = workers }, body);
            }
            catch (AggregateException aggregate)
            {
                Exception? callback = FindCallbackException(aggregate);
                if (callback is not null)
                    ExceptionDispatchInfo.Capture(callback).Throw();
                Exception[] inner = aggregate.Flatten().InnerExceptions.ToArray();
                if (inner.Length == 1) ExceptionDispatchInfo.Capture(inner[0]).Throw();
                throw;
            }
        }

        private static float[] ReadStagedFrame(string path)
        {
            byte[] bytes = File.ReadAllBytes(path);
            try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            if (bytes.Length != FrameBytes * 4) throw new IOException("暂存归一化帧长度无效。");
            var values = new float[FrameBytes];
            Buffer.BlockCopy(bytes, 0, values, 0, bytes.Length);
            return values;
        }

        private bool NativeUseHardware(string path, int hardwareDevice)
            => _options.EnableDirectMl && hardwareDevice >= 0 && HardwareDecodeSupport.IsSupported(path);

        private SorterNativeFrameOutcome[] RunNativeFrameRequests(
            List<(int ItemIndex, string Path, double DurationSeconds, double[] Fractions, string[] OutputPaths, bool UseHardware, int DecoderThreads)> requests,
            int hardwareDevice, Func<bool>? isCancelled)
        {
            if (requests.Count == 0) return Array.Empty<SorterNativeFrameOutcome>();
            var native = new (string Path, double DurationSeconds, double[] Fractions, string[] OutputPaths, bool UseHardware, int DecoderThreads)[requests.Count];
            for (int index = 0; index < requests.Count; index++)
            {
                var request = requests[index];
                native[index] = (request.Path, request.DurationSeconds, request.Fractions, request.OutputPaths,
                    request.UseHardware, request.DecoderThreads);
            }
            return SorterNativeBackend.ExtractFrames(_options.FfmpegPath, hardwareDevice, _decodeWorkers, native, isCancelled);
        }

        private sealed record NativeFirstDecision(bool Deep, bool Conflict, OrientationContentResult? Result);
        private sealed record NativeVoteDecision(OrientationContentResult Result, bool ThreeFramesAgree);
        private sealed record NativeUnavailableResult(OrientationContentResult Result);
        private sealed record NativeDecoderThreads(int Threads);

        private static object PredictionPayload(OrientationPrediction prediction) => new
        {
            decision = prediction.Decision.ToString(),
            horizontalScore = prediction.HorizontalScore,
            verticalScore = prediction.VerticalScore,
            probabilities = prediction.Probabilities,
            usedDirectMl = prediction.UsedDirectMl,
            confidence = prediction.Confidence
        };

        private static NativeFirstDecision DecideFirst(OrientationPrediction first, bool? expectedRawSideways, int framesUsed)
            => OrientNative.Call<NativeFirstDecision>("orient.decide.first", new
            {
                prediction = PredictionPayload(first),
                expectedRawSideways,
                framesUsed
            });

        private static OrientationContentResult DecideVote(OrientationPrediction first, OrientationPrediction second,
            OrientationPrediction third, bool forceVote, int framesUsed)
        {
            NativeVoteDecision decision = OrientNative.Call<NativeVoteDecision>("orient.decide.vote", new
            {
                first = PredictionPayload(first),
                second = PredictionPayload(second),
                third = PredictionPayload(third),
                forceVote,
                framesUsed
            });
            return decision.Result;
        }

        internal OrientationContentResult[] AnalyzeBatch(IReadOnlyList<OrientationAnalyzeItem> items, Func<bool>? isCancelled)
        {
            var results = new OrientationContentResult[items.Count];
            if (items.Count == 0) return results;
            Func<bool>? isCancelledWrapped = WrapCallback(isCancelled);
            string stageRoot = MediaTools.Core.AppPaths.IsTestIsolationEnabled
                ? Path.Combine(MediaTools.Core.AppPaths.TestRoot, "Temp", "sorter-stage")
                : Path.Combine(Path.GetTempPath(), "MediaTools", "sorter-stage");
            string stage = Path.Combine(stageRoot, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            try
            {
                int workers = Math.Clamp(_options.Workers, 1, 32);
                int hardwareDevice = -1;
                if (_options.EnableDirectMl && OperatingSystem.IsWindows())
                {
                    var (device, adapter) = OnnxOrientationClassifier.SelectBestDirectMlAdapter();
                    if (!string.IsNullOrEmpty(adapter) && adapter != "CPU") hardwareDevice = device;
                }
                double[] durations = new double[items.Count];
                for (int index = 0; index < items.Count; index++) durations[index] = items[index].DurationSeconds;

                var prefetchRequests = new List<(int ItemIndex, string Path, double DurationSeconds, double[] Fractions, string[] OutputPaths, bool UseHardware, int DecoderThreads)>();
                var prefetchIndices = new List<int>();
                for (int index = 0; index < items.Count; index++)
                {
                    OrientationAnalyzeItem item = items[index];
                    if (!double.IsFinite(durations[index]) || durations[index] <= 0) continue;
                    prefetchIndices.Add(index);
                    prefetchRequests.Add((index, item.Path, durations[index], new[] { 0.5 },
                        new[] { Path.Combine(stage, $"i{index}-f0.f32") },
                        NativeUseHardware(item.Path, hardwareDevice), SelectDecoderThreads(item.WidthHint, item.HeightHint)));
                }
                var outcomesByItem = new SorterNativeFrameOutcome?[items.Count];
                Task<SorterNativeFrameOutcome[]>? prefetchTask = prefetchRequests.Count == 0
                    ? null
                    : Task.Factory.StartNew(() => RunNativeFrameRequests(prefetchRequests, hardwareDevice, isCancelledWrapped),
                        CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

                Exception? preflightThrown = null;
                try { EnsurePreflight(); }
                catch (Exception error) { preflightThrown = error; }
                if (prefetchTask is not null)
                {
                    try
                    {
                        SorterNativeFrameOutcome[] outcomes = prefetchTask.GetAwaiter().GetResult();
                        for (int index = 0; index < prefetchIndices.Count; index++)
                            outcomesByItem[prefetchIndices[index]] = outcomes[index];
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception error)
                    {
                        Exception? callback = FindCallbackException(error);
                        if (callback is not null) ExceptionDispatchInfo.Capture(callback).Throw();
                        throw;
                    }
                }
                if (preflightThrown is not null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(preflightThrown).Throw();
                if (_preflightError.Length > 0)
                {
                    if (MediaTools.Core.AppPaths.IsTestIsolationEnabled)
                        throw new InvalidOperationException("隔离方向识别无法加载 ONNX 模型或运行库：" + _preflightError);
                    for (int index = 0; index < items.Count; index++) results[index] = Unavailable(_preflightError);
                    return results;
                }

                // 时长缺失时走与旧版一致的 ffprobe 查询。
                var missingDuration = new List<int>();
                for (int index = 0; index < items.Count; index++)
                    if (!double.IsFinite(durations[index]) || durations[index] <= 0) missingDuration.Add(index);
                if (missingDuration.Count > 0)
                {
                    string[] paths = missingDuration.Select(index => items[index].Path).ToArray();
                    (double DurationSeconds, string Error)[] probed = SorterNativeBackend.ProbeDurations(paths, _options.FfprobePath, isCancelledWrapped);
                    for (int position = 0; position < missingDuration.Count; position++)
                    {
                        int index = missingDuration[position];
                        if (probed[position].Error.Length > 0)
                        {
                            results[index] = Unavailable("媒资解码/分析失败：准确模式无法定位视频抽帧位置：" + probed[position].Error);
                        }
                        else if (double.IsFinite(probed[position].DurationSeconds) && probed[position].DurationSeconds > 0)
                        {
                            durations[index] = probed[position].DurationSeconds;
                        }
                        else
                        {
                            results[index] = Unavailable("媒资解码/分析失败：准确模式无法定位视频抽帧位置：ffprobe 未返回有效的视频时长。");
                        }
                    }
                }

                // 预取异常（并非单项失败）或时长后补项：统一补一次首批抽帧。
                var missingFirst = new List<(int ItemIndex, string Path, double DurationSeconds, double[] Fractions, string[] OutputPaths, bool UseHardware, int DecoderThreads)>();
                var missingFirstIndices = new List<int>();
                for (int index = 0; index < items.Count; index++)
                {
                    if (results[index] is not null) continue;
                    if (!double.IsFinite(durations[index]) || durations[index] <= 0)
                    {
                        results[index] = Unavailable("媒资解码/分析失败：准确模式无法定位视频抽帧位置：ffprobe 未返回有效的视频时长。");
                        continue;
                    }
                    if (outcomesByItem[index] is not null) continue;
                    OrientationAnalyzeItem item = items[index];
                    missingFirstIndices.Add(index);
                    missingFirst.Add((index, item.Path, durations[index], new[] { 0.5 },
                        new[] { Path.Combine(stage, $"i{index}-f0.f32") },
                        NativeUseHardware(item.Path, hardwareDevice), SelectDecoderThreads(item.WidthHint, item.HeightHint)));
                }
                if (missingFirst.Count > 0)
                {
                    SorterNativeFrameOutcome[] outcomes = RunNativeFrameRequests(missingFirst, hardwareDevice, isCancelledWrapped);
                    for (int position = 0; position < missingFirstIndices.Count; position++)
                        outcomesByItem[missingFirstIndices[position]] = outcomes[position];
                }

                var firstPredictions = new OrientationPrediction?[items.Count];
                var firstErrors = new Exception?[items.Count];
                var framesCounts = new int[items.Count];
                int cancelledFlag = 0;
                RunParallelPredictions(items.Count, workers, index =>
                {
                    if (results[index] is not null) return;
                    if (isCancelledWrapped?.Invoke() == true) { Interlocked.Exchange(ref cancelledFlag, 1); return; }
                    SorterNativeFrameOutcome? outcome = outcomesByItem[index];
                    if (outcome is null)
                    {
                        firstErrors[index] = new IOException("未取得抽帧结果。");
                        return;
                    }
                    if (outcome.TimedOut)
                    {
                        firstErrors[index] = new TimeoutException("FFmpeg 抽帧超时。");
                        return;
                    }
                    if (!outcome.Ok)
                    {
                        firstErrors[index] = new IOException(outcome.Error);
                        return;
                    }
                    try
                    {
                        float[] normalized = ReadStagedFrame(Path.Combine(stage, $"i{index}-f0.f32"));
                        framesCounts[index] = 1;
                        firstPredictions[index] = PredictNormalized(normalized, isCancelledWrapped);
                    }
                    catch (OperationCanceledException) { Interlocked.Exchange(ref cancelledFlag, 1); }
                    catch (CancellationCallbackException) { throw; }
                    catch (Exception error) { firstErrors[index] = error; }
                });
                if (cancelledFlag != 0 || isCancelledWrapped?.Invoke() == true) throw new OperationCanceledException();

                var deepIndices = new List<int>();
                var hasConflict = new bool[items.Count];
                for (int index = 0; index < items.Count; index++)
                {
                    if (results[index] is not null) continue;
                    if (firstErrors[index] is { } error)
                    {
                        results[index] = Unavailable("媒资解码/分析失败：" + error.GetBaseException().Message, framesCounts[index]);
                        continue;
                    }
                    OrientationPrediction first = firstPredictions[index] ?? throw new IOException("方向预测结果缺失。");
                    NativeFirstDecision decision = DecideFirst(first, items[index].ExpectedRawSideways, 1);
                    hasConflict[index] = decision.Conflict;
                    if (decision.Deep)
                    {
                        deepIndices.Add(index);
                    }
                    else
                    {
                        results[index] = decision.Result ?? throw new IOException("方向判定结果缺失。");
                    }
                }

                if (deepIndices.Count > 0)
                {
                    var deepRequests = new List<(int ItemIndex, string Path, double DurationSeconds, double[] Fractions, string[] OutputPaths, bool UseHardware, int DecoderThreads)>();
                    foreach (int index in deepIndices)
                    {
                        OrientationAnalyzeItem item = items[index];
                        deepRequests.Add((index, item.Path, durations[index], new[] { 0.2, 0.8 },
                            new[] { Path.Combine(stage, $"i{index}-d0.f32"), Path.Combine(stage, $"i{index}-d1.f32") },
                            NativeUseHardware(item.Path, hardwareDevice), SelectDecoderThreads(item.WidthHint, item.HeightHint)));
                    }
                    SorterNativeFrameOutcome[] deepOutcomes = RunNativeFrameRequests(deepRequests, hardwareDevice, isCancelledWrapped);
                    var deepErrors = new Exception?[items.Count];
                    var deepPredictions = new (OrientationPrediction Second, OrientationPrediction Third)?[items.Count];
                    RunParallelPredictions(deepIndices.Count, workers, position =>
                    {
                        int index = deepIndices[position];
                        if (isCancelledWrapped?.Invoke() == true) { Interlocked.Exchange(ref cancelledFlag, 1); return; }
                        SorterNativeFrameOutcome outcome = deepOutcomes[position];
                        if (outcome.TimedOut)
                        {
                            deepErrors[index] = new TimeoutException("FFmpeg 抽帧超时。");
                            return;
                        }
                        if (!outcome.Ok)
                        {
                            deepErrors[index] = new IOException(outcome.Error);
                            return;
                        }
                        try
                        {
                            float[] second = ReadStagedFrame(Path.Combine(stage, $"i{index}-d0.f32"));
                            float[] third = ReadStagedFrame(Path.Combine(stage, $"i{index}-d1.f32"));
                            framesCounts[index] = 3;
                            OrientationPrediction secondPrediction = PredictNormalized(second, isCancelledWrapped);
                            if (isCancelledWrapped?.Invoke() == true) throw new OperationCanceledException();
                            OrientationPrediction thirdPrediction = PredictNormalized(third, isCancelledWrapped);
                            deepPredictions[index] = (secondPrediction, thirdPrediction);
                        }
                        catch (OperationCanceledException) { Interlocked.Exchange(ref cancelledFlag, 1); }
                        catch (CancellationCallbackException) { throw; }
                        catch (Exception error) { deepErrors[index] = error; }
                    });
                    if (cancelledFlag != 0 || isCancelledWrapped?.Invoke() == true) throw new OperationCanceledException();
                    foreach (int index in deepIndices)
                    {
                        if (deepErrors[index] is { } error)
                        {
                            results[index] = Unavailable("媒资解码/分析失败：" + error.GetBaseException().Message, framesCounts[index]);
                            continue;
                        }
                        var (second, third) = deepPredictions[index] ?? throw new IOException("三帧投票预测结果缺失。");
                        OrientationPrediction first = firstPredictions[index]!;
                        results[index] = DecideVote(first, second, third, hasConflict[index], framesCounts[index]);
                    }
                }
                return results;
            }
            finally
            {
                try { if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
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
                    bool hardwareDecode = _options.EnableDirectMl && OperatingSystem.IsWindows();
                    _options.Log?.Invoke($"识别分池：decode={_decodeWorkers}; hw_decode={(hardwareDecode ? "d3d11va" : "off")}; hw_batch={(hardwareDecode ? 4 : 0)}; infer={_inferencePool.Capacity}");
                    _options.Log?.Invoke($"方向识别并发：workers={workers}; mode={(_inferenceBatchSize == 1 ? "single-session-b1" : "single-session-batch")}; "
                        + $"batch_size={_inferenceBatchSize}; session_reused={reused}; directml={_classifier.UsedDirectMl}; inprocess_extract=false");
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

        internal static int SelectDecoderThreads(int? widthHint, int? heightHint)
            => OrientNative.Call<NativeDecoderThreads>("orient.policy.decoder_threads", new
            {
                widthHint,
                heightHint,
                processorCount = Environment.ProcessorCount
            }).Threads;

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

        private static OrientationContentResult Unavailable(string message, int framesUsed = 0)
            => OrientNative.Call<NativeUnavailableResult>("orient.result.unavailable", new { message, framesUsed }).Result;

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
            SharedSessionHolder? sharedLease;
            bool ownsClassifier;
            lock (_gate)
            {
                _options.Log?.Invoke($"方向识别会话统计：mode={(_inferenceBatchSize == 1 ? "single-session-b1" : "single-session-batch")}; batches={_batchesRun}; max_batch={_maxBatchSeen}");
                classifier = _classifier;
                sharedLease = _sharedLease;
                ownsClassifier = _ownsClassifier;
                _classifier = null;
                _sharedLease = null;
                _inferenceThread = null;
            }
            if (ownsClassifier) classifier?.Dispose();
            else ReleaseSharedLease(sharedLease);
            _inferencePool.Dispose();
        }
    }
}
