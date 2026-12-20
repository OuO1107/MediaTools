#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core;
using MediaTools.Services.AssetParser;
using MediaTools.WinUI.Pages;

public static class CoverPersistenceSelfTest
{
    private static readonly JsonSerializerOptions ReportJsonOptions = new() { WriteIndented = true };

    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 3)
        {
            Console.Error.WriteLine("用法: CoverPersistenceSelfTest <save|load> <fixture-or-save-report-json> <report-json>");
            return 2;
        }

        string phase = args[0];
        string inputPath = Path.GetFullPath(args[1]);
        string reportPath = Path.GetFullPath(args[2]);

        try
        {
            if (!AppPaths.IsTestIsolationEnabled)
                throw new InvalidOperationException("必须设置 MEDIATOOLS_TEST_ROOT 隔离目录。");

            var store = new ParserLocalStore();
            EnsureWithinTestRoot(store.HistoryPath);
            string downloadDir = Path.Combine(AppPaths.TestRoot, "Downloads");

            Console.WriteLine($"PHASE={phase} PID={Environment.ProcessId} TIME={DateTimeOffset.Now:o}");
            Console.WriteLine($"TEST_ROOT={AppPaths.TestRoot}");
            Console.WriteLine($"HISTORY_PATH={store.HistoryPath}");

            return phase switch
            {
                "save" => await RunSavePhaseAsync(store, downloadDir, inputPath, reportPath),
                "load" => await RunLoadPhaseAsync(store, downloadDir, inputPath, reportPath),
                _ => throw new ArgumentException($"未知阶段: {phase}")
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"FAIL phase={phase} pid={Environment.ProcessId}: {ex}");
            return 1;
        }
    }

    private static async Task<int> RunSavePhaseAsync(ParserLocalStore store, string downloadDir, string fixturePath, string reportPath)
    {
        var data = new ParserLocalData
        {
            Options = new ParserAppOptions
            {
                DownloadDirectory = downloadDir,
                DownloadMode = "automatic",
                OpenFolderAfterDownload = false
            }
        };

        using JsonDocument fixtureDoc = JsonDocument.Parse(await File.ReadAllTextAsync(fixturePath));
        foreach (JsonElement caseEl in fixtureDoc.RootElement.GetProperty("cases").EnumerateArray())
        {
            string caseId = caseEl.GetProperty("id").GetString()!;
            JsonElement parseData = caseEl.GetProperty("parseData");
            ParserParseResult parsed = ParserResponseAdapter.Parse(parseData);
            data.History.Add(CreateEntryFromParse(caseId, parsed));

            // 额外增加一组清空已落盘视频封面后的重开回退用例，确保结果依赖持久化归属而非碰巧保存下来的 ThumbnailUrl。
            if (caseId is "id_prefix_collision" or "disjoint_explicit_ab" or "own_group_invalid_adj_valid" or "no_id_root_same_group" or "same_name_multi_quality")
            {
                ParserParseResult cleared = ParserResponseAdapter.Parse(parseData);
                foreach (ParserMediaItem video in cleared.MediaItems.Where(item => item.Type == "视频"))
                    video.ThumbnailUrl = string.Empty;
                data.History.Add(CreateEntryFromParse(caseId + "__cleared_thumb", cleared));
            }
        }

        // 用例：视频已有有效封面，即使同组图片更高清也不得覆盖。
        using (JsonDocument existingDoc = JsonDocument.Parse("""
        {
          "title": "已有有效封面不被覆盖",
          "videos": [{ "id": "keep-1", "url": "https://media.example.invalid/keep-v.mp4", "cover": "https://media.example.invalid/keep-existing.jpg", "quality": "720p" }],
          "images": [{ "id": "keep-1", "url": "https://media.example.invalid/keep-4k.jpg", "quality": "4K" }]
        }
        """))
        {
            data.History.Add(CreateEntryFromParse("existing_cover_keep", ParserResponseAdapter.Parse(existingDoc.RootElement)));
        }

        // 用例：同条目 extra:gallery 下无显式 ID 的视频和图片仍可精确同组，但不污染根集合。
        using (JsonDocument extraDoc = JsonDocument.Parse("""
        {
          "title": "非根集合同组与隔离",
          "gallery": [
            { "url": "https://media.example.invalid/ext-v.mp4", "name": "扩展视频" },
            { "url": "https://media.example.invalid/ext-i.jpg", "quality": "原图", "name": "扩展图" }
          ]
        }
        """))
        {
            ParserParseResult parsed = ParserResponseAdapter.Parse(extraDoc.RootElement);
            data.History.Add(CreateEntryFromParse("extra_same_group", parsed));

            ParserParseResult clearedExtra = ParserResponseAdapter.Parse(extraDoc.RootElement);
            foreach (ParserMediaItem video in clearedExtra.MediaItems.Where(item => item.Type == "视频"))
                video.ThumbnailUrl = string.Empty;
            data.History.Add(CreateEntryFromParse("extra_same_group__cleared_thumb", clearedExtra));
        }

        // 用例：根集合无 ID 与非根集合 extra:gallery 共存，清空视频封面重载后各自准确回退。
        using (JsonDocument mixedDoc = JsonDocument.Parse("""
        {
          "title": "根集合与非根集合共存",
          "videos": [{ "url": "https://media.example.invalid/mix-root-v.mp4", "quality": "1080p" }],
          "images": [{ "url": "https://media.example.invalid/mix-root-i.jpg", "quality": "原图" }],
          "gallery": [
            { "url": "https://media.example.invalid/mix-ext-v.mp4", "name": "扩展视频" },
            { "url": "https://media.example.invalid/mix-ext-i.jpg", "quality": "原图", "name": "扩展图" }
          ]
        }
        """))
        {
            ParserParseResult clearedMixed = ParserResponseAdapter.Parse(mixedDoc.RootElement);
            foreach (ParserMediaItem video in clearedMixed.MediaItems.Where(item => item.Type == "视频"))
                video.ThumbnailUrl = string.Empty;
            data.History.Add(CreateEntryFromParse("mixed_new_root_and_extra__cleared_thumb", clearedMixed));
        }

        // 用例：A 组无效图片采用与视频不同的 .webm 地址，保证未被 Parse 去重；B 组图片有效。
        using (JsonDocument webmDoc = JsonDocument.Parse("""
        {
          "title": "A组无效webm不同URL不被去重且B图有效",
          "videos": [{ "id": "A", "url": "https://media.example.invalid/inv-webm-a.mp4", "quality": "1080p" }],
          "images": [
            { "id": "A", "url": "https://media.example.invalid/inv-webm-a-clip.webm", "quality": "4K" },
            { "id": "B", "url": "https://media.example.invalid/inv-webm-b.jpg", "quality": "原图" }
          ]
        }
        """))
        {
            data.History.Add(CreateEntryFromParse("own_group_invalid_webm_distinct_url", ParserResponseAdapter.Parse(webmDoc.RootElement)));

            ParserParseResult clearedWebm = ParserResponseAdapter.Parse(webmDoc.RootElement);
            foreach (ParserMediaItem video in clearedWebm.MediaItems.Where(item => item.Type == "视频"))
                video.ThumbnailUrl = string.Empty;
            data.History.Add(CreateEntryFromParse("own_group_invalid_webm_distinct_url__cleared_thumb", clearedWebm));
        }

        // 先通过真实 CreateSnapshot + SaveAsync 写入，确保新记录经过页面实际保存路径。
        ParserLocalData snapshot = AssetParserQueueCoordinator.CreateSnapshot(data, "automatic");
        await store.SaveAsync(snapshot);

        // 再以旧版 JSON 结构（无 CoverGroupScope / CoverGroupId）追加写入旧历史条目，模拟升级前遗留记录。
        string rawHistory = await File.ReadAllTextAsync(store.HistoryPath);
        var rootObj = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(rawHistory)!;
        var historyList = JsonSerializer.Deserialize<List<JsonElement>>(rootObj["History"].GetRawText())!;
        historyList.Add(JsonDocument.Parse("""
        {
          "Id": "legacy_indexed_no_scope",
          "OriginalLink": "https://source.example.invalid/legacy_indexed_no_scope",
          "Source": "parse.flyinglife.cn",
          "Title": "旧历史纯序号无归属",
          "Status": "解析完成",
          "Summary": "2 项素材",
          "DownloadStatus": "未下载",
          "MediaItems": [
            { "Id": "old-v0", "GroupKey": "videos:0", "Name": "旧视频0", "Url": "https://media.example.invalid/old-v0.mp4", "ThumbnailUrl": "", "Type": "视频", "Quality": "1080p", "Format": "mp4" },
            { "Id": "old-i0", "GroupKey": "images:0", "Name": "旧图片0", "Url": "https://media.example.invalid/old-i0.jpg", "ThumbnailUrl": "https://media.example.invalid/old-i0.jpg", "Type": "图片", "Quality": "原图", "Format": "jpg" }
          ]
        }
        """).RootElement.Clone());
        historyList.Add(JsonDocument.Parse("""
        {
          "Id": "legacy_named_no_scope",
          "OriginalLink": "https://source.example.invalid/legacy_named_no_scope",
          "Source": "parse.flyinglife.cn",
          "Title": "旧历史同名集合无归属",
          "Status": "解析完成",
          "Summary": "2 项素材",
          "DownloadStatus": "未下载",
          "MediaItems": [
            { "Id": "old-va", "GroupKey": "videos:A", "Name": "旧视频A", "Url": "https://media.example.invalid/old-va.mp4", "ThumbnailUrl": "", "Type": "视频", "Quality": "1080p", "Format": "mp4" },
            { "Id": "old-ia", "GroupKey": "images:A", "Name": "旧图片A", "Url": "https://media.example.invalid/old-ia.jpg", "ThumbnailUrl": "https://media.example.invalid/old-ia.jpg", "Type": "图片", "Quality": "原图", "Format": "jpg" }
          ]
        }
        """).RootElement.Clone());
        historyList.Add(JsonDocument.Parse("""
        {
          "Id": "corrupt_scope_conflict",
          "OriginalLink": "https://source.example.invalid/corrupt_scope_conflict",
          "Source": "parse.flyinglife.cn",
          "Title": "损坏矛盾归属字段",
          "Status": "解析完成",
          "Summary": "2 项素材",
          "DownloadStatus": "未下载",
          "MediaItems": [
            { "Id": "bad-v0", "GroupKey": "videos:0", "CoverGroupScope": "root", "CoverGroupId": "A", "Name": "矛盾视频", "Url": "https://media.example.invalid/bad-v0.mp4", "ThumbnailUrl": "", "Type": "视频", "Quality": "1080p", "Format": "mp4" },
            { "Id": "bad-i0", "GroupKey": "images:0", "CoverGroupScope": "root", "Name": "正常根图", "Url": "https://media.example.invalid/bad-i0.jpg", "ThumbnailUrl": "https://media.example.invalid/bad-i0.jpg", "Type": "图片", "Quality": "原图", "Format": "jpg" }
          ]
        }
        """).RootElement.Clone());
        historyList.Add(JsonDocument.Parse("""
        {
          "Id": "legacy_extra_gallery_both_missing",
          "OriginalLink": "https://source.example.invalid/legacy_extra_gallery_both_missing",
          "Source": "parse.flyinglife.cn",
          "Title": "最小反例：extra:gallery双方无归属",
          "Status": "解析完成",
          "Summary": "2 项素材",
          "DownloadStatus": "未下载",
          "MediaItems": [
            { "Id": "eg-old-v", "GroupKey": "extra:gallery", "Name": "旧扩展视频", "Url": "https://media.example.invalid/eg-old-v.mp4", "ThumbnailUrl": "", "Type": "视频", "Quality": "1080p", "Format": "mp4" },
            { "Id": "eg-old-i", "GroupKey": "extra:gallery", "Name": "旧扩展图片", "Url": "https://media.example.invalid/eg-old-i.jpg", "ThumbnailUrl": "https://media.example.invalid/eg-old-i.jpg", "Type": "图片", "Quality": "原图", "Format": "jpg" }
          ]
        }
        """).RootElement.Clone());
        historyList.Add(JsonDocument.Parse("""
        {
          "Id": "conflict_root_id_a_same_extra_key",
          "OriginalLink": "https://source.example.invalid/conflict_root_id_a_same_extra_key",
          "Source": "parse.flyinglife.cn",
          "Title": "视频scope=root+A冲突且图片同键",
          "Status": "解析完成",
          "Summary": "2 项素材",
          "DownloadStatus": "未下载",
          "MediaItems": [
            { "Id": "eg-c1-v", "GroupKey": "extra:gallery", "CoverGroupScope": "root", "CoverGroupId": "A", "Name": "冲突视频", "Url": "https://media.example.invalid/eg-c1-v.mp4", "ThumbnailUrl": "", "Type": "视频", "Quality": "1080p", "Format": "mp4" },
            { "Id": "eg-c1-i", "GroupKey": "extra:gallery", "CoverGroupScope": "nonroot", "Name": "非根图片", "Url": "https://media.example.invalid/eg-c1-i.jpg", "ThumbnailUrl": "https://media.example.invalid/eg-c1-i.jpg", "Type": "图片", "Quality": "原图", "Format": "jpg" }
          ]
        }
        """).RootElement.Clone());
        historyList.Add(JsonDocument.Parse("""
        {
          "Id": "conflict_root_id_a_missing_image_same_extra_key",
          "OriginalLink": "https://source.example.invalid/conflict_root_id_a_missing_image_same_extra_key",
          "Source": "parse.flyinglife.cn",
          "Title": "视频scope=root+A冲突且图片无归属同键",
          "Status": "解析完成",
          "Summary": "2 项素材",
          "DownloadStatus": "未下载",
          "MediaItems": [
            { "Id": "eg-c2-v", "GroupKey": "extra:gallery", "CoverGroupScope": "root", "CoverGroupId": "A", "Name": "冲突视频", "Url": "https://media.example.invalid/eg-c2-v.mp4", "ThumbnailUrl": "", "Type": "视频", "Quality": "1080p", "Format": "mp4" },
            { "Id": "eg-c2-i", "GroupKey": "extra:gallery", "Name": "无归属图片", "Url": "https://media.example.invalid/eg-c2-i.jpg", "ThumbnailUrl": "https://media.example.invalid/eg-c2-i.jpg", "Type": "图片", "Quality": "原图", "Format": "jpg" }
          ]
        }
        """).RootElement.Clone());
        historyList.Add(JsonDocument.Parse("""
        {
          "Id": "image_only_missing_scope_extra_gallery",
          "OriginalLink": "https://source.example.invalid/image_only_missing_scope_extra_gallery",
          "Source": "parse.flyinglife.cn",
          "Title": "仅图片缺失标识",
          "Status": "解析完成",
          "Summary": "2 项素材",
          "DownloadStatus": "未下载",
          "MediaItems": [
            { "Id": "eg-i1-v", "GroupKey": "extra:gallery", "CoverGroupScope": "nonroot", "Name": "非根视频", "Url": "https://media.example.invalid/eg-i1-v.mp4", "ThumbnailUrl": "", "Type": "视频", "Quality": "1080p", "Format": "mp4" },
            { "Id": "eg-i1-i", "GroupKey": "extra:gallery", "Name": "缺标识图片", "Url": "https://media.example.invalid/eg-i1-i.jpg", "ThumbnailUrl": "https://media.example.invalid/eg-i1-i.jpg", "Type": "图片", "Quality": "原图", "Format": "jpg" }
          ]
        }
        """).RootElement.Clone());
        historyList.Add(JsonDocument.Parse("""
        {
          "Id": "image_conflict_root_id_a_extra_gallery",
          "OriginalLink": "https://source.example.invalid/image_conflict_root_id_a_extra_gallery",
          "Source": "parse.flyinglife.cn",
          "Title": "仅图片scope=root+A冲突",
          "Status": "解析完成",
          "Summary": "2 项素材",
          "DownloadStatus": "未下载",
          "MediaItems": [
            { "Id": "eg-i2-v", "GroupKey": "extra:gallery", "CoverGroupScope": "nonroot", "Name": "非根视频", "Url": "https://media.example.invalid/eg-i2-v.mp4", "ThumbnailUrl": "", "Type": "视频", "Quality": "1080p", "Format": "mp4" },
            { "Id": "eg-i2-i", "GroupKey": "extra:gallery", "CoverGroupScope": "root", "CoverGroupId": "A", "Name": "冲突图片", "Url": "https://media.example.invalid/eg-i2-i.jpg", "ThumbnailUrl": "https://media.example.invalid/eg-i2-i.jpg", "Type": "图片", "Quality": "原图", "Format": "jpg" }
          ]
        }
        """).RootElement.Clone());
        historyList.Add(JsonDocument.Parse("""
        {
          "Id": "video_only_missing_scope_extra_gallery",
          "OriginalLink": "https://source.example.invalid/video_only_missing_scope_extra_gallery",
          "Source": "parse.flyinglife.cn",
          "Title": "仅视频缺失标识",
          "Status": "解析完成",
          "Summary": "2 项素材",
          "DownloadStatus": "未下载",
          "MediaItems": [
            { "Id": "eg-v1-v", "GroupKey": "extra:gallery", "Name": "缺标识视频", "Url": "https://media.example.invalid/eg-v1-v.mp4", "ThumbnailUrl": "", "Type": "视频", "Quality": "1080p", "Format": "mp4" },
            { "Id": "eg-v1-i", "GroupKey": "extra:gallery", "CoverGroupScope": "nonroot", "Name": "非根图片", "Url": "https://media.example.invalid/eg-v1-i.jpg", "ThumbnailUrl": "https://media.example.invalid/eg-v1-i.jpg", "Type": "图片", "Quality": "原图", "Format": "jpg" }
          ]
        }
        """).RootElement.Clone());
        historyList.Add(JsonDocument.Parse("""
        {
          "Id": "mixed_ownership_images_extra_gallery",
          "OriginalLink": "https://source.example.invalid/mixed_ownership_images_extra_gallery",
          "Source": "parse.flyinglife.cn",
          "Title": "混合归属：nonroot+无归属图片",
          "Status": "解析完成",
          "Summary": "3 项素材",
          "DownloadStatus": "未下载",
          "MediaItems": [
            { "Id": "eg-mi1-v", "GroupKey": "extra:gallery", "CoverGroupScope": "nonroot", "Name": "非根视频", "Url": "https://media.example.invalid/eg-mi1-v.mp4", "ThumbnailUrl": "", "Type": "视频", "Quality": "1080p", "Format": "mp4" },
            { "Id": "eg-mi1-i1", "GroupKey": "extra:gallery", "CoverGroupScope": "nonroot", "Name": "非根图片", "Url": "https://media.example.invalid/eg-mi1-known.jpg", "ThumbnailUrl": "https://media.example.invalid/eg-mi1-known.jpg", "Type": "图片", "Quality": "720p", "Format": "jpg" },
            { "Id": "eg-mi1-i2", "GroupKey": "extra:gallery", "Name": "缺标识高清图", "Url": "https://media.example.invalid/eg-mi1-unknown.jpg", "ThumbnailUrl": "https://media.example.invalid/eg-mi1-unknown.jpg", "Type": "图片", "Quality": "原图", "Format": "jpg" }
          ]
        }
        """).RootElement.Clone());
        historyList.Add(JsonDocument.Parse("""
        {
          "Id": "mixed_ownership_images_nonroot_and_root_extra_gallery",
          "OriginalLink": "https://source.example.invalid/mixed_ownership_images_nonroot_and_root_extra_gallery",
          "Source": "parse.flyinglife.cn",
          "Title": "混合归属：nonroot+root图片",
          "Status": "解析完成",
          "Summary": "3 项素材",
          "DownloadStatus": "未下载",
          "MediaItems": [
            { "Id": "eg-mi2-v", "GroupKey": "extra:gallery", "CoverGroupScope": "nonroot", "Name": "非根视频", "Url": "https://media.example.invalid/eg-mi2-v.mp4", "ThumbnailUrl": "", "Type": "视频", "Quality": "1080p", "Format": "mp4" },
            { "Id": "eg-mi2-i1", "GroupKey": "extra:gallery", "CoverGroupScope": "nonroot", "Name": "非根图片", "Url": "https://media.example.invalid/eg-mi2-nr.jpg", "ThumbnailUrl": "https://media.example.invalid/eg-mi2-nr.jpg", "Type": "图片", "Quality": "720p", "Format": "jpg" },
            { "Id": "eg-mi2-i2", "GroupKey": "extra:gallery", "CoverGroupScope": "root", "Name": "根图片", "Url": "https://media.example.invalid/eg-mi2-root.jpg", "ThumbnailUrl": "https://media.example.invalid/eg-mi2-root.jpg", "Type": "图片", "Quality": "原图", "Format": "jpg" }
          ]
        }
        """).RootElement.Clone());
        historyList.Add(JsonDocument.Parse("""
        {
          "Id": "mixed_ownership_images_nonroot_and_id_extra_gallery",
          "OriginalLink": "https://source.example.invalid/mixed_ownership_images_nonroot_and_id_extra_gallery",
          "Source": "parse.flyinglife.cn",
          "Title": "混合归属：nonroot+id图片",
          "Status": "解析完成",
          "Summary": "3 项素材",
          "DownloadStatus": "未下载",
          "MediaItems": [
            { "Id": "eg-mi3-v", "GroupKey": "extra:gallery", "CoverGroupScope": "nonroot", "Name": "非根视频", "Url": "https://media.example.invalid/eg-mi3-v.mp4", "ThumbnailUrl": "", "Type": "视频", "Quality": "1080p", "Format": "mp4" },
            { "Id": "eg-mi3-i1", "GroupKey": "extra:gallery", "CoverGroupScope": "nonroot", "Name": "非根图片", "Url": "https://media.example.invalid/eg-mi3-nr.jpg", "ThumbnailUrl": "https://media.example.invalid/eg-mi3-nr.jpg", "Type": "图片", "Quality": "720p", "Format": "jpg" },
            { "Id": "eg-mi3-i2", "GroupKey": "extra:gallery", "CoverGroupScope": "id", "CoverGroupId": "X", "Name": "显式ID图片", "Url": "https://media.example.invalid/eg-mi3-id.jpg", "ThumbnailUrl": "https://media.example.invalid/eg-mi3-id.jpg", "Type": "图片", "Quality": "原图", "Format": "jpg" }
          ]
        }
        """).RootElement.Clone());
        historyList.Add(JsonDocument.Parse("""
        {
          "Id": "mixed_ownership_video_variants_extra_gallery",
          "OriginalLink": "https://source.example.invalid/mixed_ownership_video_variants_extra_gallery",
          "Source": "parse.flyinglife.cn",
          "Title": "混合归属：nonroot+无归属视频变体",
          "Status": "解析完成",
          "Summary": "3 项素材",
          "DownloadStatus": "未下载",
          "MediaItems": [
            { "Id": "eg-mv-1", "GroupKey": "extra:gallery", "CoverGroupScope": "nonroot", "Name": "非根视频", "Url": "https://media.example.invalid/eg-mv-1.mp4", "ThumbnailUrl": "", "Type": "视频", "Quality": "1080p", "Format": "mp4" },
            { "Id": "eg-mv-2", "GroupKey": "extra:gallery", "Name": "缺标识视频", "Url": "https://media.example.invalid/eg-mv-2.mp4", "ThumbnailUrl": "", "Type": "视频", "Quality": "720p", "Format": "mp4" },
            { "Id": "eg-mv-i", "GroupKey": "extra:gallery", "CoverGroupScope": "nonroot", "Name": "非根图片", "Url": "https://media.example.invalid/eg-mv-i.jpg", "ThumbnailUrl": "https://media.example.invalid/eg-mv-i.jpg", "Type": "图片", "Quality": "原图", "Format": "jpg" }
          ]
        }
        """).RootElement.Clone());
        historyList.Add(JsonDocument.Parse("""
        {
          "Id": "incompatible_nonroot_video_root_image_extra_gallery",
          "OriginalLink": "https://source.example.invalid/incompatible_nonroot_video_root_image_extra_gallery",
          "Source": "parse.flyinglife.cn",
          "Title": "不相容归属：nonroot视频+root图片",
          "Status": "解析完成",
          "Summary": "2 项素材",
          "DownloadStatus": "未下载",
          "MediaItems": [
            { "Id": "eg-inc-v", "GroupKey": "extra:gallery", "CoverGroupScope": "nonroot", "Name": "非根视频", "Url": "https://media.example.invalid/eg-inc-v.mp4", "ThumbnailUrl": "", "Type": "视频", "Quality": "1080p", "Format": "mp4" },
            { "Id": "eg-inc-i", "GroupKey": "extra:gallery", "CoverGroupScope": "root", "Name": "根图片", "Url": "https://media.example.invalid/eg-inc-i.jpg", "ThumbnailUrl": "https://media.example.invalid/eg-inc-i.jpg", "Type": "图片", "Quality": "原图", "Format": "jpg" }
          ]
        }
        """).RootElement.Clone());
        historyList.Add(JsonDocument.Parse("""
        {
          "Id": "incompatible_root_video_nonroot_image_extra_gallery",
          "OriginalLink": "https://source.example.invalid/incompatible_root_video_nonroot_image_extra_gallery",
          "Source": "parse.flyinglife.cn",
          "Title": "不相容归属：root视频+nonroot图片",
          "Status": "解析完成",
          "Summary": "2 项素材",
          "DownloadStatus": "未下载",
          "MediaItems": [
            { "Id": "eg-incr-v", "GroupKey": "extra:gallery", "CoverGroupScope": "root", "Name": "根视频", "Url": "https://media.example.invalid/eg-incr-v.mp4", "ThumbnailUrl": "", "Type": "视频", "Quality": "1080p", "Format": "mp4" },
            { "Id": "eg-incr-i", "GroupKey": "extra:gallery", "CoverGroupScope": "nonroot", "Name": "非根图片", "Url": "https://media.example.invalid/eg-incr-i.jpg", "ThumbnailUrl": "https://media.example.invalid/eg-incr-i.jpg", "Type": "图片", "Quality": "原图", "Format": "jpg" }
          ]
        }
        """).RootElement.Clone());
        historyList.Add(JsonDocument.Parse("""
        {
          "Id": "extra_gallery_existing_cover_with_unknown_image",
          "OriginalLink": "https://source.example.invalid/extra_gallery_existing_cover_with_unknown_image",
          "Source": "parse.flyinglife.cn",
          "Title": "已有有效封面不被未知图片影响",
          "Status": "解析完成",
          "Summary": "2 项素材",
          "DownloadStatus": "未下载",
          "MediaItems": [
            { "Id": "eg-keep-v", "GroupKey": "extra:gallery", "CoverGroupScope": "nonroot", "Name": "已有封面视频", "Url": "https://media.example.invalid/eg-keep-v.mp4", "ThumbnailUrl": "https://media.example.invalid/eg-keep-existing.jpg", "Type": "视频", "Quality": "1080p", "Format": "mp4" },
            { "Id": "eg-keep-i", "GroupKey": "extra:gallery", "Name": "缺标识图片", "Url": "https://media.example.invalid/eg-keep-other.jpg", "ThumbnailUrl": "https://media.example.invalid/eg-keep-other.jpg", "Type": "图片", "Quality": "原图", "Format": "jpg" }
          ]
        }
        """).RootElement.Clone());
        historyList.Add(JsonDocument.Parse("""
        {
          "Id": "valid_nonroot_with_unrelated_unknown_image",
          "OriginalLink": "https://source.example.invalid/valid_nonroot_with_unrelated_unknown_image",
          "Source": "parse.flyinglife.cn",
          "Title": "无关未知图片不破坏明确同组nonroot",
          "Status": "解析完成",
          "Summary": "3 项素材",
          "DownloadStatus": "未下载",
          "MediaItems": [
            { "Id": "eg-ok-v", "GroupKey": "extra:gallery", "CoverGroupScope": "nonroot", "Name": "非根视频", "Url": "https://media.example.invalid/eg-ok-v.mp4", "ThumbnailUrl": "", "Type": "视频", "Quality": "1080p", "Format": "mp4" },
            { "Id": "eg-ok-i", "GroupKey": "extra:gallery", "CoverGroupScope": "nonroot", "Name": "非根图片", "Url": "https://media.example.invalid/eg-ok-i.jpg", "ThumbnailUrl": "https://media.example.invalid/eg-ok-i.jpg", "Type": "图片", "Quality": "原图", "Format": "jpg" },
            { "Id": "eg-ok-unk", "GroupKey": "legacy:0", "Name": "无关未知图", "Url": "https://media.example.invalid/eg-ok-unk.jpg", "ThumbnailUrl": "https://media.example.invalid/eg-ok-unk.jpg", "Type": "图片", "Quality": "4K", "Format": "jpg" }
          ]
        }
        """).RootElement.Clone());
        rootObj["History"] = JsonSerializer.SerializeToElement(historyList);
        await File.WriteAllTextAsync(store.HistoryPath, JsonSerializer.Serialize(rootObj, ReportJsonOptions));

        // 进程一报告：记录真实分组、封面与自动下载目标（仅针对本次 Parse 后经 CreateSnapshot 保存的条目）。
        var entryReports = snapshot.History.Select(entry => BuildEntryReport(entry, downloadDir)).ToList();
        var report = new PhaseReport("save", Environment.ProcessId, DateTimeOffset.Now, store.HistoryPath, entryReports);
        Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
        await File.WriteAllTextAsync(reportPath, JsonSerializer.Serialize(report, ReportJsonOptions));

        PrintReport(report);
        Console.WriteLine($"PASS save phase: entries={entryReports.Count} history={store.HistoryPath}");
        return 0;
    }

    private static async Task<int> RunLoadPhaseAsync(ParserLocalStore store, string downloadDir, string saveReportPath, string loadReportPath)
    {
        PhaseReport saveReport = JsonSerializer.Deserialize<PhaseReport>(await File.ReadAllTextAsync(saveReportPath))
            ?? throw new InvalidOperationException("无法读取进程一报告。");

        ParserLocalData loaded = await store.LoadAsync();
        if (loaded.Options.DownloadMode != "automatic")
            throw new InvalidOperationException($"重载后 DownloadMode 异常: {loaded.Options.DownloadMode}");

        var entryReports = loaded.History.Select(entry => BuildEntryReport(entry, downloadDir)).ToList();
        var loadReport = new PhaseReport("load", Environment.ProcessId, DateTimeOffset.Now, store.HistoryPath, entryReports);
        Directory.CreateDirectory(Path.GetDirectoryName(loadReportPath)!);
        await File.WriteAllTextAsync(loadReportPath, JsonSerializer.Serialize(loadReport, ReportJsonOptions));

        PrintReport(loadReport);

        // 1) 所有进程一保存的新条目，重开前后分组键、封面、视频/图片/总目标数及每个下载目标必须逐项完全一致。
        var loadedById = entryReports.ToDictionary(e => e.EntryId, StringComparer.Ordinal);
        foreach (EntryReport before in saveReport.Entries)
        {
            if (!loadedById.TryGetValue(before.EntryId, out EntryReport? after))
                throw new InvalidOperationException($"重开后缺失条目: {before.EntryId}");
            AssertEqual(before.VideoTargetCount, after.VideoTargetCount, $"{before.EntryId} VideoTargetCount");
            AssertEqual(before.ImageTargetCount, after.ImageTargetCount, $"{before.EntryId} ImageTargetCount");
            AssertEqual(before.TotalTargetCount, after.TotalTargetCount, $"{before.EntryId} TotalTargetCount");
            AssertEqual(before.Groups.Count, after.Groups.Count, $"{before.EntryId} Groups.Count");
            for (int i = 0; i < before.Groups.Count; i++)
            {
                GroupReport g1 = before.Groups[i];
                GroupReport g2 = after.Groups[i];
                AssertEqual(g1.ResultGroupKey, g2.ResultGroupKey, $"{before.EntryId}[{i}] ResultGroupKey");
                AssertEqual(g1.ThumbnailUrl, g2.ThumbnailUrl, $"{before.EntryId}({g1.ResultGroupKey}) ThumbnailUrl");
                AssertEqual(g1.SelectedVariantUrl, g2.SelectedVariantUrl, $"{before.EntryId}({g1.ResultGroupKey}) SelectedVariantUrl");
                AssertEqual(g1.DownloadTargetUrl, g2.DownloadTargetUrl, $"{before.EntryId}({g1.ResultGroupKey}) DownloadTargetUrl");
                AssertEqual(g1.CoverGroupScope ?? "<null>", g2.CoverGroupScope ?? "<null>", $"{before.EntryId}({g1.ResultGroupKey}) CoverGroupScope");
                AssertEqual(g1.CoverGroupId ?? "<null>", g2.CoverGroupId ?? "<null>", $"{before.EntryId}({g1.ResultGroupKey}) CoverGroupId");
            }
        }

        // 2) 针对任务 5 大必测场景及补充负例逐条显式断言。
        AssertCover(loadedById["disjoint_explicit_ab"], "视频:videos:0", "");
        AssertCover(loadedById["disjoint_explicit_ab"], "图片:images:0", "https://media.example.invalid/disjoint-b.jpg");
        AssertCover(loadedById["disjoint_explicit_ab__cleared_thumb"], "视频:videos:0", "");
        AssertCover(loadedById["disjoint_explicit_ab__cleared_thumb"], "图片:images:0", "https://media.example.invalid/disjoint-b.jpg");

        AssertCover(loadedById["own_group_invalid_adj_valid"], "视频:videos:0", "");
        AssertCover(loadedById["own_group_invalid_adj_valid__cleared_thumb"], "视频:videos:0", "");

        AssertCover(loadedById["no_id_root_same_group"], "视频:videos:0", "https://media.example.invalid/cover-hd.jpg");
        AssertCover(loadedById["no_id_root_same_group__cleared_thumb"], "视频:videos:0", "https://media.example.invalid/cover-hd.jpg");

        AssertCover(loadedById["same_name_multi_quality"], "视频:videos:same-name", "https://media.example.invalid/sn-hd.jpg");
        AssertCover(loadedById["same_name_multi_quality__cleared_thumb"], "视频:videos:same-name", "https://media.example.invalid/sn-hd.jpg");

        AssertCover(loadedById["existing_cover_keep"], "视频:videos:0", "https://media.example.invalid/keep-existing.jpg");
        AssertCover(loadedById["extra_same_group"], "视频:extra:gallery", "https://media.example.invalid/ext-i.jpg");
        AssertCover(loadedById["extra_same_group__cleared_thumb"], "视频:extra:gallery", "https://media.example.invalid/ext-i.jpg");

        EntryReport mixedRootExtra = loadedById["mixed_new_root_and_extra__cleared_thumb"];
        AssertCover(mixedRootExtra, "视频:videos:0", "https://media.example.invalid/mix-root-i.jpg");
        AssertCover(mixedRootExtra, "视频:extra:gallery", "https://media.example.invalid/mix-ext-i.jpg");
        AssertEqual(2, mixedRootExtra.VideoTargetCount, "mixed_new_root_and_extra__cleared_thumb VideoTargetCount");
        AssertEqual(2, mixedRootExtra.ImageTargetCount, "mixed_new_root_and_extra__cleared_thumb ImageTargetCount");
        AssertEqual(4, mixedRootExtra.TotalTargetCount, "mixed_new_root_and_extra__cleared_thumb TotalTargetCount");

        // A 组无效图片为不同 .webm URL（未被去重），B 图有效：两条图片项均保留，A 视频仍为空封面。
        foreach (string webmId in new[] { "own_group_invalid_webm_distinct_url", "own_group_invalid_webm_distinct_url__cleared_thumb" })
        {
            ParserHistoryEntry rawWebm = loaded.History.Single(h => h.Id == webmId);
            ParserMediaItem[] webmImages = rawWebm.MediaItems.Where(item => item.Type == "图片").ToArray();
            AssertEqual(2, webmImages.Length, $"{webmId} RawImageCount(not deduplicated)");
            if (!webmImages.Any(item => item.Url.EndsWith("inv-webm-a-clip.webm", StringComparison.Ordinal) && item.CoverGroupId == "A"))
                throw new InvalidOperationException($"{webmId} 缺少未去重的 A 组 .webm 图片项。");
            EntryReport webmReport = loadedById[webmId];
            AssertEqual(1, webmReport.VideoTargetCount, $"{webmId} VideoTargetCount");
            AssertEqual(2, webmReport.ImageTargetCount, $"{webmId} ImageTargetCount");
            AssertEqual(3, webmReport.TotalTargetCount, $"{webmId} TotalTargetCount");
            AssertCover(webmReport, "视频:videos:0", "");
            AssertCover(webmReport, "图片:images:1", "https://media.example.invalid/inv-webm-b.jpg");
        }

        AssertCover(loadedById["legacy_indexed_no_scope"], "视频:videos:0", "");
        AssertCover(loadedById["legacy_indexed_no_scope"], "图片:images:0", "https://media.example.invalid/old-i0.jpg");
        AssertEqual(1, loadedById["legacy_indexed_no_scope"].VideoTargetCount, "legacy_indexed_no_scope VideoTargetCount");
        AssertEqual(1, loadedById["legacy_indexed_no_scope"].ImageTargetCount, "legacy_indexed_no_scope ImageTargetCount");
        AssertEqual(2, loadedById["legacy_indexed_no_scope"].TotalTargetCount, "legacy_indexed_no_scope TotalTargetCount");
        ParserHistoryEntry rawLegacyEntry = loaded.History.Single(h => h.Id == "legacy_indexed_no_scope");
        if (rawLegacyEntry.MediaItems.Any(item => item.CoverGroupScope is not null || item.CoverGroupId is not null))
            throw new InvalidOperationException("旧记录重载后被错误写入了 CoverGroupScope/CoverGroupId。");

        AssertCover(loadedById["legacy_named_no_scope"], "视频:videos:A", "");
        AssertCover(loadedById["legacy_named_no_scope"], "图片:images:A", "https://media.example.invalid/old-ia.jpg");
        AssertEqual(1, loadedById["legacy_named_no_scope"].VideoTargetCount, "legacy_named_no_scope VideoTargetCount");
        AssertEqual(2, loadedById["legacy_named_no_scope"].TotalTargetCount, "legacy_named_no_scope TotalTargetCount");
        AssertCover(loadedById["corrupt_scope_conflict"], "视频:videos:0", "");
        AssertEqual(1, loadedById["corrupt_scope_conflict"].VideoTargetCount, "corrupt_scope_conflict VideoTargetCount");
        AssertEqual(2, loadedById["corrupt_scope_conflict"].TotalTargetCount, "corrupt_scope_conflict TotalTargetCount");

        // 返工回归：相同 extra:gallery 键下归属不明/冲突/仅图缺标识/混合归属/不相容归属一律不借图；已有有效封面与无关未知图不破坏正常项。
        string[] blockedExtraCases =
        {
            "legacy_extra_gallery_both_missing",
            "conflict_root_id_a_same_extra_key",
            "conflict_root_id_a_missing_image_same_extra_key",
            "image_only_missing_scope_extra_gallery",
            "image_conflict_root_id_a_extra_gallery",
            "video_only_missing_scope_extra_gallery",
            "mixed_ownership_images_extra_gallery",
            "mixed_ownership_images_nonroot_and_root_extra_gallery",
            "mixed_ownership_images_nonroot_and_id_extra_gallery",
            "mixed_ownership_video_variants_extra_gallery",
            "incompatible_nonroot_video_root_image_extra_gallery",
            "incompatible_root_video_nonroot_image_extra_gallery"
        };
        foreach (string caseId in blockedExtraCases)
        {
            EntryReport rep = loadedById[caseId];
            AssertCover(rep, "视频:extra:gallery", "");
            AssertEqual(1, rep.VideoTargetCount, $"{caseId} VideoTargetCount");
            AssertEqual(1, rep.ImageTargetCount, $"{caseId} ImageTargetCount");
            AssertEqual(2, rep.TotalTargetCount, $"{caseId} TotalTargetCount");
        }
        AssertCover(loadedById["legacy_extra_gallery_both_missing"], "图片:extra:gallery", "https://media.example.invalid/eg-old-i.jpg");
        AssertCover(loadedById["conflict_root_id_a_same_extra_key"], "图片:extra:gallery", "https://media.example.invalid/eg-c1-i.jpg");
        AssertCover(loadedById["image_only_missing_scope_extra_gallery"], "图片:extra:gallery", "https://media.example.invalid/eg-i1-i.jpg");
        AssertCover(loadedById["extra_gallery_existing_cover_with_unknown_image"], "视频:extra:gallery", "https://media.example.invalid/eg-keep-existing.jpg");
        AssertCover(loadedById["valid_nonroot_with_unrelated_unknown_image"], "视频:extra:gallery", "https://media.example.invalid/eg-ok-i.jpg");
        AssertEqual(1, loadedById["valid_nonroot_with_unrelated_unknown_image"].VideoTargetCount, "valid_nonroot_with_unrelated_unknown_image VideoTargetCount");
        AssertEqual(2, loadedById["valid_nonroot_with_unrelated_unknown_image"].ImageTargetCount, "valid_nonroot_with_unrelated_unknown_image ImageTargetCount");
        AssertEqual(3, loadedById["valid_nonroot_with_unrelated_unknown_image"].TotalTargetCount, "valid_nonroot_with_unrelated_unknown_image TotalTargetCount");

        EntryReport collision = loadedById["id_prefix_collision"];
        EntryReport collisionCleared = loadedById["id_prefix_collision__cleared_thumb"];
        foreach (EntryReport col in new[] { collision, collisionCleared })
        {
            AssertEqual(2, col.VideoTargetCount, $"{col.EntryId} VideoTargetCount");
            AssertEqual(1, col.ImageTargetCount, $"{col.EntryId} ImageTargetCount");
            AssertEqual(3, col.TotalTargetCount, $"{col.EntryId} TotalTargetCount");
            AssertCover(col, "视频:videos:0", "https://media.example.invalid/col-img-a.jpg");
            AssertCover(col, "视频:videos:id:a", "");
            AssertCover(col, "图片:images:0", "https://media.example.invalid/col-img-a.jpg");
        }

        // 验证磁盘上的 history.json 未被 LoadAsync 改写，旧记录依然不带 CoverGroupScope/CoverGroupId。
        string diskAfterLoad = await File.ReadAllTextAsync(store.HistoryPath);
        using JsonDocument diskDoc = JsonDocument.Parse(diskAfterLoad);
        foreach (string legacyId in new[] { "legacy_indexed_no_scope", "legacy_named_no_scope", "legacy_extra_gallery_both_missing" })
        {
            JsonElement legacyDiskItem = diskDoc.RootElement.GetProperty("History").EnumerateArray()
                .Single(e => e.GetProperty("Id").GetString() == legacyId);
            foreach (JsonElement mediaEl in legacyDiskItem.GetProperty("MediaItems").EnumerateArray())
            {
                if (mediaEl.TryGetProperty("CoverGroupScope", out _) || mediaEl.TryGetProperty("CoverGroupId", out _))
                    throw new InvalidOperationException($"旧记录 {legacyId} 在磁盘上被凭空补写了归属字段。");
            }
        }

        // 3) 真实 ParserDownloadManager.Enqueue 隔离入队计数核验（离线拒网 Handler，零外网下载、完成数必须为 0）。
        int totalTargetsAllEntries = await VerifyIsolatedEnqueueCountsAsync(loaded.History, downloadDir);

        Console.WriteLine($"PASS load phase: verified={saveReport.Entries.Count} roundtrip + legacy + conflict + extra_gallery + webm + enqueue({totalTargetsAllEntries}, completed=0); history={store.HistoryPath}");
        return 0;
    }

    private static async Task<int> VerifyIsolatedEnqueueCountsAsync(List<ParserHistoryEntry> history, string downloadDir)
    {
        string partialsDir = Path.Combine(AppPaths.TestRoot, "partials");
        EnsureWithinTestRoot(partialsDir);
        var offlineHandler = new OfflineBlockHandler();
        using var httpClient = new HttpClient(offlineHandler);
        using var manager = new ParserDownloadManager(partialsDir, httpClient);

        var sync = new object();
        var pendingJobs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int queuedEvents = 0;
        int completedEvents = 0;
        int cancelledEvents = 0;
        int failedEvents = 0;

        manager.Changed += (_, args) =>
        {
            string jobKey = args.EntryId + "|" + args.ItemId;
            lock (sync)
            {
                if (args.Status == ParserDownloadStatus.Queued) queuedEvents++;
                else if (args.Status == ParserDownloadStatus.Completed) completedEvents++;
                else if (args.Status == ParserDownloadStatus.Cancelled) cancelledEvents++;
                else if (args.Status == ParserDownloadStatus.Failed) failedEvents++;

                if (args.Status is ParserDownloadStatus.Completed or ParserDownloadStatus.Cancelled or ParserDownloadStatus.Failed)
                {
                    pendingJobs.Remove(jobKey);
                    if (pendingJobs.Count == 0) allDone.TrySetResult(true);
                }
            }
        };

        int enqueuedTotal = 0;
        foreach (ParserHistoryEntry entry in history)
        {
            List<ParserResultGroup> groups = AssetParserQueueCoordinator.BuildResultGroups(entry);
            foreach (ParserResultGroup group in groups) group.IsSelected = true;
            ParserMediaItem[] targets = groups.Select(group => group.SelectedVariant).ToArray();
            int entryQueued = 0;
            foreach (ParserMediaItem item in targets)
            {
                ParserDownloadRequest req = AssetParserQueueCoordinator.CreateDownloadRequest(entry, item, downloadDir);
                string jobKey = req.EntryId + "|" + req.ItemId;
                lock (sync) pendingJobs.Add(jobKey);
                if (!manager.Enqueue(req))
                    throw new InvalidOperationException($"真实入队失败: entry={entry.Id} item={item.Id}");
                entryQueued++;
                enqueuedTotal++;
                manager.Cancel(req.EntryId, req.ItemId);
            }
            AssertEqual(groups.Count, entryQueued, $"EnqueueCount({entry.Id})");
            Console.WriteLine($"ENQUEUE entry={entry.Id} groups={groups.Count} enqueued={entryQueued} videos={targets.Count(t => t.Type == "视频")} images={targets.Count(t => t.Type == "图片")}");
        }

        if (enqueuedTotal > 0)
        {
            Task finished = await Task.WhenAny(allDone.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            if (finished != allDone.Task)
                throw new TimeoutException("隔离入队任务取消等待超时。");
        }

        AssertEqual(enqueuedTotal, queuedEvents, "QueuedEventCount");
        AssertEqual(0, completedEvents, "CompletedEventCount(must be 0 offline)");
        Console.WriteLine($"ENQUEUE_SUMMARY totalEnqueued={enqueuedTotal} queuedEvents={queuedEvents} cancelledEvents={cancelledEvents} failedEvents={failedEvents} completedEvents={completedEvents} blockedNetworkAttempts={offlineHandler.BlockedAttempts}");
        return enqueuedTotal;
    }

    private sealed class OfflineBlockHandler : HttpMessageHandler
    {
        private int _blockedAttempts;
        public int BlockedAttempts => Volatile.Read(ref _blockedAttempts);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _blockedAttempts);
            return Task.FromException<HttpResponseMessage>(new OperationCanceledException("离线隔离测试禁止发起外网下载。"));
        }
    }

    private static ParserHistoryEntry CreateEntryFromParse(string id, ParserParseResult parsed) => new()
    {
        Id = id,
        OriginalLink = $"https://source.example.invalid/{id}",
        Title = parsed.Title,
        Text = parsed.Text,
        Status = parsed.IsEmpty ? "结果为空" : "解析完成",
        Summary = parsed.Summary,
        DownloadStatus = "未下载",
        MediaItems = parsed.MediaItems
    };

    private static EntryReport BuildEntryReport(ParserHistoryEntry entry, string downloadDir)
    {
        List<ParserResultGroup> groups = AssetParserQueueCoordinator.BuildResultGroups(entry);
        // 复现 AssetParserPage.ApplyDownloadMode 自动下载目标生成（仅构建请求，绝不发起下载）。
        foreach (ParserResultGroup group in groups) group.IsSelected = true;
        ParserMediaItem[] autoTargets = groups.Select(group => group.SelectedVariant).ToArray();
        ParserDownloadRequest[] requests = autoTargets
            .Select(item => AssetParserQueueCoordinator.CreateDownloadRequest(entry, item, downloadDir))
            .ToArray();
        var requestByItemId = requests.ToDictionary(r => r.ItemId, StringComparer.Ordinal);

        var groupReports = groups.Select(group =>
        {
            ParserMediaItem selected = group.SelectedVariant;
            ParserDownloadRequest req = requestByItemId[selected.Id];
            return new GroupReport(
                ResultGroupKey: ParserResponseAdapter.GetResultGroupKey(selected),
                GroupKey: selected.GroupKey,
                Type: group.Type,
                VariantCount: group.Variants.Count,
                CoverGroupScope: selected.CoverGroupScope,
                CoverGroupId: selected.CoverGroupId,
                ThumbnailUrl: group.ThumbnailUrl,
                SelectedVariantId: selected.Id,
                SelectedVariantUrl: selected.Url,
                DownloadTargetItemId: req.ItemId,
                DownloadTargetUrl: req.Url
            );
        }).ToList();

        int videoTargets = autoTargets.Count(item => item.Type == "视频");
        int imageTargets = autoTargets.Count(item => item.Type == "图片");
        return new EntryReport(entry.Id, videoTargets, imageTargets, autoTargets.Length, groupReports);
    }

    private static void PrintReport(PhaseReport report)
    {
        foreach (EntryReport entry in report.Entries)
        {
            Console.WriteLine($"ENTRY {report.Phase} id={entry.EntryId} videoTargets={entry.VideoTargetCount} imageTargets={entry.ImageTargetCount} totalTargets={entry.TotalTargetCount}");
            foreach (GroupReport g in entry.Groups)
            {
                Console.WriteLine($"  GROUP key={g.ResultGroupKey} groupKey={g.GroupKey} type={g.Type} variants={g.VariantCount} scope={g.CoverGroupScope ?? "<null>"} coverId={g.CoverGroupId ?? "<null>"} thumb={(string.IsNullOrEmpty(g.ThumbnailUrl) ? "<empty>" : g.ThumbnailUrl)} targetId={g.DownloadTargetItemId} targetUrl={g.DownloadTargetUrl}");
            }
        }
    }

    private static void AssertCover(EntryReport entry, string groupKey, string expectedThumb)
    {
        GroupReport g = entry.Groups.Single(x => x.ResultGroupKey == groupKey);
        AssertEqual(expectedThumb, g.ThumbnailUrl, $"{entry.EntryId}({groupKey}) ThumbnailUrl");
    }

    private static void AssertEqual<T>(T expected, T actual, string label)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"断言失败 [{label}]: expected=<{expected}> actual=<{actual}>");
    }

    private static void EnsureWithinTestRoot(string path)
    {
        if (!AppPaths.IsPathWithinTestRoot(path))
            throw new InvalidOperationException($"路径未隔离在 TEST_ROOT 内: {path} (root={AppPaths.TestRoot})");
    }

    private sealed record PhaseReport(string Phase, int ProcessId, DateTimeOffset Timestamp, string HistoryPath, List<EntryReport> Entries);
    private sealed record EntryReport(string EntryId, int VideoTargetCount, int ImageTargetCount, int TotalTargetCount, List<GroupReport> Groups);
    private sealed record GroupReport(
        string ResultGroupKey,
        string GroupKey,
        string Type,
        int VariantCount,
        string? CoverGroupScope,
        string? CoverGroupId,
        string ThumbnailUrl,
        string SelectedVariantId,
        string SelectedVariantUrl,
        string DownloadTargetItemId,
        string DownloadTargetUrl);
}
