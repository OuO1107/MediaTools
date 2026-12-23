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
    string Lane,
    double Start,
    double Duration,
    string ClipName,
    double Speed,
    bool IsCurve,
    string CurveName,
    int CurvePointCount,
    double? MinCurveSpeed,
    double? MaxCurveSpeed,
    bool IsReverse,
    string Summary);

/// <summary>转场明细。</summary>
public sealed record Stage4TransitionDetail(
    string Lane,
    double Start,
    double Duration,
    string ClipName,
    string Name,
    string Category,
    double TransitionDuration,
    bool IsOverlap,
    string ResourceId,
    string Summary);

/// <summary>特效 / 滤镜 / 调色 / 蒙版 / 动画明细。</summary>
public sealed record Stage4EffectDetail(
    string Lane,
    double Start,
    double Duration,
    string ClipName,
    string Category,
    string Name,
    string Type,
    double? Value,
    string ResourceId,
    string Summary);

/// <summary>单个关键帧控制点（TimeOffset 相对源片段或属性时间轴，TimelineTime 为换算后的时间线秒数）。</summary>
public sealed record Stage4KeyframePoint(
    double TimeOffset,
    double? TimelineTime,
    string ValueText,
    string CurveType);

/// <summary>关键帧属性组明细。</summary>
public sealed record Stage4KeyframeDetail(
    string Lane,
    double Start,
    double Duration,
    string ClipName,
    string PropertyType,
    string PropertyLabel,
    IReadOnlyList<Stage4KeyframePoint> Points,
    string Summary);

/// <summary>
/// 剪映 <c>draft_content.json</c> / <c>draft_info.json</c> 的只读解析器（画布尺寸回退链 + 轨道/片段/标记 + 变速/转场/特效/关键帧明细提取）。
///
/// <para>为什么在服务层：这段是纯 JSON/磁盘格式知识，零 UI 依赖
/// （自测工程过去直接 source-link 它就能编译通过，早已证明不是界面代码）。
/// 页面只负责把结果画出来。</para>
/// </summary>
public sealed class Stage4Timeline
{
    public long DurationMicroseconds { get; private set; }
    public double Duration => DurationMicroseconds / 1_000_000d;
    public static double ProjectFps(JsonElement root) => ResolveJson.ProjectFps(root);
    public double Fps { get; private set; }
    public string Resolution { get; private set; } = "未知";
    public string Error { get; private set; } = "";
    /// <summary>加密草稿自动解密成功后的说明（展示用，不含路径）。</summary>
    public string Note { get; private set; } = "";
    /// <summary>解密使用的组件版本号（明文草稿为空）。</summary>
    public string DecryptComponent { get; private set; } = "";
    /// <summary>是否仅从本地缓存恢复摘要（选中或转换时按需校验/加载完整轨道明细）。</summary>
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

    /// <summary>从本地缓存摘要还原列表态时间线（不读草稿文件、不调用剪映 DLL）。</summary>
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

    /// <summary>
    /// 读取一条时间线。剪映 11.x 的 draft_content.json 可能是加密的（base64 密文，
    /// 首字节不是 '{'），直接交给 JsonDocument 只会得到
    /// "'g' is an invalid start of a value" —— 所以这里必须先过解密读取链。
    /// 文件级校验（不存在/空文件/超过读取上限）只在 <see cref="Stage4DraftReader.Read"/> 里做一次。
    /// </summary>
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

    // 剪映会为带类型的空轨省略 segments。显式写入 null 或错误类型仍按坏轨处理。
    public static bool IsEmptyTrack(JsonElement track) =>
        ResolveJson.Get(track, "type") is { ValueKind: JsonValueKind.String } type && !string.IsNullOrWhiteSpace(type.GetString())
        && !track.TryGetProperty("segments", out _);

    public static Stage4Timeline Parse(JsonElement root) => Parse(root, null);

