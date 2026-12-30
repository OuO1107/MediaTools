#nullable enable
using System;
using System.Numerics;
using System.Runtime.Intrinsics.X86;
using MediaTools.Services.Native;
using System.Threading;
using System.Threading.Tasks;

namespace MediaTools.Services.Lut;

/// <summary>低延迟 LUT 预览服务：D3D11-GPU 优先，CPU SIMD 作为确定性后备路径。</summary>
public sealed class GpuLutPreviewEngine : IDisposable
{
    private readonly object _gate = new();
    private readonly Action<string>? _log;
    private D3D11LutRenderer? _gpu;
    private bool _disposed;

    /// <summary>真实生效的后端：GPU 就绪时为「D3D11-GPU (适配器名 · FL 11.0)」，回退后如实回到「CPU-SIMD」，绝不假报。</summary>
    public string ActiveBackend { get; private set; } = "CPU-SIMD";
    public string? LastFallbackReason { get; private set; }

    /// <summary>给界面看的展示名：回退时补上「CPU 回退」与该原因；底层后端字段仍保持 CPU-SIMD 供金标自测判定。</summary>
    public string DisplayBackend => LastFallbackReason is null ? ActiveBackend : "CPU 回退（" + LastFallbackReason + "）";
    /// <summary>底部状态栏精简标签：不暴露硬件型号，只报后端类别。</summary>
    public string ShortDisplayBackend => LastFallbackReason is null ? (GpuActive ? "D3D11-GPU" : "CPU-SIMD") : "CPU 回退";
    public bool GpuActive => _gpu is not null;
    public int GpuFrameCount { get; private set; }
    public int CpuFrameCount { get; private set; }

    public GpuLutPreviewEngine(Action<string>? log = null, bool enableGpu = true)
    {
        _log = log;
        if (!enableGpu) { FallBack("GPU 加速已在设置中关闭。"); return; }
        try
        {
            _gpu = new D3D11LutRenderer();
            _gpu.SelfTest();   // 构造期就证明「GPU 真的算了一帧」，杜绝静默不生效
            ActiveBackend = $"D3D11-GPU ({_gpu.AdapterName} · FL {_gpu.FeatureLevel})";
            // 正常 GPU 路径保持静默：日志只留给真实回退，便于在运行日志里一眼定位 CPU 兜底。
        }
        catch (Exception error) { FallBack(error.Message); }
    }

    public Task<byte[]> RenderAsync(ReadOnlyMemory<byte> rgba, int width, int height, CubeLut lut,
        float strength = 1f, CancellationToken cancellationToken = default) => Task.Run(() =>
        RenderCore(rgba, width, height, lut, strength, destination: null, bgraPremultiplied: false, cancellationToken), cancellationToken);

