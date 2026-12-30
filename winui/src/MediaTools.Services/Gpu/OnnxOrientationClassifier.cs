#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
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

    private sealed record OnnxBatchRequest(
        string ModelPath,
        string RuntimePath,
        bool EnableDirectMl,
        int DirectMlDeviceId,
        OnnxBatchFrame[] Items);

    private sealed record OnnxBatchFrame(int Index, long OffsetBytes, long LengthBytes);

    private sealed record OnnxBatchResult(
        float[]? Logits,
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
    private readonly Action<string>? _log;
    private readonly string _runtimePath;
    private readonly bool _enableDirectMl;
    private bool _disposed;
    public bool UsedDirectMl { get; private set; }
    public string ModelPath { get; }
    public int DirectMlDeviceId { get; private set; }
    public string AdapterName { get; private set; } = "CPU";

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
        _enableDirectMl = enableDirectMl;
        _log = log;
        if (!File.Exists(ModelPath)) throw new FileNotFoundException("方向识别 ONNX 模型不存在。", ModelPath);
#if !MEDIATOOLS_BUNDLED_MEDIA
        string runtime = EnsureFrameworkRuntime();
        _runtimePath = runtime;
        _log?.Invoke("方向识别运行库：" + runtime);
#else
        if (!TryFindFrameworkRuntimeFile(out string? runtimeFile) || string.IsNullOrWhiteSpace(runtimeFile))
            throw new FileNotFoundException("方向识别运行库 onnxruntime.dll 不存在。",
                Path.Combine(AppContext.BaseDirectory, "onnxruntime.dll"));
        _runtimePath = runtimeFile;
#endif
        if (_enableDirectMl)
        {
            var (deviceId, adapterName) = SelectBestDirectMlAdapter();
            if (string.IsNullOrWhiteSpace(adapterName) || string.Equals(adapterName, "CPU", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("启用 DirectML 时未检测到可用的硬件适配器，拒绝回退 CPU。");
            DirectMlDeviceId = deviceId;
            AdapterName = adapterName;
            _log?.Invoke($"DirectML adapter={AdapterName}; device_id={DirectMlDeviceId}");
        }
        else
        {
            UsedDirectMl = false;
            AdapterName = "CPU";
            DirectMlDeviceId = 0;
            _log?.Invoke("方向识别使用显式 CPU 兼容模式（非 DirectML）。");
        }
        try { _ = Predict(new float[InputElements]); }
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
            long totalBytesLong = (long)count * InputBytesPerFrame;
            if (totalBytesLong > int.MaxValue)
                throw new ArgumentException("方向模型输入批次过大。", nameof(normalizedNchwRgbInputs));
            byte[] binaryData = EncodeBatch(normalizedNchwRgbInputs, (int)totalBytesLong);
            var frames = new OnnxBatchFrame[count];
            for (int index = 0; index < count; index++)
                frames[index] = new OnnxBatchFrame(index, (long)index * InputBytesPerFrame, InputBytesPerFrame);
            var request = new OnnxBatchRequest(ModelPath, _runtimePath, _enableDirectMl, DirectMlDeviceId, frames);
            NativeResponse<NativeBatch<OnnxBatchResult>> response =
                NativeBackendHost.Execute<OnnxBatchRequest, NativeBatch<OnnxBatchResult>>(
                    "sorter.onnx.batch", request, binaryData);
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
                float[]? logits = data.Logits;
                if (logits is null || logits.Length != 4)
                    throw new InvalidDataException("方向模型必须输出与输入批次一致的 4 项分类分数。");
                if (logits.Any(value => !float.IsFinite(value)))
                    throw new InvalidDataException("方向模型输出包含非有限分类分数。");
                bool usedDirectMl = ResolveExecutionProvider(data);
                float max = logits.Max();
                float[] probabilities = Softmax(logits, max);
                double horizontal = probabilities[0] + probabilities[2];
                double vertical = probabilities[1] + probabilities[3];
                double dominant = Math.Max(horizontal, vertical);
                OrientationDecision decision = dominant < 0.70 ? OrientationDecision.Review
                    : horizontal > vertical ? OrientationDecision.Horizontal : OrientationDecision.Vertical;
                predictions[index] = new OrientationPrediction(decision, (float)horizontal, (float)vertical,
                    probabilities, usedDirectMl, dominant);
            }
            if (!response.Success)
                throw new InvalidOperationException(response.Error ?? "方向识别推理失败。");
            MediaTools.Modules.Sorter.SorterPerfTrace.Stop("infer", inferStart);
            return predictions;
        }
    }

    private bool ResolveExecutionProvider(OnnxBatchResult data)
    {
        if (_enableDirectMl)
        {
            bool cpuProvider = !string.IsNullOrWhiteSpace(data.ExecutionProvider)
                && data.ExecutionProvider.Contains("CPU", StringComparison.OrdinalIgnoreCase);
            if (!data.UsedDirectMl || cpuProvider)
            {
                UsedDirectMl = false;
                AdapterName = string.IsNullOrWhiteSpace(data.Adapter) ? "CPU" : data.Adapter;
                DirectMlDeviceId = data.DeviceId;
                _log?.Invoke($"DirectML 推理失败，拒绝 CPU 回退：used_directml={data.UsedDirectMl}; execution_provider={data.ExecutionProvider ?? "unknown"}");
                throw new InvalidOperationException("启用 DirectML 时后端不能回退 CPU。");
            }
            if (string.IsNullOrWhiteSpace(data.Adapter)
                || string.Equals(data.Adapter, "CPU", StringComparison.OrdinalIgnoreCase))
            {
                UsedDirectMl = false;
                AdapterName = "CPU";
                DirectMlDeviceId = data.DeviceId;
                throw new InvalidOperationException("DirectML 后端未返回有效的硬件适配器信息。");
            }
            UsedDirectMl = true;
            AdapterName = data.Adapter;
            DirectMlDeviceId = data.DeviceId;
            return true;
        }
        if (data.UsedDirectMl)
        {
            UsedDirectMl = false;
            AdapterName = "CPU";
            DirectMlDeviceId = 0;
            throw new InvalidDataException("CPU 兼容模式返回了 DirectML 推理结果。");
        }
        UsedDirectMl = false;
        AdapterName = "CPU";
        DirectMlDeviceId = 0;
        return false;
    }

    private static byte[] EncodeBatch(IReadOnlyList<float[]> inputs, int totalBytes)
    {
        byte[] binary = new byte[totalBytes];
        if (BitConverter.IsLittleEndian)
        {
            for (int index = 0; index < inputs.Count; index++)
            {
                float[] input = inputs[index];
                MemoryMarshal.AsBytes(input.AsSpan()).CopyTo(
                    binary.AsSpan(index * InputBytesPerFrame, InputBytesPerFrame));
            }
            return binary;
        }
        for (int index = 0; index < inputs.Count; index++)
        {
            float[] input = inputs[index];
            int offset = index * InputBytesPerFrame;
            for (int element = 0; element < InputElements; element++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(
                    binary.AsSpan(offset + element * sizeof(float), sizeof(float)), input[element]);
            }
        }
        return binary;
    }

    public static float[] Softmax(float[] logits, float maximum)
    {
        double total = logits.Sum(value => Math.Exp(value - maximum));
        return logits.Select(value => (float)(Math.Exp(value - maximum) / total)).ToArray();
    }

    public static OrientationPrediction Vote(OrientationPrediction first, OrientationPrediction? second = null,
        OrientationPrediction? third = null, bool forceVote = false)
    {
        if (!forceVote && first.Confidence >= 0.92) return first;
        if (second is null || third is null) return first with { Decision = OrientationDecision.Review };
        double horizontal = first.HorizontalScore * 0.5 + second.HorizontalScore * 0.25 + third.HorizontalScore * 0.25;
        double vertical = first.VerticalScore * 0.5 + second.VerticalScore * 0.25 + third.VerticalScore * 0.25;
        double confidence = Math.Max(horizontal, vertical);
        OrientationDecision decision = confidence < 0.70 ? OrientationDecision.Review
            : horizontal > vertical ? OrientationDecision.Horizontal : OrientationDecision.Vertical;
        float[] probabilities = first.Probabilities.Select((value, index) =>
            value * .5f + second.Probabilities[index] * .25f + third.Probabilities[index] * .25f).ToArray();
        return new OrientationPrediction(decision, (float)horizontal, (float)vertical,
            probabilities, first.UsedDirectMl && second.UsedDirectMl && third.UsedDirectMl, confidence);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
        }
    }
}
