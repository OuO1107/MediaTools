#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using MediaTools.Core.Logging;
using MediaTools.Modules.Sorter;
using MediaTools.Services.Native;
using Vortice.DXGI;

namespace MediaTools.Services.Gpu;

public enum OrientationDecision { Horizontal, Vertical, Square, Review }
public sealed record OrientationPrediction(OrientationDecision Decision, float HorizontalScore,
    float VerticalScore, float[] Probabilities, bool UsedDirectMl, double Confidence);

/// <summary>方向模型生产推理经 NativeBackendHost 调用 Rust sorter.onnx.batch；C# 不持有 InferenceSession。</summary>
public sealed class OnnxOrientationClassifier : IDisposable
{
    private const int InputElements = 3 * 384 * 384;
    private const int InputBytesPerFrame = InputElements * sizeof(float);

#if !MEDIATOOLS_BUNDLED_MEDIA
    private static readonly object RuntimePathSync = new();
    private static string? _configuredRuntimePath;
    private static bool _runtimePathResolved;

    // 轻量版复用当前 WinUI 已激活的应用框架，避免命中旧版 Windows 的同名占位库。
    private static string? _frameworkRuntimePath;

    private static string EnsureFrameworkRuntime()
    {
        lock (RuntimePathSync)
        {
            if (!string.IsNullOrEmpty(_frameworkRuntimePath)) return _frameworkRuntimePath;
            string path = ResolveFrameworkRuntime();
            _frameworkRuntimePath = path;
            return path;
        }
    }

    private static string ResolveFrameworkRuntime()
    {
        _runtimePathResolved = true;
        string path;
        if (!string.IsNullOrWhiteSpace(_configuredRuntimePath) && File.Exists(_configuredRuntimePath))
            path = Path.GetFullPath(_configuredRuntimePath);
        else
        {
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            var runtime = process.Modules.Cast<System.Diagnostics.ProcessModule>().FirstOrDefault(module =>
                module.ModuleName.Equals("onnxruntime.dll", StringComparison.OrdinalIgnoreCase));
            if (runtime is not null) path = runtime.FileName;
            else
            {
                var xaml = process.Modules.Cast<System.Diagnostics.ProcessModule>().FirstOrDefault(module =>
                    module.ModuleName.Equals("Microsoft.UI.Xaml.dll", StringComparison.OrdinalIgnoreCase));
                if (xaml is null) throw new InvalidOperationException("未找到已加载的 Windows 应用框架。");
                path = Path.Combine(Path.GetDirectoryName(xaml.FileName)!, "onnxruntime.dll");
            }
        }
        if (!File.Exists(path)) throw new FileNotFoundException("应用框架缺少方向识别组件，请修复 Windows App Runtime 2.7。", path);
        return path;
    }
#endif

    private sealed record OpenRequest(string ModelPath, string RuntimePath, bool EnableDirectMl, int DirectMlDeviceId);
    private sealed record SessionHandle(ulong SessionId);
    private sealed record CloseResult(bool Released);
    private sealed record OnnxBatchRequest(ulong SessionId, OnnxBatchFrame[] Items);
    private sealed record OnnxBatchFrame(int Index, long OffsetBytes, long LengthBytes);

    private sealed record OnnxBatchResult(
        float[]? Probabilities,
        float HorizontalScore,
        float VerticalScore,
        string? Decision,
        double Confidence,
        bool UsedDirectMl,
        string? Adapter,
        int DeviceId,
        string? ExecutionProvider);

    private readonly object _gate = new();
    private readonly SessionHandle _session;
    private bool _disposed;
    public bool UsedDirectMl { get; }
    public string ModelPath { get; }
    public int DirectMlDeviceId { get; }
    public string AdapterName { get; } = "CPU";

    public static bool TryEnsureFrameworkRuntime(out string? path)
    {
        path = null;
#if !MEDIATOOLS_BUNDLED_MEDIA
        try { path = EnsureFrameworkRuntime(); return true; }
        catch { return false; }
#else
        return true;
#endif
    }