    public static Stage4Timeline Parse(JsonElement root, string? path)
    {
        if (root.ValueKind != JsonValueKind.Object) return new() { Error = "草稿结构不是对象，预览不可读。" };
        var resolution = ResolveResolution(root, path);
        var result = new Stage4Timeline
        {
            DurationMicroseconds = Math.Max(0, ResolveJson.Time(ResolveJson.Get(root, "duration"))),
            Fps = ProjectFps(root),
            Resolution = resolution is { } size ? $"{size.Width}×{size.Height}" : "未知"
        };
        var materials = new Dictionary<string, (JsonElement Value, string Category)>();
        if (root.TryGetProperty("materials", out var all) && all.ValueKind == JsonValueKind.Object)
            foreach (var category in all.EnumerateObject())
                if (category.Value.ValueKind == JsonValueKind.Array)
                    foreach (var material in category.Value.EnumerateArray())
                    { string id = ResolveJson.FirstValue(material, "id", "material_id").Trim(); if (id.Length > 0) materials[id] = (material, category.Name); }
        var topKeyframes = IndexTopKeyframes(root);
        int videos = 0, audios = 0, others = 0;
        if (root.TryGetProperty("tracks", out var tracks) && tracks.ValueKind == JsonValueKind.Array)
            foreach (var track in tracks.EnumerateArray())
            {
                var segments = ResolveJson.Get(track, "segments");
                if (segments.ValueKind != JsonValueKind.Array)
                {
                    if (IsEmptyTrack(track)) continue;
                    result.Error = "草稿含无效轨道，请检查轨道列表。";
                    continue;
                }
                string rawTrackType = ResolveJson.FirstValue(track, "type", "track_type").Trim().ToLowerInvariant();
                string type = ResolveTimelineConverter.Classify(rawTrackType, default);
                string lane = type == "video" ? $"V{++videos}" : type == "audio" ? $"A{++audios}" : $"T{++others}";
                if (!ResolveJson.Enabled(track)) continue;
                foreach (var segment in segments.EnumerateArray())
                {
                    if (segment.ValueKind != JsonValueKind.Object || ResolveJson.Get(segment, "target_timerange").ValueKind != JsonValueKind.Object)
                    {
                        result.Error = $"草稿的 {lane} 轨含无效片段。";
                        continue;
                    }
                    if (!ResolveJson.Enabled(segment)) continue;
                    var range = ResolveJson.Range(segment, "target_timerange");
                    var sourceUs = ResolveJson.Range(segment, "source_timerange");
                    double start = range.Start / 1_000_000d, duration = range.Duration / 1_000_000d;
                    if (duration <= 0) continue;
                    string? referenceId = ResolveTimelineConverter.MaterialReference(segment);
                    if (referenceId is null && ResolveJson.Get(segment, "extra_material_refs") is { ValueKind: JsonValueKind.Array } references)
                        foreach (var reference in references.EnumerateArray())
                            if (reference.ValueKind == JsonValueKind.String && materials.TryGetValue(reference.GetString()!.Trim(), out var linked)
                                && ResolveTimelineConverter.Classify(linked.Category, linked.Value) is "video" or "audio")
                            { referenceId = reference.GetString()!.Trim(); break; }
                    materials.TryGetValue(referenceId ?? "", out var material);
                    if (type == "audio" && (!ResolveJson.Audible(track) || !ResolveJson.Audible(segment) || !ResolveJson.Audible(material.Value))) continue;
                    var media = material.Value.ValueKind == JsonValueKind.Object ? material.Value : segment;
                    var kind = type == "other" ? ResolveTimelineConverter.Classify(material.Category, material.Value) : type;
                    result.HasExportableSegment |= kind is not ("video" or "audio") || ResolveJson.IsCompound(segment)
                        || ResolveJson.IsCompound(media) || !string.IsNullOrEmpty(ResolveTimelineConverter.FindMediaPath(media));
                    string name = Text(material.Value, "name");
                    if (name.Length == 0) name = Path.GetFileName(Text(material.Value, "path"));
                    if (name.Length == 0) name = rawTrackType == "adjust" ? "调节层" : type == "text" ? "字幕" : type == "audio" ? "音频" : "片段";
                    var waveform = new List<double>();
                    if (material.Value.ValueKind == JsonValueKind.Object && material.Value.TryGetProperty("waveform", out var samples) && samples.ValueKind == JsonValueKind.Array)
                        foreach (var sample in samples.EnumerateArray()) if (sample.ValueKind == JsonValueKind.Number && sample.TryGetDouble(out double amplitude)) waveform.Add(Math.Clamp(Math.Abs(amplitude), 0, 1));
                    double sourceStart = sourceUs.Start / 1_000_000d;
                    result.Clips.Add(new(lane, start, duration, name, waveform, Text(material.Value, "path"), sourceStart));
                    result.DurationMicroseconds = Math.Max(result.DurationMicroseconds, checked(range.Start + range.Duration));

                    var labels = new HashSet<string>();
                    bool isReverse = ResolveJson.Get(segment, "reverse").ValueKind == JsonValueKind.True
                        || ResolveJson.Get(segment, "is_reverse").ValueKind == JsonValueKind.True;
                    if (isReverse) labels.Add("倒放");
                    double segSpeed = Number(segment, "speed");
                    bool hasSegSpeed = segSpeed > 0 && Math.Abs(segSpeed - 1) > .0001;
                    if (hasSegSpeed) labels.Add($"变速 {segSpeed:0.##}x");
                    if (type == "text") labels.Add("文字样式");
                    if (type is "sticker" or "effect") labels.Add(type == "sticker" ? "贴纸" : "效果");

                    // 变速明细（合并 segment.speed / reverse 与 materials.speeds 曲线变速，避免重复）。
                    bool hasCurveSpeed = false;
                    string curveName = "";
                    int curvePoints = 0;
                    double? curveMin = null, curveMax = null;
                    double effectiveSpeed = hasSegSpeed ? segSpeed : 1d;
                    bool hasSpeedMaterial = false;
                    var seenRefs = new HashSet<string>(StringComparer.Ordinal);

                    // 主引用本身可能是特效/滤镜（如独立 effect / filter / adjust 轨）。
                    if (!string.IsNullOrEmpty(referenceId) && seenRefs.Add(referenceId) && material.Value.ValueKind == JsonValueKind.Object)
                        TryAddEffectDetail(result, lane, start, duration, name, material.Category, material.Value);

                    if (segment.TryGetProperty("extra_material_refs", out var refs) && refs.ValueKind == JsonValueKind.Array)
                        foreach (var reference in refs.EnumerateArray())
                        {
                            if (reference.ValueKind != JsonValueKind.String) continue;
                            string refId = reference.GetString()!.Trim();
                            if (refId.Length == 0 || !seenRefs.Add(refId)) continue;
                            if (!materials.TryGetValue(refId, out var extra)) continue;

                            string label = ResolveJson.EffectLabel(extra.Category);
                            if (extra.Category == "speeds")
                            {
                                double matSpeed = Number(extra.Value, "speed");
                                bool matCurve = TryReadCurveSpeed(extra.Value, out string cName, out int cCount, out double? cMin, out double? cMax);
                                bool matNonUnit = matSpeed > 0 && Math.Abs(matSpeed - 1) > .0001;
                                if (!matCurve && !matNonUnit) continue;
                                hasSpeedMaterial = true;
                                if (matNonUnit) effectiveSpeed = matSpeed;
                                if (matCurve)
                                {
                                    hasCurveSpeed = true;
                                    curveName = cName;
                                    curvePoints = cCount;
                                    curveMin = cMin;
                                    curveMax = cMax;
                                }
                                labels.Add(matCurve ? "曲线变速" : $"变速 {(matNonUnit ? matSpeed : effectiveSpeed):0.##}x");
                            }
                            else if (extra.Category == "transitions")
                            {
                                TryAddTransitionDetail(result, lane, start, duration, name, extra.Value);
                                labels.Add("转场");
                            }
                            else
                            {
                                if (TryAddEffectDetail(result, lane, start, duration, name, extra.Category, extra.Value) && label.Length > 0)
                                    labels.Add(label);
                                else if (label.Length > 0 && extra.Category != "material_animations")
                                    labels.Add(label);
                            }
                        }

                    if (isReverse || hasSegSpeed || hasSpeedMaterial || hasCurveSpeed)
                    {
                        var speedParts = new List<string>();
                        if (hasCurveSpeed)
                        {
                            string curveLabel = curveName.Length > 0 ? $"曲线 {curveName}" : "曲线变速";
                            if (curvePoints > 0) curveLabel += $"（{curvePoints} 点）";
                            speedParts.Add(curveLabel);
                            if (curveMin.HasValue && curveMax.HasValue)
                                speedParts.Add($"范围 {curveMin.Value:0.##}x–{curveMax.Value:0.##}x");
                            if (Math.Abs(effectiveSpeed - 1) > .0001)
                                speedParts.Add($"均速 {effectiveSpeed:0.##}x");
                        }
                        else if (Math.Abs(effectiveSpeed - 1) > .0001)
                        {
                            speedParts.Add($"恒定 {effectiveSpeed:0.##}x");
                        }
                        if (isReverse) speedParts.Add("倒放");
                        result.Speeds.Add(new Stage4SpeedDetail(
                            lane, start, duration, name, effectiveSpeed,
                            hasCurveSpeed, curveName, curvePoints, curveMin, curveMax, isReverse,
                            string.Join(" · ", speedParts)));
                    }

                    // 关键帧明细：common_keyframes（新版）+ keyframe_refs -> 顶层 keyframes（旧版）。
                    int kfBefore = result.Keyframes.Count;
                    ExtractSegmentKeyframes(result, segment, topKeyframes, lane, start, duration, name, range, sourceUs);
                    if (result.Keyframes.Count > kfBefore) labels.Add("关键帧");

                    foreach (string label in labels) result.Flags.Add(new(start, label));
                }
            }
        else result.Error = "草稿缺少顶层 tracks 列表。";
        if (result.DurationMicroseconds > TimeSpan.MaxValue.Ticks / 10) return new() { Error = "草稿时长超出预览范围。" };
        return result;
    }

