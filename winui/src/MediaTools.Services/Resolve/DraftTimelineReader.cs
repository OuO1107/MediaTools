#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using MediaTools.Modules.Resolve;

namespace MediaTools.Services.Resolve;

/// <summary>时间线上的一段。</summary>
public sealed record Stage4Clip(string Lane, double Start, double Duration, string Name, IReadOnlyList<double> Waveform, string SourcePath = "", double SourceStart = 0);

/// <summary>时间线上的一个标记（变速/转场/贴纸…）。</summary>
public sealed record Stage4Flag(double Start, string Label);

/// <summary>变速与倒放明细（支持恒定变速与曲线变速 speed_points）。</summary>
public sealed record Stage4SpeedDetail(
    string Lane, double Start, double Duration, string ClipName, double Speed, bool IsCurve,
    string CurveName, int CurvePointCount, double? MinCurveSpeed, double? MaxCurveSpeed, bool IsReverse, string Summary);

/// <summary>转场明细。</summary>
public sealed record Stage4TransitionDetail(
    string Lane, double Start, double Duration, string ClipName, string Name, string Category,
    double TransitionDuration, bool IsOverlap, string ResourceId, string Summary);

/// <summary>特效 / 滤镜 / 调色 / 蒙版 / 动画明细。</summary>
public sealed record Stage4EffectDetail(
    string Lane, double Start, double Duration, string ClipName, string Category, string Name,
    string Type, double? Value, string ResourceId, string Summary);

/// <summary>单个关键帧控制点。</summary>
public sealed record Stage4KeyframePoint(double TimeOffset, double? TimelineTime, string ValueText, string CurveType);

/// <summary>关键帧属性组明细。</summary>
public sealed record Stage4KeyframeDetail(
    string Lane, double Start, double Duration, string ClipName, string PropertyType,
    string PropertyLabel, IReadOnlyList<Stage4KeyframePoint> Points, string Summary);

