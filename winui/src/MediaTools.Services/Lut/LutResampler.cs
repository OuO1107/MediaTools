#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text.Json.Nodes;
using System.Threading;

namespace MediaTools.Services.Lut;

/// <summary>双精度 RGB 三元组，用于高精度 LUT 解析、插值与重采样导出（不截断至 8-bit，不随意 Clamp）。</summary>
public readonly record struct RgbDouble(double R, double G, double B)
{
    public static readonly RgbDouble Zero = new(0.0, 0.0, 0.0);
    public static readonly RgbDouble One = new(1.0, 1.0, 1.0);

    public bool IsFinite => double.IsFinite(R) && double.IsFinite(G) && double.IsFinite(B);

    public Vector3 ToVector3() => new((float)R, (float)G, (float)B);

    public static RgbDouble FromVector3(Vector3 value) => new(value.X, value.Y, value.Z);

    public static RgbDouble operator +(RgbDouble a, RgbDouble b) => new(a.R + b.R, a.G + b.G, a.B + b.B);
    public static RgbDouble operator -(RgbDouble a, RgbDouble b) => new(a.R - b.R, a.G - b.G, a.B - b.B);
    public static RgbDouble operator *(RgbDouble a, double s) => new(a.R * s, a.G * s, a.B * s);
}

/// <summary>双精度 3D LUT 数据模型：保留原始 TITLE、DOMAIN_MIN、DOMAIN_MAX 与未 Clamp 的浮点采样值。</summary>
public sealed record HighPrecisionCubeLut(
    int Size,
    RgbDouble[] Values,
    string Title,
    RgbDouble DomainMin,
    RgbDouble DomainMax)
{
    public static HighPrecisionCubeLut FromCubeLut(CubeLut lut)
    {
        ArgumentNullException.ThrowIfNull(lut);
        var values = new RgbDouble[lut.Values.Length];
        for (int i = 0; i < values.Length; i++)
            values[i] = RgbDouble.FromVector3(lut.Values[i]);
        return new HighPrecisionCubeLut(
            lut.Size,
            values,
            lut.Title,
            RgbDouble.FromVector3(lut.DomainMin),
            RgbDouble.FromVector3(lut.DomainMax));
    }

    public CubeLut ToCubeLut()
    {
        var values = new Vector3[Values.Length];
        for (int i = 0; i < values.Length; i++)
            values[i] = Values[i].ToVector3();
        return new CubeLut(Size, values, Title, DomainMin.ToVector3(), DomainMax.ToVector3());
    }
}

/// <summary>LUT 导出重采样插值算法。</summary>
public enum LutInterpolationMethod
{
    /// <summary>四面体插值（默认，Sakamoto/Kuhn 6 四面体沿中性灰对角线剖分）。</summary>
    Tetrahedral = 0,
    /// <summary>三线性插值。</summary>
    Trilinear = 1,
    /// <summary>不重采样（仅允许保持原始网格尺寸）。</summary>
    None = 2
}

/// <summary>LUT 导出重采样与精度选项。</summary>
public sealed record LutExportOptions(
    int? TargetSize = null,
    LutInterpolationMethod Interpolation = LutInterpolationMethod.Tetrahedral,
    int DecimalPlaces = 9)
{
    public const int MinGridSize = 2;
    public const int MaxGridSize = 256;

    /// <summary>新导出默认配置：保持原始尺寸、四面体插值、9 位小数。</summary>
    public static LutExportOptions Default => new(null, LutInterpolationMethod.Tetrahedral, 9);

    /// <summary>兼容既有调用方的默认配置：保持原始尺寸、不重采样、6 位小数。</summary>
    public static LutExportOptions Legacy => new(null, LutInterpolationMethod.None, 6);
}

