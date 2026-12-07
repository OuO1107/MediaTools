#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using MediaTools.Modules.Resolve;

namespace MediaTools.WinUI.Pages;

internal sealed record HomeSegment(int Row, double Start, double Duration);
internal sealed record HomeDraft(DraftEntry Entry, string Detail, double Duration, HomeSegment[] Segments);

/// <summary>从既有发现服务读取摘要；没有真实轨道就留空。</summary>
internal static class HomePageSupport
{
    internal static string DefaultDraftRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "JianyingPro", "User Data", "Projects", "com.lveditor.draft");
    internal static HomeDraft[] ReadDrafts(string root)
    {
        var drafts = TimelinePageSupport.Flatten(new DraftDiscoveryService().Scan(string.IsNullOrWhiteSpace(root) ? DefaultDraftRoot : root));
        return drafts.OrderByDescending(d => d.Modified).Take(12).Select(ReadDraft).ToArray();
    }
    private static HomeDraft ReadDraft(DraftEntry draft)
    {
        try
        {
            if (new FileInfo(draft.JsonPath).Length > 32 * 1024 * 1024) return new(draft, "草稿较大 · 点击打开", 0, []);
            using var json = JsonDocument.Parse(File.ReadAllText(draft.JsonPath));
            var root = json.RootElement;
            double duration = Number(root, "duration") / 1_000_000;
            double fps = Number(root, "fps");
            var segments = new List<HomeSegment>();
            if (root.TryGetProperty("tracks", out var tracks) && tracks.ValueKind == JsonValueKind.Array)
            {
                int row = 0;
                foreach (var track in tracks.EnumerateArray().Take(3))
                {
                    if (track.TryGetProperty("segments", out var items) && items.ValueKind == JsonValueKind.Array)
                        foreach (var segment in items.EnumerateArray().Take(64))
                            if (segment.TryGetProperty("target_timerange", out var range))
                            {
                                double start = Number(range, "start") / 1_000_000, length = Number(range, "duration") / 1_000_000;
                                if (start >= 0 && length > 0) { segments.Add(new(row, start, length)); duration = Math.Max(duration, start + length); }
                            }
                    row++;
                }
            }
            string detail = duration > 0 ? TimeSpan.FromSeconds(duration).ToString(@"hh\:mm\:ss") : "时长未知";
            detail += fps > 0 ? $" · {fps:0.##} FPS" : " · 帧率未知";
            return new(draft, detail, duration, segments.ToArray());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or OverflowException)
        { return new(draft, "草稿预览暂不可读 · 点击打开", 0, []); }
    }
    private static double Number(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value) && value.TryGetDouble(out double number) && double.IsFinite(number) ? number : 0;
}