    /// <summary>只查运行库文件位置，不 NativeLibrary.Load；供设置页 GPU 探测避免常驻推理内存。</summary>
    public static bool TryFindFrameworkRuntimeFile(out string? path)
    {
        path = null;
        if (OperatingSystem.IsWindows())
        {
            string basePath = Path.Combine(AppContext.BaseDirectory, "onnxruntime.dll");
            if (File.Exists(basePath)) { path = basePath; return true; }
            string nativePath = Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native", "onnxruntime.dll");
            if (File.Exists(nativePath)) { path = nativePath; return true; }
        }
#if !MEDIATOOLS_BUNDLED_MEDIA
        try
        {
            string? configured;
            lock (RuntimePathSync) configured = _configuredRuntimePath;
            if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
            {
                path = Path.GetFullPath(configured);
                return true;
            }
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            var runtime = process.Modules.Cast<System.Diagnostics.ProcessModule>().FirstOrDefault(module =>
                module.ModuleName.Equals("onnxruntime.dll", StringComparison.OrdinalIgnoreCase));
            if (runtime is not null && File.Exists(runtime.FileName))
            {
                path = runtime.FileName;
                return true;
            }
            var xaml = process.Modules.Cast<System.Diagnostics.ProcessModule>().FirstOrDefault(module =>
                module.ModuleName.Equals("Microsoft.UI.Xaml.dll", StringComparison.OrdinalIgnoreCase));
            if (xaml is not null)
            {
                string frameworkPath = Path.Combine(Path.GetDirectoryName(xaml.FileName)!, "onnxruntime.dll");
                if (File.Exists(frameworkPath)) { path = frameworkPath; return true; }
            }
        }
        catch (Exception) { }
#endif
        return false;
    }

    public static (int DeviceId, string AdapterName) SelectBestDirectMlAdapter()
    {
        int bestId = 0;
        string bestName = "CPU";
        bool foundHardware = false;
        nuint largestDedicated = 0;
        nuint largestShared = 0;
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint index = 0; factory.EnumAdapters1(index, out var adapter).Success; index++)
            {
                using (adapter)
                {
                    AdapterDescription1 description = adapter.Description1;
                    if ((description.Flags & AdapterFlags.Software) != 0) continue;
                    bool better = !foundHardware
                        || description.DedicatedVideoMemory > largestDedicated
                        || (description.DedicatedVideoMemory == largestDedicated && description.SharedSystemMemory > largestShared);
                    if (better)
                    {
                        foundHardware = true;
                        largestDedicated = description.DedicatedVideoMemory;
                        largestShared = description.SharedSystemMemory;
                        bestId = (int)index;
                        bestName = description.Description;
                    }
                }
            }
        }
        catch (Exception error) when (error is COMException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine("[OnnxOrientationClassifier] DXGI adapter enumeration failed: " + error.Message);
        }
        return (bestId, bestName);
    }

    public static bool ConfigureRuntimePath(string? path)
    {
#if !MEDIATOOLS_BUNDLED_MEDIA
        lock (RuntimePathSync)
        {
            if (_runtimePathResolved || !string.IsNullOrEmpty(_frameworkRuntimePath)) return false;
            _configuredRuntimePath = string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);
        }
