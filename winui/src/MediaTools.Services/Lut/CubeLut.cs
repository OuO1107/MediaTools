#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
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
    public static CubeLut Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("CUBE 路径为空。", nameof(path));
        int size = 0;
        string title = string.Empty;
        Vector3 minimum = Vector3.Zero, maximum = Vector3.One;
        var values = new List<Vector3>();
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
        if (!Finite(minimum) || !Finite(maximum)
            || maximum.X <= minimum.X || maximum.Y <= minimum.Y || maximum.Z <= minimum.Z)
            throw new InvalidDataException("CUBE 定义域无效。");
        if (values.Any(value => !Finite(value))) throw new InvalidDataException("CUBE 采样值含非法数值。");
        return new CubeLut(size, values.ToArray(), title, minimum, maximum);
    }

    private static Vector3 Parse(string[] values) => new(
        float.Parse(values[^3], CultureInfo.InvariantCulture), float.Parse(values[^2], CultureInfo.InvariantCulture),
        float.Parse(values[^1], CultureInfo.InvariantCulture));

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
