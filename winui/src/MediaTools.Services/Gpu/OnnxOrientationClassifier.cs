#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using Vortice.DXGI;

namespace MediaTools.Services.Gpu;

public enum OrientationDecision { Horizontal, Vertical, Square, Review }
public sealed record OrientationPrediction(OrientationDecision Decision, float HorizontalScore,
    float VerticalScore, float[] Probabilities, bool UsedDirectMl, double Confidence);

/// <summary>服务实例持有单一预热会话；RGB 输入使用 ImageNet 均值和方差标准化。</summary>
public sealed class OnnxOrientationClassifier : IDisposable
{
#if !MEDIATOOLS_BUNDLED_MEDIA
    private static readonly object RuntimePathSync = new();
    private static string? _configuredRuntimePath;
    private static bool _runtimePathResolved;

    // 轻量版复用当前 WinUI 已激活的应用框架，避免命中旧版 Windows 的同名占位库。
    // 不再用 Lazy<T> 缓存异常：初始化偶发失败后允许下次重试，且避免重复注册 DllImportResolver 抛 InvalidOperationException。
    private static string? _frameworkRuntimePath;
    private static bool _resolverRegistered;

    private static string EnsureFrameworkRuntime()
    {
        lock (RuntimePathSync)
        {
            if (!string.IsNullOrEmpty(_frameworkRuntimePath)) return _frameworkRuntimePath;
            string path = LoadFrameworkRuntime();
            _frameworkRuntimePath = path;
            return path;
        }
    }

    private static string LoadFrameworkRuntime()
    {
        string? configured;
        lock (RuntimePathSync)
        {
            _runtimePathResolved = true;
            configured = _configuredRuntimePath;
        }
        string path;
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) path = Path.GetFullPath(configured);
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
        var assembly = typeof(OrtEnv).Assembly;
        var library = NativeLibrary.Load(path, assembly,
            DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32);
        if (!NativeLibrary.TryGetExport(library, "OrtGetApiBase", out _))
        {
            NativeLibrary.Free(library);
            throw new InvalidOperationException("应用框架中的方向识别组件版本不兼容。");
        }
        // 模型检查、扫描和整理共用同一托管程序集，原生句柄随进程存活。
        // Microsoft.ML.OnnxRuntime 的静态构造或其它组件可能已经注册了 DllImportResolver：
        // 若已注册则复用现有解析器（onnxruntime.dll 已加载进当前进程），不再抛 "A resolver is already set for the assembly."。
        if (!_resolverRegistered)
        {
            try
            {
                OrtEnv.DisableDllImportResolver = true;
            }
            catch (Exception) { }
            try
            {
                NativeLibrary.SetDllImportResolver(assembly, (name, _, _) => name == "onnxruntime" ? library : IntPtr.Zero);
            }
            catch (InvalidOperationException)
            {
                // 已有解析器，直接使用已加载进进程的 onnxruntime.dll；保留 library 句柄避免被卸载。
            }
            _resolverRegistered = true;
        }
        return path;
    }
#endif
    private readonly object _gate = new();
    private readonly Action<string>? _log;
    private InferenceSession? _session;
    private bool _fixedBatch;
    private RunOptions? _runOptions;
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
        _log = log;
        if (!File.Exists(ModelPath)) throw new FileNotFoundException("方向识别 ONNX 模型不存在。", ModelPath);
#if !MEDIATOOLS_BUNDLED_MEDIA
        string runtime = EnsureFrameworkRuntime();
        _log?.Invoke("方向识别运行库：" + runtime);
