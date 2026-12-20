#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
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
            data.History.Add(CreateEntryFromParse("extra_same_group", ParserResponseAdapter.Parse(extraDoc.RootElement)));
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
        JsonElement legacyDiskItem = diskDoc.RootElement.GetProperty("History").EnumerateArray()
            .Single(e => e.GetProperty("Id").GetString() == "legacy_indexed_no_scope");
        foreach (JsonElement mediaEl in legacyDiskItem.GetProperty("MediaItems").EnumerateArray())
        {
            if (mediaEl.TryGetProperty("CoverGroupScope", out _) || mediaEl.TryGetProperty("CoverGroupId", out _))
                throw new InvalidOperationException("旧记录在磁盘上被凭空补写了归属字段。");
        }

        Console.WriteLine($"PASS load phase: verified={saveReport.Entries.Count} roundtrip + legacy + conflict; history={store.HistoryPath}");
        return 0;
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
