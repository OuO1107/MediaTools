#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Numerics;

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

    internal static CubeLut LoadChecked(string path, Action checkCancelled)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("CUBE 路径为空。", nameof(path));
        int size = 0, number = 0;
        bool hasMinimum = false, hasMaximum = false, hasTitle = false;
        string title = string.Empty;
        Vector3 minimum = Vector3.Zero, maximum = Vector3.One;
        var values = new List<Vector3>();
        InvalidDataException Error(string reason) => new($"CUBE 第 {Math.Max(1, number)} 行：{reason}");
        Vector3 Parse(string[] parts, int offset)
        {
            if (parts.Length != offset + 3 || !TryNumber(parts[offset], out float x)
                || !TryNumber(parts[offset + 1], out float y) || !TryNumber(parts[offset + 2], out float z))
                throw Error(offset == 0 ? "采样点应含三个有限数值。" : "定义域应含三个有限数值。");
            return new Vector3(x, y, z);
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
                    || !TryNumber(sample[fields[0]], out float red) || !TryNumber(sample[fields[1]], out float green)
                    || !TryNumber(sample[fields[2]], out float blue)) throw Error("采样点应含三个有限数值。");
                values.Add(new Vector3(red, green, blue));
                continue;
            }
            string[] parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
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
                values.EnsureCapacity(Math.Min(size * size * size, 64 * 64 * 64));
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
            if (values.Count == 0 && hasMinimum && hasMaximum && !ValidDomain(minimum, maximum))
                throw Error("CUBE 定义域无效。");
        }
        checkCancelled();
        if (size == 0 || values.Count != size * size * size) throw Error("网格尺寸或采样点数无效。");
        if (!ValidDomain(minimum, maximum)) throw Error("CUBE 定义域无效。");
        return new CubeLut(size, values.ToArray(), title, minimum, maximum);
    }

    private static bool TryNumber(ReadOnlySpan<char> text, out float value) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);

    internal static bool ValidDomain(Vector3 minimum, Vector3 maximum)
    {
        Vector3 span = maximum - minimum;
        return span.X > 0 && span.Y > 0 && span.Z > 0 && Finite(span) && Finite(Vector3.One / span);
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