    /// <summary>
    /// 画布尺寸回退链：本稿 canvas_config → 本稿 draft_canvas_config → 工程
    /// draft_meta_info.json → 父工程 draft_content.json → 主视频素材自身宽高 → 「未知」。
    /// 新版剪映把子时间线（subdraft/、Timelines/）的 canvas_config 写成 width=0 height=0
    /// 占位，画布尺寸属于父工程 —— 这是历史上显示「0×0」的根因。
    /// 硬原则：取不到就显示「未知」，绝不再显示「0×0」。
    /// </summary>
    internal static (int Width, int Height)? ResolveResolution(JsonElement root, string? path)
    {
        if (TryCanvas(root, "canvas_config", out var canvas)) return canvas;
        if (TryCanvas(root, "draft_canvas_config", out canvas)) return canvas;
        if (ResolveTimelineConverter.LegacyResolution(root) is { } legacy) return legacy;

        string? project = ProjectRootOf(path);
        if (project is not null)
        {
            string meta = Path.Combine(project, "draft_meta_info.json");
            if (TryCanvasFromFile(meta, "draft_canvas_config", out canvas)) return canvas;
            if (TryCanvasFromFile(meta, "canvas_config", out canvas)) return canvas;
            foreach (string candidate in DraftDiscoveryService.DraftFileNames)
            {
                string parentDraft = Path.Combine(project, candidate);
                if (path is null || !string.Equals(Path.GetFullPath(parentDraft), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                    if (TryCanvasFromFile(parentDraft, "canvas_config", out canvas)
                        || TryCanvasFromFile(parentDraft, "draft_canvas_config", out canvas)) return canvas;
            }
        }
        if (TryVideoMaterialSize(root, out canvas)) return canvas;
        return null;
    }

    /// <summary>
    /// 从草稿路径反推工程根目录：subdraft/&lt;guid&gt; 与 Timelines/&lt;guid&gt; 都回退一级以上。
    /// 标记表取 <see cref="DraftDiscoveryService.SubTimelineMarkers"/> —— 与草稿扫描共用同一份布局知识。
    /// </summary>
    private static string? ProjectRootOf(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        int index = DraftDiscoveryService.TimelineMarkers(full).Root;
        return index > 0 ? full[..index] : Path.GetDirectoryName(full);
    }

    private static bool TryCanvasFromFile(string file, string key, out (int Width, int Height) text)
    {
        text = default;
        try
        {
            if (!File.Exists(file)) return false;
            using var document = JsonDocument.Parse(Stage4DraftReader.Read(file).Text, new JsonDocumentOptions { MaxDepth = 1024 });
            return TryCanvas(document.RootElement, key, out text);
        }
        catch (Stage4DraftReadException) { return false; }
        catch (JsonException) { return false; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        { return false; }
    }

    /// <summary>取画布宽高；宽高可能是数字也可能是数字字符串，还可能是嵌套结构。</summary>
    private static bool TryCanvas(JsonElement root, string key, out (int Width, int Height) text)
    {
        text = default;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(key, out var canvas)) return false;
        if (canvas.ValueKind != JsonValueKind.Object) return false;
        double width = Number(canvas, "width"), height = Number(canvas, "height");
        if ((width <= 0 || height <= 0) && canvas.TryGetProperty("draft_canvas_config", out var nested))
        { width = Number(nested, "width"); height = Number(nested, "height"); }
        if (!(width is >= 1 and <= int.MaxValue && height is >= 1 and <= int.MaxValue)) return false;
        text = ((int)Math.Round(width), (int)Math.Round(height));
        return true;
    }

    /// <summary>兜底：主视频素材自带 width/height（子时间线没有画布时的最后一档）。</summary>
    private static bool TryVideoMaterialSize(JsonElement root, out (int Width, int Height) text)
    {
        text = default;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("materials", out var materials)
            || materials.ValueKind != JsonValueKind.Object || !materials.TryGetProperty("videos", out var videos)
            || videos.ValueKind != JsonValueKind.Array) return false;
        foreach (var video in videos.EnumerateArray())
        {
            if (video.ValueKind != JsonValueKind.Object) continue;
            double width = Number(video, "width"), height = Number(video, "height");
            if (!(width is >= 1 and <= int.MaxValue && height is >= 1 and <= int.MaxValue)) continue;
            text = ((int)Math.Round(width), (int)Math.Round(height));
            return true;
        }
        return false;
    }

    /// <summary>
    /// 剪映不同版本会把同一个数值写成数字或数字字符串（"1920"），旧实现只认
    /// JsonValueKind.Number，字符串一律当 0 —— 这是分辨率退化成 0 的直接原因之一。
    /// </summary>
    private static double Number(JsonElement element, string key)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(key, out var value)) return 0;
        switch (value.ValueKind)
        {
            case JsonValueKind.Number:
                return value.TryGetDouble(out double number) && double.IsFinite(number) ? number : 0;
            case JsonValueKind.String:
                return double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) && double.IsFinite(parsed) ? parsed : 0;
            default:
                return 0;
        }
    }

    private static string Text(JsonElement element, string key) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static Dictionary<string, (JsonElement Value, string Group)> IndexTopKeyframes(JsonElement root)
    {
        var map = new Dictionary<string, (JsonElement Value, string Group)>(StringComparer.Ordinal);
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("keyframes", out var keyframes) || keyframes.ValueKind != JsonValueKind.Object)
            return map;
        foreach (var group in keyframes.EnumerateObject())
        {
            if (group.Value.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in group.Value.EnumerateArray())
            {
                string id = ResolveJson.FirstValue(item, "id").Trim();
                if (id.Length > 0) map[id] = (item, group.Name);
            }
        }
        return map;
    }

    private static bool TryReadCurveSpeed(JsonElement speedMaterial, out string name, out int pointCount, out double? minSpeed, out double? maxSpeed)
    {
        name = "";
        pointCount = 0;
        minSpeed = null;
        maxSpeed = null;
        if (speedMaterial.ValueKind != JsonValueKind.Object || !speedMaterial.TryGetProperty("curve_speed", out var curve)
            || curve.ValueKind != JsonValueKind.Object)
            return false;

        name = Text(curve, "name");
        double min = double.PositiveInfinity, max = double.NegativeInfinity;
        if (curve.TryGetProperty("speed_points", out var points) && points.ValueKind == JsonValueKind.Array)
        {
            foreach (var pt in points.EnumerateArray())
            {
                if (pt.ValueKind != JsonValueKind.Object) continue;
                pointCount++;
                double y = Number(pt, "y");
                if (y > 0)
                {
                    if (y < min) min = y;
                    if (y > max) max = y;
                }
            }
        }
        if (pointCount > 0 && double.IsFinite(min) && double.IsFinite(max))
        {
            minSpeed = min;
            maxSpeed = max;
        }
        return pointCount > 0 || name.Length > 0;
    }

    private static void TryAddTransitionDetail(Stage4Timeline result, string lane, double start, double duration, string clipName, JsonElement transition)
    {
        string name = Text(transition, "name");
        string category = Text(transition, "category_name");
        double transDuration = Math.Max(0, ResolveJson.Time(ResolveJson.Get(transition, "duration"))) / 1_000_000d;
        bool isOverlap = ResolveJson.Get(transition, "is_overlap").ValueKind == JsonValueKind.True;
        string resourceId = ResolveJson.FirstValue(transition, "resource_id", "effect_id");
        if (name.Length == 0) name = resourceId.Length > 0 ? $"转场 {resourceId}" : "转场";
        var parts = new List<string>();
        if (transDuration > 0) parts.Add($"时长 {transDuration:0.##}s");
        parts.Add(isOverlap ? "重叠转场" : "顺序转场");
        if (category.Length > 0) parts.Add(category);
        result.Transitions.Add(new Stage4TransitionDetail(
            lane, start, duration, clipName, name, category, transDuration, isOverlap, resourceId,
            string.Join(" · ", parts)));
    }

    private static bool TryAddEffectDetail(Stage4Timeline result, string lane, double start, double duration, string clipName, string category, JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return false;

        if (category == "material_animations")
        {
            if (!item.TryGetProperty("animations", out var animations) || animations.ValueKind != JsonValueKind.Array || animations.GetArrayLength() == 0)
                return false;
            bool added = false;
            foreach (var anim in animations.EnumerateArray())
            {
                if (anim.ValueKind != JsonValueKind.Object) continue;
                string animName = Text(anim, "name");
                string animType = Text(anim, "type");
                string typeLabel = animType switch { "in" => "入场动画", "out" => "出场动画", "group" => "组合动画", _ => "动画" };
                double animDur = Math.Max(0, ResolveJson.Time(ResolveJson.Get(anim, "duration"))) / 1_000_000d;
                string resId = ResolveJson.FirstValue(anim, "resource_id", "id");
                string displayName = animName.Length > 0 ? animName : typeLabel;
                string summary = animDur > 0 ? $"{typeLabel} · {animDur:0.##}s" : typeLabel;
                result.Effects.Add(new Stage4EffectDetail(lane, start, duration, clipName, "动画", displayName, animType, null, resId, summary));
                added = true;
            }
            return added;
        }

        string? categoryLabel = category switch
        {
            "video_effects" => "画面特效",
            "audio_effects" => "音频特效",
            "filters" => "滤镜",
            "effects" => "特效/调节",
            "masks" or "common_mask" => "蒙版",
            "chromas" => "色度抠图",
            "hsl" => "HSL 调色",
            "color_curves" => "颜色曲线",
            "hsl_curves" => "HSL 曲线",
            "primary_color_wheels" => "一级色轮",
            "log_color_wheels" => "Log 色轮",
            _ => null
        };
        if (categoryLabel is null) return false;

        string type = Text(item, "type");
        string name = Text(item, "name");
        if (name.Length == 0) name = FriendlyEffectType(type);
        if (name.Length == 0) name = categoryLabel;
        double? value = item.TryGetProperty("value", out var valEl) ? ResolveJson.Number(valEl) : null;
        string resourceId = ResolveJson.FirstValue(item, "resource_id", "effect_id");
        string subCategory = Text(item, "category_name");

        var parts = new List<string> { categoryLabel };
        if (subCategory.Length > 0) parts.Add(subCategory);
        if (value.HasValue && double.IsFinite(value.Value))
            parts.Add($"数值 {value.Value:0.##}");
        if (type.Length > 0 && !name.Equals(type, StringComparison.OrdinalIgnoreCase) && !name.Equals(FriendlyEffectType(type), StringComparison.Ordinal))
            parts.Add(type);

        result.Effects.Add(new Stage4EffectDetail(
            lane, start, duration, clipName, categoryLabel, name, type, value, resourceId,
            string.Join(" · ", parts)));
        return true;
    }

    private static string FriendlyEffectType(string type) => type.ToLowerInvariant() switch
    {
        "brightness" => "亮度",
        "contrast" => "对比度",
        "saturation" => "饱和度",
        "temperature" => "色温",
        "tone" or "tint" => "色调",
        "highlight" => "高光",
        "shadow" => "阴影",
        "white" => "白色色阶",
        "black" => "黑色色阶",
        "sharp" or "sharpen" => "锐化",
        "fade" => "褪色",
        "vignetting" => "暗角",
        "particle" => "颗粒",
        "mix_mode" => "混合模式",
        "lut" => "LUT 调色",
        "color_correct" => "色彩校正",
        "smart_color_adjust" => "智能调色",
        "skin_tone_correction" => "肤色校正",
        "filter" => "滤镜",
        "video_effect" => "画面特效",
        "audio_effect" => "音频特效",
        "text_effect" => "文字特效",
        "chroma" => "色度抠图",
        _ => type
    };

    private static string FriendlyKeyframeProperty(string propertyType) => propertyType switch
    {
        "KFTypePositionX" => "位置 X",
        "KFTypePositionY" => "位置 Y",
        "KFTypeScaleX" => "缩放 X",
        "KFTypeScaleY" => "缩放 Y",
        "UNIFORM_SCALE" => "等比缩放",
        "KFTypeRotation" => "旋转",
        "KFTypeAlpha" => "不透明度",
        "KFTypeVolume" => "音量",
        "KFTypeSaturation" => "饱和度",
        "KFTypeContrast" => "对比度",
        "KFTypeBrightness" => "亮度",
        "KFTypeBlur" => "模糊",
        "KFTypeMaskPositionX" => "蒙版位置 X",
        "KFTypeMaskPositionY" => "蒙版位置 Y",
        "KFTypeMaskSize" => "蒙版尺寸",
        "KFTypeMaskRotation" => "蒙版旋转",
        "KFTypeMaskFeather" => "蒙版羽化",
        _ => propertyType.StartsWith("KFType", StringComparison.Ordinal) ? propertyType[6..] : propertyType
    };

    private static void ExtractSegmentKeyframes(
        Stage4Timeline result,
        JsonElement segment,
        Dictionary<string, (JsonElement Value, string Group)> topKeyframes,
        string lane,
        double start,
        double duration,
        string clipName,
        (long Start, long Duration) targetRange,
        (long Start, long Duration) sourceRange)
    {
        if (segment.TryGetProperty("common_keyframes", out var common) && common.ValueKind == JsonValueKind.Array)
        {
            foreach (var group in common.EnumerateArray())
            {
                if (group.ValueKind != JsonValueKind.Object) continue;
                string propType = Text(group, "property_type");
                if (propType.Length == 0) propType = "未知属性";
                if (!group.TryGetProperty("keyframe_list", out var list) || list.ValueKind != JsonValueKind.Array) continue;
                var points = ParseKeyframePoints(list, targetRange, sourceRange);
                if (points.Count == 0) continue;
                string propLabel = FriendlyKeyframeProperty(propType);
                result.Keyframes.Add(new Stage4KeyframeDetail(
                    lane, start, duration, clipName, propType, propLabel, points,
                    FormatKeyframeSummary(points)));
            }
        }

        if (segment.TryGetProperty("keyframe_refs", out var kfRefs) && kfRefs.ValueKind == JsonValueKind.Array)
        {
            foreach (var refEl in kfRefs.EnumerateArray())
            {
                if (refEl.ValueKind != JsonValueKind.String) continue;
                string refId = refEl.GetString()!.Trim();
                if (!topKeyframes.TryGetValue(refId, out var kf)) continue;
                string propType = ResolveJson.FirstValue(kf.Value, "property_type", "curveType");
                if (propType.Length == 0) propType = kf.Group;
                string propLabel = FriendlyKeyframeProperty(propType);
                var points = new List<Stage4KeyframePoint>();
                if (kf.Value.TryGetProperty("keyframe_list", out var nested) && nested.ValueKind == JsonValueKind.Array)
                    points.AddRange(ParseKeyframePoints(nested, targetRange, sourceRange));
                else
                {
                    var single = ParseSingleKeyframePoint(kf.Value, targetRange, sourceRange);
                    if (single is not null) points.Add(single);
                }
                if (points.Count == 0) continue;
                result.Keyframes.Add(new Stage4KeyframeDetail(
                    lane, start, duration, clipName, propType, propLabel, points,
                    FormatKeyframeSummary(points)));
            }
        }
    }

    private static List<Stage4KeyframePoint> ParseKeyframePoints(
        JsonElement list,
        (long Start, long Duration) targetRange,
        (long Start, long Duration) sourceRange)
    {
        var points = new List<Stage4KeyframePoint>();
        foreach (var item in list.EnumerateArray())
        {
            var point = ParseSingleKeyframePoint(item, targetRange, sourceRange);
            if (point is not null) points.Add(point);
        }
        return points;
    }

    private static Stage4KeyframePoint? ParseSingleKeyframePoint(
        JsonElement item,
        (long Start, long Duration) targetRange,
        (long Start, long Duration) sourceRange)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        // 剪映会在首帧省略 time_offset（按 0 处理）。
        long offsetUs = ResolveJson.Time(ResolveJson.Get(item, "time_offset"));
        double offsetSec = offsetUs / 1_000_000d;

        // 剪映 12.0 实测：common_keyframes 的 time_offset 落在 source_timerange 内；
        // 按 source -> target 线性映射得到时间线绝对秒数，越界则置空避免误导。
        double? timelineSec = null;
        const long toleranceUs = 100_000;
        if (sourceRange.Duration > 0
            && offsetUs >= sourceRange.Start - toleranceUs
            && offsetUs <= sourceRange.Start + sourceRange.Duration + toleranceUs)
        {
            double frac = Math.Clamp((double)(offsetUs - sourceRange.Start) / sourceRange.Duration, 0, 1);
            timelineSec = (targetRange.Start + frac * targetRange.Duration) / 1_000_000d;
        }
        else if (offsetUs >= -toleranceUs && offsetUs <= targetRange.Duration + toleranceUs)
        {
            timelineSec = (targetRange.Start + Math.Clamp(offsetUs, 0, targetRange.Duration)) / 1_000_000d;
        }

        string valueText = FormatKeyframeValues(item);
        string curveType = ReadKeyframeCurve(item);
        return new Stage4KeyframePoint(offsetSec, timelineSec, valueText, curveType);
    }

    private static string FormatKeyframeValues(JsonElement item)
    {
        if (item.TryGetProperty("values", out var values) && values.ValueKind == JsonValueKind.Array && values.GetArrayLength() > 0)
        {
            var parts = new List<string>();
            foreach (var v in values.EnumerateArray())
            {
                if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d) && double.IsFinite(d))
                    parts.Add(d.ToString("0.###", CultureInfo.InvariantCulture));
                else
                    parts.Add(ResolveJson.Text(v));
            }
            return string.Join(", ", parts);
        }
        double? single = ResolveJson.Number(ResolveJson.Get(item, "value"));
        return single.HasValue && double.IsFinite(single.Value) ? single.Value.ToString("0.###", CultureInfo.InvariantCulture) : "—";
    }

    private static string ReadKeyframeCurve(JsonElement item)
    {
        bool hasBezier = IsNonZeroControl(ResolveJson.Get(item, "left_control"))
            || IsNonZeroControl(ResolveJson.Get(item, "right_control"));
        if (hasBezier) return "贝塞尔";
        string raw = Text(item, "curveType");
        if (raw.Length == 0 || raw.Equals("Line", StringComparison.OrdinalIgnoreCase)) return "线性";
        return raw;
    }

    private static bool IsNonZeroControl(JsonElement control) =>
        control.ValueKind == JsonValueKind.Object
        && (Math.Abs(Number(control, "x")) > 1e-6 || Math.Abs(Number(control, "y")) > 1e-6);

    private static string FormatKeyframeSummary(IReadOnlyList<Stage4KeyframePoint> points)
    {
        if (points.Count == 0) return "";
        string FormatPoint(Stage4KeyframePoint p) =>
            p.TimelineTime.HasValue ? $"{p.TimelineTime.Value:0.##}s={p.ValueText}" : $"源+{p.TimeOffset:0.##}s={p.ValueText}";
        if (points.Count == 1)
            return $"1 帧 · {FormatPoint(points[0])} · {points[0].CurveType}";
        if (points.Count <= 3)
            return $"{points.Count} 帧 · " + string.Join(" → ", points.Select(FormatPoint));
        return $"{points.Count} 帧 · {FormatPoint(points[0])} → … → {FormatPoint(points[^1])}";
    }
}
