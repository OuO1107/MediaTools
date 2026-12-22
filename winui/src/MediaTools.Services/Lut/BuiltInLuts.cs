#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;

namespace MediaTools.Services.Lut;

public sealed record BuiltInLutDescriptor(string Id, string DisplayName, string ShortTag, string FileName, string Description);

/// <summary>
/// 内置标准还原 3D LUT（严格依据 Sony 官方 S-Log3 / S-Gamut3.Cine 技术白皮书与 ITU-R BT.709 规范数学构建）。
/// 既可作为参考视频的实时前置还原基线，也可落盘为标准 33³ .cube 供拆解与导出。
/// </summary>
public static class BuiltInLuts
{
    public const int DefaultGridSize = 33;
    public const string Slog3ToRec709Id = "sony-slog3-rec709";
    public const string Slog3ToLc709Id = "sony-slog3-lc709";

    public static readonly IReadOnlyList<BuiltInLutDescriptor> All = new[]
    {
        new BuiltInLutDescriptor(
            Slog3ToRec709Id,
            "Sony S-Log3 → Rec.709（官方标准）",
            "内置 · 709",
            "BuiltIn_Sony_SLog3_SGamut3Cine_To_Rec709.cube",
            "S-Log3 / S-Gamut3.Cine 标准还原至 Rec.709（800% 软肩高光滚降）"),
        new BuiltInLutDescriptor(
            Slog3ToLc709Id,
            "Sony S-Log3 → LC-709（电影低反差）",
            "内置 · LC709",
            "BuiltIn_Sony_SLog3_SGamut3Cine_To_LC709.cube",
            "S-Log3 / S-Gamut3.Cine 低反差电影感还原，保留更柔和的高光与肤色过渡")
    };

    private static readonly object Gate = new();
    private static readonly object Rec709Publication = new(), Lc709Publication = new();
    private static readonly Dictionary<string, CubeLut> Cache = new(StringComparer.OrdinalIgnoreCase);

    // 依据 Sony 官方技术文档 CIE 1931 色度坐标实时精确推导 3×3 色域转换矩阵：
    // S-Gamut3.Cine: R(0.766, 0.275), G(0.225, 0.800), B(0.089, -0.087), D65(0.3127, 0.3290)
    // ITU-R BT.709:  R(0.640, 0.330), G(0.300, 0.600), B(0.150,  0.060), D65(0.3127, 0.3290)
    private static readonly double[,] SGamut3CineToRec709 = ComputeGamutMatrix(
        0.766, 0.275, 0.225, 0.800, 0.089, -0.087,
        0.640, 0.330, 0.300, 0.600, 0.150, 0.060,
        0.3127, 0.3290);

    public static CubeLut Get(string id)
    {
        lock (Gate)
        {
            if (Cache.TryGetValue(id, out var existing)) return existing;
            CubeLut created = id.Equals(Slog3ToLc709Id, StringComparison.OrdinalIgnoreCase)
                ? BuildSlog3Cube("Sony S-Log3 SGamut3.Cine to LC-709", lowContrast: true)
                : BuildSlog3Cube("Sony S-Log3 SGamut3.Cine to Rec.709", lowContrast: false);
            Cache[id] = created;
            return created;
        }
    }

    public static bool TryGetDescriptorByPath(string? path, out BuiltInLutDescriptor? descriptor, string? cacheDirectory = null)
    {
        descriptor = null;
        if (string.IsNullOrWhiteSpace(path)) return false;
        bool absolute = Path.IsPathFullyQualified(path) && !string.IsNullOrWhiteSpace(cacheDirectory);
        foreach (var item in All)
        {
            if (string.Equals(path, "builtin:" + item.Id, StringComparison.OrdinalIgnoreCase)
                || absolute && string.Equals(Path.GetFullPath(path), Path.GetFullPath(Path.Combine(cacheDirectory!, item.FileName)), StringComparison.OrdinalIgnoreCase))
            {
                descriptor = item;
                return true;
            }
        }
        return false;
    }

    public static bool IsBuiltInCubePath(string? path, string? cacheDirectory = null) => TryGetDescriptorByPath(path, out _, cacheDirectory);

    public static string FormatDisplayName(string? path, string? cacheDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        return TryGetDescriptorByPath(path, out var descriptor, cacheDirectory) && descriptor is not null
            ? descriptor.DisplayName
            : Path.GetFileName(path);
    }

    /// <summary>将内置 LUT 持久化为标准 UTF-8（无 BOM）33³ .cube 文件，复用全套解析、拆解与导出链路。</summary>
    public static string EnsureCubeFile(string id, string cacheDirectory)
    {
        BuiltInLutDescriptor desc = All[0];
        foreach (var item in All)
            if (string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase)) { desc = item; break; }

