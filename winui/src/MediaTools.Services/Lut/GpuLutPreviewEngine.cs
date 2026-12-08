#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;

namespace MediaTools.Services.Lut;

public sealed record CubeLut(int Size, Vector3[] Values, string Title, Vector3 DomainMin, Vector3 DomainMax)
{
    public static CubeLut Load(string path)
    {
        int size = 0;
        string title = string.Empty;
        Vector3 minimum = Vector3.Zero, maximum = Vector3.One;
        var values = new System.Collections.Generic.List<Vector3>();
        foreach (string source in File.ReadLines(path))
        {
            string line = source.Trim();
            if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
            string[] parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts[0] == "TITLE") { title = line.Length > 6 ? line[6..].Trim().Trim('"') : string.Empty; continue; }
            if (parts[0] == "DOMAIN_MIN") { minimum = Parse(parts); continue; }
            if (parts[0] == "DOMAIN_MAX") { maximum = Parse(parts); continue; }
            if (parts[0] == "LUT_3D_SIZE") { size = int.Parse(parts[1], CultureInfo.InvariantCulture); continue; }
            if (parts.Length == 3) values.Add(Parse(parts));
        }
        if (size < 2 || values.Count != size * size * size) throw new InvalidDataException("CUBE 网格尺寸或采样点数无效。");
        return new CubeLut(size, values.ToArray(), title, minimum, maximum);
    }

    private static Vector3 Parse(string[] values) => new(
        float.Parse(values[^3], CultureInfo.InvariantCulture), float.Parse(values[^2], CultureInfo.InvariantCulture),
        float.Parse(values[^1], CultureInfo.InvariantCulture));
}

/// <summary>低延迟 LUT 预览服务。CPU SIMD 作为设备不可用时的确定性后备路径。</summary>
public sealed class GpuLutPreviewEngine : IDisposable
{
    private readonly object _gate = new();
    private readonly Action<string>? _log;
    private D3D11LutRenderer? _gpu;
    private bool _disposed;
    public string ActiveBackend { get; private set; } = "CPU-SIMD";
    public string? LastFallbackReason { get; private set; }

    public GpuLutPreviewEngine(Action<string>? log = null, bool enableGpu = true)
    {
        _log = log;
        if (!enableGpu) { FallBack("GPU 加速已被显式禁用。"); return; }
        try
        {
            _gpu = new D3D11LutRenderer();
            ActiveBackend = $"D3D11-GPU ({_gpu.AdapterName})";
        }
        catch (Exception error) { FallBack(error.Message); }
    }

    public Task<byte[]> RenderAsync(ReadOnlyMemory<byte> rgba, int width, int height, CubeLut lut,
        float strength = 1f) => Task.Run(() =>
    {
        if (width <= 0 || height <= 0 || rgba.Length != checked(width * height * 4))
            throw new ArgumentException("RGBA 缓冲区尺寸无效。", nameof(rgba));
        if (!float.IsFinite(strength) || strength is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(strength));
        ArgumentNullException.ThrowIfNull(lut);
        if (lut.Size < 2 || lut.Values is null || lut.Values.LongLength != (long)lut.Size * lut.Size * lut.Size
            || !Finite(lut.DomainMin) || !Finite(lut.DomainMax)
            || lut.DomainMax.X <= lut.DomainMin.X || lut.DomainMax.Y <= lut.DomainMin.Y || lut.DomainMax.Z <= lut.DomainMin.Z
            || lut.Values.Any(value => !Finite(value)))
            throw new ArgumentException("LUT 网格或定义域无效。", nameof(lut));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_gpu is not null)
            {
                try { return _gpu.Render(rgba, width, height, lut, strength); }
                catch (Exception error) { FallBack(error.Message); }
            }
            return RenderCpu(rgba, width, height, lut, strength);
        }
    });

    private static byte[] RenderCpu(ReadOnlyMemory<byte> rgba, int width, int height, CubeLut lut, float strength)
    {
        byte[] result = rgba.ToArray();
        Parallel.For(0, width * height, index =>
        {
            int offset = index * 4;
            Vector3 source = new(result[offset] / 255f, result[offset + 1] / 255f, result[offset + 2] / 255f);
            Vector3 mapped = Sample(lut, source);
            result[offset] = Mix(source.X, mapped.X, strength);
            result[offset + 1] = Mix(source.Y, mapped.Y, strength);
            result[offset + 2] = Mix(source.Z, mapped.Z, strength);
        });
        return result;
    }

    private static bool Finite(Vector3 value) => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private void FallBack(string reason)
    {
        _gpu?.Dispose();
        _gpu = null;
        ActiveBackend = "CPU-SIMD";
        LastFallbackReason = reason;
        try { _log?.Invoke("GPU LUT 回退 CPU-SIMD：" + reason.Replace('\r', ' ').Replace('\n', ' ')); }
        catch (Exception) { }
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

    private static byte Mix(float source, float mapped, float strength) =>
        (byte)Math.Clamp(MathF.Round((source + (mapped - source) * strength) * 255), 0, 255);

    public static Vector3 Sample(CubeLut lut, Vector3 input)
    {
        Vector3 normalized = Vector3.Clamp((input - lut.DomainMin) / (lut.DomainMax - lut.DomainMin), Vector3.Zero, Vector3.One)
            * (lut.Size - 1);
        int x = (int)normalized.X, y = (int)normalized.Y, z = (int)normalized.Z;
        int x1 = Math.Min(x + 1, lut.Size - 1), y1 = Math.Min(y + 1, lut.Size - 1), z1 = Math.Min(z + 1, lut.Size - 1);
        Vector3 f = new(normalized.X - x, normalized.Y - y, normalized.Z - z);
        Vector3 a = Vector3.Lerp(Read(x, y, z), Read(x1, y, z), f.X);
        Vector3 b = Vector3.Lerp(Read(x, y1, z), Read(x1, y1, z), f.X);
        Vector3 c = Vector3.Lerp(Read(x, y, z1), Read(x1, y, z1), f.X);
        Vector3 d = Vector3.Lerp(Read(x, y1, z1), Read(x1, y1, z1), f.X);
        return Vector3.Clamp(Vector3.Lerp(Vector3.Lerp(a, b, f.Y), Vector3.Lerp(c, d, f.Y), f.Z), Vector3.Zero, Vector3.One);
        Vector3 Read(int r, int g, int bIndex) => lut.Values[(bIndex * lut.Size + g) * lut.Size + r];
    }
}