#endif
        return true;
    }

    public OnnxOrientationClassifier(string modelPath, bool enableDirectMl = true, Action<string>? log = null)
    {
        ModelPath = Path.GetFullPath(modelPath);
        if (!File.Exists(ModelPath)) throw new FileNotFoundException("方向识别 ONNX 模型不存在。", ModelPath);
#if !MEDIATOOLS_BUNDLED_MEDIA
        string runtime = EnsureFrameworkRuntime();
#else
        if (!TryFindFrameworkRuntimeFile(out string? runtime) || string.IsNullOrWhiteSpace(runtime))
            throw new FileNotFoundException("方向识别运行库 onnxruntime.dll 不存在。",
                Path.Combine(AppContext.BaseDirectory, "onnxruntime.dll"));
#endif
        if (enableDirectMl)
        {
            (DirectMlDeviceId, AdapterName) = SelectBestDirectMlAdapter();
            if (string.IsNullOrWhiteSpace(AdapterName) || AdapterName == "CPU")
                throw new InvalidOperationException("启用 DirectML 时未检测到可用的硬件适配器。");
        }
        var request = new OpenRequest(ModelPath, runtime, enableDirectMl, DirectMlDeviceId);
        var opened = NativeBackendHost.Execute<OpenRequest, SessionHandle>("sorter.onnx.open", request);
        if (!opened.Success || opened.Payload is not { SessionId: > 0 })
            throw new InvalidOperationException(opened.Error ?? "方向模型加载失败。");
        _session = opened.Payload;
        UsedDirectMl = enableDirectMl;
        try
        {
            // 构造时即验证实际推理，设置页的模型校验和扫描预检依赖此行为。
            _ = Predict(new float[InputElements]);
            log?.Invoke($"Rust ONNX runtime={runtime}; provider={Provider}; adapter={AdapterName}; device_id={DirectMlDeviceId}");
        }
        catch { Dispose(); throw; }
    }

    public OrientationPrediction Predict(float[] normalizedNchwRgb)
        => PredictBatch(new[] { normalizedNchwRgb })[0];

    public OrientationPrediction[] PredictBatch(IReadOnlyList<float[]> normalizedNchwRgbInputs)
    {
        ArgumentNullException.ThrowIfNull(normalizedNchwRgbInputs);
        int count = normalizedNchwRgbInputs.Count;
        if (count == 0) return Array.Empty<OrientationPrediction>();
        for (int index = 0; index < count; index++)
            if (normalizedNchwRgbInputs[index] is null || normalizedNchwRgbInputs[index].Length != InputElements)
                throw new ArgumentException("方向模型输入必须是 384×384 RGB NCHW 张量。", nameof(normalizedNchwRgbInputs));
        lock (_gate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(OnnxOrientationClassifier));
            long inferStart = MediaTools.Modules.Sorter.SorterPerfTrace.Start();
            float[] values = normalizedNchwRgbInputs[0];
            if (count > 1)
            {
                values = new float[checked(count * InputElements)];
                for (int index = 0; index < count; index++)
                    normalizedNchwRgbInputs[index].CopyTo(values, index * InputElements);
            }
            var frames = new OnnxBatchFrame[count];
            for (int index = 0; index < count; index++)
                frames[index] = new OnnxBatchFrame(index, (long)index * InputBytesPerFrame, InputBytesPerFrame);
            var request = new OnnxBatchRequest(_session.SessionId, frames);
            var response = NativeBackendHost.ExecuteFloat32<OnnxBatchRequest, NativeBatch<OnnxBatchResult>>(
                "sorter.onnx.batch", request, values);
            if (response.Cancelled) throw new OperationCanceledException(response.Error ?? "方向识别已取消。");
            if (response.TimedOut) throw new TimeoutException(response.Error ?? "方向识别超时。");
            if (response.Payload is null)
                throw new InvalidOperationException(response.Error ?? "方向识别推理失败。");
            NativeBatch<OnnxBatchResult> batch = response.Payload;
            if (batch.Items is null || batch.Items.Length != count)
                throw new InvalidDataException("方向模型必须输出与输入批次一致的 4 项分类分数。");
            var predictions = new OrientationPrediction[count];
            for (int index = 0; index < count; index++)
            {
                NativeItem<OnnxBatchResult> item = batch.Items[index];
                if (item is null || item.Index != index)
                    throw new InvalidDataException("方向模型批量结果与输入顺序不一致。");
                if (item.Cancelled) throw new OperationCanceledException(item.Error ?? "方向识别已取消。");
                if (item.TimedOut) throw new TimeoutException(item.Error ?? "方向识别超时。");
                if (!item.Ok || item.Data is null)
                    throw new InvalidOperationException(item.Error ?? response.Error ?? "方向识别推理失败。");
                OnnxBatchResult data = item.Data;
                if (data.UsedDirectMl != UsedDirectMl || data.ExecutionProvider != Provider
                    || data.DeviceId != (UsedDirectMl ? DirectMlDeviceId : -1) || data.Adapter != AdapterName)
                    throw new InvalidDataException("方向模型执行设备与会话不符。");
                if (data.Probabilities is not { Length: 4 } || !data.Probabilities.All(float.IsFinite)
                    || !float.IsFinite(data.HorizontalScore) || !float.IsFinite(data.VerticalScore)
                    || !double.IsFinite(data.Confidence) || !Enum.TryParse(data.Decision, out OrientationDecision decision)
                    || decision is not (OrientationDecision.Horizontal or OrientationDecision.Vertical or OrientationDecision.Review))
                    throw new InvalidDataException("方向模型返回无效的单帧结果。");
                predictions[index] = new OrientationPrediction(decision, data.HorizontalScore, data.VerticalScore,
                    data.Probabilities, data.UsedDirectMl, data.Confidence);
            }
            if (!response.Success)
                throw new InvalidOperationException(response.Error ?? "方向识别推理失败。");
            MediaTools.Modules.Sorter.SorterPerfTrace.Stop("infer", inferStart);
            return predictions;
        }
    }

    private string Provider => UsedDirectMl ? "DmlExecutionProvider" : "CPUExecutionProvider";

    public static float[] Softmax(float[] logits, float maximum)
    {
        ArgumentNullException.ThrowIfNull(logits);
        var response = NativeBackendHost.ExecuteFloat32<object, uint[]>("sorter.onnx.softmax",
            new { maximumBits = BitConverter.SingleToUInt32Bits(maximum) }, logits);
        if (!response.Success || response.Payload?.Length != logits.Length)
            throw new InvalidDataException(response.Error ?? "方向概率数量与输入不一致。");
        return Array.ConvertAll(response.Payload, BitConverter.UInt32BitsToSingle);
    }

    private sealed record VoteResult(bool UseFirst, NativePrediction Prediction);
    private sealed record NativePrediction(string Decision, float HorizontalScore, float VerticalScore,
        float[] Probabilities, bool UsedDirectMl, double Confidence);

    internal static object? PredictionPayload(OrientationPrediction? prediction) => prediction is null ? null : new
    {
        decision = prediction.Decision.ToString(),
        prediction.HorizontalScore,
        prediction.VerticalScore,
        prediction.Probabilities,
        prediction.UsedDirectMl,
        prediction.Confidence
    };

    public static OrientationPrediction Vote(OrientationPrediction first, OrientationPrediction? second = null,
        OrientationPrediction? third = null, bool forceVote = false)
    {
        var result = OrientNative.Call<VoteResult>("orient.decide.vote", new
        {
            first = PredictionPayload(first),
            second = PredictionPayload(second),
            third = PredictionPayload(third),
            forceVote
        });
        if (result.UseFirst) return first;
        var prediction = result.Prediction;
        var decision = Enum.Parse<OrientationDecision>(prediction.Decision);
        if (second is null || third is null) return first with { Decision = decision };
        if (second.Probabilities.Length < first.Probabilities.Length || third.Probabilities.Length < first.Probabilities.Length)
            throw new IndexOutOfRangeException();
        float[] probabilities = prediction.Probabilities;
        if (probabilities.Length != first.Probabilities.Length) Array.Resize(ref probabilities, first.Probabilities.Length);
        return new OrientationPrediction(decision, prediction.HorizontalScore, prediction.VerticalScore,
            probabilities, prediction.UsedDirectMl, prediction.Confidence);
    }

    ~OnnxOrientationClassifier()
    {
        try { Dispose(false); }
        catch (Exception) { /* 进程关闭时日志组件也可能已不可用，异常不能逃出终结器。 */ }
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    private void Dispose(bool disposing)
    {
        // 构造函数可能在取得原生句柄之前就失败。
        if (_session is null) return;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        string reason;
        try
        {
            var result = NativeBackendHost.Execute<SessionHandle, CloseResult>("sorter.onnx.close", _session);
            if (result.Success && result.Payload is { Released: true }) return;
            reason = result.Error ?? "后端未确认释放";
        }
        catch (Exception error)
        {
            reason = error.Message;
        }
        string source = disposing ? "Dispose" : "终结器";
        AppLog.Warn("Sorter", $"释放 ONNX 会话失败（{source}，sessionId={_session.SessionId}）：{reason}");
    }
}
