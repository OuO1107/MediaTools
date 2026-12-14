#nullable enable
using System;
using System.Globalization;

namespace MediaTools.WinUI.Pages;

/// <summary>
/// 时间线页/对比控件的<b>纯 UI 交互助手</b>：比例换算、滚轮步进、帧步进、数值解析。
///
/// 剪映草稿的解密读取与 JSON 解析（Stage4DraftReader / Stage4Timeline / 原生解密互操作）
/// 已经归位到 <c>MediaTools.Services.Resolve</c>：那是业务与平台互操作，跟“哪一页显示”无关，
/// 留在这里会让任何一次界面重构都可能碰断解密链路。
/// </summary>
internal static class Stage4Interaction
{
    internal static double Percent(double position, double width, double inset = 0) => width <= inset || !double.IsFinite(position) ? 0 : Math.Clamp((position - inset) / (width - inset) * 100, 0, 100);
    internal static double Wheel(double value, int delta, bool shift, double maximum) => Math.Clamp(value + Math.Sign(delta) * (shift ? 10 : 1), 0, maximum);
    internal static double Scrub(double value, double distance, double maximum) => Math.Clamp(Math.Round(value + distance), 0, maximum);
    internal static long FramePosition(long position, int frames, double fps, long duration)
    {
        if (!double.IsFinite(fps) || fps is <= 0 or > 1000 || duration <= 0) return 0;
        // 探测文本只保留两位小数。把常用 NTSC 速率还原成分数，按绝对帧号定位。
        double nominal = Math.Round(fps * 1.001);
        bool ntsc = nominal is 24 or 30 or 48 or 60 or 120
            && Math.Abs(fps - nominal * 1000 / 1001) < 0.005;
        double rate = ntsc ? nominal : fps;
        double unit = ntsc ? 1001 : 1000;
        double current = Math.Round(position * rate / unit, MidpointRounding.AwayFromZero);
        double target = Math.Round((current + frames) * unit / rate, MidpointRounding.AwayFromZero);
        return (long)Math.Clamp(target, 0, Math.Max(0, duration - Math.Ceiling(unit / rate)));
    }
    internal static bool TryValue(string text, double maximum, out double value)
    {
        bool valid = double.TryParse(text.Trim().TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
        if (valid) value = Math.Clamp(Math.Round(value), 0, maximum);
        return valid;
    }
}

/// <summary>对比视图（分屏/原图/纯效果）的交互状态。</summary>
internal sealed class Stage4CompareState
{
    internal string Mode { get; private set; } = "wipe";
    internal double Split { get; private set; } = 50;
    internal bool OriginalHeld { get; private set; }
    internal bool Active { get; private set; }
    internal string VisibleMode => OriginalHeld ? "original" : Mode;
    internal void Select(string mode) { if (mode is "wipe" or "side" or "original" or "result") Mode = mode; }
    internal void Move(double percent) => Split = Math.Clamp(percent, 5, 95);
    internal void Center() => Split = 50;
    internal void Hold(bool held) => OriginalHeld = Active && held;
    internal void Enter() => Active = true;
    internal void Leave() { Active = false; OriginalHeld = false; }
}