    internal byte[] RenderCore(ReadOnlyMemory<byte> rgba, int width, int height, CubeLut lut,
        float strength, byte[]? destination, bool bgraPremultiplied, CancellationToken cancellationToken,
        Action? beforeMap = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (width <= 0 || height <= 0 || rgba.Length != checked(width * height * 4))
            throw new ArgumentException("RGBA 缓冲区尺寸无效。", nameof(rgba));
        if (destination is not null && destination.Length != rgba.Length)
            throw new ArgumentException("输出缓冲区尺寸无效。", nameof(destination));
        if (!float.IsFinite(strength) || strength is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(strength));
        ArgumentNullException.ThrowIfNull(lut);
        if (lut.Size < 2 || lut.Values is null || lut.Values.LongLength != (long)lut.Size * lut.Size * lut.Size
            || !CubeLut.ValidDomain(lut.DomainMin, lut.DomainMax))
            throw new ArgumentException("LUT 网格或定义域无效。", nameof(lut));
        for (int index = 0; index < lut.Values.Length; index++)
        {
            if ((index & 8191) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (!Finite(lut.Values[index])) throw new ArgumentException("LUT 采样点无效。", nameof(lut));
        }
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_gpu is not null)
            {
                try
                {
                    byte[] gpu = _gpu.Render(rgba, width, height, lut, strength, destination, bgraPremultiplied, beforeMap);
                    cancellationToken.ThrowIfCancellationRequested();
                    string? invalid = Validate(gpu, rgba, width, height, lut, strength, bgraPremultiplied, cancellationToken);
                    if (invalid is null) { GpuFrameCount++; return gpu; }
                    FallBack(invalid);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception error) { FallBack(error.Message); }
            }
            cancellationToken.ThrowIfCancellationRequested();
            CpuFrameCount++;
            return RenderCpu(rgba, width, height, lut, strength, destination, bgraPremultiplied, cancellationToken);
        }
    }

    /// <summary>结果自检：GPU 回读必须「有像素、与输入不同（当 CPU 期望当前帧也非原图时）、不透明」，否则视为 GPU 路径失效。</summary>
    private static string? Validate(byte[] rendered, ReadOnlyMemory<byte> source, int width, int height,
        CubeLut lut, float strength, bool bgraPremultiplied, CancellationToken cancellationToken)
    {
        if (rendered.Length != width * height * 4) return $"GPU 回读长度异常（{rendered.Length} ≠ {width * height * 4}）。";
        int pixels = width * height;
        bool allTransparent = true, allZero = true, identical = true, sourceOpaque = false;
        ReadOnlySpan<byte> input = source.Span;
        int rOffset = bgraPremultiplied ? 2 : 0;
        int bOffset = bgraPremultiplied ? 0 : 2;
        for (int index = 0; index < rendered.Length; index += 4)
        {
            if ((index & 0x3fff) == 0) cancellationToken.ThrowIfCancellationRequested();
            byte rr = rendered[index + rOffset], rg = rendered[index + 1], rb = rendered[index + bOffset], ra = rendered[index + 3];
            byte sr = input[index], sg = input[index + 1], sb = input[index + 2], sa = input[index + 3];
            if (ra != 0) allTransparent = false;
            if (sa != 0) sourceOpaque = true;
            if (rr != 0 || rg != 0 || rb != 0) allZero = false;
            if (identical)
            {
                if (bgraPremultiplied && sa != 255)
                {
                    if (rr != sr * sa / 255 || rg != sg * sa / 255 || rb != sb * sa / 255) identical = false;
                }
                else if (rr != sr || rg != sg || rb != sb)
                {
                    identical = false;
                }
            }
            // 三项否证条件一旦全部达成，语义上已可确定有效，立即提前结束避免全帧扫描。
            if (!allTransparent && !allZero && !identical) return null;
        }
        // alpha 由引擎原样透传：只有源帧本来就不透明、回读却全透明，才是读回纹理没写。
        if (allTransparent && sourceOpaque) return "GPU 回读整帧 alpha 全为 0（读回未初始化纹理），拒绝显示假结果。";
        byte[]? cpuExpected = null;
        if (allZero && pixels > 0 && strength > 0.001f)
        {
            // 全 0 输出本身可能是合法调色结果（例如纯黑帧、全透明帧预乘或压黑 LUT），
            // 只在「CPU 按相同输出格式算出的画面并非全黑」时才判定 Dispatch 没写输出。
            cpuExpected = RenderCpu(source, width, height, lut, strength, destination: null, bgraPremultiplied, cancellationToken);
            for (int index = 0; index < cpuExpected.Length; index += 4)
            {
                if ((index & 0x3fff) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (cpuExpected[index + rOffset] != 0 || cpuExpected[index + 1] != 0 || cpuExpected[index + bOffset] != 0)
                    return "GPU 回读整帧为全 0（Dispatch 未写输出）。";
            }
        }
        if (!identical) return null;
        // 输出与输入逐字节相同：先排除强度 0 与恒等 LUT；若 LUT 非恒等但当前帧恰好全部落在恒等点
        // （如黑场淡入帧、灰场或纯黑底字幕帧），须以 CPU 同参数核算当前帧：只有 CPU 期望结果与 GPU
        // 输出明显偏离时才说明着色器未参与计算，避免合法黑帧误杀 GPU。
        if (strength <= 0.001f) return null;
        float deviation = lut.MaxDeviationFromIdentity();
        if (deviation <= 1f / 255f) return null;
        cpuExpected ??= RenderCpu(source, width, height, lut, strength, destination: null, bgraPremultiplied, cancellationToken);
        for (int index = 0; index < cpuExpected.Length; index += 4)
        {
            if ((index & 0x3fff) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (Math.Abs(cpuExpected[index + rOffset] - rendered[index + rOffset]) > 2
                || Math.Abs(cpuExpected[index + 1] - rendered[index + 1]) > 2
                || Math.Abs(cpuExpected[index + bOffset] - rendered[index + bOffset]) > 2)
                return $"GPU 输出与原图逐字节相同，但该 LUT 最大偏离 {deviation * 255:0.0}/255 —— 说明着色器没真正参与计算。";
        }
        return null;
    }

    private static byte[] RenderCpu(ReadOnlyMemory<byte> rgba, int width, int height, CubeLut lut,
        float strength, byte[]? destination, bool bgraPremultiplied, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        byte[] result = destination ?? GC.AllocateUninitializedArray<byte>(rgba.Length);
        rgba.Span.CopyTo(result);
        uint flags = (bgraPremultiplied ? 1u : 0u) | (Fma.IsSupported ? 2u : 0u);
        NativeBackendHost.RenderLut(result, lut.Values, lut.Size,
            [lut.DomainMin.X, lut.DomainMin.Y, lut.DomainMin.Z, lut.DomainMax.X, lut.DomainMax.Y, lut.DomainMax.Z],
            strength, flags, cancellationToken);
        return result;
    }

    private static bool Finite(Vector3 value) => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private void FallBack(string reason)
    {
        string message = string.IsNullOrWhiteSpace(reason) ? "未知原因。" : reason.Trim();
        _gpu?.Dispose();
        _gpu = null;
        ActiveBackend = "CPU-SIMD";
        LastFallbackReason = message;
        Log("GPU LUT 回退 CPU-SIMD：" + message.Replace('\r', ' ').Replace('\n', ' '));
    }

    private void Log(string message)
    {
        try { _log?.Invoke(message); }
        catch (Exception) { }
    }

    internal void ReleaseMedia()
    {
        lock (_gate) _gpu?.ReleaseMedia();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _gpu?.Dispose();
            _gpu = null;
        }
    }

    private sealed record SampleResult(float[]? Rgb, float Deviation);

    private static SampleResult Evaluate(CubeLut lut, float[]? input)
    {
        var response = NativeBackendHost.ExecutePinned<object, SampleResult, Vector3>("lut.preview.sample", new
        {
            lut.Size,
            domainMin = new[] { lut.DomainMin.X, lut.DomainMin.Y, lut.DomainMin.Z },
            domainMax = new[] { lut.DomainMax.X, lut.DomainMax.Y, lut.DomainMax.Z },
            fused = Fma.IsSupported,
            input
        }, lut.Values);
        if (!response.Success || response.Payload is null)
            throw new ArgumentException(response.Error ?? "LUT 采样失败。", nameof(lut));
        return response.Payload;
    }

    internal static float MaxDeviation(CubeLut lut) => Evaluate(lut, null).Deviation;

    /// <summary>三线性采样，沿用实时预览的向量插值和舍入顺序。</summary>
    public static Vector3 Sample(CubeLut lut, Vector3 input) =>
        new(Evaluate(lut, [input.X, input.Y, input.Z]).Rgb!);
}
