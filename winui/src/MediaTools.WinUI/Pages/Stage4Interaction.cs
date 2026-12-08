#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace MediaTools.WinUI.Pages;

internal static class Stage4Interaction
{
    internal static double Percent(double position, double width, double inset = 0) => width <= inset || !double.IsFinite(position) ? 0 : Math.Clamp((position - inset) / (width - inset) * 100, 0, 100);
    internal static double Wheel(double value, int delta, bool shift, double maximum) => Math.Clamp(value + Math.Sign(delta) * (shift ? 10 : 1), 0, maximum);
    internal static double Scrub(double value, double distance, double maximum) => Math.Clamp(Math.Round(value + distance), 0, maximum);
    internal static long FramePosition(long position, int frames, double fps, long duration) => Math.Clamp(position + (long)Math.Round(frames * 1000 / fps), 0, Math.Max(0, duration - (long)Math.Ceiling(1000 / fps)));
    internal static bool TryValue(string text, double maximum, out double value)
    {
        bool valid = double.TryParse(text.Trim().TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
        if (valid) value = Math.Clamp(Math.Round(value), 0, maximum);
        return valid;
    }
}

internal sealed class Stage4CompareState
{
    internal string Mode { get; private set; } = "wipe";
    internal double Split { get; private set; } = 50;
    internal bool OriginalHeld { get; private set; }
    internal bool Active { get; private set; }
    internal string VisibleMode => OriginalHeld ? "original" : Mode;
    internal void Select(string mode) { if (mode is "wipe" or "original" or "result") Mode = mode; }
    internal void Move(double percent) => Split = Math.Clamp(percent, 5, 95);
    internal void Center() => Split = 50;
    internal void Hold(bool held) => OriginalHeld = Active && held;
    internal void Enter() => Active = true;
    internal void Leave() { Active = false; OriginalHeld = false; }
}

internal sealed record Stage4Clip(string Lane, double Start, double Duration, string Name, IReadOnlyList<double> Waveform, string SourcePath = "", double SourceStart = 0);
internal sealed record Stage4Flag(double Start, string Label);
internal sealed class Stage4Timeline
{
    internal double Duration { get; private set; }
    internal double Fps { get; private set; }
    internal string Resolution { get; private set; } = "未知";
    internal string Error { get; private set; } = "";
    internal List<Stage4Clip> Clips { get; } = new();
    internal List<Stage4Flag> Flags { get; } = new();
    internal string DurationText => TimeSpan.FromSeconds(Duration).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
    internal static Stage4Timeline Read(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > 64 * 1024 * 1024) return new() { Error = "草稿超过预览读取上限，仍可使用原转换服务。" };
            using var document = JsonDocument.Parse(stream);
            return Parse(document.RootElement);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        { return new() { Error = "草稿预览不可读（可能加密）：" + error.Message }; }
    }
    internal static Stage4Timeline Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return new() { Error="草稿结构不是对象，预览不可读。" };
        var result = new Stage4Timeline { Duration = Number(root, "duration") / 1000000, Fps = Number(root, "fps") };
        if (root.TryGetProperty("canvas_config", out var canvas)) result.Resolution = $"{Number(canvas, "width"):0}×{Number(canvas, "height"):0}";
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
                    double sourceStart=segment.TryGetProperty("source_timerange",out var sourceRange) ? Number(sourceRange,"start")/1000000 : 0;
                    result.Clips.Add(new(lane, start, duration, name, waveform, Text(material.Value,"path"), sourceStart));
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
    private static double Number(JsonElement element, string key) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number) ? number : 0;
    private static string Text(JsonElement element, string key) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
}
