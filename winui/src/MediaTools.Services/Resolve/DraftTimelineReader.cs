#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using MediaTools.Modules.Resolve;

namespace MediaTools.Services.Resolve;

/// <summary>时间线上的一段。</summary>
public sealed record Stage4Clip(string Lane, double Start, double Duration, string Name, IReadOnlyList<double> Waveform, string SourcePath = "", double SourceStart = 0);

/// <summary>时间线上的一个标记（变速/转场/贴纸…）。</summary>
public sealed record Stage4Flag(double Start, string Label);

/// <summary>
/// 剪映 <c>draft_content.json</c> 的只读解析器（画布尺寸回退链 + 轨道/片段/标记提取）。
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
    public List<Stage4Clip> Clips { get; } = new();
    public bool HasExportableSegment { get; private set; }
    public List<Stage4Flag> Flags { get; } = new();
    public string DurationText => TimeSpan.FromTicks(DurationMicroseconds * 10).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);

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
            if (draft.Decrypted) timeline.Note = "加密草稿已用剪映 " + draft.Component + " 自动解密预览";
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
                string type = ResolveTimelineConverter.Classify(ResolveJson.FirstValue(track, "type", "track_type"), default);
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
                    if (name.Length == 0) name = type == "text" ? "字幕" : type == "audio" ? "音频" : "片段";
                    var waveform = new List<double>();
                    if (material.Value.ValueKind == JsonValueKind.Object && material.Value.TryGetProperty("waveform", out var samples) && samples.ValueKind == JsonValueKind.Array)
                        foreach (var sample in samples.EnumerateArray()) if (sample.ValueKind == JsonValueKind.Number && sample.TryGetDouble(out double amplitude)) waveform.Add(Math.Clamp(Math.Abs(amplitude), 0, 1));
                    double sourceStart = segment.TryGetProperty("source_timerange", out var sourceRange) ? Number(sourceRange, "start") / 1000000 : 0;
                    result.Clips.Add(new(lane, start, duration, name, waveform, Text(material.Value, "path"), sourceStart));
                    result.DurationMicroseconds = Math.Max(result.DurationMicroseconds, checked(range.Start + range.Duration));
                    var labels = new HashSet<string>();
                    if (ResolveJson.Get(segment, "reverse").ValueKind == JsonValueKind.True
                        || ResolveJson.Get(segment, "is_reverse").ValueKind == JsonValueKind.True) labels.Add("倒放");
                    double speed = Number(segment, "speed");
                    if (speed > 0 && Math.Abs(speed - 1) > .0001) labels.Add($"变速 {speed:0.##}x");
                    if (type == "text") labels.Add("文字样式");
                    if (type is "sticker" or "effect") labels.Add(type == "sticker" ? "贴纸" : "效果");
                    if (segment.TryGetProperty("extra_material_refs", out var refs) && refs.ValueKind == JsonValueKind.Array)
                        foreach (var reference in refs.EnumerateArray())
                            if (reference.ValueKind == JsonValueKind.String && materials.TryGetValue(reference.GetString()!, out var extra))
                            {
                                string label = ResolveJson.EffectLabel(extra.Category);
                                if (label == "变速" && Number(extra.Value, "speed") == 1 && !ResolveJson.Truthy(ResolveJson.Get(extra.Value, "curve_speed"))) continue;
                                if (label.Length > 0) labels.Add(label);
                            }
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
            string parentDraft = Path.Combine(project, "draft_content.json");
            if (path is null || !string.Equals(Path.GetFullPath(parentDraft), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                if (TryCanvasFromFile(parentDraft, "canvas_config", out canvas)
                    || TryCanvasFromFile(parentDraft, "draft_canvas_config", out canvas)) return canvas;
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
            using var document = JsonDocument.Parse(Stage4DraftReader.Read(file).Text);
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
}
