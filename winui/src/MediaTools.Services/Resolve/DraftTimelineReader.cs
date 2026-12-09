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
    public double Duration { get; private set; }
    public double Fps { get; private set; }
    public string Resolution { get; private set; } = "未知";
    public string Error { get; private set; } = "";
    /// <summary>加密草稿自动解密成功后的说明（展示用，不含路径）。</summary>
    public string Note { get; private set; } = "";
    public List<Stage4Clip> Clips { get; } = new();
    public List<Stage4Flag> Flags { get; } = new();
    public string DurationText => TimeSpan.FromSeconds(Duration).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);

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
            using var document = JsonDocument.Parse(draft.Text);
            Stage4Timeline timeline = Parse(document.RootElement, path);
            if (draft.Decrypted) timeline.Note = "加密草稿已用剪映 " + draft.Component + " 自动解密预览";
            return timeline;
        }
        catch (Stage4DraftReadException error) { return new() { Error = error.Message }; }
        catch (JsonException error) { return new() { Error = "草稿 JSON 解析失败：" + error.Message }; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        { return new() { Error = "草稿读取失败：" + error.Message }; }
    }

    public static Stage4Timeline Parse(JsonElement root) => Parse(root, null);

    public static Stage4Timeline Parse(JsonElement root, string? path)
    {
        if (root.ValueKind != JsonValueKind.Object) return new() { Error = "草稿结构不是对象，预览不可读。" };
        var result = new Stage4Timeline
        {
            Duration = Number(root, "duration") / 1000000,
            Fps = FirstPositive(Number(root, "fps"), Number(root, "frame_rate"), Nested(root, "config", "fps")),
            Resolution = ResolveResolution(root, path)
        };
        var materials = new Dictionary<string, (JsonElement Value, string Category)>();
        if (root.TryGetProperty("materials", out var all) && all.ValueKind == JsonValueKind.Object)
            foreach (var category in all.EnumerateObject())
                if (category.Value.ValueKind == JsonValueKind.Array)
                    foreach (var material in category.Value.EnumerateArray())
                    { string id = Text(material, "id"); if (id.Length > 0) materials[id] = (material, category.Name); }
        int videos = 0, audios = 0;
        if (root.TryGetProperty("tracks", out var tracks) && tracks.ValueKind == JsonValueKind.Array)
            foreach (var track in tracks.EnumerateArray())
            {
                string type = Text(track, "type");
                string lane = type == "video" ? (++videos == 1 ? "V1" : "V2") : type == "audio" ? (++audios == 1 ? "A1" : "A2") : "T1";
                if (!track.TryGetProperty("segments", out var segments) || segments.ValueKind != JsonValueKind.Array) continue;
                foreach (var segment in segments.EnumerateArray())
                {
                    if (!segment.TryGetProperty("target_timerange", out var range)) continue;
                    double start = Number(range, "start") / 1000000, duration = Number(range, "duration") / 1000000;
                    if (duration <= 0) continue;
                    materials.TryGetValue(Text(segment, "material_id"), out var material);
                    string name = Text(material.Value, "name");
                    if (name.Length == 0) name = Path.GetFileName(Text(material.Value, "path"));
                    if (name.Length == 0) name = type == "text" ? "字幕" : type == "audio" ? "音频" : "片段";
                    var waveform = new List<double>();
                    if (material.Value.ValueKind == JsonValueKind.Object && material.Value.TryGetProperty("waveform", out var samples) && samples.ValueKind == JsonValueKind.Array)
                        foreach (var sample in samples.EnumerateArray()) if (sample.ValueKind == JsonValueKind.Number && sample.TryGetDouble(out double amplitude)) waveform.Add(Math.Clamp(Math.Abs(amplitude), 0, 1));
                    double sourceStart = segment.TryGetProperty("source_timerange", out var sourceRange) ? Number(sourceRange, "start") / 1000000 : 0;
                    result.Clips.Add(new(lane, start, duration, name, waveform, Text(material.Value, "path"), sourceStart));
                    result.Duration = Math.Max(result.Duration, start + duration);
                    var labels = new HashSet<string>();
                    double speed = Number(segment, "speed");
                    if (speed > 0 && Math.Abs(speed - 1) > .0001) labels.Add($"变速 {speed:0.##}x");
                    if (type == "text") labels.Add("文字样式");
                    if (type is "sticker" or "effect") labels.Add(type == "sticker" ? "贴纸" : "效果");
                    if (segment.TryGetProperty("extra_material_refs", out var refs) && refs.ValueKind == JsonValueKind.Array)
                        foreach (var reference in refs.EnumerateArray())
                            if (reference.ValueKind == JsonValueKind.String && materials.TryGetValue(reference.GetString()!, out var extra))
                            {
                                string label = extra.Category switch { "transitions" => "转场", "masks" => "蒙版", "effects" or "filters" => "滤镜", "stickers" => "贴纸", "templates" => "剪映模板", "speeds" => "变速", _ => "" };
                                if (label.Length > 0) labels.Add(label);
                            }
                    foreach (string label in labels) result.Flags.Add(new(start, label));
                }
            }
        return result;
    }

    /// <summary>
    /// 画布尺寸回退链：本稿 canvas_config → 本稿 draft_canvas_config → 工程
    /// draft_meta_info.json → 父工程 draft_content.json → 主视频素材自身宽高 → 「未知」。
    /// 新版剪映把子时间线（subdraft/、Timelines/）的 canvas_config 写成 width=0 height=0
    /// 占位，画布尺寸属于父工程 —— 这是历史上显示「0×0」的根因。
    /// 硬原则：取不到就显示「未知」，绝不再显示「0×0」。
    /// </summary>
    private static string ResolveResolution(JsonElement root, string? path)
    {
        if (TryCanvas(root, "canvas_config", out string canvas)) return canvas;
        if (TryCanvas(root, "draft_canvas_config", out canvas)) return canvas;

        string? project = ProjectRootOf(path);
        if (project is not null)
        {
            string meta = Path.Combine(project, "draft_meta_info.json");
            if (TryCanvasFromFile(meta, "draft_canvas_config", out canvas)) return canvas;
            if (TryCanvasFromFile(meta, "canvas_config", out canvas)) return canvas;
            string parentDraft = Path.Combine(project, "draft_content.json");
            if (path is null || !string.Equals(Path.GetFullPath(parentDraft), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                if (TryCanvasFromFile(parentDraft, "canvas_config", out canvas)) return canvas;
        }
        if (TryVideoMaterialSize(root, out canvas)) return canvas;
        return "未知";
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
        string normalized = full.Replace('\\', '/');
        foreach (string marker in DraftDiscoveryService.SubTimelineMarkers)
        {
            int index = normalized.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (index >= 0)
            {
                string root = normalized.Substring(0, index);
                return root.Length == 0 ? null : root.Replace('/', '\\');
            }
        }
        return Path.GetDirectoryName(full);
    }

    private static bool TryCanvasFromFile(string file, string key, out string text)
    {
        text = "";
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
    private static bool TryCanvas(JsonElement root, string key, out string text)
    {
        text = "";
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(key, out var canvas)) return false;
        if (canvas.ValueKind != JsonValueKind.Object) return false;
        double width = Number(canvas, "width"), height = Number(canvas, "height");
        if ((width <= 0 || height <= 0) && canvas.TryGetProperty("draft_canvas_config", out var nested))
        { width = Number(nested, "width"); height = Number(nested, "height"); }
        if (width <= 0 || height <= 0) return false;
        text = width.ToString("0", CultureInfo.InvariantCulture) + "×" + height.ToString("0", CultureInfo.InvariantCulture);
        return true;
    }

    /// <summary>兜底：主视频素材自带 width/height（子时间线没有画布时的最后一档）。</summary>
    private static bool TryVideoMaterialSize(JsonElement root, out string text)
    {
        text = "";
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("materials", out var materials)
            || materials.ValueKind != JsonValueKind.Object || !materials.TryGetProperty("videos", out var videos)
            || videos.ValueKind != JsonValueKind.Array) return false;
        foreach (var video in videos.EnumerateArray())
        {
            if (video.ValueKind != JsonValueKind.Object) continue;
            double width = Number(video, "width"), height = Number(video, "height");
            if (width <= 0 || height <= 0) continue;
            text = width.ToString("0", CultureInfo.InvariantCulture) + "×" + height.ToString("0", CultureInfo.InvariantCulture);
            return true;
        }
        return false;
    }

    private static double FirstPositive(params double[] values)
    {
        foreach (double value in values) if (double.IsFinite(value) && value > 0) return value;
        return 0;
    }

    private static double Nested(JsonElement element, string outer, string inner) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(outer, out var parent) ? Number(parent, inner) : 0;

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
