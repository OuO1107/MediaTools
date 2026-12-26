#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using MediaTools.Services.AssetParser;
using MediaTools.WinUI.Pages;
using MediaTools.WinUI.Settings;

internal static class Batch1RestSelfTest
{
    private static int _passed;

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + message);
        _passed++;
    }

    private static void ExpectThrows<TException>(Action action, string message) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            _passed++;
            return;
        }
        throw new InvalidOperationException($"FAIL (expected {typeof(TException).Name}): " + message);
    }

    private static int Main(string[] args)
    {
        string repoRoot = args.Length > 0 && Directory.Exists(args[0]) ? Path.GetFullPath(args[0]) : FindRepoRoot();
        string tempRoot = Path.Combine(Path.GetTempPath(), "mt-batch1-selftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            TestPrivatePathsCleaned(repoRoot);
            TestMissingToolsLogic(repoRoot, tempRoot);
            TestConfigHomeMigration(tempRoot);
            TestConfigBackupRoundTripAndRollback(tempRoot);
            TestLegacyImportAndBadFiles(tempRoot);
            TestSettingsServiceReload(tempRoot);
            Console.WriteLine($"BATCH1_REST_SELFTEST_OK ({_passed} assertions PASS)");
            return 0;
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); }
            catch { }
        }
    }

    private static void TestPrivatePathsCleaned(string repoRoot)
    {
        string[] checkFiles =
        {
            @"winui\src\MediaTools.Services\Resolve\JianyingDecryptNative.cs",
            @"tools\icon-preview\Program.cs",
            @"tools\perf1216\ingest\Program.cs",
            @"tools\perf1216\run_final_regressions.py",
            @"winui\src\MediaTools.WinUI\App.xaml.cs",
            @"winui\src\MediaTools.WinUI\Pages\LutSplitPage.Studio.cs"
        };
        foreach (string rel in checkFiles)
        {
            string text = File.ReadAllText(Path.Combine(repoRoot, rel));
            Check(!text.Contains("HRSoftstore", StringComparison.OrdinalIgnoreCase), $"无 HRSoftstore 残留：{rel}");
            Check(!text.Contains(@"C:\Program Files\dotnet", StringComparison.OrdinalIgnoreCase), $"无写死 dotnet 绝对路径：{rel}");
            Check(!text.Contains(@"C:\Windows\Fonts\msyh.ttc", StringComparison.OrdinalIgnoreCase), $"无写死字体绝对路径：{rel}");
            Check(!text.Contains("[LOCAL_PATH]", StringComparison.Ordinal), $"无旧占位符路径：{rel}");
        }
        string props = File.ReadAllText(Path.Combine(repoRoot, @"winui\Directory.Build.props"));
        Check(props.Contains("<VersionPrefix>1.0.123</VersionPrefix>", StringComparison.Ordinal), "版本号为 1.0.123");
    }

    private static void TestMissingToolsLogic(string repoRoot, string tempRoot)
    {
        var emptySettings = new WinUiSettings();
        emptySettings.Normalize();
        IReadOnlyList<MissingToolInfo> allMissing = MediaToolStatus.GetMissingTools(emptySettings, allowHostProbe: false);
        Check(allMissing.Count == 6, "禁用宿主探测时 6 个外部工具全部识别为缺失");
        string summary = MediaToolStatus.FormatHomeSummary(allMissing);
        Check(summary.Contains("ffmpeg", StringComparison.Ordinal)
            && summary.Contains("ffprobe", StringComparison.Ordinal)
            && summary.Contains("方向识别模型", StringComparison.Ordinal)
            && summary.Contains("MPV", StringComparison.Ordinal)
            && summary.Contains("ONNX 推理库", StringComparison.Ordinal)
            && summary.Contains("parse-video", StringComparison.Ordinal),
            "首页红字摘要列出所有缺失工具名");
        Check(allMissing.All(t => !string.IsNullOrWhiteSpace(t.Impact)), "每个缺失工具均包含功能影响说明");

        // 无效记录路径应标记 HasInvalidRecordedPath
        string missingFile = Path.Combine(tempRoot, "no-such-ffmpeg.exe");
        emptySettings.Tools.FfmpegPath = missingFile;
        IReadOnlyList<MissingToolInfo> withInvalid = MediaToolStatus.GetMissingTools(emptySettings, allowHostProbe: false);
        MissingToolInfo ffmpegMissing = withInvalid.Single(t => t.Id == "ffmpeg");
        Check(ffmpegMissing.HasInvalidRecordedPath && ffmpegMissing.RecordedPath == missingFile, "失效的工具路径被正确标出");

        // 存在的工具应不再报缺失
        string existingFfmpeg = Path.Combine(tempRoot, "ffmpeg.exe");
        File.WriteAllText(existingFfmpeg, "stub");
        emptySettings.Tools.FfmpegPath = existingFfmpeg;
        IReadOnlyList<MissingToolInfo> partial = MediaToolStatus.GetMissingTools(emptySettings, allowHostProbe: false);
        Check(partial.Count == 5 && partial.All(t => t.Id != "ffmpeg"), "本地已存在工具不报缺失");

        // 源码静态核对：首页红字弹窗 + 跳转设置页；MediaToolPrompt 无自动/直连下载
        string homeXaml = File.ReadAllText(Path.Combine(repoRoot, @"winui\src\MediaTools.WinUI\Pages\HomePage.xaml"));
        Check(homeXaml.Contains("x:Name=\"MissingToolsBanner\"", StringComparison.Ordinal)
            && homeXaml.Contains("StudioErrorBrush", StringComparison.Ordinal), "HomePage.xaml 含红字缺失工具横幅");
        string homeCs = File.ReadAllText(Path.Combine(repoRoot, @"winui\src\MediaTools.WinUI\Pages\HomePage.xaml.cs"));
        Check(homeCs.Contains("OnMissingToolsClick", StringComparison.Ordinal)
            && homeCs.Contains("前往设置下载", StringComparison.Ordinal)
            && homeCs.Contains("NavigateTo(\"settings\", \"tools\")", StringComparison.Ordinal), "首页红字点击弹框并跳转设置工具区");
        string promptCs = File.ReadAllText(Path.Combine(repoRoot, @"winui\src\MediaTools.WinUI\Pages\MediaToolPrompt.cs"));
        Check(!promptCs.Contains("DownloadToolAsync", StringComparison.Ordinal)
            && promptCs.Contains("前往设置下载", StringComparison.Ordinal), "MediaToolPrompt 不再弹窗内直连下载，只跳转设置页");
        string appCs = File.ReadAllText(Path.Combine(repoRoot, @"winui\src\MediaTools.WinUI\App.xaml.cs"));
        Check(appCs.Contains("MediaTools.Core.AppPaths.AppFolder", StringComparison.Ordinal)
            && appCs.Contains("ConfigHomeMigration.Consolidate", StringComparison.Ordinal), "App.xaml.cs 收拢配置家到 AppPaths.AppFolder");
    }

    private static void TestConfigHomeMigration(string tempRoot)
    {
        // Case A: 目标空 + 旧 WinUI 目录有 settings.json 和 bosskey.json
        string targetA = Path.Combine(tempRoot, "migA-target");
        string legacyA = Path.Combine(tempRoot, "migA-legacy");
        Directory.CreateDirectory(legacyA);
        string winUiJson = JsonSerializer.Serialize(new WinUiSettings { ThemeMode = "Dark" });
        string bossJson = "{\"Version\":4,\"Modifiers\":3,\"Key\":72,\"Bindings\":[],\"TargetWindows\":[],\"Options\":{\"RestoreOnExit\":true,\"HideSelf\":false,\"HideTray\":true,\"MatchByProcessName\":true},\"Presets\":[],\"SelectedPresetId\":\"\"}";
        File.WriteAllText(Path.Combine(legacyA, "settings.json"), winUiJson);
        File.WriteAllText(Path.Combine(legacyA, "bosskey.json"), bossJson);
        string? noticeA = ConfigHomeMigration.Consolidate(targetA, legacyA);
        Check(!string.IsNullOrWhiteSpace(noticeA), "空目标目录迁移返回提示");
        Check(File.Exists(Path.Combine(targetA, "settings.json")) && File.Exists(Path.Combine(targetA, "bosskey.json")), "目标目录已迁入 settings 与 bosskey");
        Check(File.Exists(Path.Combine(legacyA, "settings.json")), "旧目录原文件未被删除");

        // Case B: 目标为旧版 WPF v1 + 旧 WinUI 目录有较新 WinUI v1
        string targetB = Path.Combine(tempRoot, "migB-target");
        Directory.CreateDirectory(targetB);
        string wpfJson = "{\"SettingsVersion\":1,\"Appearance\":{\"ThemeMode\":\"Light\",\"FollowAccentColor\":false,\"CustomAccentColor\":\"#FF00AA\"}}";
        File.WriteAllText(Path.Combine(targetB, "settings.json"), wpfJson);
        string? noticeB = ConfigHomeMigration.Consolidate(targetB, legacyA);
        Check(!string.IsNullOrWhiteSpace(noticeB), "旧 WPF 与较新 WinUI 共存时迁移返回提示");
        Check(Directory.Exists(Path.Combine(targetB, "backups"))
            && Directory.GetFiles(Path.Combine(targetB, "backups"), "settings.legacy-v1-*.json").Length == 1, "旧 WPF 文件已备份");
        Check(JsonDocument.Parse(File.ReadAllText(Path.Combine(targetB, "settings.json"))).RootElement.GetProperty("ThemeMode").GetString() == "Dark",
            "迁入的是较新 WinUI 配置");

        // Case C: 仅旧版 WPF v1，无旧 WinUI 目录
        string targetC = Path.Combine(tempRoot, "migC-target");
        Directory.CreateDirectory(targetC);
        File.WriteAllText(Path.Combine(targetC, "settings.json"), wpfJson);
        string? noticeC = ConfigHomeMigration.Consolidate(targetC, null);
        Check(!string.IsNullOrWhiteSpace(noticeC), "纯旧版 WPF 原地升级返回提示");
        var migratedC = new JsonSettingsStore(targetC).Load();
        Check(migratedC.Version == 1 && migratedC.ThemeMode == "Light", "纯旧版 WPF 迁移后可被 WinUI 读取");
        Check(Directory.GetFiles(Path.Combine(targetC, "backups"), "settings.legacy-v1-*.json").Length == 1, "原地升级已备份旧 WPF 文件");

        // Case D: 坏 settings.json 不得被覆盖
        string targetD = Path.Combine(tempRoot, "migD-target");
        Directory.CreateDirectory(targetD);
        File.WriteAllText(Path.Combine(targetD, "settings.json"), "{not-valid-json");
        _ = ConfigHomeMigration.Consolidate(targetD, legacyA);
        Check(File.ReadAllText(Path.Combine(targetD, "settings.json")) == "{not-valid-json", "损坏的 settings.json 未被覆盖");
    }

    private static void TestConfigBackupRoundTripAndRollback(string tempRoot)
    {
        string sourceDir = Path.Combine(tempRoot, "backup-src");
        string destDir = Path.Combine(tempRoot, "backup-dst");
        string validDir = Path.Combine(tempRoot, "real-folder");
        string validLut = Path.Combine(tempRoot, "look.cube");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(destDir);
        Directory.CreateDirectory(validDir);
        File.WriteAllText(validLut, "LUT_3D_SIZE 2");

        // 制造要排除的噪音：日志、缓存、整理批次、大工具占位文件
        Directory.CreateDirectory(Path.Combine(sourceDir, "logs"));
        File.WriteAllText(Path.Combine(sourceDir, "logs", "app.log"), "secret-log-line");
        Directory.CreateDirectory(Path.Combine(sourceDir, "Dependencies"));
        File.WriteAllText(Path.Combine(sourceDir, "Dependencies", "ffmpeg.exe"), "big-binary");
        Directory.CreateDirectory(Path.Combine(sourceDir, "sorter-state"));
        File.WriteAllText(Path.Combine(sourceDir, "sorter-state", "batch.json"), "{\"batch\":1}");
        Directory.CreateDirectory(Path.Combine(sourceDir, "asset-parser", "partials"));
        File.WriteAllText(Path.Combine(sourceDir, "asset-parser", "partials", "x.part"), "cache-bytes");
        Directory.CreateDirectory(Path.Combine(sourceDir, "cache"));
        File.WriteAllText(Path.Combine(sourceDir, "cache", "orientation-results-cache.json"), "{\"sentinel\":\"orientation-cache-sentinel\"}");

        var settings = new WinUiSettings
        {
            ThemeMode = "Dark",
            CustomAccentColor = "#123456",
            OnnxModelPath = Path.Combine(tempRoot, "missing-model.onnx"),
            Sorter = { LastRoot = Path.Combine(tempRoot, "missing-sorter"), LastManifestPath = Path.Combine(tempRoot, "batch.json"),
                HorizontalFolderName = "横屏成片", VerticalFolderName = "竖屏成片" },
            AiAccess = { Enabled = true },
            Updates = { AutoInstallUpdates = true, CheckIntervalHours = 12 },
            FormatConvert =
            {
                OutputDirectory = Path.Combine(tempRoot, "missing-format-convert-out"),
                OpenOutputFolderAfterConvert = false,
                PreferredAudioTarget = "wav",
                PreferredVideoTarget = "extract:mp3"
            },
            Workspace =
            {
                DraftRoot = validDir,
                IngestDestinationRoot = validDir,
                IngestPathTemplate = @"素材\{年份}\{月份}\{日期}_{项目}",
                FavoriteLuts = new List<string> { validLut, "builtin:sony-slog3-rec709" },
                RecentLuts = Enumerable.Range(1, 15).Select(i => Path.Combine(tempRoot, $"recent-{i}.cube")).ToList()
            }
        };
        settings.Normalize();
        Check(settings.Workspace.RecentLuts.Count == 10, "RecentLuts 自动截断至 10 项");
        new JsonSettingsStore(sourceDir).Save(settings);

        string bossJson = "{\"Version\":4,\"Modifiers\":3,\"Key\":66,\"Bindings\":[],\"TargetWindows\":[],\"Options\":{\"RestoreOnExit\":true,\"HideSelf\":false,\"HideTray\":true,\"MatchByProcessName\":true},\"Presets\":[],\"SelectedPresetId\":\"\"}";
        File.WriteAllText(Path.Combine(sourceDir, "bosskey.json"), bossJson);
        File.WriteAllText(Path.Combine(sourceDir, "photo-layout-orientation.json"), "1");
        File.WriteAllText(Path.Combine(sourceDir, "photo-layout-watermark.json"), "{\"Enabled\":true}");
        File.WriteAllText(Path.Combine(sourceDir, "photo-layout-export-settings.json"), "{\"OpenOutputFolder\":false}");
        Directory.CreateDirectory(Path.Combine(sourceDir, "asset-parser"));
        File.WriteAllText(Path.Combine(sourceDir, "asset-parser", "history.json"),
            JsonSerializer.Serialize(new ParserLocalData
            {
                Options = new ParserAppOptions
                {
                    DownloadDirectory = validDir,
                    DownloadMode = "auto",
                    OpenFolderAfterDownload = true,
                    AutoDownloadAudio = false,
                    AutoDownloadVideo = true,
                    AutoDownloadImage = false,
                    AutoDownloadText = true
                },
                History = new List<ParserHistoryEntry> { new() { Title = "should-not-export" } }
            }));
        var srcAuth = new DpapiParserAuthStore(Path.Combine(sourceDir, "asset-parser"));
        srcAuth.Save(new ParserAuthData { Email = "user@example.com", Password = "pw-value", SessionId = "sess-123" });

        var exporter = new ConfigBackupService(sourceDir, srcAuth);
        string backupFile = Path.Combine(tempRoot, "single-backup.json");
        ConfigExportResult exported = exporter.ExportToFile(backupFile, settings, "1.0.96");
        Check(exported.ContainsCredentials && exported.HasBossKey && exported.HasPhotoLayout && exported.HasParserOptions, "导出完整包含全部目标分段");

        string rawBackup = File.ReadAllText(backupFile);
        Check(!rawBackup.Contains("secret-log-line", StringComparison.Ordinal)
            && !rawBackup.Contains("big-binary", StringComparison.Ordinal)
            && !rawBackup.Contains("cache-bytes", StringComparison.Ordinal)
            && !rawBackup.Contains("orientation-cache-sentinel", StringComparison.Ordinal)
            && !rawBackup.Contains("should-not-export", StringComparison.Ordinal)
            && !rawBackup.Contains("batch.json", StringComparison.Ordinal),
            "导出 JSON 排除了日志、缓存、方向识别缓存、整理批次、历史列表与大工具本体");

        // 目标目录先写入既有配置与解析历史，验证导入后既有解析历史保留、可回滚
        var originalDestSettings = new WinUiSettings { ThemeMode = "Light", CustomAccentColor = "#ABCDEF" };
        new JsonSettingsStore(destDir).Save(originalDestSettings);
        Directory.CreateDirectory(Path.Combine(destDir, "asset-parser"));
        File.WriteAllText(Path.Combine(destDir, "asset-parser", "history.json"),
            JsonSerializer.Serialize(new ParserLocalData
            {
                Options = new ParserAppOptions { DownloadDirectory = "" },
                History = new List<ParserHistoryEntry> { new() { Title = "keep-existing-history" } }
            }));

        var dstAuth = new DpapiParserAuthStore(Path.Combine(destDir, "asset-parser"));
        var importer = new ConfigBackupService(destDir, dstAuth);
        ConfigImportResult imported = importer.ImportFromFile(backupFile);
        Check(imported.RestoredBossKey && imported.RestoredPhotoLayout && imported.RestoredParserOptions && imported.RestoredLoginState, "导入还原了所有配置段");
        Check(Directory.Exists(imported.BackupDirectory) && importer.CanRollback(), "导入前自动创建了可回滚备份");
        Check(imported.InvalidPaths.Any(p => p.Key == "sorter")
            && imported.InvalidPaths.Any(p => p.Key == "tool-orientation-model")
            && imported.InvalidPaths.Any(p => p.Key == "format-convert-out"),
            "导入后准确检出失效目录（含格式转换输出目录）和工具路径");
        Check(imported.InvalidPaths.All(p => !p.Path.StartsWith("builtin:", StringComparison.OrdinalIgnoreCase)),
            "builtin LUT 不误判为失效路径");

        var loadedAfterImport = new JsonSettingsStore(destDir).Load();
        Check(loadedAfterImport.ThemeMode == "Dark" && loadedAfterImport.Workspace.RecentLuts.Count == 10, "设置与最近 LUT 正确恢复");
        Check(loadedAfterImport.AiAccess.Enabled, "AI 访问开关完整随单 JSON 导出导入往返");
        Check(!loadedAfterImport.FormatConvert.OpenOutputFolderAfterConvert
            && loadedAfterImport.FormatConvert.PreferredAudioTarget == "wav"
            && loadedAfterImport.FormatConvert.PreferredVideoTarget == "extract:mp3",
            "格式转换配置（含导出完成后打开文件夹开关与偏好）完整随单 JSON 导出导入往返");
        Check(loadedAfterImport.Sorter.LastManifestPath == string.Empty, "整理批次指针保持清空");
        Check(loadedAfterImport.Updates.AutoInstallUpdates && loadedAfterImport.Updates.CheckIntervalHours == 12,
            "自动更新开关与检查间隔随单 JSON 导出导入往返");
        Check(loadedAfterImport.Workspace.IngestPathTemplate == @"素材\{年份}\{月份}\{日期}_{项目}"
            && loadedAfterImport.Sorter.HorizontalFolderName == "横屏成片"
            && loadedAfterImport.Sorter.VerticalFolderName == "竖屏成片",
            "收卡路径模板与横竖子文件夹名随单 JSON 导出导入往返");
        Check(dstAuth.Load().Email == "user@example.com" && dstAuth.Load().SessionId == "sess-123", "登录态按 DPAPI 重新加密恢复");
        string mergedHistory = File.ReadAllText(Path.Combine(destDir, "asset-parser", "history.json"));
        Check(mergedHistory.Contains("keep-existing-history", StringComparison.Ordinal)
            && mergedHistory.Contains("auto", StringComparison.Ordinal)
            && mergedHistory.Contains("\"AutoDownloadText\": true", StringComparison.Ordinal)
            && mergedHistory.Contains("\"AutoDownloadAudio\": false", StringComparison.Ordinal),
            "导入解析选项同时保留原有解析历史并完整往返自动模式四项勾选");

        // 回滚验证：原先存在的设置还原，原先不存在的 bosskey.json 和 auth.dpapi 被移除
        ConfigRollbackResult rolled = importer.RollbackLastImport();
        Check(rolled.RestoredFiles >= 2 && rolled.DeletedFiles >= 2, "回滚还原既有文件并清理导入新增文件");
        var afterRollback = new JsonSettingsStore(destDir).Load();
        Check(afterRollback.ThemeMode == "Light" && afterRollback.CustomAccentColor == "#ABCDEF", "回滚后设置恢复为导入前值");
        Check(!File.Exists(Path.Combine(destDir, "bosskey.json")), "回滚后移除了导入前不存在的 bosskey.json");
        Check(!File.Exists(Path.Combine(destDir, "asset-parser", "auth.dpapi")), "回滚后移除了导入前不存在的 auth.dpapi");
    }

    private static void TestLegacyImportAndBadFiles(string tempRoot)
    {
        string configDir = Path.Combine(tempRoot, "bad-import-cfg");
        Directory.CreateDirectory(configDir);
        var baseline = new WinUiSettings { ThemeMode = "Light", CustomAccentColor = "#224466" };
        new JsonSettingsStore(configDir).Save(baseline);
        string settingsPath = Path.Combine(configDir, "settings.json");
        string originalBytes = File.ReadAllText(settingsPath);
        var service = new ConfigBackupService(configDir);

        string txtFile = Path.Combine(tempRoot, "not-json.txt");
        File.WriteAllText(txtFile, "{}");
        ExpectThrows<InvalidDataException>(() => service.ImportFromFile(txtFile), "拒绝非 .json 文件");

        string emptyFile = Path.Combine(tempRoot, "empty.json");
        File.WriteAllText(emptyFile, "");
        ExpectThrows<InvalidDataException>(() => service.ImportFromFile(emptyFile), "拒绝空 JSON 文件");

        string brokenFile = Path.Combine(tempRoot, "broken.json");
        File.WriteAllText(brokenFile, "{broken");
        ExpectThrows<InvalidDataException>(() => service.ImportFromFile(brokenFile), "拒绝损坏 JSON");

        string wrongVersion = Path.Combine(tempRoot, "wrong-ver.json");
        File.WriteAllText(wrongVersion, "{\"format\":\"mediatools-config-backup\",\"backupVersion\":99,\"settings\":{\"Version\":1}}");
        ExpectThrows<InvalidDataException>(() => service.ImportFromFile(wrongVersion), "拒绝不支持的备份版本");

        string badBossKey = Path.Combine(tempRoot, "bad-bosskey.json");
        File.WriteAllText(badBossKey, "{\"format\":\"mediatools-config-backup\",\"backupVersion\":1,\"settings\":{\"Version\":1},\"bossKey\":{\"Version\":4,\"Modifiers\":0,\"Key\":0,\"Options\":{}}}");
        ExpectThrows<InvalidDataException>(() => service.ImportFromFile(badBossKey), "拒绝无效老板键配置");

        Check(File.ReadAllText(settingsPath) == originalBytes, "所有坏文件导入失败后原设置文件分毫未改");
        Check(!service.CanRollback(), "坏文件验证失败不产生多余回滚备份");

        // 直接导入旧版 WinUI settings.json
        string winUiFile = Path.Combine(tempRoot, "old-winui.json");
        File.WriteAllText(winUiFile, JsonSerializer.Serialize(new WinUiSettings { ThemeMode = "Dark" }));
        var winUiImported = service.ImportFromFile(winUiFile);
        Check(winUiImported.SourceFormat.Contains("WinUI", StringComparison.Ordinal)
            && new JsonSettingsStore(configDir).Load().ThemeMode == "Dark", "兼容直接导入旧版 WinUI settings.json");

        string missingFieldsFile = Path.Combine(tempRoot, "old-missing-fields.json");
        File.WriteAllText(missingFieldsFile, "{\"Version\":1,\"Updates\":{\"AutoCheckUpdates\":true},\"Workspace\":{},\"Sorter\":{}}");
        _ = service.ImportFromFile(missingFieldsFile);
        var migratedMissing = new JsonSettingsStore(configDir).Load();
        Check(!migratedMissing.Updates.AutoInstallUpdates && migratedMissing.Updates.CheckIntervalHours == 6
            && migratedMissing.Workspace.IngestPathTemplate == WorkspaceOptions.DefaultIngestPathTemplate
            && migratedMissing.Sorter.HorizontalFolderName == "横版素材"
            && migratedMissing.Sorter.VerticalFolderName == "竖版素材",
            "旧配置缺少新字段时回默认：自动安装关、间隔 6 小时、现有路径与分类夹名不变");

        // 直接导入旧版 WPF settings.json
        string wpfFile = Path.Combine(tempRoot, "old-wpf.json");
        File.WriteAllText(wpfFile, "{\"SettingsVersion\":1,\"Appearance\":{\"ThemeMode\":\"Light\",\"FollowAccentColor\":false,\"CustomAccentColor\":\"#FF8800\"}}");
        var wpfImported = service.ImportFromFile(wpfFile);
        Check(wpfImported.SourceFormat.Contains("WPF", StringComparison.Ordinal)
            && new JsonSettingsStore(configDir).Load().ThemeMode == "Light", "兼容直接导入旧版 WPF settings.json");
    }

    private static void TestSettingsServiceReload(string tempRoot)
    {
        string dir = Path.Combine(tempRoot, "reload-cfg");
        Directory.CreateDirectory(dir);
        var store = new JsonSettingsStore(dir);
        store.Save(new WinUiSettings { ThemeMode = "Light" });
        var svc = new SettingsService(store);
        Check(svc.Snapshot.ThemeMode == "Light", "初始内存快照为 Light");
        var saved = new WinUiSettings
        {
            ThemeMode = "Dark",
            Updates = { AutoInstallUpdates = true, CheckIntervalHours = 12 },
            Workspace =
            {
                IngestDestinationRoot = @"F:\MediaBench\VideoRoot",
                IngestPathTemplate = @"素材\{年份}\{项目}"
            },
            Sorter = { HorizontalFolderName = "横屏成片", VerticalFolderName = "竖屏成片" }
        };
        store.Save(saved);
        svc.ReloadFromStore();
        Check(svc.Snapshot.ThemeMode == "Dark"
            && svc.Snapshot.Updates.AutoInstallUpdates && svc.Snapshot.Updates.CheckIntervalHours == 12
            && svc.Snapshot.Workspace.IngestDestinationRoot == @"F:\MediaBench\VideoRoot"
            && svc.Snapshot.Workspace.IngestPathTemplate == @"素材\{年份}\{项目}"
            && svc.Snapshot.Sorter.HorizontalFolderName == "横屏成片"
            && svc.Snapshot.Sorter.VerticalFolderName == "竖屏成片",
            "ReloadFromStore 后自动更新与收卡目的地/路径模板设置完整保持");

        // 模拟重启与更新后的新进程读取：通过 SettingsService.Save 写入目的地根目录与模板，再开新 Store/Service 读回绝不回默认
        string restartDir = Path.Combine(tempRoot, "restart-ingest-persist");
        Directory.CreateDirectory(restartDir);
        File.WriteAllText(Path.Combine(restartDir, "settings.json"), "{\"Version\":1,\"Workspace\":{}}");
        var firstRun = new SettingsService(new JsonSettingsStore(restartDir));
        Check(firstRun.Snapshot.Workspace.IngestDestinationRoot == string.Empty
            && firstRun.Snapshot.Workspace.IngestPathTemplate == WorkspaceOptions.DefaultIngestPathTemplate,
            "旧配置缺字段时回默认且不破坏读取");
        var updated = firstRun.Snapshot;
        updated.Workspace.IngestDestinationRoot = @"F:\ShootRoot\Videos";
        updated.Workspace.IngestPathTemplate = @"{年份}{月份}\{年份}{月份}{日期}_{项目}";
        firstRun.Save(updated);

        var secondRun = new SettingsService(new JsonSettingsStore(restartDir));
        Check(secondRun.Snapshot.Workspace.IngestDestinationRoot == @"F:\ShootRoot\Videos"
            && secondRun.Snapshot.Workspace.IngestPathTemplate == @"{年份}{月份}\{年份}{月份}{日期}_{项目}",
            "收卡目的地根目录与路径模板重启往返保持，不再回退 C 盘默认");

        // 再次写其他字段（如主题）不得冲掉已保存的收卡目的地与模板
        var themeChange = secondRun.Snapshot;
        themeChange.ThemeMode = "Dark";
        secondRun.Save(themeChange);
        var thirdRun = new SettingsService(new JsonSettingsStore(restartDir));
        Check(thirdRun.Snapshot.ThemeMode == "Dark"
            && thirdRun.Snapshot.Workspace.IngestDestinationRoot == @"F:\ShootRoot\Videos"
            && thirdRun.Snapshot.Workspace.IngestPathTemplate == @"{年份}{月份}\{年份}{月份}{日期}_{项目}",
            "修改其他设置后收卡目的地与路径模板不丢失");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "winui", "Directory.Build.props")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("找不到仓库根目录。");
    }
}
