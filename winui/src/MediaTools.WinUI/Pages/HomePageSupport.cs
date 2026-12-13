#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using MediaTools.Modules.Resolve;
using MediaTools.Services.Resolve;

namespace MediaTools.WinUI.Pages;

internal sealed record HomeSegment(int Row, double Start, double Duration);
internal sealed record HomeDraft(DraftEntry Entry, string Detail, double Duration, HomeSegment[] Segments)
{
    internal string? CoverPath => Stage4DraftDisplay.FindCover(Entry);
}

/// <summary>从既有发现服务读取摘要；没有真实轨道就留空。</summary>
internal static class HomePageSupport
{
    private static string? _activeDraftRoot;
    internal static void SetActiveDraftRoot(string root)
    {
        _activeDraftRoot = string.IsNullOrWhiteSpace(root) ? null : Path.GetFullPath(root.Trim());
    }

    internal static string DefaultDraftRoot => global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
        ? Path.Combine(global::MediaTools.Core.AppPaths.TestRoot, "Drafts")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "JianyingPro", "User Data", "Projects", "com.lveditor.draft");
    internal static HomeDraft[] ReadDrafts(string root)
    {
        string selectedRoot = _activeDraftRoot ?? (string.IsNullOrWhiteSpace(root) ? DefaultDraftRoot : root);
        var drafts = TimelinePageSupport.Flatten(new DraftDiscoveryService().Scan(selectedRoot));
        return drafts.OrderByDescending(d => d.Modified).Take(12).Select(ReadDraft).ToArray();
    }
    /// <summary>首页卡片读取单条草稿。internal 是为了让自测工程能对它做真实运行时验证。</summary>
    internal static HomeDraft ReadDraft(DraftEntry draft)
    {
        try
        {
            // 不存在／空／超过读取上限的唯一判定在 Stage4DraftReader.Read 里（全应用一个上限常量），
            // 这里不再自带 32MB 门槛——否则同一份草稿在首页与时间线页会得到两个结论。
            // 首页 03 时间线卡片必须走时间线页同一套解密读取入口。
            // 过去这里直接 File.ReadAllText + JsonDocument.Parse，加密草稿首字节是
            // base64 字符（'g' …），必然抛 JsonException，卡片就永远停在
            // 「草稿预览暂不可读 · 点击打开」——同一个草稿在首页看不到、进转换页才有。
            Stage4DraftText content = Stage4DraftReader.Read(draft.JsonPath);
            using var json = JsonDocument.Parse(content.Text);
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
            if (content.Decrypted) detail += " · 已解密";
            return new(draft, detail, duration, segments.ToArray());
        }
        catch (Stage4DraftReadException error)
        {
            // 加密但解不开：要说清是缺组件还是被剪映拒绝，别让用户以为草稿坏了。
            return new(draft, error.Summary + " · 点击打开", 0, []);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or OverflowException)
        { return new(draft, "草稿预览暂不可读 · 点击打开", 0, []); }
    }
    private static double Number(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value) && value.TryGetDouble(out double number) && double.IsFinite(number) ? number : 0;
}