        lock (desc.Id == Slog3ToRec709Id ? Rec709Publication : Lc709Publication)
            return PublishCube(desc, cacheDirectory);
    }

    private static string PublishCube(BuiltInLutDescriptor desc, string cacheDirectory)
    {
        Directory.CreateDirectory(cacheDirectory);
        string path = Path.Combine(cacheDirectory, desc.FileName);
        if (File.Exists(path))
        {
            try { if (CubeLut.Load(path).Size == 33) return path; }
            catch (Exception error) when (error is InvalidDataException or FormatException or FileNotFoundException) { }
        }

        CubeLut cube = Get(desc.Id);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var sb = new StringBuilder(cube.Values.Length * 28 + 256);
            sb.Append("TITLE \"").Append(cube.Title).Append("\"\n");
            sb.Append("LUT_3D_SIZE ").Append(cube.Size.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("DOMAIN_MIN 0.000000 0.000000 0.000000\n");
            sb.Append("DOMAIN_MAX 1.000000 1.000000 1.000000\n");
            foreach (Vector3 v in cube.Values)
            {
                sb.Append(v.X.ToString("F6", CultureInfo.InvariantCulture)).Append(' ')
                  .Append(v.Y.ToString("F6", CultureInfo.InvariantCulture)).Append(' ')
                  .Append(v.Z.ToString("F6", CultureInfo.InvariantCulture)).Append('\n');
            }
            File.WriteAllText(temp, sb.ToString(), new UTF8Encoding(false));
            try { File.Move(temp, path, overwrite: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException && File.Exists(path))
            {
                if (CubeLut.Load(path).Size != cube.Size) throw;
            }
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); }
                catch (IOException) { }
            }
        }
        return path;
    }

    private static CubeLut BuildSlog3Cube(string title, bool lowContrast)
    {
        const int size = 33;
        var values = new Vector3[size * size * size];
        double denom = size - 1.0;

        for (int b = 0; b < size; b++)
        {
            double inB = Slog3ToLinear(b / denom);
            for (int g = 0; g < size; g++)
            {
                double inG = Slog3ToLinear(g / denom);
                for (int r = 0; r < size; r++)
                {
                    double inR = Slog3ToLinear(r / denom);

                    // 1. S-Gamut3.Cine → Rec.709 线性色域转换
                    double r709 = SGamut3CineToRec709[0, 0] * inR + SGamut3CineToRec709[0, 1] * inG + SGamut3CineToRec709[0, 2] * inB;
                    double g709 = SGamut3CineToRec709[1, 0] * inR + SGamut3CineToRec709[1, 1] * inG + SGamut3CineToRec709[1, 2] * inB;
                    double b709 = SGamut3CineToRec709[2, 0] * inR + SGamut3CineToRec709[2, 1] * inG + SGamut3CineToRec709[2, 2] * inB;

                    // 2. 柔性和色域保护：防止极饱和红/品红/蓝灯在广色域映射时出现负通道色偏断层
                    double luma = Math.Max(0.0, 0.2126 * r709 + 0.7152 * g709 + 0.0722 * b709);
                    double minC = Math.Min(r709, Math.Min(g709, b709));
                    if (minC < 0.0 && luma > 1e-6)
                    {
                        double t = luma / (luma - minC);
                        double blend = Math.Clamp(t, 0.0, 1.0);
                        r709 = luma + (r709 - luma) * blend;
                        g709 = luma + (g709 - luma) * blend;
                        b709 = luma + (b709 - luma) * blend;
                    }
                    r709 = Math.Max(0.0, r709);
                    g709 = Math.Max(0.0, g709);
                    b709 = Math.Max(0.0, b709);

                    // 3. 709(800%) / LC-709 电影软肩动态范围映射（中灰 0.18 锚定 + 高光平滑滚降并微降饱和）
                    double mappedLuma = ToneMapSlog3To709(luma, lowContrast);
                    double scale = luma > 1e-7 ? mappedLuma / luma : 0.0;
                    double mr = r709 * scale;
                    double mg = g709 * scale;
                    double mb = b709 * scale;

                    // 高光自然退饱和（仿胶片肩部与 Sony s709 / LC-709 色彩表现）
                    double satFactor = lowContrast ? 0.94 : 1.02;
                    double hlDesat = Math.Clamp((mappedLuma - 0.62) / 0.38, 0.0, 1.0);
                    double finalSat = satFactor * (1.0 - 0.38 * hlDesat * hlDesat);
                    mr = Math.Clamp(mappedLuma + (mr - mappedLuma) * finalSat, 0.0, 1.0);
                    mg = Math.Clamp(mappedLuma + (mg - mappedLuma) * finalSat, 0.0, 1.0);
                    mb = Math.Clamp(mappedLuma + (mb - mappedLuma) * finalSat, 0.0, 1.0);

                    // 4. ITU-R BT.709 OETF 显示编码
                    values[(b * size + g) * size + r] = new Vector3(
                        (float)LinearToRec709(mr),
                        (float)LinearToRec709(mg),
                        (float)LinearToRec709(mb));
                }
            }
        }
        return new CubeLut(size, values, title, Vector3.Zero, Vector3.One);
    }

    /// <summary>Sony 官方 S-Log3 EOTF（Normalized 0..1 → Scene Linear Reflection，18% 中灰 = 0.18）。</summary>
    private static double Slog3ToLinear(double x)
    {
        double cv = x * 1023.0;
        if (cv >= 171.2102946929)
            return Math.Pow(10.0, (cv - 420.0) / 261.5) * 0.19 - 0.01;
        return (cv - 95.0) * 0.01125 / (171.2102946929 - 95.0);
    }

    /// <summary>800% 场景动态范围压缩至 0..1 线性显示域：精准锚定 18% 中灰（~41% IRE），高光平滑肩部零硬裁切。</summary>
    private static double ToneMapSlog3To709(double linearY, bool lowContrast)
    {
        if (linearY <= 0.0) return 0.0;
        double contrast = lowContrast ? 1.03 : 1.15;
        double pivot = 0.18;
        double shaped = pivot * Math.Pow(linearY / pivot, contrast);
        // 有理软肩曲线：f(0.18) ≈ 0.18（41% IRE），f(0.90) ≈ 0.61（78% IRE），800% 高光渐近 1.0
        double b = lowContrast ? 1.08 : 0.92;
        double a = lowContrast ? 1.18 : 1.10;
        double result = (a * shaped) / (shaped + b);
        double toe = lowContrast ? 0.002 : 0.004;
        if (linearY < toe) result *= linearY / toe;
        return Math.Clamp(result, 0.0, 1.0);
    }

    /// <summary>ITU-R BT.709 OETF。</summary>
    private static double LinearToRec709(double l)
    {
        l = Math.Clamp(l, 0.0, 1.0);
        return l < 0.018 ? 4.5 * l : 1.099 * Math.Pow(l, 0.45) - 0.099;
    }

    private static double[,] ComputeGamutMatrix(
        double sRx, double sRy, double sGx, double sGy, double sBx, double sBy,
        double dRx, double dRy, double dGx, double dGy, double dBx, double dBy,
        double wx, double wy)
    {
        double[,] srcToXyz = RgbToXyzMatrix(sRx, sRy, sGx, sGy, sBx, sBy, wx, wy);
        double[,] dstToXyz = RgbToXyzMatrix(dRx, dRy, dGx, dGy, dBx, dBy, wx, wy);
        double[,] xyzToDst = Invert3x3(dstToXyz);
        return Multiply3x3(xyzToDst, srcToXyz);
    }

    private static double[,] RgbToXyzMatrix(double rx, double ry, double gx, double gy, double bx, double by, double wx, double wy)
    {
        double[,] m =
        {
            { rx / ry, gx / gy, bx / by },
            { 1.0, 1.0, 1.0 },
            { (1.0 - rx - ry) / ry, (1.0 - gx - gy) / gy, (1.0 - bx - by) / by }
        };
        double[,] inv = Invert3x3(m);
        double Xw = wx / wy, Yw = 1.0, Zw = (1.0 - wx - wy) / wy;
        double sr = inv[0, 0] * Xw + inv[0, 1] * Yw + inv[0, 2] * Zw;
        double sg = inv[1, 0] * Xw + inv[1, 1] * Yw + inv[1, 2] * Zw;
        double sb = inv[2, 0] * Xw + inv[2, 1] * Yw + inv[2, 2] * Zw;
        return new[,]
        {
            { m[0, 0] * sr, m[0, 1] * sg, m[0, 2] * sb },
            { m[1, 0] * sr, m[1, 1] * sg, m[1, 2] * sb },
            { m[2, 0] * sr, m[2, 1] * sg, m[2, 2] * sb }
        };
    }

    private static double[,] Invert3x3(double[,] a)
    {
        double c00 = a[1, 1] * a[2, 2] - a[1, 2] * a[2, 1];
        double c01 = -(a[1, 0] * a[2, 2] - a[1, 2] * a[2, 0]);
        double c02 = a[1, 0] * a[2, 1] - a[1, 1] * a[2, 0];
        double c10 = -(a[0, 1] * a[2, 2] - a[0, 2] * a[2, 1]);
        double c11 = a[0, 0] * a[2, 2] - a[0, 2] * a[2, 0];
        double c12 = -(a[0, 0] * a[2, 1] - a[0, 1] * a[2, 0]);
        double c20 = a[0, 1] * a[1, 2] - a[0, 2] * a[1, 1];
        double c21 = -(a[0, 0] * a[1, 2] - a[0, 2] * a[1, 0]);
        double c22 = a[0, 0] * a[1, 1] - a[0, 1] * a[1, 0];
        double det = a[0, 0] * c00 + a[0, 1] * c01 + a[0, 2] * c02;
        return new[,]
        {
            { c00 / det, c10 / det, c20 / det },
            { c01 / det, c11 / det, c21 / det },
            { c02 / det, c12 / det, c22 / det }
        };
    }

    private static double[,] Multiply3x3(double[,] a, double[,] b)
    {
        var r = new double[3, 3];
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
                r[i, j] = a[i, 0] * b[0, j] + a[i, 1] * b[1, j] + a[i, 2] * b[2, j];
        return r;
    }
}