/// <summary>重采样导出自检与独立高密度 RGB 采样误差报告。</summary>
public sealed record LutResampleVerification(
    int SourceSize,
    int TargetSize,
    long PointCount,
    long ExpectedPointCount,
    bool GridCountValid,
    bool AllFinite,
    bool DomainPreserved,
    LutInterpolationMethod Interpolation,
    int DecimalPlaces,
    int ProbeGridSize,
    int ProbePointCount,
    double MaxChannelError,
    double MeanChannelError,
    double RmseChannel,
    double MaxEuclideanError,
    double MeanEuclideanError,
    double RmseEuclidean)
{
    public bool Passed => GridCountValid && AllFinite && DomainPreserved;

    public string FormatSummary()
    {
        string methodLabel = LutResampler.FormatInterpolationName(Interpolation);
        string status = Passed ? "通过" : "失败";
        return FormattableString.Invariant(
            $"校验{status}：{SourceSize}³→{TargetSize}³（{PointCount}/{ExpectedPointCount} 点，{methodLabel}，{DecimalPlaces} 位小数，Domain={(DomainPreserved ? "保留" : "异常")}，有限值={(AllFinite ? "全部有限" : "异常")}，独立 {ProbeGridSize}³={ProbePointCount} 点抽样：最大通道误差={MaxChannelError:E3}，平均误差={MeanChannelError:E3}，RMSE={RmseChannel:E3}；欧氏最大={MaxEuclideanError:E3}，平均={MeanEuclideanError:E3}，RMSE={RmseEuclidean:E3}；注：网格重采样不新增源 LUT 之外的信息）");
    }
}

/// <summary>
/// 高精度 3D LUT 重采样与导出校验模块（实现位于原生后端 lutcube.resampler.*）。
/// 仅供导出链路使用，不替换 <see cref="GpuLutPreviewEngine"/> 的实时预览采样实现。
/// </summary>
public static class LutResampler
{
    public const int DefaultProbeGridSize = 38;

    public static string FormatInterpolationName(LutInterpolationMethod method) => method switch
    {
        LutInterpolationMethod.Tetrahedral => "四面体",
        LutInterpolationMethod.Trilinear => "三线性",
        LutInterpolationMethod.None => "不重采样",
        _ => method.ToString()
    };

    /// <summary>校验自定义输出网格边长文本（合法范围 2~256 整数）。</summary>
    public static bool TryParseCustomGridSize(string? text, out int size, out string error)
    {
        var payload = new JsonObject { ["text"] = text is null ? null : JsonValue.Create(text) };
        JsonObject response = LutCubeNative.Call("lutcube.resampler.parsegrid", payload);
        bool ok = response["ok"]?.GetValue<bool>() == true;
        size = response["size"]?.GetValue<int>() ?? 0;
        error = response["error"]?.GetValue<string>() ?? string.Empty;
        return ok;
    }

    public static void ValidateOptions(LutExportOptions options, int? sourceSize = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var payload = new JsonObject
        {
            ["targetSize"] = options.TargetSize.HasValue ? JsonValue.Create(options.TargetSize.Value) : null,
            ["interpolation"] = JsonValue.Create((int)options.Interpolation),
            ["decimalPlaces"] = JsonValue.Create(options.DecimalPlaces),
            ["sourceSize"] = sourceSize.HasValue ? JsonValue.Create(sourceSize.Value) : null
        };
        LutCubeNative.Call("lutcube.resampler.validateoptions", payload);
    }

    public static void ValidateLut(HighPrecisionCubeLut lut, Action? checkCancelled = null)
    {
        ArgumentNullException.ThrowIfNull(lut);
        var payload = new JsonObject
        {
            ["size"] = JsonValue.Create(lut.Size),
            ["domainMin"] = LutCubeNative.DoubleArray(lut.DomainMin.R, lut.DomainMin.G, lut.DomainMin.B),
            ["domainMax"] = LutCubeNative.DoubleArray(lut.DomainMax.R, lut.DomainMax.G, lut.DomainMax.B)
        };
        byte[]? binary = LutCubeNative.EncodeNullable(lut.Values);
        LutCubeNative.Call("lutcube.resampler.validatelut", payload, binary, checkCancelled);
    }