/// <summary>
/// 剪映 draft_content.json / draft_info.json 的只读解析器。解析、轨道遍历、明细提取与画布回退全部在原生后端完成，
/// 这里只保留公开数据模型与结果映射。
/// </summary>
public sealed class Stage4Timeline
{
    public long DurationMicroseconds { get; private set; }
    public double Duration => DurationMicroseconds / 1_000_000d;
    public static double ProjectFps(JsonElement root)
    {
        FpsWire wire = ResolveNative.Execute<FpsWire>("resolve.timeline.projectfps", new { rootJson = root.GetRawText() });
        return wire.Fps;
    }
    public double Fps { get; private set; }
    public string Resolution { get; private set; } = "未知";
    public string Error { get; private set; } = "";
    public string Note { get; private set; } = "";
    public string DecryptComponent { get; private set; } = "";
    public bool IsSummaryOnly { get; private set; }
    public int CachedClipCount { get; private set; }
    public int CachedFlagCount { get; private set; }
    public int CachedSpeedCount { get; private set; }
    public int CachedTransitionCount { get; private set; }
    public int CachedEffectCount { get; private set; }
    public int CachedKeyframeCount { get; private set; }
    public List<Stage4Clip> Clips { get; } = new();
    public bool HasExportableSegment { get; private set; }
    public List<Stage4Flag> Flags { get; } = new();
    public List<Stage4SpeedDetail> Speeds { get; } = new();
    public List<Stage4TransitionDetail> Transitions { get; } = new();
    public List<Stage4EffectDetail> Effects { get; } = new();
    public List<Stage4KeyframeDetail> Keyframes { get; } = new();
    public int DetailCount => IsSummaryOnly
        ? CachedSpeedCount + CachedTransitionCount + CachedEffectCount + CachedKeyframeCount
        : Speeds.Count + Transitions.Count + Effects.Count + Keyframes.Count;
    public int DisplayClipCount => IsSummaryOnly ? CachedClipCount : Clips.Count;
    public int DisplayFlagCount => IsSummaryOnly ? CachedFlagCount : Flags.Count;
    public string DurationText => TimeSpan.FromTicks(DurationMicroseconds * 10).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);

    public static Stage4Timeline FromSummary(TimelineDraftCacheEntry entry) => new()
    {
        IsSummaryOnly = true,
        DurationMicroseconds = Math.Max(0, entry.DurationMicroseconds),
        Fps = entry.Fps,
        Resolution = string.IsNullOrWhiteSpace(entry.Resolution) ? "未知" : entry.Resolution,
        Error = entry.ErrorMessage ?? string.Empty,
        Note = entry.Note ?? string.Empty,
        DecryptComponent = entry.DecryptComponent ?? string.Empty,
        HasExportableSegment = entry.HasExportableSegment,
        CachedClipCount = Math.Max(0, entry.ClipCount),
        CachedFlagCount = Math.Max(0, entry.FlagCount),
        CachedSpeedCount = Math.Max(0, entry.SpeedCount),
        CachedTransitionCount = Math.Max(0, entry.TransitionCount),
        CachedEffectCount = Math.Max(0, entry.EffectCount),
        CachedKeyframeCount = Math.Max(0, entry.KeyframeCount)
    };

    public static Stage4Timeline Read(string path)
    {
        try
        {
            Stage4DraftText draft = Stage4DraftReader.Read(path);
            using var document = JsonDocument.Parse(draft.Text, new JsonDocumentOptions { MaxDepth = 1024 });
            Stage4Timeline timeline = Parse(document.RootElement, path);
            if (draft.Decrypted)
            {
                timeline.DecryptComponent = draft.Component;
                timeline.Note = "加密草稿已用剪映 " + draft.Component + " 自动解密预览";
            }
            return timeline;
        }
        catch (Stage4DraftReadException error) { return new() { Error = error.Message }; }
        catch (JsonException error) { return new() { Error = "草稿 JSON 解析失败：" + error.Message }; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or InvalidOperationException or OverflowException or FormatException)
        { return new() { Error = "草稿读取失败：" + error.Message }; }
    }

    public static bool IsEmptyTrack(JsonElement track)
    {
        BoolWire wire = ResolveNative.Execute<BoolWire>("resolve.timeline.isemptytrack", new { trackJson = track.GetRawText() });
        return wire.Result;
    }

    public static Stage4Timeline Parse(JsonElement root) => Parse(root, null);

    public static Stage4Timeline Parse(JsonElement root, string? path)
    {
        TimelineWire wire = ResolveNative.Execute<TimelineWire>("resolve.timeline.parse", new { rootJson = root.GetRawText(), path });
        Stage4Timeline timeline = new();
        timeline.Apply(wire.Timeline ?? new TimelineData());
        return timeline;
    }

    internal static (int Width, int Height)? ResolveResolution(JsonElement root, string? path)
    {
        TimelineWire wire = ResolveNative.Execute<TimelineWire>("resolve.timeline.parse", new { rootJson = root.GetRawText(), path });
        string resolution = wire.Timeline?.Resolution ?? "未知";
        if (resolution == "未知") return null;
        string[] parts = resolution.Split('×');
        if (parts.Length == 2 && int.TryParse(parts[0], out int width) && int.TryParse(parts[1], out int height))
            return (width, height);
        return null;
    }

    private void Apply(TimelineData data)
    {
        DurationMicroseconds = data.DurationMicroseconds;
        Fps = data.Fps;
        Resolution = string.IsNullOrEmpty(data.Resolution) ? "未知" : data.Resolution;
        Error = data.Error ?? string.Empty;
        Note = data.Note ?? string.Empty;
        DecryptComponent = data.DecryptComponent ?? string.Empty;
        IsSummaryOnly = data.IsSummaryOnly;
        CachedClipCount = data.CachedClipCount;
        CachedFlagCount = data.CachedFlagCount;
        CachedSpeedCount = data.CachedSpeedCount;
        CachedTransitionCount = data.CachedTransitionCount;
        CachedEffectCount = data.CachedEffectCount;
        CachedKeyframeCount = data.CachedKeyframeCount;
        HasExportableSegment = data.HasExportableSegment;
        Clips.Clear();
        foreach (ClipData c in data.Clips ?? new List<ClipData>())
            Clips.Add(new Stage4Clip(c.Lane ?? "", c.Start, c.Duration, c.Name ?? "", c.Waveform ?? new List<double>(), c.SourcePath ?? "", c.SourceStart));
        Flags.Clear();
        foreach (FlagData f in data.Flags ?? new List<FlagData>())
            Flags.Add(new Stage4Flag(f.Start, f.Label ?? ""));
        Speeds.Clear();
        foreach (SpeedData s in data.Speeds ?? new List<SpeedData>())
            Speeds.Add(new Stage4SpeedDetail(s.Lane ?? "", s.Start, s.Duration, s.ClipName ?? "", s.Speed, s.IsCurve, s.CurveName ?? "", s.CurvePointCount, s.MinCurveSpeed, s.MaxCurveSpeed, s.IsReverse, s.Summary ?? ""));
        Transitions.Clear();
        foreach (TransitionData t in data.Transitions ?? new List<TransitionData>())
            Transitions.Add(new Stage4TransitionDetail(t.Lane ?? "", t.Start, t.Duration, t.ClipName ?? "", t.Name ?? "", t.Category ?? "", t.TransitionDuration, t.IsOverlap, t.ResourceId ?? "", t.Summary ?? ""));
        Effects.Clear();
        foreach (EffectData e in data.Effects ?? new List<EffectData>())
            Effects.Add(new Stage4EffectDetail(e.Lane ?? "", e.Start, e.Duration, e.ClipName ?? "", e.Category ?? "", e.Name ?? "", e.Type ?? "", e.Value, e.ResourceId ?? "", e.Summary ?? ""));
        Keyframes.Clear();
        foreach (KeyframeData k in data.Keyframes ?? new List<KeyframeData>())
        {
            var points = new List<Stage4KeyframePoint>();
            foreach (PointData p in k.Points ?? new List<PointData>())
                points.Add(new Stage4KeyframePoint(p.TimeOffset, p.TimelineTime, p.ValueText ?? "", p.CurveType ?? ""));
            Keyframes.Add(new Stage4KeyframeDetail(k.Lane ?? "", k.Start, k.Duration, k.ClipName ?? "", k.PropertyType ?? "", k.PropertyLabel ?? "", points, k.Summary ?? ""));
        }
    }
}