#endif
        if (enableDirectMl)
        {
            try
            {
                var (deviceId, adapterName) = SelectBestDirectMlAdapter();
                DirectMlDeviceId = deviceId;
                AdapterName = adapterName;
                _session = CreateFixedBatchSession(DirectMlDeviceId);
                if (_session is null)
                {
                    using var options = new SessionOptions { EnableMemoryPattern = false, ExecutionMode = ExecutionMode.ORT_SEQUENTIAL };
                    options.AppendExecutionProvider_DML(DirectMlDeviceId);
                    _session = new InferenceSession(ModelPath, options);
                }
                _fixedBatch = _session.InputMetadata.Values.First().Dimensions is { Length: 4 } dims && dims[0] == 1;
                UsedDirectMl = true;
                _log?.Invoke($"DirectML adapter={AdapterName}; device_id={DirectMlDeviceId}");
            }
            catch (Exception error) { AdapterName = "CPU"; _log?.Invoke("DirectML 会话创建失败，回退 CPU：" + error.Message); }
        }
        if (_session is null)
        {
            using var options = new SessionOptions();
            _session = new InferenceSession(ModelPath, options);
        }
        try { _ = Predict(new float[3 * 384 * 384]); }
        catch { _session?.Dispose(); _runOptions?.Dispose(); throw; }
    }

    // 固定批次维后 DirectML 可预先编译整图；多帧请求在 Run 中逐帧执行。
    private InferenceSession? CreateFixedBatchSession(int deviceId)
    {
        try
        {
            using var options = new SessionOptions { EnableMemoryPattern = false, ExecutionMode = ExecutionMode.ORT_SEQUENTIAL };
            options.AddFreeDimensionOverrideByName("batch_size", 1);
            options.AppendExecutionProvider_DML(deviceId);
            return new InferenceSession(ModelPath, options);
        }
        catch (OnnxRuntimeException) { return null; }
    }

    public OrientationPrediction Predict(float[] normalizedNchwRgb)
        => PredictBatch(new[] { normalizedNchwRgb })[0];

    public OrientationPrediction[] PredictBatch(IReadOnlyList<float[]> normalizedNchwRgbInputs)
    {
        ArgumentNullException.ThrowIfNull(normalizedNchwRgbInputs);
        int count = normalizedNchwRgbInputs.Count;
        if (count == 0) return Array.Empty<OrientationPrediction>();
        for (int index = 0; index < count; index++)
            if (normalizedNchwRgbInputs[index] is null || normalizedNchwRgbInputs[index].Length != 3 * 384 * 384)
                throw new ArgumentException("方向模型输入必须是 384×384 RGB NCHW 张量。", nameof(normalizedNchwRgbInputs));
        lock (_gate)
        {
            long inferStart = MediaTools.Modules.Sorter.SorterPerfTrace.Start();
            InferenceSession session = _session ?? throw new ObjectDisposedException(nameof(OnnxOrientationClassifier));
            float[] scores;
            try
            {
                scores = Run(session, normalizedNchwRgbInputs);
            }
            catch (OnnxRuntimeException error) when (UsedDirectMl)
            {
                _log?.Invoke("DirectML 推理失败，回退 CPU：" + error.Message);
                _session?.Dispose();
                using var options = new SessionOptions();
                _session = new InferenceSession(ModelPath, options);
                _fixedBatch = false;
                UsedDirectMl = false;
                AdapterName = "CPU";
                scores = Run(_session, normalizedNchwRgbInputs);
            }
            if (scores.Length != count * 4) throw new InvalidDataException("方向模型必须输出与输入批次一致的 4 项分类分数。");
            var predictions = new OrientationPrediction[count];
            for (int index = 0; index < count; index++)
            {
                float[] row = new float[4];
                Array.Copy(scores, index * 4, row, 0, 4);
                float max = row.Max();
                float[] probabilities = Softmax(row, max);
                double horizontal = probabilities[0] + probabilities[2];
                double vertical = probabilities[1] + probabilities[3];
                double dominant = Math.Max(horizontal, vertical);
                OrientationDecision decision = dominant < 0.70 ? OrientationDecision.Review
                    : horizontal > vertical ? OrientationDecision.Horizontal : OrientationDecision.Vertical;
                predictions[index] = new OrientationPrediction(decision, (float)horizontal, (float)vertical,
                    probabilities, UsedDirectMl, dominant);
            }
            MediaTools.Modules.Sorter.SorterPerfTrace.Stop("infer", inferStart);
            return predictions;
        }
    }

    private float[] Run(InferenceSession session, IReadOnlyList<float[]> inputs)
    {
        int count = inputs.Count;
        if (_fixedBatch && count > 1)
        {
            var rows = new float[count * 4];
            for (int index = 0; index < count; index++)
            {
                float[] row = RunTensor(session, inputs[index], 1);
                if (row.Length != 4) throw new InvalidDataException("方向模型必须输出与输入批次一致的 4 项分类分数。");
                row.CopyTo(rows, index * 4);
            }
            return rows;
        }
        float[] data = inputs[0];
        if (count > 1)
        {
            data = new float[count * 3 * 384 * 384];
            for (int index = 0; index < count; index++)
                Array.Copy(inputs[index], 0, data, index * 3 * 384 * 384, 3 * 384 * 384);
        }
        return RunTensor(session, data, count);
    }

    private float[] RunTensor(InferenceSession session, float[] data, int batch)
    {
        using OrtValue input = OrtValue.CreateTensorValueFromMemory(data, new long[] { batch, 3, 384, 384 });
        using IDisposableReadOnlyCollection<OrtValue> output = session.Run(_runOptions ??= new RunOptions(),
            new[] { session.InputNames[0] }, new[] { input }, new[] { session.OutputNames[0] });
        return output[0].GetTensorDataAsSpan<float>().ToArray();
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
            _session?.Dispose();
            _session = null;
            _runOptions?.Dispose();
            _runOptions = null;
        }
    }
}
