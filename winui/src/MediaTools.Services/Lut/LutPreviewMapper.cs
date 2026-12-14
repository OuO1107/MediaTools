#nullable enable
using System;
using System.Numerics;
using System.Threading;

namespace MediaTools.Services.Lut;

/// <summary>预览参数快照：4 种模式 + 3 个滑杆 + S-Log 保守。</summary>
public readonly record struct LutPreviewSettings(
    string Mode, int ColorStrength, int LightStrength, int Protect, bool SlogConservative)
{
    public static LutPreviewSettings Default => new("color", 100, 100, 0, false);
}

/// <summary>
/// 4 种模式 × 3 个滑杆 → 3D LUT 采样值映射的<b>唯一实现</b>。
/// 之前这段逻辑写在 LutSplitPage.Gpu.cs 里，测试无法复用，也是「模式和滑杆看起来有用、像素却没变」
/// 无从证伪的结构性原因。现在页面只负责传参数。
/// </summary>
public static class LutPreviewMapper
{
    public static readonly string[] Modes = { "color", "light", "original", "rebuild" };

    public static string NormalizeMode(string? mode) =>
        mode is "color" or "light" or "original" or "rebuild" ? mode : "color";

    public static CubeLut Map(CubeLut source, LutPreviewSettings settings, CancellationToken cancellationToken = default) =>
        MapChecked(source, settings, cancellationToken.ThrowIfCancellationRequested);

    internal static CubeLut MapChecked(CubeLut source, LutPreviewSettings settings, Action checkCancelled)
    {
        checkCancelled();
        string mode = NormalizeMode(settings.Mode);
        float protect = Math.Clamp(settings.Protect, 0, 100) / 100f;
        float color = Math.Clamp(settings.ColorStrength / 100f * (1 - protect * .45f) * (settings.SlogConservative ? .85f : 1), 0, 2);
        float light = Math.Clamp(settings.LightStrength / 100f * (1 - protect * .35f), 0, 2);
        if (settings.SlogConservative && mode == "rebuild") light = Math.Min(light, .35f);
        var weights = new Vector3(.2126f, .7152f, .0722f);
        int size = source.Size;
        var values = new Vector3[source.Values.Length];
        for (int index = 0; index < values.Length; index++)
        {
            if ((index & 0x1fff) == 0) checkCancelled();
            var input = new Vector3(index % size, index / size % size, index / (size * size)) / (size - 1);
            Vector3 output = Vector3.Clamp(source.Values[index], Vector3.Zero, Vector3.One);
            float before = Vector3.Dot(input, weights), after = Vector3.Dot(output, weights);
            Vector3 chroma = input + ((output - new Vector3(after)) - (input - new Vector3(before))) * color;
            chroma += new Vector3(before - Vector3.Dot(chroma, weights));
            float target = before + (after - before) * light;
            Vector3 rebuilt = chroma + new Vector3(target - before);
            rebuilt += new Vector3(target - Vector3.Dot(rebuilt, weights));
            values[index] = Vector3.Clamp(mode switch
            {
                "original" => output,
                "color" => chroma,
                "light" => input + new Vector3(target - before),
                _ => rebuilt
            }, Vector3.Zero, Vector3.One);
        }
        return source with { Values = values };
    }
}
