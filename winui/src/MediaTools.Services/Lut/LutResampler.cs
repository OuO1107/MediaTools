#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Numerics;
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
/// 独立高精度 3D LUT 重采样与导出校验模块。
/// 仅供导出链路使用，不替换 <see cref="GpuLutPreviewEngine"/> 的实时预览采样实现。
/// 内部全程使用 double 运算，保留 TITLE/DOMAIN_MIN/DOMAIN_MAX，不随意 Clamp 超出 [0,1] 的合法数值。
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
        size = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = $"请输入 {LutExportOptions.MinGridSize} 至 {LutExportOptions.MaxGridSize} 之间的整数。";
            return false;
        }
        if (!int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            error = "网格尺寸必须为整数。";
            return false;
        }
        if (parsed is < LutExportOptions.MinGridSize or > LutExportOptions.MaxGridSize)
        {
            error = $"网格尺寸超出范围（允许 {LutExportOptions.MinGridSize}~{LutExportOptions.MaxGridSize}）。";
            return false;
        }
        size = parsed;
        error = string.Empty;
        return true;
    }

    public static void ValidateOptions(LutExportOptions options, int? sourceSize = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.TargetSize is int target && target is < LutExportOptions.MinGridSize or > LutExportOptions.MaxGridSize)
            throw new ArgumentOutOfRangeException(nameof(options),
                $"目标网格尺寸 {target} 超出合法范围（{LutExportOptions.MinGridSize}~{LutExportOptions.MaxGridSize}）。");
        if (options.Interpolation is not (LutInterpolationMethod.Tetrahedral or LutInterpolationMethod.Trilinear or LutInterpolationMethod.None))
            throw new ArgumentOutOfRangeException(nameof(options), "不支持的 LUT 插值方式。");
        if (options.DecimalPlaces is not (6 or 9 or 15))
            throw new ArgumentOutOfRangeException(nameof(options), "小数精度仅支持 6、9 或 15 位。");
        if (sourceSize is int src)
        {
            if (src is < LutExportOptions.MinGridSize or > LutExportOptions.MaxGridSize)
                throw new ArgumentOutOfRangeException(nameof(sourceSize), "源 LUT 网格尺寸无效。");
            int effectiveTarget = options.TargetSize ?? src;
            if (options.Interpolation == LutInterpolationMethod.None && effectiveTarget != src)
                throw new ArgumentException($"插值方式为「不重采样」时，输出尺寸（{effectiveTarget}³）必须与源 LUT 尺寸（{src}³）一致。", nameof(options));
        }
    }

    public static void ValidateLut(HighPrecisionCubeLut lut, Action? checkCancelled = null)
    {
        ArgumentNullException.ThrowIfNull(lut);
        if (lut.Size is < LutExportOptions.MinGridSize or > LutExportOptions.MaxGridSize)
            throw new ArgumentException($"LUT 网格尺寸无效：{lut.Size}。", nameof(lut));
        long expected = (long)lut.Size * lut.Size * lut.Size;
        if (lut.Values is null || lut.Values.LongLength != expected)
            throw new ArgumentException($"LUT 网格点数不匹配：期望 {expected}，实际 {lut.Values?.LongLength ?? 0}。", nameof(lut));
        if (!CubeLut.ValidDomain(lut.DomainMin, lut.DomainMax))
            throw new ArgumentException("LUT 定义域无效（DOMAIN_MIN 必须小于 DOMAIN_MAX 且均为有限值）。", nameof(lut));
        for (int i = 0; i < lut.Values.Length; i++)
        {
            if ((i & 4095) == 0) checkCancelled?.Invoke();
            if (!lut.Values[i].IsFinite)
                throw new InvalidDataException($"LUT 第 {i} 个采样点包含 NaN 或 Infinity。");
        }
    }

    /// <summary>在输入定义域 [DomainMin, DomainMax] 内采样任意 RGB 点（双精度，不对输出值做 [0,1] Clamp）。</summary>
    public static RgbDouble Sample(HighPrecisionCubeLut lut, RgbDouble input, LutInterpolationMethod method)
    {
        ArgumentNullException.ThrowIfNull(lut);
        if (method == LutInterpolationMethod.None)
            throw new ArgumentException("任意 RGB 点采样需要四面体或三线性插值。", nameof(method));
        double ur = Math.Clamp((input.R - lut.DomainMin.R) / (lut.DomainMax.R - lut.DomainMin.R), 0.0, 1.0);
        double ug = Math.Clamp((input.G - lut.DomainMin.G) / (lut.DomainMax.G - lut.DomainMin.G), 0.0, 1.0);
        double ub = Math.Clamp((input.B - lut.DomainMin.B) / (lut.DomainMax.B - lut.DomainMin.B), 0.0, 1.0);
        return SampleNormalized(lut, ur, ug, ub, method);
    }

    public static RgbDouble Sample(CubeLut lut, RgbDouble input, LutInterpolationMethod method) =>
        Sample(HighPrecisionCubeLut.FromCubeLut(lut), input, method);

    /// <summary>按归一化坐标 (ur, ug, ub) ∈ [0,1]³ 在 3D LUT 上做双精度插值（不 Clamp 输出值）。</summary>
    public static RgbDouble SampleNormalized(HighPrecisionCubeLut lut, double ur, double ug, double ub, LutInterpolationMethod method)
    {
        int n = lut.Size;
        int last = n - 1;
        double x = Math.Clamp(ur, 0.0, 1.0) * last;
        double y = Math.Clamp(ug, 0.0, 1.0) * last;
        double z = Math.Clamp(ub, 0.0, 1.0) * last;

        int i0 = Math.Min((int)Math.Floor(x), last);
        int j0 = Math.Min((int)Math.Floor(y), last);
        int k0 = Math.Min((int)Math.Floor(z), last);
        int i1 = Math.Min(i0 + 1, last);
        int j1 = Math.Min(j0 + 1, last);
        int k1 = Math.Min(k0 + 1, last);

        double fr = x - i0;
        double fg = y - j0;
        double fb = z - k0;

        RgbDouble[] values = lut.Values;
        int n2 = n * n;
        int row00 = k0 * n2 + j0 * n;
        // 精确命中源网格节点时直接返回节点原值，零插值舍入误差。
        if (fr == 0.0 && fg == 0.0 && fb == 0.0)
            return values[row00 + i0];

        int row10 = k0 * n2 + j1 * n;
        int row01 = k1 * n2 + j0 * n;
        int row11 = k1 * n2 + j1 * n;

        RgbDouble c000 = values[row00 + i0];
        RgbDouble c111 = values[row11 + i1];

        if (method == LutInterpolationMethod.Tetrahedral)
        {
            // Sakamoto / Kuhn 6-四面体剖分（共享中性灰主对角线 C000→C111，保证灰阶严格单调且连续）。
            if (fr > fg)
            {
                if (fg > fb)
                {
                    // fr > fg > fb: C000, C100, C110, C111
                    RgbDouble c100 = values[row00 + i1];
                    RgbDouble c110 = values[row10 + i1];
                    return Combine4(c000, 1.0 - fr, c100, fr - fg, c110, fg - fb, c111, fb);
                }
                else if (fr > fb)
                {
                    // fr > fb >= fg: C000, C100, C101, C111
                    RgbDouble c100 = values[row00 + i1];
                    RgbDouble c101 = values[row01 + i1];
                    return Combine4(c000, 1.0 - fr, c100, fr - fb, c101, fb - fg, c111, fg);
                }
                else
                {
                    // fb >= fr > fg: C000, C001, C101, C111
                    RgbDouble c001 = values[row01 + i0];
                    RgbDouble c101 = values[row01 + i1];
                    return Combine4(c000, 1.0 - fb, c001, fb - fr, c101, fr - fg, c111, fg);
                }
            }
            else
            {
                if (fb > fg)
                {
                    // fb > fg >= fr: C000, C001, C011, C111
                    RgbDouble c001 = values[row01 + i0];
                    RgbDouble c011 = values[row11 + i0];
                    return Combine4(c000, 1.0 - fb, c001, fb - fg, c011, fg - fr, c111, fr);
                }
                else if (fb > fr)
                {
                    // fg >= fb > fr: C000, C010, C011, C111
                    RgbDouble c010 = values[row10 + i0];
                    RgbDouble c011 = values[row11 + i0];
                    return Combine4(c000, 1.0 - fg, c010, fg - fb, c011, fb - fr, c111, fr);
                }
                else
                {
                    // fg >= fr >= fb: C000, C010, C110, C111
                    RgbDouble c010 = values[row10 + i0];
                    RgbDouble c110 = values[row10 + i1];
                    return Combine4(c000, 1.0 - fg, c010, fg - fr, c110, fr - fb, c111, fb);
                }
            }
        }

        if (method == LutInterpolationMethod.Trilinear)
        {
            RgbDouble c100 = values[row00 + i1];
            RgbDouble c010 = values[row10 + i0];
            RgbDouble c110 = values[row10 + i1];
            RgbDouble c001 = values[row01 + i0];
            RgbDouble c101 = values[row01 + i1];
            RgbDouble c011 = values[row11 + i0];

            RgbDouble c00 = Lerp(c000, c100, fr);
            RgbDouble c10 = Lerp(c010, c110, fr);
            RgbDouble c01 = Lerp(c001, c101, fr);
            RgbDouble c11 = Lerp(c011, c111, fr);
            RgbDouble c0 = Lerp(c00, c10, fg);
            RgbDouble c1 = Lerp(c01, c11, fg);
            return Lerp(c0, c1, fb);
        }

        throw new ArgumentOutOfRangeException(nameof(method), "不支持的 LUT 插值方式。");
    }

    private static RgbDouble Combine4(
        RgbDouble v0, double w0,
        RgbDouble v1, double w1,
        RgbDouble v2, double w2,
        RgbDouble v3, double w3) => new(
            v0.R * w0 + v1.R * w1 + v2.R * w2 + v3.R * w3,
            v0.G * w0 + v1.G * w1 + v2.G * w2 + v3.G * w3,
            v0.B * w0 + v1.B * w1 + v2.B * w2 + v3.B * w3);

    private static RgbDouble Lerp(RgbDouble a, RgbDouble b, double t) => new(
        a.R + (b.R - a.R) * t,
        a.G + (b.G - a.G) * t,
        a.B + (b.B - a.B) * t);

    /// <summary>对双精度 3D LUT 执行确定性重采样（保持原始尺寸时原样保留网格，不引入额外插值误差）。</summary>
    public static HighPrecisionCubeLut Resample(HighPrecisionCubeLut source, LutExportOptions options, CancellationToken token = default) =>
        Resample(source, options, token.ThrowIfCancellationRequested);

    public static HighPrecisionCubeLut Resample(CubeLut source, LutExportOptions options, CancellationToken token = default) =>
        Resample(HighPrecisionCubeLut.FromCubeLut(source), options, token.ThrowIfCancellationRequested);

    public static HighPrecisionCubeLut Resample(HighPrecisionCubeLut source, LutExportOptions options, Action? checkCancelled)
    {
        ValidateLut(source, checkCancelled);
        ValidateOptions(options, source.Size);
        int targetSize = options.TargetSize ?? source.Size;
        if (targetSize == source.Size)
        {
            var copy = new RgbDouble[source.Values.Length];
            Array.Copy(source.Values, copy, copy.Length);
            return source with { Values = copy };
        }

        long totalLong = (long)targetSize * targetSize * targetSize;
        int total = checked((int)totalLong);
        var output = new RgbDouble[total];
        double denom = targetSize - 1.0;
        LutInterpolationMethod method = options.Interpolation;
        int index = 0;

        // 严格按标准 CUBE 序（红最快、绿其次、蓝最慢）顺序写入，100% 确定性输出。
        for (int b = 0; b < targetSize; b++)
        {
            double ub = b / denom;
            for (int g = 0; g < targetSize; g++)
            {
                double ug = g / denom;
                for (int r = 0; r < targetSize; r++)
                {
                    if ((index & 4095) == 0) checkCancelled?.Invoke();
                    double ur = r / denom;
                    RgbDouble sampled = SampleNormalized(source, ur, ug, ub, method);
                    if (!sampled.IsFinite)
                        throw new InvalidDataException($"重采样节点 ({r},{g},{b}) 产生非有限数值。");
                    output[index++] = sampled;
                }
            }
        }

        return new HighPrecisionCubeLut(targetSize, output, source.Title, source.DomainMin, source.DomainMax);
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
        if (decimalPlaces is not (6 or 9 or 15))
            throw new ArgumentOutOfRangeException(nameof(decimalPlaces), "小数精度仅支持 6、9 或 15 位。");
        ValidateLut(lut, checkCancelled);

        string format = "F" + decimalPlaces.ToString(CultureInfo.InvariantCulture);
        double zeroThreshold = 0.5 * Math.Pow(10.0, -decimalPlaces);
        string title = SanitizeTitle(titleOverride ?? lut.Title);
        if (title.Length > 0)
            writer.WriteLine($"TITLE \"{title}\"");
        writer.WriteLine("LUT_3D_SIZE " + lut.Size.ToString(CultureInfo.InvariantCulture));
        writer.WriteLine("DOMAIN_MIN " + FormatDomain(lut.DomainMin, decimalPlaces, format, zeroThreshold));
        writer.WriteLine("DOMAIN_MAX " + FormatDomain(lut.DomainMax, decimalPlaces, format, zeroThreshold));

        RgbDouble[] values = lut.Values;
        for (int i = 0; i < values.Length; i++)
        {
            if ((i & 1023) == 0) checkCancelled?.Invoke();
            RgbDouble value = values[i];
            writer.Write(FormatChannel(value.R, format, zeroThreshold));
            writer.Write(' ');
            writer.Write(FormatChannel(value.G, format, zeroThreshold));
            writer.Write(' ');
            writer.WriteLine(FormatChannel(value.B, format, zeroThreshold));
        }
    }

    private static string SanitizeTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;
        return title.Replace('\r', ' ').Replace('\n', ' ').Replace('"', '\'').Trim();
    }

    private static string FormatChannel(double value, string format, double zeroThreshold)
    {
        if (value == 0.0 || (value < 0.0 && Math.Abs(value) < zeroThreshold))
            value = 0.0;
        return value.ToString(format, CultureInfo.InvariantCulture);
    }

    // 优先按用户指定精度格式化 Domain；若窄定义域边界会被定点舍入改写，则自动退回无损 G17 保留边界。
    private static string FormatDomain(RgbDouble value, int decimalPlaces, string format, double zeroThreshold)
    {
        string FormatOne(double channel)
        {
            string fixedText = FormatChannel(channel, format, zeroThreshold);
            if (double.TryParse(fixedText, NumberStyles.Float, CultureInfo.InvariantCulture, out double roundTripped))
            {
                double tol = decimalPlaces <= 6 ? 1e-12 : 1e-15;
                if (Math.Abs(roundTripped - channel) <= tol)
                    return fixedText;
            }
            if (channel == 0.0) return fixedText;
            return channel.ToString("G17", CultureInfo.InvariantCulture);
        }
        return $"{FormatOne(value.R)} {FormatOne(value.G)} {FormatOne(value.B)}";
    }

    /// <summary>
    /// 验证重采样/导出后的 LUT：核对网格点数=N³、无 NaN/Infinity、Domain 保留，
    /// 并以独立高密度 RGB 测试点（默认 38³=54,872 点，互质步长避开 17/33/65 节点对齐偏差）计算最大误差、平均误差与 RMSE。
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

        long expectedCount = (long)expectedSize * expectedSize * expectedSize;
        long actualCount = candidate.Values?.LongLength ?? 0;
        bool gridCountValid = candidate.Size == expectedSize && actualCount == expectedCount;

        bool allFinite = candidate.DomainMin.IsFinite && candidate.DomainMax.IsFinite;
        if (allFinite && candidate.Values is not null)
        {
            for (int i = 0; i < candidate.Values.Length; i++)
            {
                if ((i & 4095) == 0) checkCancelled?.Invoke();
                if (!candidate.Values[i].IsFinite)
                {
                    allFinite = false;
                    break;
                }
            }
        }

        const double domainTol = 1e-9;
        bool domainPreserved = CubeLut.ValidDomain(candidate.DomainMin, candidate.DomainMax)
            && Math.Abs(candidate.DomainMin.R - reference.DomainMin.R) <= domainTol
            && Math.Abs(candidate.DomainMin.G - reference.DomainMin.G) <= domainTol
            && Math.Abs(candidate.DomainMin.B - reference.DomainMin.B) <= domainTol
            && Math.Abs(candidate.DomainMax.R - reference.DomainMax.R) <= domainTol
            && Math.Abs(candidate.DomainMax.G - reference.DomainMax.G) <= domainTol
            && Math.Abs(candidate.DomainMax.B - reference.DomainMax.B) <= domainTol;

        int probePoints = probeGridSize * probeGridSize * probeGridSize;
        if (!gridCountValid || !allFinite || !domainPreserved)
        {
            return new LutResampleVerification(
                reference.Size, candidate.Size, actualCount, expectedCount,
                gridCountValid, allFinite, domainPreserved, interpolation, decimalPlaces,
                probeGridSize, probePoints,
                double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN);
        }

        LutInterpolationMethod evalMethod = interpolation == LutInterpolationMethod.None
            ? LutInterpolationMethod.Tetrahedral
            : interpolation;

        double minR = reference.DomainMin.R, spanR = reference.DomainMax.R - minR;
        double minG = reference.DomainMin.G, spanG = reference.DomainMax.G - minG;
        double minB = reference.DomainMin.B, spanB = reference.DomainMax.B - minB;
        double denom = probeGridSize - 1.0;

        double maxChan = 0.0, sumChan = 0.0, sumChanSq = 0.0;
        double maxEuc = 0.0, sumEuc = 0.0, sumEucSq = 0.0;
        int checkedCount = 0;

        for (int b = 0; b < probeGridSize; b++)
        {
            double inB = minB + (b / denom) * spanB;
            for (int g = 0; g < probeGridSize; g++)
            {
                double inG = minG + (g / denom) * spanG;
                for (int r = 0; r < probeGridSize; r++)
                {
                    if ((checkedCount++ & 4095) == 0) checkCancelled?.Invoke();
                    double inR = minR + (r / denom) * spanR;
                    var point = new RgbDouble(inR, inG, inB);
                    RgbDouble expected = Sample(reference, point, evalMethod);
                    RgbDouble actual = Sample(candidate, point, evalMethod);

                    double dr = Math.Abs(actual.R - expected.R);
                    double dg = Math.Abs(actual.G - expected.G);
                    double db = Math.Abs(actual.B - expected.B);

                    if (dr > maxChan) maxChan = dr;
                    if (dg > maxChan) maxChan = dg;
                    if (db > maxChan) maxChan = db;
                    sumChan += dr + dg + db;
                    double sq = dr * dr + dg * dg + db * db;
                    sumChanSq += sq;

                    double euc = Math.Sqrt(sq);
                    if (euc > maxEuc) maxEuc = euc;
                    sumEuc += euc;
                    sumEucSq += sq;
                }
            }
        }

        double totalChannels = probePoints * 3.0;
        return new LutResampleVerification(
            reference.Size,
            candidate.Size,
            actualCount,
            expectedCount,
            gridCountValid,
            allFinite,
            domainPreserved,
            interpolation,
            decimalPlaces,
            probeGridSize,
            probePoints,
            maxChan,
            sumChan / totalChannels,
            Math.Sqrt(sumChanSq / totalChannels),
            maxEuc,
            sumEuc / probePoints,
            Math.Sqrt(sumEucSq / probePoints));
    }
}
