#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Threading;

namespace MediaTools.Services.Lut;

/// <summary>
/// 一张 3D LUT 的不可变数据（CUBE 文本解析结果）。
/// 拆成独立文件的原因见 <c>LutPreviewMapper</c>/<c>LutFrameExtraction</c>：
/// 它们分别只有几十到两百行、各自职责单一，塞在 500 行的 GPU 渲染文件里
/// 任何一处扩展都要动整份渲染引擎。
/// </summary>
public sealed record CubeLut(int Size, Vector3[] Values, string Title, Vector3 DomainMin, Vector3 DomainMax)
{
    /// <summary>标准 CUBE 文本解析：TITLE / DOMAIN_MIN / DOMAIN_MAX / LUT_3D_SIZE / 三列采样（红最快）。</summary>
    public static CubeLut Load(string path, CancellationToken token = default) => LoadChecked(path, token.ThrowIfCancellationRequested);

    /// <summary>双精度 CUBE 文本解析：供高精度重采样导出管线复用同一套语法校验，不把原始小数截断到 8-bit 或单精度。</summary>
    public static HighPrecisionCubeLut LoadHighPrecision(string path, CancellationToken token = default) =>
        LoadHighPrecisionChecked(path, token.ThrowIfCancellationRequested);

    /// <summary>仅扫描 CUBE 文件头快速读取 LUT_3D_SIZE（不读采样体），供 LUT 列表显示 17³/33³/65³ 尺寸标签。</summary>
    public static bool TryReadGridSize(string? path, out int size)
    {
        size = 0;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;
        try
        {
            int scannedLines = 0;
            foreach (string source in File.ReadLines(path))
            {
                if (++scannedLines > 2048) return false;
                string line = source.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                int comment = line.IndexOf('#', line.LastIndexOf('"') + 1);
                if (comment >= 0) line = line[..comment].TrimEnd();
                if (line.Length == 0) continue;
                if (char.IsAsciiDigit(line[0]) || line[0] is '-' or '+' or '.') return false;
                string[] parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 2 && parts[0].Equals("LUT_3D_SIZE", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
                        && parsed is >= 2 and <= 256)
                    {
                        size = parsed;
                        return true;
                    }
                    return false;
                }
            }
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return false;
        }
    }

    internal static CubeLut LoadChecked(string path, Action checkCancelled)
    {
        HighPrecisionCubeLut high = LoadHighPrecisionChecked(path, checkCancelled, requireFloatFinite: true);
        return high.ToCubeLut();
    }

    internal static HighPrecisionCubeLut LoadHighPrecisionChecked(string path, Action checkCancelled, bool requireFloatFinite = false)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("CUBE 路径为空。", nameof(path));
        int size = 0, number = 0;
        bool hasMinimum = false, hasMaximum = false, hasTitle = false;
        string title = string.Empty;
        RgbDouble minimum = RgbDouble.Zero, maximum = RgbDouble.One;
        var values = new List<RgbDouble>();
        InvalidDataException Error(string reason) => new($"CUBE 第 {Math.Max(1, number)} 行：{reason}");
        RgbDouble Parse(string[] parts, int offset)
        {
            if (parts.Length != offset + 3
                || !TryDouble(parts[offset], requireFloatFinite, out double x)
                || !TryDouble(parts[offset + 1], requireFloatFinite, out double y)
                || !TryDouble(parts[offset + 2], requireFloatFinite, out double z))
                throw Error(offset == 0 ? "采样点应含三个有限数值。" : "定义域应含三个有限数值。");
            return new RgbDouble(x, y, z);
        }

        checkCancelled();
        Span<Range> fields = stackalloc Range[4];
        foreach (string source in File.ReadLines(path))
        {
            if ((++number & 1023) == 0) checkCancelled();
            string line = source.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            // 标题引号内的 # 是名称的一部分，其他位置允许行尾注释。
            int comment = line.IndexOf('#', line.LastIndexOf('"') + 1);
            if (comment >= 0) line = line[..comment].TrimEnd();
            if (size != 0 && line.Length > 0 && (char.IsAsciiDigit(line[0]) || line[0] is '-' or '+' or '.'))
            {
                if (values.Count >= size * size * size) throw Error("采样点多于声明的网格尺寸。");
                ReadOnlySpan<char> sample = line;
                if (sample.SplitAny(fields, ReadOnlySpan<char>.Empty, StringSplitOptions.RemoveEmptyEntries) != 3
                    || !TryDouble(sample[fields[0]], requireFloatFinite, out double red)
                    || !TryDouble(sample[fields[1]], requireFloatFinite, out double green)
                    || !TryDouble(sample[fields[2]], requireFloatFinite, out double blue))
                    throw Error("采样点应含三个有限数值。");
                values.Add(new RgbDouble(red, green, blue));
                continue;
            }
            string[] parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;
            if (parts[0].Equals("TITLE", StringComparison.OrdinalIgnoreCase))
            {
                if (hasTitle || values.Count != 0 || parts.Length < 2) throw Error("TITLE 无效或重复。");
                title = line[5..].Trim();
                if (title.StartsWith('"') && (title.Length < 2 || !title.EndsWith('"'))) throw Error("TITLE 缺少结束引号。");
                title = title.Trim('"');
                hasTitle = true;
            }
            else if (parts[0].Equals("LUT_3D_SIZE", StringComparison.OrdinalIgnoreCase))
            {
                if (size != 0 || parts.Length != 2 || !int.TryParse(parts[1], NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out size) || size is < 2 or > 256)
                    throw Error("LUT_3D_SIZE 必须且只能指定一次，取值为 2 至 256 的整数。");
                values.EnsureCapacity(Math.Min(size * size * size, 65 * 65 * 65));
            }
            else if (parts[0].Equals("DOMAIN_MIN", StringComparison.OrdinalIgnoreCase))
            {
                if (hasMinimum || values.Count != 0) throw Error("DOMAIN_MIN 重复或位于采样点之后。");
                minimum = Parse(parts, 1);
                hasMinimum = true;
            }
            else if (parts[0].Equals("DOMAIN_MAX", StringComparison.OrdinalIgnoreCase))
            {
                if (hasMaximum || values.Count != 0) throw Error("DOMAIN_MAX 重复或位于采样点之后。");
                maximum = Parse(parts, 1);
                hasMaximum = true;
            }
            else
            {
                if (size == 0) throw Error("缺少 LUT_3D_SIZE 或包含不支持的头字段。");
                if (values.Count >= size * size * size) throw Error("采样点多于声明的网格尺寸。");
                values.Add(Parse(parts, 0));
            }
            if (values.Count == 0 && hasMinimum && hasMaximum && !ValidDomain(minimum, maximum, requireFloatFinite))
                throw Error("CUBE 定义域无效。");
        }
        checkCancelled();
        if (size == 0 || values.Count != size * size * size) throw Error("网格尺寸或采样点数无效。");
        if (!ValidDomain(minimum, maximum, requireFloatFinite)) throw Error("CUBE 定义域无效。");
        return new HighPrecisionCubeLut(size, values.ToArray(), title, minimum, maximum);
    }

    private static bool TryDouble(ReadOnlySpan<char> text, bool requireFloatFinite, out double value)
    {
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) || !double.IsFinite(value))
            return false;
        if (requireFloatFinite && !float.IsFinite((float)value))
            return false;
        return true;
    }

    internal static bool ValidDomain(Vector3 minimum, Vector3 maximum)
    {
        Vector3 span = maximum - minimum;
        return span.X > 0 && span.Y > 0 && span.Z > 0 && Finite(span) && Finite(Vector3.One / span);
    }

    internal static bool ValidDomain(RgbDouble minimum, RgbDouble maximum, bool requireFloatFinite = false)
    {
        if (!minimum.IsFinite || !maximum.IsFinite) return false;
        double dx = maximum.R - minimum.R;
        double dy = maximum.G - minimum.G;
        double dz = maximum.B - minimum.B;
        if (dx <= 0 || dy <= 0 || dz <= 0 || !double.IsFinite(dx) || !double.IsFinite(dy) || !double.IsFinite(dz))
            return false;
        if (!double.IsFinite(1.0 / dx) || !double.IsFinite(1.0 / dy) || !double.IsFinite(1.0 / dz))
            return false;
        if (requireFloatFinite && !ValidDomain(minimum.ToVector3(), maximum.ToVector3()))
            return false;
        return true;
    }

    private static bool Finite(Vector3 value) => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    /// <summary>
    /// 相对「恒等 LUT」的最大偏离（0~1）。用来判断一张 LUT 是否真的会改像素：
    /// 恒等 LUT 时 GPU 输出等于输入是正确行为，不能当成失败；非恒等时输出还等于输入就必须报故障。
    /// </summary>
    public float MaxDeviationFromIdentity()
    {
        float worst = 0;
        foreach (float channel in new[] { 0f, .5f, 1f })
            foreach (float green in new[] { 0f, .5f, 1f })
                foreach (float red in new[] { 0f, 1f })
                {
                    var point = new Vector3(red, green, channel);
                    Vector3 mapped = GpuLutPreviewEngine.Sample(this, point);
                    worst = Math.Max(worst, Math.Abs(mapped.X - point.X));
                    worst = Math.Max(worst, Math.Abs(mapped.Y - point.Y));
                    worst = Math.Max(worst, Math.Abs(mapped.Z - point.Z));
                }
        return worst;
    }
}