    /// <summary>在输入定义域 [DomainMin, DomainMax] 内采样任意 RGB 点（双精度，不对输出值做 [0,1] Clamp）。</summary>
    public static RgbDouble Sample(HighPrecisionCubeLut lut, RgbDouble input, LutInterpolationMethod method)
    {
        ArgumentNullException.ThrowIfNull(lut);
        var payload = LutCubeNative.LutPayload(lut);
        payload["input"] = LutCubeNative.DoubleArray(input.R, input.G, input.B);
        payload["method"] = JsonValue.Create((int)method);
        JsonObject response = LutCubeNative.Call("lutcube.resampler.sample", payload, LutCubeNative.EncodeNullable(lut.Values));
        return new RgbDouble(response["r"]!.GetValue<double>(), response["g"]!.GetValue<double>(), response["b"]!.GetValue<double>());
    }

    public static RgbDouble Sample(CubeLut lut, RgbDouble input, LutInterpolationMethod method)
    {
        ArgumentNullException.ThrowIfNull(lut);
        return Sample(HighPrecisionCubeLut.FromCubeLut(lut), input, method);
    }

    /// <summary>按归一化坐标 (ur, ug, ub) ∈ [0,1]³ 在 3D LUT 上做双精度插值（不 Clamp 输出值）。</summary>
    public static RgbDouble SampleNormalized(HighPrecisionCubeLut lut, double ur, double ug, double ub, LutInterpolationMethod method)
    {
        _ = lut.Size;
        var payload = LutCubeNative.LutPayload(lut);
        payload["ur"] = JsonValue.Create(ur);
        payload["ug"] = JsonValue.Create(ug);
        payload["ub"] = JsonValue.Create(ub);
        payload["method"] = JsonValue.Create((int)method);
        JsonObject response = LutCubeNative.Call("lutcube.resampler.samplenormalized", payload, LutCubeNative.EncodeNullable(lut.Values));
        return new RgbDouble(response["r"]!.GetValue<double>(), response["g"]!.GetValue<double>(), response["b"]!.GetValue<double>());
    }

    /// <summary>对双精度 3D LUT 执行确定性重采样（保持原始尺寸时原样保留网格，不引入额外插值误差）。</summary>
    public static HighPrecisionCubeLut Resample(HighPrecisionCubeLut source, LutExportOptions options, CancellationToken token = default) =>
        Resample(source, options, token.ThrowIfCancellationRequested);

    public static HighPrecisionCubeLut Resample(CubeLut source, LutExportOptions options, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        return Resample(HighPrecisionCubeLut.FromCubeLut(source), options, token.ThrowIfCancellationRequested);
    }

    public static HighPrecisionCubeLut Resample(HighPrecisionCubeLut source, LutExportOptions options, Action? checkCancelled)
    {
        if (source is null) throw new ArgumentNullException("lut");
        ArgumentNullException.ThrowIfNull(options);
        var payload = LutCubeNative.LutPayload(source);
        payload["targetSize"] = options.TargetSize.HasValue ? JsonValue.Create(options.TargetSize.Value) : null;
        payload["interpolation"] = JsonValue.Create((int)options.Interpolation);
        payload["decimalPlaces"] = JsonValue.Create(options.DecimalPlaces);
        JsonObject response = LutCubeNative.Call("lutcube.resampler.resample", payload, LutCubeNative.EncodeNullable(source.Values), checkCancelled);
        int size = response["size"]!.GetValue<int>();
        double[] raw = LutCubeNative.DecodeDoubles(response["valuesBase64"]!.GetValue<string>());
        var values = new RgbDouble[raw.Length / 3];
        for (int i = 0; i < values.Length; i++)
            values[i] = new RgbDouble(raw[i * 3], raw[i * 3 + 1], raw[i * 3 + 2]);
        return new HighPrecisionCubeLut(size, values, source.Title, source.DomainMin, source.DomainMax);
    }