internal sealed class FpsWire { public double Fps { get; set; } }
internal sealed class BoolWire { public bool Result { get; set; } }
internal sealed class TimelineWire { public TimelineData? Timeline { get; set; } }
internal sealed class TimelineData
{
    public long DurationMicroseconds { get; set; }
    public double Fps { get; set; }
    public string? Resolution { get; set; }
    public string? Error { get; set; }
    public string? Note { get; set; }
    public string? DecryptComponent { get; set; }
    public bool IsSummaryOnly { get; set; }
    public int CachedClipCount { get; set; }
    public int CachedFlagCount { get; set; }
    public int CachedSpeedCount { get; set; }
    public int CachedTransitionCount { get; set; }
    public int CachedEffectCount { get; set; }
    public int CachedKeyframeCount { get; set; }
    public List<ClipData>? Clips { get; set; }
    public bool HasExportableSegment { get; set; }
    public List<FlagData>? Flags { get; set; }
    public List<SpeedData>? Speeds { get; set; }
    public List<TransitionData>? Transitions { get; set; }
    public List<EffectData>? Effects { get; set; }
    public List<KeyframeData>? Keyframes { get; set; }
}
internal sealed class ClipData
{
    public string? Lane { get; set; }
    public double Start { get; set; }
    public double Duration { get; set; }
    public string? Name { get; set; }
    public List<double>? Waveform { get; set; }
    public string? SourcePath { get; set; }
    public double SourceStart { get; set; }
}
internal sealed class FlagData { public double Start { get; set; } public string? Label { get; set; } }
internal sealed class SpeedData
{
    public string? Lane { get; set; } public double Start { get; set; } public double Duration { get; set; }
    public string? ClipName { get; set; } public double Speed { get; set; } public bool IsCurve { get; set; }
    public string? CurveName { get; set; } public int CurvePointCount { get; set; }
    public double? MinCurveSpeed { get; set; } public double? MaxCurveSpeed { get; set; }
    public bool IsReverse { get; set; } public string? Summary { get; set; }
}
internal sealed class TransitionData
{
    public string? Lane { get; set; } public double Start { get; set; } public double Duration { get; set; }
    public string? ClipName { get; set; } public string? Name { get; set; } public string? Category { get; set; }
    public double TransitionDuration { get; set; } public bool IsOverlap { get; set; }
    public string? ResourceId { get; set; } public string? Summary { get; set; }
}
internal sealed class EffectData
{
    public string? Lane { get; set; } public double Start { get; set; } public double Duration { get; set; }
    public string? ClipName { get; set; } public string? Category { get; set; } public string? Name { get; set; }
    public string? Type { get; set; } public double? Value { get; set; }
    public string? ResourceId { get; set; } public string? Summary { get; set; }
}
internal sealed class KeyframeData
{
    public string? Lane { get; set; } public double Start { get; set; } public double Duration { get; set; }
    public string? ClipName { get; set; } public string? PropertyType { get; set; }
    public string? PropertyLabel { get; set; } public List<PointData>? Points { get; set; } public string? Summary { get; set; }
}
internal sealed class PointData
{
    public double TimeOffset { get; set; }
    public double? TimelineTime { get; set; }
    public string? ValueText { get; set; }
    public string? CurveType { get; set; }
}