    /// <summary>按指定小数精度（6/9/15）将双精度 3D LUT 写入标准 UTF-8 无 BOM CUBE 文本，保留 TITLE 与 DOMAIN。</summary>
    public static void WriteCube(
        TextWriter writer,
        HighPrecisionCubeLut lut,
        int decimalPlaces,
        string? titleOverride = null,
        Action? checkCancelled = null)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(lut);
        var payload = LutCubeNative.LutPayload(lut);
        payload["title"] = lut.Title is null ? null : JsonValue.Create(lut.Title);
        payload["titleOverride"] = titleOverride is null ? null : JsonValue.Create(titleOverride);
        payload["decimalPlaces"] = JsonValue.Create(decimalPlaces);
        JsonObject response = LutCubeNative.Call("lutcube.resampler.writecube", payload, LutCubeNative.EncodeNullable(lut.Values), checkCancelled);
        string text = response["text"]?.GetValue<string>() ?? string.Empty;
        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) is not null)
            writer.WriteLine(line);
    }

    /// <summary>
    /// 验证重采样/导出后的 LUT：核对网格点数=N³、无 NaN/Infinity、Domain 保留，
    /// 并以独立高密度 RGB 测试点（默认 38³=54,872 点）计算最大误差、平均误差与 RMSE。
    /// </summary>
    public static LutResampleVerification Verify(
        HighPrecisionCubeLut reference,
        HighPrecisionCubeLut candidate,
        int expectedSize,
        LutInterpolationMethod interpolation,
        int decimalPlaces,
        int probeGridSize = DefaultProbeGridSize,
        Action? checkCancelled = null)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(candidate);
        if (probeGridSize < 2) throw new ArgumentOutOfRangeException(nameof(probeGridSize));

        long refCount = reference.Values?.LongLength ?? 0;
        long candCount = candidate.Values?.LongLength ?? 0;
        var payload = new JsonObject
        {
            ["refSize"] = JsonValue.Create(reference.Size),
            ["refDomainMin"] = LutCubeNative.DoubleArray(reference.DomainMin.R, reference.DomainMin.G, reference.DomainMin.B),
            ["refDomainMax"] = LutCubeNative.DoubleArray(reference.DomainMax.R, reference.DomainMax.G, reference.DomainMax.B),
            ["candidateSize"] = JsonValue.Create(candidate.Size),
            ["candidateDomainMin"] = LutCubeNative.DoubleArray(candidate.DomainMin.R, candidate.DomainMin.G, candidate.DomainMin.B),
            ["candidateDomainMax"] = LutCubeNative.DoubleArray(candidate.DomainMax.R, candidate.DomainMax.G, candidate.DomainMax.B),
            ["expectedSize"] = JsonValue.Create(expectedSize),
            ["interpolation"] = JsonValue.Create((int)interpolation),
            ["decimalPlaces"] = JsonValue.Create(decimalPlaces),
            ["probeGridSize"] = JsonValue.Create(probeGridSize),
            ["refValueCount"] = JsonValue.Create(refCount),
            ["candidateValueCount"] = JsonValue.Create(candCount)
        };
        byte[]? binary = LutCubeNative.EncodeNullable(reference.Values, candidate.Values);
        JsonObject response = LutCubeNative.Call("lutcube.resampler.verify", payload, binary, checkCancelled);
        static double Bits(JsonObject obj, string key) => BitConverter.Int64BitsToDouble(obj[key]!.GetValue<long>());
        return new LutResampleVerification(
            response["sourceSize"]!.GetValue<int>(),
            response["targetSize"]!.GetValue<int>(),
            response["pointCount"]!.GetValue<long>(),
            response["expectedPointCount"]!.GetValue<long>(),
            response["gridCountValid"]!.GetValue<bool>(),
            response["allFinite"]!.GetValue<bool>(),
            response["domainPreserved"]!.GetValue<bool>(),
            interpolation,
            decimalPlaces,
            response["probeGridSize"]!.GetValue<int>(),
            response["probePointCount"]!.GetValue<int>(),
            Bits(response, "maxChannelBits"),
            Bits(response, "meanChannelBits"),
            Bits(response, "rmseChannelBits"),
            Bits(response, "maxEuclideanBits"),
            Bits(response, "meanEuclideanBits"),
            Bits(response, "rmseEuclideanBits"));
    }
}
