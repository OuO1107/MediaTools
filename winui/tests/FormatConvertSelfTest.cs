#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Services;
using MediaTools.Services.FormatConvert;
using MediaTools.Services.FormatConvert.EncryptedMusic;
using MediaTools.Services.Updates;
using MediaTools.WinUI;
using MediaTools.WinUI.Pages;
using MediaTools.WinUI.Settings;

internal static class FormatConvertSelfTest
{
    private static int _checks;

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + message);
        Console.WriteLine("PASS: " + message);
        _checks++;
    }

    public static async Task<int> Main(string[] args)
    {
        string repoRoot = args.Length >= 1 && Directory.Exists(args[0]) ? Path.GetFullPath(args[0]) : FindRepoRoot();
        string workRoot = args.Length >= 2
            ? Path.GetFullPath(args[1])
            : Path.Combine(Path.GetTempPath(), "mt-format-convert-" + Guid.NewGuid().ToString("N"));
        string? ffmpeg = args.Length >= 3 && File.Exists(args[2]) ? args[2] : MediaDependencies.FindTool("ffmpeg");
        string? ffprobe = args.Length >= 4 && File.Exists(args[3]) ? args[3] : MediaDependencies.FindTool("ffprobe");

        Directory.CreateDirectory(workRoot);
        Console.WriteLine($"FormatConvertSelfTest root={workRoot} ffmpeg={ffmpeg ?? "<missing>"} ffprobe={ffprobe ?? "<missing>"}");

        TestCatalogAndPresets(workRoot);
        TestSettingsPersistence(workRoot);
        await TestConvertHistoryStoreAsync(workRoot);
        TestOutputLocationPlannerAndLogging(workRoot);
        TestHomeGridAndTitleBarLayout();
        TestUiAndSourceContracts(repoRoot);

        if (string.IsNullOrWhiteSpace(ffmpeg) || !File.Exists(ffmpeg))
            throw new InvalidOperationException("自测需要本机 ffmpeg.exe 来生成并真转音视频与图片样本。");

        var service = new FormatConversionService();
        var (realFlacPath, realMp3Path, realWavPath) = await TestRealAudioConversionsAsync(service, workRoot, ffmpeg, ffprobe);
        await TestRealVideoConversionsAsync(service, workRoot, ffmpeg, ffprobe);
        await TestRealImageConversionsAsync(service, workRoot, ffmpeg);
        if (Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_PLAINTEXT_ONLY") == "1")
            Console.WriteLine("SKIP TestEncryptedMusicChainsAsync (MEDIATOOLS_TEST_PLAINTEXT_ONLY=1)");
        else
            await TestEncryptedMusicChainsAsync(service, workRoot, ffmpeg, ffprobe, realFlacPath, realMp3Path);
        await TestCancellationCleanupAsync(service, workRoot, ffmpeg, ffprobe, realWavPath);

        Console.WriteLine($"FORMAT_CONVERT_SELFTEST_OK ({_checks} assertions passed)");
        return 0;
    }

    private static void TestCatalogAndPresets(string workRoot)
    {
        // 无损优先排序与标记
        Check(FormatConvertCatalog.AudioTargets[0].Id == "flac" && FormatConvertCatalog.AudioTargets[0].IsLossless
            && FormatConvertCatalog.AudioTargets[0].DisplayLabel.Contains("无损", StringComparison.Ordinal),
            "音频目标首位为 FLAC 无损并带无损标记");
        Check(FormatConvertCatalog.AudioTargets[1].Id == "wav" && FormatConvertCatalog.AudioTargets[1].IsLossless
            && FormatConvertCatalog.AudioTargets[1].DisplayLabel.Contains("无损", StringComparison.Ordinal),
            "音频目标次位为 WAV 无损");
        Check(FormatConvertCatalog.AudioTargets.Skip(2).All(t => !t.IsLossless && t.DisplayLabel.Contains("有损", StringComparison.Ordinal)),
            "音频有损档排在无损后并如实标有损");

        Check(FormatConvertCatalog.ImageTargets[0].Id == "png" && FormatConvertCatalog.ImageTargets[0].IsLossless
            && FormatConvertCatalog.ImageTargets[0].DisplayLabel.Contains("无损", StringComparison.Ordinal),
            "图片目标首位为 PNG 无损");
        Check(FormatConvertCatalog.ImageTargets[1].Id == "webp-lossless" && FormatConvertCatalog.ImageTargets[1].IsLossless,
            "图片无损 WebP 排在有损前");
        Check(FormatConvertCatalog.ImageTargets.Skip(2).All(t => !t.IsLossless && t.DisplayLabel.Contains("有损", StringComparison.Ordinal)),
            "图片有损档如实标有损");

        Check(FormatConvertCatalog.EncryptedMusicTargets[0].Id == "restore"
            && FormatConvertCatalog.EncryptedMusicTargets[0].IsOriginalRestore
            && FormatConvertCatalog.EncryptedMusicTargets[0].DisplayLabel.Contains("无损", StringComparison.Ordinal),
            "加密音乐默认首位为原样还原无损");
        Check(!FormatConvertCatalog.RequiresFfmpeg(FormatMediaCategory.EncryptedMusic, "restore")
            && FormatConvertCatalog.RequiresFfmpeg(FormatMediaCategory.Audio, "flac"),
            "加密音乐原样还原不依赖 FFmpeg，音视频图片转换依赖 FFmpeg");

        // 拖入自动配最佳目标格式
        Check(FormatConvertCatalog.SelectDefaultTarget(FormatMediaCategory.Audio, "a.flac").Id == "wav", "FLAC 自动默认转 WAV 无损");
        Check(FormatConvertCatalog.SelectDefaultTarget(FormatMediaCategory.Audio, "a.wav").Id == "flac", "WAV 自动默认转 FLAC 无损");
        Check(FormatConvertCatalog.SelectDefaultTarget(FormatMediaCategory.Audio, "a.mp3").Id == "flac", "MP3 自动默认转 FLAC 无损");
        Check(FormatConvertCatalog.SelectDefaultTarget(FormatMediaCategory.Image, "p.jpg").Id == "png", "JPG 自动默认转 PNG 无损");
        Check(FormatConvertCatalog.SelectDefaultTarget(FormatMediaCategory.Image, "p.webp").Id == "png", "WebP 自动默认转 PNG 无损");
        Check(FormatConvertCatalog.SelectDefaultTarget(FormatMediaCategory.Image, "p.png").Id == "webp-lossless", "PNG 自动配无损 WebP 避免空转");
        Check(FormatConvertCatalog.SelectDefaultTarget(FormatMediaCategory.Video, "v.mov").Id == "mp4", "MOV 自动默认转 MP4 无损换封装");
        Check(FormatConvertCatalog.SelectDefaultTarget(FormatMediaCategory.Video, "v.mp4").Id == "mkv", "MP4 自动默认转 MKV 无损换封装");
        Check(FormatConvertCatalog.SelectDefaultTarget(FormatMediaCategory.EncryptedMusic, "s.ncm").Id == "restore", "NCM 自动默认原样还原");

        // 四家加密后缀全部正确分类（含双后缀）
        foreach (string ext in new[] { ".ncm", ".qmc0", ".qmc3", ".qmcflac", ".mflac", ".mflac0", ".mgg", ".mgg1", ".tkm", ".tm2", ".tm6", ".kgm", ".vpr", ".kgma", ".kgg", ".kwm", ".kgm.flac", ".kgg.flac" })
        {
            Check(FormatConvertCatalog.TryClassify("track" + ext, out FormatMediaCategory cat, out string badge)
                && cat == FormatMediaCategory.EncryptedMusic && badge.Length > 0,
                $"识别加密音乐扩展名 {ext} → {badge}");
        }

        // 预设逻辑：提取音频一键把队列视频设为转 mp3
        Check(FormatConvertPageSupport.ResolvePresetTargetId(FormatPresetKind.ExtractAudioMp3, FormatMediaCategory.Video, "a.mov") == "extract:mp3",
            "提取音频预设把视频设为 extract:mp3");
        Check(FormatConvertPageSupport.ResolvePresetTargetId(FormatPresetKind.ExtractAudioMp3, FormatMediaCategory.Image, "a.jpg") is null,
            "提取音频预设不影响图片");
        Check(FormatConvertPageSupport.ResolvePresetTargetId(FormatPresetKind.AllLossless, FormatMediaCategory.EncryptedMusic, "a.ncm") == "restore",
            "全部无损预设把加密音乐恢复原样还原");

        // 视频流复制判定：兼容容器不标转码，不兼容标转码
        var h264Aac = new MediaStreamInfo(true, 10, "h264", "aac", true, true, 16, 1280, 720);
        Check(!FormatConvertCatalog.WillRequireVideoTranscode(FormatMediaCategory.Video, "a.mov", "mp4", h264Aac),
            "H.264+AAC MOV→MP4 判定为无损流复制");
        Check(FormatConvertCatalog.WillRequireVideoTranscode(FormatMediaCategory.Video, "a.mov", "webm", h264Aac),
            "H.264+AAC MOV→WebM 判定为必须转码");

        // 目录递归扫描 + 非覆盖后缀规划
        string scanDir = Directory.CreateDirectory(Path.Combine(workRoot, "scan-dir")).FullName;
        string subDir = Directory.CreateDirectory(Path.Combine(scanDir, "nested")).FullName;
        File.WriteAllBytes(Path.Combine(scanDir, "a.mp3"), new byte[10]);
        File.WriteAllBytes(Path.Combine(scanDir, "ignore.txt"), new byte[10]);
        File.WriteAllBytes(Path.Combine(subDir, "b.kgm.flac"), new byte[10]);
        var expanded = FormatConvertCatalog.ExpandSupportedPaths(new[] { scanDir });
        Check(expanded.Count == 2 && expanded.Any(p => p.EndsWith("b.kgm.flac", StringComparison.OrdinalIgnoreCase)),
            "整文件夹递归扫描仅收录受支持媒体且兼容双后缀");

        var resolver = new FormatOutputPathResolver();
        string dupSource = Path.Combine(scanDir, "same.flac");
        File.WriteAllBytes(dupSource, new byte[10]);
        string first = resolver.ReserveUniquePath(dupSource, scanDir, ".flac");
        string second = resolver.ReserveUniquePath(dupSource, scanDir, ".flac");
        Check(Path.GetFileName(first) == "same_1.flac" && Path.GetFileName(second) == "same_2.flac",
            "同名同目录绝不覆盖原文件且自动顺延 _1 / _2");
        string cleanDouble = resolver.ReserveUniquePath(Path.Combine(subDir, "b.kgm.flac"), scanDir, ".flac");
        Check(Path.GetFileName(cleanDouble) == "b.flac", "双后缀加密文件还原后去掉中间加密后缀");
    }

    private static void TestSettingsPersistence(string workRoot)
    {
        string cfgDir = Directory.CreateDirectory(Path.Combine(workRoot, "settings")).FullName;
        var store = new JsonSettingsStore(cfgDir);
        WinUiSettings s = store.Load();
        Check(s.FormatConvert.OpenOutputFolderAfterConvert, "首次加载「导出完成后打开文件夹」默认开启");

        // 兼容旧 v1.0.107 settings.json（缺少 OpenOutputFolderAfterConvert 字段时仍默认开启）
        File.WriteAllText(store.FilePath, "{\"Version\":1,\"FormatConvert\":{\"OutputDirectory\":\"D:\\\\out\",\"PreferredAudioTarget\":\"flac\"}}");
        WinUiSettings legacy = store.Load();
        Check(legacy.FormatConvert.OpenOutputFolderAfterConvert && legacy.FormatConvert.OutputDirectory == "D:\\out",
            "旧版缺少开关字段时自动默认开启导出后打开文件夹");

        legacy.Shell.LastPage = "convert";
        legacy.FormatConvert.OutputDirectory = Path.Combine(workRoot, "custom-out");
        legacy.FormatConvert.OpenOutputFolderAfterConvert = false;
        legacy.FormatConvert.PreferredAudioTarget = "wav";
        legacy.FormatConvert.PreferredVideoTarget = "extract:mp3";
        legacy.FormatConvert.PreferredImageTarget = "png";
        legacy.FormatConvert.PreferredEncryptedTarget = "restore";
        WinUiSettings copied = legacy.Copy();
        Check(!copied.FormatConvert.OpenOutputFolderAfterConvert, "WinUiSettings.Copy() 保留导出后打开文件夹开关值");
        store.Save(legacy);

        WinUiSettings reloaded = store.Load();
        Check(reloaded.Shell.LastPage == "convert"
            && reloaded.FormatConvert.OutputDirectory == legacy.FormatConvert.OutputDirectory
            && !reloaded.FormatConvert.OpenOutputFolderAfterConvert
            && reloaded.FormatConvert.PreferredAudioTarget == "wav"
            && reloaded.FormatConvert.PreferredVideoTarget == "extract:mp3"
            && reloaded.FormatConvert.PreferredEncryptedTarget == "restore",
            "输出目录、导出后打开开关与格式偏好保存后重读完全一致");
    }

    private static async Task TestConvertHistoryStoreAsync(string workRoot)
    {
        string histDir = Path.Combine(workRoot, "convert-history");
        var store = new FormatConvertHistoryStore(histDir);
        Check((await store.LoadAsync()).Count == 0, "全新格式转换历史目录首次加载为空");

        var entries = new List<FormatConvertHistoryEntry>
        {
            new()
            {
                CreatedAt = DateTimeOffset.Now.AddMinutes(-10),
                SourcePath = @"D:\in\song.ncm",
                OutputPath = @"D:\out\song.flac",
                FileName = "song.ncm",
                Category = FormatMediaCategory.EncryptedMusic,
                SourceFormatBadge = "NCM",
                TargetId = "restore",
                TargetLabel = "原样还原 · 无损",
                Succeeded = true,
                Summary = "无损还原",
                OutputBytes = 123456
            },
            new()
            {
                CreatedAt = DateTimeOffset.Now.AddMinutes(-1),
                SourcePath = @"D:\in\clip.mov",
                OutputPath = @"D:\out\clip.mp4",
                FileName = "clip.mov",
                Category = FormatMediaCategory.Video,
                SourceFormatBadge = "MOV",
                TargetId = "mp4",
                TargetLabel = "MP4（流复制优先）",
                Succeeded = true,
                UsedTranscode = false,
                Summary = "无损换封装"
            }
        };
        await store.SaveAsync(entries);
        List<FormatConvertHistoryEntry> reloaded = await new FormatConvertHistoryStore(histDir).LoadAsync();
        Check(reloaded.Count == 2
            && reloaded[0].FileName == "clip.mov"
            && reloaded[0].FormatFlowDisplay == "MOV → MP4"
            && reloaded[1].FileName == "song.ncm"
            && reloaded[1].FormatFlowDisplay == "NCM → FLAC"
            && reloaded[1].CanOpenOutput
            && reloaded[1].CanRequeue,
            "格式转换历史原子持久化、倒序恢复与展示字段准确");

        // 超过 200 条上限时自动裁剪保留最新 200 条
        var overflow = Enumerable.Range(0, 215).Select(i => new FormatConvertHistoryEntry
        {
            CreatedAt = DateTimeOffset.Now.AddMinutes(-i),
            SourcePath = $@"D:\in\item_{i}.wav",
            OutputPath = $@"D:\out\item_{i}.flac",
            FileName = $"item_{i}.wav",
            Category = FormatMediaCategory.Audio,
            SourceFormatBadge = "WAV",
            TargetId = "flac",
            Succeeded = true
        }).ToList();
        await store.SaveAsync(overflow);
        List<FormatConvertHistoryEntry> trimmed = await store.LoadAsync();
        Check(trimmed.Count == FormatConvertHistoryStore.MaxEntries && trimmed[0].FileName == "item_0.wav",
            "格式转换历史超过上限时自动裁剪保留最新 200 条");
    }

    private static void TestOutputLocationPlannerAndLogging(string workRoot)
    {
        string customDir = Path.Combine(workRoot, "custom-target");
        // 无已完成项时回退到自定义输出目录
        FormatOutputOpenPlan emptyPlan = FormatConvertPageSupport.BuildOpenOutputsPlan(Array.Empty<string>(), customDir);
        Check(emptyPlan.Groups.Count == 0 && emptyPlan.FallbackDirectory == Path.GetFullPath(customDir) && !emptyPlan.RequiresDistributionDialog,
            "无完成项时回退到自定义输出目录");

        // 单目录多文件：只开 1 个窗口并定位选中第一个完成文件
        string dirA = Path.Combine(workRoot, "srcA");
        string fileA1 = Path.Combine(dirA, "a1.flac");
        string fileA2 = Path.Combine(dirA, "a2.flac");
        FormatOutputOpenPlan singlePlan = FormatConvertPageSupport.BuildOpenOutputsPlan(new[] { fileA1, fileA2, fileA1 }, null);
        Check(singlePlan.Groups.Count == 1
            && singlePlan.Groups[0].OutputFiles.Count == 2
            && singlePlan.Groups[0].PrimaryFileToSelect == Path.GetFullPath(fileA1)
            && !singlePlan.RequiresDistributionDialog,
            "单目录多完成文件去重聚合，打开并选中实际完成文件");

        // 多源目录（3 个目录 <= 4）：逐个保留，绝不只开最后一个
        string dirB = Path.Combine(workRoot, "srcB");
        string dirC = Path.Combine(workRoot, "srcC");
        FormatOutputOpenPlan multiPlan = FormatConvertPageSupport.BuildOpenOutputsPlan(
            new[] { fileA1, Path.Combine(dirB, "b1.mp4"), Path.Combine(dirC, "c1.png"), fileA2 }, null);
        Check(multiPlan.Groups.Count == 3
            && !multiPlan.RequiresDistributionDialog
            && multiPlan.Groups[0].DirectoryPath == Path.GetFullPath(dirA)
            && multiPlan.Groups[1].DirectoryPath == Path.GetFullPath(dirB)
            && multiPlan.Groups[2].DirectoryPath == Path.GetFullPath(dirC)
            && multiPlan.SummaryText.Contains("srcA(2)", StringComparison.Ordinal)
            && multiPlan.SummaryText.Contains("srcB(1)", StringComparison.Ordinal)
            && multiPlan.SummaryText.Contains("srcC(1)", StringComparison.Ordinal),
            "多源目录（3 个）完整保留全部目录与分布提示，绝不只开最后一个");

        // 超过 4 个目录：走分布清单弹框避免瞬间弹出过多窗口
        var fiveDirs = Enumerable.Range(1, 5).Select(i => Path.Combine(workRoot, $"dir{i}", $"f{i}.flac")).ToArray();
        FormatOutputOpenPlan overflowPlan = FormatConvertPageSupport.BuildOpenOutputsPlan(fiveDirs, null);
        Check(overflowPlan.Groups.Count == 5 && overflowPlan.RequiresDistributionDialog && overflowPlan.SummaryText.Contains("5 个目录", StringComparison.Ordinal),
            "超过 4 个输出目录时自动切分布清单弹框并汇总目录数量");

        // Explorer /select 参数格式（不转义引号，含空格中文安全）
        string selectArg = FormatConvertPageSupport.BuildExplorerArguments(@"C:\测试 目录\夜曲 01.flac", selectFile: true);
        string folderArg = FormatConvertPageSupport.BuildExplorerArguments(@"C:\测试 目录", selectFile: false);
        Check(selectArg == "/select,\"C:\\测试 目录\\夜曲 01.flac\"" && folderArg == "\"C:\\测试 目录\"",
            "Explorer 定位选中与打开目录参数格式精确无额外转义");

        // 结构化日志包含源路径、输出落点、模式与说明
        string logLine = FormatConvertPageSupport.FormatConversionLogEntry(
            "转换完成", @"D:\in\a.ncm", @"D:\out\a.flac", FormatMediaCategory.EncryptedMusic, "restore", usedTranscode: false, detail: "原样还原");
        Check(logLine.Contains(@"源=D:\in\a.ncm", StringComparison.Ordinal)
            && logLine.Contains(@"输出=D:\out\a.flac", StringComparison.Ordinal)
            && logLine.Contains("无损/流复制", StringComparison.Ordinal)
            && logLine.Contains("原样还原", StringComparison.Ordinal),
            "转换记录日志包含完整源路径、输出落点与转换模式");
    }

    private static void TestHomeGridAndTitleBarLayout()
    {
        // 首页 9 卡等宽等高计算（主内容铺满窗口顶部 y=0，顶部预留 56px 悬浮顶栏安全区）
        HomeGridMetrics desktop = HomeGridLayout.Compute(1180, 800, hasMissingToolsBanner: false, tileCount: 9);
        Check(desktop.Columns == 3 && desktop.Rows == 3 && Math.Abs(desktop.ColumnStarWeight - 1.0) < 0.001
            && desktop.PaddingTop >= HomeGridLayout.TopBarInset + 10
            && desktop.RowHeight >= HomeGridLayout.DesktopMinRowHeight && desktop.RowHeight <= HomeGridLayout.DesktopMaxRowHeight
            && desktop.FitWithoutVerticalScroll,
            $"桌面 1180x800 首页为 3x3 等宽（1*）等高（{desktop.RowHeight:0}px）、顶留白 {desktop.PaddingTop:0}px 且整屏可见");

        HomeGridMetrics maximized = HomeGridLayout.Compute(1920, 1040, hasMissingToolsBanner: false, tileCount: 9);
        Check(maximized.Columns == 3 && maximized.Rows == 3 && maximized.RowHeight == HomeGridLayout.DesktopMaxRowHeight,
            "1080p 最大化下首页 9 卡等高且上限收敛，无拉长空洞");

        HomeGridMetrics shortWin = HomeGridLayout.Compute(1180, 560, hasMissingToolsBanner: false, tileCount: 9);
        Check(shortWin.Columns == 3 && shortWin.Rows == 3 && shortWin.RowHeight == HomeGridLayout.DesktopMinRowHeight && !shortWin.FitWithoutVerticalScroll,
            "矮窗口下首页保持等高并开启滚动，卡片不被压扁");

        HomeGridMetrics medium = HomeGridLayout.Compute(860, 700, hasMissingToolsBanner: false, tileCount: 9);
        HomeGridMetrics narrow = HomeGridLayout.Compute(580, 700, hasMissingToolsBanner: false, tileCount: 9);
        Check(medium.Columns == 2 && medium.Rows == 5 && Math.Abs(medium.ColumnStarWeight - 1.0) < 0.001
            && medium.PaddingTop >= HomeGridLayout.TopBarInset + 10
            && narrow.Columns == 1 && narrow.Rows == 9 && narrow.RowHeight == HomeGridLayout.NarrowRowHeight
            && narrow.PaddingTop >= HomeGridLayout.TopBarInset + 10,
            "中屏 2 列与窄屏 1 列均保持等宽等高对齐且顶部避开 56px 悬浮顶栏不遮挡上沿");

        // 顶部悬浮导航栏防遮挡与非客户区透传区域计算
        TitleBarCenterNavLayout wideNav = TitleBarLayoutCalculator.ComputeCenterNavLayout(1148, 144, 440, 264, sidebarOpen: false);
        Check(wideNav.ShowTopNav && wideNav.TargetColumn == 0 && wideNav.TargetColumnSpan == 3,
            "宽屏下顶部悬浮导航栏显示并真正全栏居中");

        TitleBarCenterNavLayout tightNav = TitleBarLayoutCalculator.ComputeCenterNavLayout(820, 144, 440, 264, sidebarOpen: false);
        Check(!tightNav.ShowTopNav, "宽度不足容纳 10 钮悬浮导航岛与左右胶囊时主动收起，绝不被右侧操作钮遮挡");

        TitleBarCenterNavLayout sidebarNav = TitleBarLayoutCalculator.ComputeCenterNavLayout(1148, 144, 440, 264, sidebarOpen: true);
        Check(!sidebarNav.ShowTopNav, "侧栏展开时隐藏顶部悬浮导航岛");

        TitleBarRegionPlan regions = TitleBarLayoutCalculator.ComputeRegions(1180,
            new[]
            {
                new TitleBarHorizontalSpan(16, 140),
                new TitleBarHorizontalSpan(370, 440),
                new TitleBarHorizontalSpan(808, 250) // 与前一个略有重叠，应自动合并
            },
            modalOpen: false);
        Check(regions.PassthroughSpans.Count == 2
            && regions.PassthroughSpans[0] == new TitleBarHorizontalSpan(16, 140)
            && regions.PassthroughSpans[1] == new TitleBarHorizontalSpan(370, 688)
            && regions.DragSpans.SequenceEqual(new[]
            {
                new TitleBarHorizontalSpan(0, 16),
                new TitleBarHorizontalSpan(156, 214),
                new TitleBarHorizontalSpan(1058, 122)
            }),
            "标题栏透传区自动合并重叠项并与拖拽区严格互补无死区");

        TitleBarRegionPlan modalRegions = TitleBarLayoutCalculator.ComputeRegions(1180,
            new[] { new TitleBarHorizontalSpan(16, 140) }, modalOpen: true);
        Check(modalRegions.DragSpans.Count == 0 && modalRegions.PassthroughSpans.Count == 1
            && modalRegions.PassthroughSpans[0] == new TitleBarHorizontalSpan(0, 1180),
            "弹窗打开时全标题栏切为透传区不误拖拽");
    }

    private static void TestUiAndSourceContracts(string repoRoot)
    {
        string xaml = File.ReadAllText(Path.Combine(repoRoot, "winui/src/MediaTools.WinUI/Pages/FormatConvertPage.xaml"));
        string cs = File.ReadAllText(Path.Combine(repoRoot, "winui/src/MediaTools.WinUI/Pages/FormatConvertPage.xaml.cs"));
        string homeXaml = File.ReadAllText(Path.Combine(repoRoot, "winui/src/MediaTools.WinUI/Pages/HomePage.xaml"));
        string homeCs = File.ReadAllText(Path.Combine(repoRoot, "winui/src/MediaTools.WinUI/Pages/HomePage.xaml.cs"));
        string homeMotionCs = File.ReadAllText(Path.Combine(repoRoot, "winui/src/MediaTools.WinUI/Pages/HomePage.Motion.cs"));
        string mainXaml = File.ReadAllText(Path.Combine(repoRoot, "winui/src/MediaTools.WinUI/MainWindow.xaml"));
        string titleBarCs = File.ReadAllText(Path.Combine(repoRoot, "winui/src/MediaTools.WinUI/MainWindow.TitleBar.cs"));
        string visualsCs = File.ReadAllText(Path.Combine(repoRoot, "winui/src/MediaTools.WinUI/MainWindow.Visuals.cs"));
        string props = File.ReadAllText(Path.Combine(repoRoot, "winui/Directory.Build.props"));

        Check(props.Contains("<VersionPrefix>1.0.139</VersionPrefix>", StringComparison.Ordinal), "版本号为 1.0.139");
        Check(xaml.Contains("x:Name=\"ConvertHistoryCard\"", StringComparison.Ordinal)
            && xaml.Contains("x:Name=\"ConvertHistoryScroll\"", StringComparison.Ordinal)
            && xaml.Contains("VerticalContentAlignment=\"Top\"", StringComparison.Ordinal)
            && xaml.Contains("x:Name=\"ConvertHistoryList\"", StringComparison.Ordinal)
            && xaml.Contains("FormatHistoryItemTemplate", StringComparison.Ordinal)
            && !xaml.Contains("UniformHistoryGridPanel", StringComparison.Ordinal)
            && xaml.Contains("StackPanel Orientation=\"Vertical\"", StringComparison.Ordinal)
            && xaml.Contains("MinHeight=\"60\"", StringComparison.Ordinal)
            && xaml.Contains("StudioCompactDangerButtonStyle", StringComparison.Ordinal)
            && cs.Contains("FormatConvertHistoryStore", StringComparison.Ordinal)
            && cs.Contains("RecordHistoryEntry(", StringComparison.Ordinal),
            "格式转换页底部配备顶对齐内滚动持久化转换历史，与解析历史共用统一条状行/按钮规范");
        Check(xaml.Contains("FfmpegMissingBanner", StringComparison.Ordinal)
            && xaml.Contains("StudioErrorBrush", StringComparison.Ordinal)
            && cs.Contains("NavigateTo(\"settings\", \"tools\")", StringComparison.Ordinal)
            && cs.Contains("MediaToolPrompt.EnsureAsync", StringComparison.Ordinal),
            "FFmpeg 未下载时红字提醒、点击弹框说明受影响功能并跳设置页下载");
        Check(xaml.Contains("FilterAllChip", StringComparison.Ordinal)
            && xaml.Contains("FilterAudioChip", StringComparison.Ordinal)
            && xaml.Contains("FilterVideoChip", StringComparison.Ordinal)
            && xaml.Contains("FilterImageChip", StringComparison.Ordinal)
            && xaml.Contains("FilterEncryptedChip", StringComparison.Ordinal),
            "筛选 chips 覆盖全部/音频/视频/图片/加密音乐");
        Check(xaml.Contains("FormatPresetExtractMp3", StringComparison.Ordinal)
            && xaml.Contains("TranscodeBadgeVisibility", StringComparison.Ordinal)
            && xaml.Contains("FormatConvertCancelAll", StringComparison.Ordinal)
            && xaml.Contains("FormatConvertOpenOutputDir", StringComparison.Ordinal),
            "包含预设、转码标记、单/全取消和打开文件夹控件");
        Check(xaml.Contains("OpenFolderAfterConvertCheckBox", StringComparison.Ordinal)
            && xaml.Contains("导出完成后打开文件夹", StringComparison.Ordinal)
            && xaml.Contains("FormatConvertOpenAfter", StringComparison.Ordinal)
            && xaml.Contains("CompletedPathVisibility", StringComparison.Ordinal)
            && xaml.Contains("OutputPathDisplay", StringComparison.Ordinal)
            && xaml.Contains("TextWrapping=\"Wrap\"", StringComparison.Ordinal)
            && cs.Contains("_loadingPreferences = true;", StringComparison.Ordinal)
            && cs.Contains("OpenOutputsAsync", StringComparison.Ordinal)
            && cs.Contains("ShowOutputDistributionDialogAsync", StringComparison.Ordinal)
            && cs.Contains("AppLog.Info(\"格式转换\"", StringComparison.Ordinal)
            && cs.Contains("AppLog.Flush()", StringComparison.Ordinal),
            "格式转换页已接入自动打开开关、完成行可点击全路径、多目录打开与日志落点记录");
        Check(!xaml.Contains("破解", StringComparison.Ordinal) && !cs.Contains("破解", StringComparison.Ordinal),
            "界面文案低调只叫「加密音乐」，不出现破解字样");

        // 首页 9 卡统一细线装饰图、等宽等高网格与悬浮上浮阴影微动契约
        int homeTileCount = homeXaml.Split("Style=\"{StaticResource HomeTile}\"").Length - 1;
        int homeStageCount = homeXaml.Split("Style=\"{StaticResource HomeIllustrationStage}\"").Length - 1;
        int homeCanvasCount = homeXaml.Split("<Canvas Width=\"240\" Height=\"80\">").Length - 1;
        Check(homeTileCount == 9 && homeStageCount == 9 && homeCanvasCount == 9
            && homeXaml.Contains("x:Name=\"TileShadowMask\"", StringComparison.Ordinal)
            && !homeXaml.Contains("MaxHeight=\"192\"", StringComparison.Ordinal)
            && !homeXaml.Contains("MaxHeight=\"164\"", StringComparison.Ordinal)
            && !homeCs.Contains("1.22", StringComparison.Ordinal)
            && homeCs.Contains("HomeGridLayout.Compute(", StringComparison.Ordinal)
            && homeCs.Contains("GridUnitType.Pixel", StringComparison.Ordinal)
            && homeCs.Contains("AnimateSorterDecor", StringComparison.Ordinal)
            && homeCs.Contains("AnimateConvertDecor", StringComparison.Ordinal)
            && homeCs.Contains("AnimateBossDecor", StringComparison.Ordinal)
            && homeCs.Contains("StopAllCardLoops(", StringComparison.Ordinal)
            && homeMotionCs.Contains("AnimationIterationBehavior.Forever", StringComparison.Ordinal)
            && homeMotionCs.Contains("SorterReticle", StringComparison.Ordinal)
            && homeMotionCs.Contains("IngestMiniLane", StringComparison.Ordinal)
            && homeMotionCs.Contains("PhotoLayoutBottomRightCell", StringComparison.Ordinal)
            && homeMotionCs.Contains("LutColorBar", StringComparison.Ordinal)
            && homeMotionCs.Contains("DraftXmlBadge", StringComparison.Ordinal)
            && homeMotionCs.Contains("WatermarkGuideLines", StringComparison.Ordinal)
            && homeMotionCs.Contains("ConvertEqBar6", StringComparison.Ordinal)
            && homeMotionCs.Contains("ParserDownloadArrow", StringComparison.Ordinal)
            && homeMotionCs.Contains("BossSignalPulse", StringComparison.Ordinal)
            && visualsCs.Contains("TileShadowMask", StringComparison.Ordinal)
            && visualsCs.Contains("CreateDropShadow()", StringComparison.Ordinal),
            "首页 9 卡全部配备统一 240x80 细线装饰图舞台、等宽等高网格、阻尼上浮阴影及九套各异持续循环悬浮动效");

        string settingsXaml = File.ReadAllText(Path.Combine(repoRoot, "winui/src/MediaTools.WinUI/Pages/SettingsPage.xaml"));
        string settingsCs = File.ReadAllText(Path.Combine(repoRoot, "winui/src/MediaTools.WinUI/Pages/SettingsPage.xaml.cs"));
        string settingsPathCs = File.ReadAllText(Path.Combine(repoRoot, "winui/src/MediaTools.WinUI/Pages/SettingsPage.IngestPath.cs"));
        string ingestXaml = File.ReadAllText(Path.Combine(repoRoot, "winui/src/MediaTools.WinUI/Pages/IngestPage.xaml"));
        string ingestCs = File.ReadAllText(Path.Combine(repoRoot, "winui/src/MediaTools.WinUI/Pages/IngestPage.xaml.cs"));
        string mainWindowCs = File.ReadAllText(Path.Combine(repoRoot, "winui/src/MediaTools.WinUI/MainWindow.xaml.cs"));
        string tokensXaml = File.ReadAllText(Path.Combine(repoRoot, "winui/src/MediaTools.WinUI/Themes/StudioTokens.xaml"));

        // 1. 设置页应用更新分区 XAML 静态置顶（构造期零运行时搬移）+ 导航故障恢复不修改导航中 BackStack
        _ = System.Xml.Linq.XDocument.Parse(settingsXaml);
        int updateSectionAt = settingsXaml.IndexOf("x:Name=\"UpdateSection\"", StringComparison.Ordinal);
        int updateHeaderAt = settingsXaml.IndexOf("x:Name=\"UpdateHeader\"", StringComparison.Ordinal);
        int appearanceAt = settingsXaml.IndexOf("x:Name=\"AppearanceHeader\"", StringComparison.Ordinal);
        Check(updateSectionAt > 0 && updateHeaderAt > updateSectionAt && appearanceAt > updateHeaderAt
            && !settingsXaml.Contains("UpdateTopHost", StringComparison.Ordinal)
            && !settingsCs.Contains("MoveUpdateSectionToTop", StringComparison.Ordinal)
            && !settingsPathCs.Contains("MoveUpdateSectionToTop", StringComparison.Ordinal)
            && !settingsPathCs.Contains("Children.Add(UpdateSection)", StringComparison.Ordinal)
            && settingsXaml.Contains("x:Name=\"AutoInstallToggle\"", StringComparison.Ordinal)
            && settingsXaml.Contains("x:Name=\"UpdateIntervalBox\"", StringComparison.Ordinal),
            "设置页应用更新分区已在 XAML 直接置顶，构造期不再运行时搬移元素防 COMException 0x800F1000");
        Check(mainWindowCs.Contains("private bool _navigating,", StringComparison.Ordinal)
            && mainWindowCs.Contains("ScheduleRecoverNavigation();", StringComparison.Ordinal)
            && mainWindowCs.Contains("ClearBackStackSafely(", StringComparison.Ordinal)
            && mainWindowCs.Contains("SyncNavigation(fallback, clearBackStack: false);", StringComparison.Ordinal)
            && mainWindowCs.Contains("catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException)", StringComparison.Ordinal),
            "MainWindow 导航故障隔离延迟恢复与安全清栈，导航中绝不同步改 BackStack");

        // 2. 收卡目的地更改/拖放持久化写入 settings.json（重启与更新后不回默认）
        Check(ingestCs.Contains("ApplyPickedDestination(folder.Path);", StringComparison.Ordinal)
            && ingestCs.Contains("ProjectSuffixPath.ExtractPersistentRoot(", StringComparison.Ordinal)
            && ingestCs.Contains("candidate.Workspace.IngestDestinationRoot = persistentRoot;", StringComparison.Ordinal)
            && ingestCs.Contains("_settings.Save(candidate);", StringComparison.Ordinal)
            && settingsCs.Contains("candidate.Workspace.IngestDestinationRoot = folder.Path;", StringComparison.Ordinal),
            "收卡台选目录与拖放目录均持久化写入 Workspace.IngestDestinationRoot");

        // 3. 首页 9 卡悬浮动效挂载隔离：Wire 不再污染 HomeTileWired/FlowPillWired，构造即挂载
        Check(visualsCs.Contains("HomeTileWired", StringComparison.Ordinal)
            && visualsCs.Contains("FlowPillWired", StringComparison.Ordinal)
            && visualsCs.Contains("else if (root is ButtonBase button && ShouldAnimatePress(button) && !Wired.TryGetValue(root, out _))", StringComparison.Ordinal)
            && visualsCs.Contains("new Vector3(0, -4.0f, 0)", StringComparison.Ordinal)
            && visualsCs.Contains("new Vector3(3.5f, -3.5f, 0)", StringComparison.Ordinal)
            && visualsCs.Contains("0.988f", StringComparison.Ordinal)
            && (homeCs.Contains("InitializeComponent();\r\n        InstallCardMotion();", StringComparison.Ordinal)
               || homeCs.Contains("InitializeComponent();\n        InstallCardMotion();", StringComparison.Ordinal)),
            "首页 9 卡悬浮动效使用独立 HomeTileWired 表防 Wire 拦截，并在构造即挂载（保留 v1.0.109 全套阻尼/阴影/箭头/微动效）");

        // 4. 收卡台折叠区统一标准 Expander + 无 DefaultExpanderStyle 缺失键
        _ = System.Xml.Linq.XDocument.Parse(ingestXaml);
        _ = System.Xml.Linq.XDocument.Parse(tokensXaml);
        Check(tokensXaml.Contains("x:Key=\"StudioExpanderStyle\"", StringComparison.Ordinal)
            && !tokensXaml.Contains("DefaultExpanderStyle", StringComparison.Ordinal)
            && tokensXaml.Contains("x:Key=\"StudioTopBarCapsuleBrush\"", StringComparison.Ordinal)
            && tokensXaml.Contains("<AcrylicBrush x:Key=\"StudioTopBarCapsuleBrush\"", StringComparison.Ordinal)
            && ingestXaml.Contains("<Expander x:Name=\"MoreOptions\" Header=\"更多收卡选项\" Style=\"{StaticResource StudioExpanderStyle}\" AutomationProperties.AutomationId=\"IngestMoreOptions\">", StringComparison.Ordinal)
            && ingestXaml.Contains("<Expander x:Name=\"CompletionDetailsExpander\" Header=\"收卡详情\" Style=\"{StaticResource StudioExpanderStyle}\" AutomationProperties.AutomationId=\"IngestDetailsToggleButton\">", StringComparison.Ordinal)
            && ingestXaml.Contains("x:Name=\"MoreOptionsBody\"", StringComparison.Ordinal)
            && ingestXaml.Contains("x:Name=\"CompletionDetailsPanel\"", StringComparison.Ordinal)
            && !ingestXaml.Contains("x:Name=\"DetailsToggleButton\"", StringComparison.Ordinal)
            && !ingestXaml.Contains("OnMoreOptionsChanged", StringComparison.Ordinal)
            && !ingestXaml.Contains("OnToggleCompletionDetails", StringComparison.Ordinal)
            && ingestCs.Contains("CompletionDetailsExpander.IsExpanded = false", StringComparison.Ordinal),
            "收卡台更多收卡选项与完成区收卡详情统一为标准 Expander，原 AutomationId 保留且展开/收起等价");
        Check(ingestXaml.Contains("x:Name=\"VerifyButton\" Content=\"校验 SHA-256\" Style=\"{StaticResource StudioCompactButtonStyle}\"", StringComparison.Ordinal)
            && ingestXaml.Contains("x:Name=\"CopyPathButton\" Content=\"复制路径\" Style=\"{StaticResource StudioCompactButtonStyle}\"", StringComparison.Ordinal)
            && ingestXaml.Contains("x:Name=\"OpenFolderButton\" Content=\"打开文件夹\" Style=\"{StaticResource StudioCompactButtonStyle}\"", StringComparison.Ordinal)
            && ingestXaml.Contains("x:Name=\"GoSorterButton\" Content=\"去素材整理 →\" Style=\"{StaticResource StudioCompactButtonStyle}\"", StringComparison.Ordinal)
            && ingestXaml.Contains("x:Name=\"SortSummaryText\"", StringComparison.Ordinal)
            && ingestXaml.Contains("x:Name=\"VerificationSummaryText\"", StringComparison.Ordinal)
            && ingestXaml.Contains("x:Name=\"ManifestText\"", StringComparison.Ordinal)
            && ingestXaml.Contains("x:Name=\"ResultDirectorySelector\"", StringComparison.Ordinal),
            "收卡完成区保留同排紧凑操作与收卡详情内容（排序/校验/清单/实际目的地）");

        Check(settingsXaml.Contains("x:Name=\"IngestTemplateBox\"", StringComparison.Ordinal)
            && settingsXaml.Contains("x:Name=\"IngestTemplatePreview\"", StringComparison.Ordinal)
            && settingsXaml.Contains("x:Name=\"IngestTemplateError\"", StringComparison.Ordinal)
            && settingsXaml.Contains("x:Name=\"HorizontalFolderBox\"", StringComparison.Ordinal)
            && settingsXaml.Contains("x:Name=\"VerticalFolderBox\"", StringComparison.Ordinal)
            && settingsPathCs.Contains("IngestPathTemplate.Resolve(", StringComparison.Ordinal)
            && ingestCs.Contains("ResolveDestination(", StringComparison.Ordinal)
            && ingestCs.Contains("destinationTemplate: _destinationTemplate", StringComparison.Ordinal)
            && ingestCs.Contains("service.GetDestination(now, suffix)", StringComparison.Ordinal),
            "设置页提供收卡路径模板实时预览、非法提示与横竖子文件夹名，收卡页共用同一配置");
        Check(homeXaml.Contains("x:Name=\"UpdateBanner\"", StringComparison.Ordinal)
            && homeXaml.Contains("Click=\"OnUpdateBannerClick\"", StringComparison.Ordinal)
            && homeCs.Contains("OnUpdateBannerClick", StringComparison.Ordinal)
            && homeCs.Contains("NavigateTo(\"settings\", SettingsSectionNavSupport.KeyUpdate)", StringComparison.Ordinal)
            && homeCs.Contains("UpdateSchedulePolicy.ShouldShowHomeHint(snapshot.State)", StringComparison.Ordinal)
            && homeCs.Contains("UpdateBanner.Visibility = Visibility.Collapsed", StringComparison.Ordinal),
            "首页可用更新横幅只在有更新时显示，点击跳转到设置页应用更新分区");
        Check(UpdateSchedulePolicy.ShouldShowHomeHint(UpdateState.Available)
            && UpdateSchedulePolicy.ShouldShowHomeHint(UpdateState.Downloading)
            && UpdateSchedulePolicy.ShouldShowHomeHint(UpdateState.ReadyToInstall)
            && !UpdateSchedulePolicy.ShouldShowHomeHint(UpdateState.UpToDate)
            && !UpdateSchedulePolicy.ShouldShowHomeHint(UpdateState.Checking)
            && !UpdateSchedulePolicy.ShouldShowHomeHint(UpdateState.Error),
            "首页更新提示随可用/下载/待安装状态显隐，无更新不显示");

        // 顶部悬浮半透明毛玻璃胶囊导航栏层级、铺满窗口顶部与透传刷新源码契约
        int splitEnd = mainXaml.IndexOf("</SplitView>", StringComparison.Ordinal);
        int titleBarAt = mainXaml.IndexOf("x:Name=\"TitleBarSurface\"", StringComparison.Ordinal);
        Check(splitEnd > 0 && titleBarAt > splitEnd
            && mainXaml.Contains("x:Name=\"Navigation\" Grid.Row=\"0\" Grid.RowSpan=\"2\" Canvas.ZIndex=\"0\"", StringComparison.Ordinal)
            && mainXaml.Contains("x:Name=\"TitleBarSurface\" Grid.Row=\"0\" Canvas.ZIndex=\"50\" Background=\"Transparent\"", StringComparison.Ordinal)
            && mainXaml.Contains("x:Name=\"BrandCapsule\" UseLayoutRounding=\"True\" Height=\"40\" Padding=\"6,0,16,0\" CornerRadius=\"20\" Background=\"{ThemeResource StudioTopBarCapsuleBrush}\"", StringComparison.Ordinal)
            && mainXaml.Contains("x:Name=\"CenterNavCapsule\" UseLayoutRounding=\"True\" Grid.Column=\"1\" Canvas.ZIndex=\"20\" Height=\"40\" Padding=\"4,0\" CornerRadius=\"20\" Background=\"{ThemeResource StudioTopBarCapsuleBrush}\"", StringComparison.Ordinal)
            && mainXaml.Contains("x:Name=\"WindowCaptionCapsule\" UseLayoutRounding=\"True\" Height=\"40\" Padding=\"4,0\" CornerRadius=\"20\" Background=\"{ThemeResource StudioTopBarCapsuleBrush}\"", StringComparison.Ordinal)
            && mainXaml.Contains("x:Name=\"CommandOverlay\" Grid.RowSpan=\"2\" Canvas.ZIndex=\"100\"", StringComparison.Ordinal)
            && visualsCs.Contains("TitleBarSurface.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);", StringComparison.Ordinal)
            && visualsCs.Contains("UpdateContentViewportClip()", StringComparison.Ordinal)
            && visualsCs.Contains("CreateInsetClip", StringComparison.Ordinal)
            && titleBarCs.Contains("TitleBarLayoutCalculator.ComputeRegions", StringComparison.Ordinal)
            && titleBarCs.Contains("QueueTitleBarRegionsRefresh(force: true)", StringComparison.Ordinal),
            "顶部悬浮毛玻璃胶囊导航栏位于全高内容层之上（Grid.RowSpan=2 + Transparent 顶栏底 + AcrylicBrush 胶囊 + Canvas.ZIndex=50 + 强制刷新透传区）");
    }

    private static async Task<(string FlacPath, string Mp3Path, string WavPath)> TestRealAudioConversionsAsync(
        FormatConversionService service,
        string workRoot,
        string ffmpeg,
        string? ffprobe)
    {
        string audioDir = Directory.CreateDirectory(Path.Combine(workRoot, "audio")).FullName;
        string outDir = Directory.CreateDirectory(Path.Combine(audioDir, "out")).FullName;
        string srcWav = Path.Combine(audioDir, "tone.wav");

        RunTool(ffmpeg, "-hide_banner", "-nostdin", "-y", "-v", "error", "-f", "lavfi", "-i", "sine=frequency=440:duration=1", "-c:a", "pcm_s16le", srcWav);
        byte[] srcWavHash = SHA256.HashData(File.ReadAllBytes(srcWav));

        var resolver = new FormatOutputPathResolver();
        var toFlac = await service.ConvertAsync(new FormatConvertRequest(srcWav, FormatMediaCategory.Audio, "flac", outDir, ffmpeg, ffprobe), resolver);
        Check(toFlac.Success && File.Exists(toFlac.OutputPath) && File.ReadAllBytes(toFlac.OutputPath).AsSpan(0, 4).SequenceEqual("fLaC"u8),
            "真实音频 WAV → FLAC 无损转换成功");

        // 同名再转一次不覆盖
        var toFlacDup = await service.ConvertAsync(new FormatConvertRequest(srcWav, FormatMediaCategory.Audio, "flac", outDir, ffmpeg, ffprobe), resolver);
        Check(toFlacDup.Success && Path.GetFileName(toFlacDup.OutputPath) == "tone_1.flac" && File.Exists(toFlac.OutputPath),
            "同名输出自动加后缀 tone_1.flac 且不覆盖原输出");

        // FLAC → WAV 互转无损
        var toWav = await service.ConvertAsync(new FormatConvertRequest(toFlac.OutputPath, FormatMediaCategory.Audio, "wav", outDir, ffmpeg, ffprobe), resolver);
        Check(toWav.Success && File.Exists(toWav.OutputPath) && File.ReadAllBytes(toWav.OutputPath).AsSpan(0, 4).SequenceEqual("RIFF"u8),
            "真实音频 FLAC → WAV 互转无损成功");

        // MP3 / AAC / OGG
        var toMp3 = await service.ConvertAsync(new FormatConvertRequest(srcWav, FormatMediaCategory.Audio, "mp3", outDir, ffmpeg, ffprobe), resolver);
        var toAac = await service.ConvertAsync(new FormatConvertRequest(srcWav, FormatMediaCategory.Audio, "aac", outDir, ffmpeg, ffprobe), resolver);
        var toOgg = await service.ConvertAsync(new FormatConvertRequest(srcWav, FormatMediaCategory.Audio, "ogg", outDir, ffmpeg, ffprobe), resolver);
        Check(toMp3.Success && new FileInfo(toMp3.OutputPath).Length > 1000, "真实音频 WAV → MP3 转换成功");
        Check(toAac.Success && new FileInfo(toAac.OutputPath).Length > 1000, "真实音频 WAV → AAC 转换成功");
        Check(toOgg.Success && File.ReadAllBytes(toOgg.OutputPath).AsSpan(0, 4).SequenceEqual("OggS"u8), "真实音频 WAV → OGG 转换成功");

        Check(SHA256.HashData(File.ReadAllBytes(srcWav)).SequenceEqual(srcWavHash), "音频转换全程原文件分毫未动");
        return (toFlac.OutputPath, toMp3.OutputPath, srcWav);
    }

    private static async Task TestRealVideoConversionsAsync(
        FormatConversionService service,
        string workRoot,
        string ffmpeg,
        string? ffprobe)
    {
        string videoDir = Directory.CreateDirectory(Path.Combine(workRoot, "video")).FullName;
        string outDir = Directory.CreateDirectory(Path.Combine(videoDir, "out")).FullName;
        string srcMov = Path.Combine(videoDir, "sample.mov");
        string silentMp4 = Path.Combine(videoDir, "silent.mp4");

        RunTool(ffmpeg, "-hide_banner", "-nostdin", "-y", "-v", "error",
            "-f", "lavfi", "-i", "testsrc2=size=160x120:rate=10:duration=1",
            "-f", "lavfi", "-i", "sine=frequency=520:duration=1",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest", srcMov);
        RunTool(ffmpeg, "-hide_banner", "-nostdin", "-y", "-v", "error",
            "-f", "lavfi", "-i", "testsrc2=size=160x120:rate=10:duration=1",
            "-an", "-c:v", "libx264", "-pix_fmt", "yuv420p", silentMp4);

        var resolver = new FormatOutputPathResolver();
        MediaStreamInfo probed = await service.ProbeMediaAsync(srcMov, ffprobe);
        Check(probed.Probed && probed.HasVideo && probed.HasAudio && probed.VideoCodec == "h264", "ffprobe 准确探测源视频编码与音轨");

        // MOV → MP4 无损流复制
        var remuxMp4 = await service.ConvertAsync(new FormatConvertRequest(srcMov, FormatMediaCategory.Video, "mp4", outDir, ffmpeg, ffprobe, probed), resolver);
        Check(remuxMp4.Success && !remuxMp4.UsedTranscode && File.Exists(remuxMp4.OutputPath),
            "真实视频 MOV → MP4 无损流复制换封装（不触发转码）");

        // MOV → MKV 无损流复制
        var remuxMkv = await service.ConvertAsync(new FormatConvertRequest(srcMov, FormatMediaCategory.Video, "mkv", outDir, ffmpeg, ffprobe, probed), resolver);
        Check(remuxMkv.Success && !remuxMkv.UsedTranscode && File.Exists(remuxMkv.OutputPath),
            "真实视频 MOV → MKV 无损流复制换封装");

        // MOV (H.264+AAC) → WebM 必须转码并如实标记 UsedTranscode=true
        var transcodeWebm = await service.ConvertAsync(new FormatConvertRequest(srcMov, FormatMediaCategory.Video, "webm", outDir, ffmpeg, ffprobe, probed), resolver);
        Check(transcodeWebm.Success && transcodeWebm.UsedTranscode && File.Exists(transcodeWebm.OutputPath),
            "真实视频 MOV → WebM 必须重编码时如实标记 UsedTranscode=true");

        // 视频提取音频（MP3 + FLAC）
        var extractMp3 = await service.ConvertAsync(new FormatConvertRequest(srcMov, FormatMediaCategory.Video, "extract:mp3", outDir, ffmpeg, ffprobe, probed), resolver);
        var extractFlac = await service.ConvertAsync(new FormatConvertRequest(srcMov, FormatMediaCategory.Video, "extract:flac", outDir, ffmpeg, ffprobe, probed), resolver);
        Check(extractMp3.Success && new FileInfo(extractMp3.OutputPath).Length > 1000, "真实视频提取音频 MP3 成功");
        Check(extractFlac.Success && File.ReadAllBytes(extractFlac.OutputPath).AsSpan(0, 4).SequenceEqual("fLaC"u8), "真实视频提取无损音频 FLAC 成功");

        // 无音轨视频提取音频如实失败
        var noAudioFail = await service.ConvertAsync(new FormatConvertRequest(silentMp4, FormatMediaCategory.Video, "extract:mp3", outDir, ffmpeg, ffprobe), resolver);
        Check(!noAudioFail.Success && noAudioFail.ErrorMessage.Contains("音轨", StringComparison.Ordinal),
            "无音轨视频提取音频如实报明确原因");
    }

    private static async Task TestRealImageConversionsAsync(
        FormatConversionService service,
        string workRoot,
        string ffmpeg)
    {
        string imgDir = Directory.CreateDirectory(Path.Combine(workRoot, "image")).FullName;
        string outDir = Directory.CreateDirectory(Path.Combine(imgDir, "out")).FullName;
        string srcJpg = Path.Combine(imgDir, "photo.jpg");

        RunTool(ffmpeg, "-hide_banner", "-nostdin", "-y", "-v", "error",
            "-f", "lavfi", "-i", "testsrc2=size=128x96:rate=1:duration=1", "-frames:v", "1", "-update", "1", srcJpg);

        var resolver = new FormatOutputPathResolver();
        var toPng = await service.ConvertAsync(new FormatConvertRequest(srcJpg, FormatMediaCategory.Image, "png", outDir, ffmpeg, null), resolver);
        byte[] pngHead = File.ReadAllBytes(toPng.OutputPath);
        Check(toPng.Success && pngHead.Length > 8 && pngHead[0] == 0x89 && pngHead[1] == 0x50 && pngHead[2] == 0x4E && pngHead[3] == 0x47,
            "真实图片 JPG → PNG 无损转换成功");

        var toWebpLossless = await service.ConvertAsync(new FormatConvertRequest(toPng.OutputPath, FormatMediaCategory.Image, "webp-lossless", outDir, ffmpeg, null), resolver);
        byte[] webpBytes = File.ReadAllBytes(toWebpLossless.OutputPath);
        Check(toWebpLossless.Success && webpBytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) && webpBytes.AsSpan(8, 4).SequenceEqual("WEBP"u8),
            "真实图片 PNG → WebP 无损转换成功");

        var toWebpLossy = await service.ConvertAsync(new FormatConvertRequest(toPng.OutputPath, FormatMediaCategory.Image, "webp", outDir, ffmpeg, null), resolver);
        Check(toWebpLossy.Success && Path.GetFileName(toWebpLossy.OutputPath) == "photo_1.webp",
            "真实图片 PNG → WebP 有损转换成功且自动加后缀不覆盖");

        var toJpg = await service.ConvertAsync(new FormatConvertRequest(toPng.OutputPath, FormatMediaCategory.Image, "jpg", outDir, ffmpeg, null), resolver);
        byte[] jpgBytes = File.ReadAllBytes(toJpg.OutputPath);
        Check(toJpg.Success && jpgBytes.Length > 4 && jpgBytes[0] == 0xFF && jpgBytes[1] == 0xD8,
            "真实图片 PNG → JPG 转换成功");

        // Batch entry: one native request covers the whole batch, suffixing stays
        // safe, per-item cancellation/failures stay isolated and staging dirs vanish.
        string batchDir = Directory.CreateDirectory(Path.Combine(imgDir, "batch")).FullName;
        var batchResolver = new FormatOutputPathResolver();
        var cancelledItemCts = new CancellationTokenSource();
        cancelledItemCts.Cancel();
        var batchProgress = new List<(int Index, Double Percent)>();
        var batchItems = new[]
        {
            new FormatConvertBatchItem(new FormatConvertRequest(srcJpg, FormatMediaCategory.Image, "png", batchDir, ffmpeg, null)),
            new FormatConvertBatchItem(new FormatConvertRequest(srcJpg, FormatMediaCategory.Image, "png", batchDir, ffmpeg, null)),
            new FormatConvertBatchItem(new FormatConvertRequest(Path.Combine(imgDir, "missing.jpg"), FormatMediaCategory.Image, "png", batchDir, ffmpeg, null)),
            new FormatConvertBatchItem(new FormatConvertRequest(srcJpg, FormatMediaCategory.Image, "not-a-target", batchDir, ffmpeg, null)),
            new FormatConvertBatchItem(new FormatConvertRequest(srcJpg, FormatMediaCategory.Image, "jpg", batchDir, ffmpeg, null), cancelledItemCts.Token),
            new FormatConvertBatchItem(new FormatConvertRequest(srcJpg, FormatMediaCategory.Image, "jpg", batchDir, ffmpeg, null))
        };
        IReadOnlyList<FormatConvertResult> batchResults = await service.ConvertImagesBatchAsync(
            batchItems, batchResolver, (index, progress) => batchProgress.Add((index, progress.Percent)));
        Check(batchResults.Count == batchItems.Length && batchResults[0].Success && batchResults[1].Success
            && Path.GetFileName(batchResults[0].OutputPath) == "photo.png"
            && Path.GetFileName(batchResults[1].OutputPath) == "photo_1.png"
            && File.Exists(batchResults[0].OutputPath) && File.Exists(batchResults[1].OutputPath),
            "图片批量入口一次处理整批且同名输出自动顺延 _1");
        Check(!batchResults[2].Success && batchResults[2].ErrorMessage.Contains("源文件", StringComparison.Ordinal)
            && !batchResults[3].Success && batchResults[3].ErrorMessage.Contains("不支持的目标格式", StringComparison.Ordinal),
            "图片批量入口逐项返回校验失败");
        Check(batchResults[4].Cancelled && !batchResults[4].Success
            && batchResults[5].Success && Path.GetFileName(batchResults[5].OutputPath) == "photo.jpg"
            && File.Exists(batchResults[5].OutputPath),
            "图片批量入口单项取消不影响其余项并保留后缀顺延");
        Check(!Directory.EnumerateDirectories(batchDir, ".mtconv-stage-*").Any()
            && !Directory.EnumerateFiles(batchDir, ".mtconv_*").Any(),
            "图片批量入口清理同卷私有暂存目录");
        Check(batchProgress.Any(entry => entry.Index == 0 && entry.Percent == 15)
            && batchProgress.Any(entry => entry.Index == 1 && entry.Percent == 100),
            "图片批量入口逐项报告开始与完成进度");

        string[] beforeGlobalCancel = Directory.GetFiles(batchDir).OrderBy(path => path).ToArray();
        using var globalCancel = new CancellationTokenSource();
        globalCancel.Cancel();
        IReadOnlyList<FormatConvertResult> cancelledBatch = await service.ConvertImagesBatchAsync(
            [new FormatConvertRequest(srcJpg, FormatMediaCategory.Image, "png", batchDir, ffmpeg, null)],
            batchResolver, null, globalCancel.Token);
        Check(cancelledBatch.Count == 1 && cancelledBatch[0].Cancelled
            && Directory.GetFiles(batchDir).OrderBy(path => path).SequenceEqual(beforeGlobalCancel)
            && !Directory.EnumerateDirectories(batchDir, ".mtconv-stage-*").Any(),
            "图片批量入口全局取消整批停止且不留产物或暂存目录");
    }

    private static async Task TestEncryptedMusicChainsAsync(
        FormatConversionService service,
        string workRoot,
        string ffmpeg,
        string? ffprobe,
        string realFlacPath,
        string realMp3Path)
    {
        string encDir = Directory.CreateDirectory(Path.Combine(workRoot, "encrypted")).FullName;
        string outDir = Directory.CreateDirectory(Path.Combine(encDir, "out")).FullName;
        byte[] realFlac = File.ReadAllBytes(realFlacPath);
        byte[] realMp3 = File.ReadAllBytes(realMp3Path);

        var resolver = new FormatOutputPathResolver();

        // 1. 网易云 NCM（经典帧与扩展帧，不依赖 FFmpeg 原样无损还原）
        string ncmFlac = Path.Combine(encDir, "netease_classic.ncm");
        File.WriteAllBytes(ncmFlac, BuildSyntheticNcm(realFlac, "flac", extendedCoverFrame: false));
        var ncmRes1 = await service.ConvertAsync(new FormatConvertRequest(ncmFlac, FormatMediaCategory.EncryptedMusic, "restore", outDir, FfmpegPath: null, FfprobePath: null), resolver);
        Check(ncmRes1.Success && ncmRes1.OutputExtension == ".flac" && File.ReadAllBytes(ncmRes1.OutputPath).SequenceEqual(realFlac),
            "网易云 NCM（经典封面布局，无 FFmpeg）原样无损还原 FLAC 字节完全一致");

        string ncmExtMp3 = Path.Combine(encDir, "netease_ext.ncm");
        File.WriteAllBytes(ncmExtMp3, BuildSyntheticNcm(realMp3, "mp3", extendedCoverFrame: true));
        var ncmRes2 = await service.ConvertAsync(new FormatConvertRequest(ncmExtMp3, FormatMediaCategory.EncryptedMusic, "restore", outDir, FfmpegPath: null, FfprobePath: null), resolver);
        Check(ncmRes2.Success && ncmRes2.OutputExtension == ".mp3" && File.ReadAllBytes(ncmRes2.OutputPath).SequenceEqual(realMp3),
            "网易云 NCM（扩展封面布局）原样无损还原 MP3 字节完全一致");

        // NCM 损坏文件如实失败
        string badNcm = Path.Combine(encDir, "broken.ncm");
        File.WriteAllBytes(badNcm, Encoding.ASCII.GetBytes("CTENFDAM00badtruncated"));
        var badNcmRes = await service.ConvertAsync(new FormatConvertRequest(badNcm, FormatMediaCategory.EncryptedMusic, "restore", outDir, null, null), resolver);
        Check(!badNcmRes.Success && badNcmRes.ErrorMessage.Length > 0, "损坏的 NCM 如实报失败原因，不假装成功");

        // NCM（内含 FLAC）改选目标为 WAV → 解密后无损转 WAV
        var ncmToWav = await service.ConvertAsync(new FormatConvertRequest(ncmFlac, FormatMediaCategory.EncryptedMusic, "wav", outDir, ffmpeg, ffprobe), resolver);
        Check(ncmToWav.Success && ncmToWav.OutputExtension == ".wav" && File.ReadAllBytes(ncmToWav.OutputPath).AsSpan(0, 4).SequenceEqual("RIFF"u8),
            "加密音乐显式改选 WAV 目标后自动解密并无损转码");

        // 2. QQ 音乐 QMC1 静态表（qmcflac & qmc0）
        string qmcFlac = Path.Combine(encDir, "qq_static.qmcflac");
        byte[] qmcFlacEnc = (byte[])realFlac.Clone();
        new QmcDecryptor.StaticQmcCipher().Decrypt(qmcFlacEnc, 0);
        File.WriteAllBytes(qmcFlac, qmcFlacEnc);
        var qmcRes1 = await service.ConvertAsync(new FormatConvertRequest(qmcFlac, FormatMediaCategory.EncryptedMusic, "restore", outDir, null, null), resolver);
        Check(qmcRes1.Success && qmcRes1.OutputExtension == ".flac" && File.ReadAllBytes(qmcRes1.OutputPath).SequenceEqual(realFlac),
            "QQ 音乐 QMC1 (.qmcflac) 原样无损还原 FLAC 字节完全一致");

        // 3. QQ 音乐 QMC2 Map (V1 eKey 长度尾标, .mflac)
        byte[] mapKey = Enumerable.Range(0, 128).Select(i => (byte)((i * 19 + 7) & 0xFF)).ToArray();
        string ekeyV1 = BuildSyntheticQmcEKeyV1(mapKey);
        string mflacMap = Path.Combine(encDir, "qq_map.mflac");
        File.WriteAllBytes(mflacMap, BuildQmcWithLengthSuffix(realFlac, mapKey, ekeyV1));
        var mflacMapRes = await service.ConvertAsync(new FormatConvertRequest(mflacMap, FormatMediaCategory.EncryptedMusic, "restore", outDir, null, null), resolver);
        Check(mflacMapRes.Success && mflacMapRes.OutputExtension == ".flac" && File.ReadAllBytes(mflacMapRes.OutputPath).SequenceEqual(realFlac),
            "QQ 音乐 QMC2 Map (.mflac + V1 TC-TEA eKey) 原样无损还原 FLAC 字节完全一致");

        // 4. QQ 音乐 QMC2 RC4 (V2 eKey + QTag 尾标, .mflac0, key > 300B)
        byte[] rc4Key = Enumerable.Range(0, 512).Select(i => (byte)((i * 37 + 13) % 251 + 1)).ToArray();
        string ekeyV2 = BuildSyntheticQmcEKeyV2(rc4Key);
        string mflacRc4 = Path.Combine(encDir, "qq_rc4.mflac0");
        File.WriteAllBytes(mflacRc4, BuildQmcWithQTagSuffix(realFlac, rc4Key, ekeyV2));
        var mflacRc4Res = await service.ConvertAsync(new FormatConvertRequest(mflacRc4, FormatMediaCategory.EncryptedMusic, "restore", outDir, null, null), resolver);
        Check(mflacRc4Res.Success && mflacRc4Res.OutputExtension == ".flac" && File.ReadAllBytes(mflacRc4Res.OutputPath).SequenceEqual(realFlac),
            "QQ 音乐 QMC2 RC4 (.mflac0 + V2 TC-TEA + QTag) 原样无损还原 FLAC 字节完全一致");

        // QQ 音乐 TM2 / TM3
        string tm2File = Path.Combine(encDir, "qq_ios.tm2");
        byte[] tm2Bytes = new byte[64];
        Encoding.ASCII.GetBytes("QQMU____M4A ").CopyTo(tm2Bytes, 0);
        File.WriteAllBytes(tm2File, tm2Bytes);
        var tm2Res = await service.ConvertAsync(new FormatConvertRequest(tm2File, FormatMediaCategory.EncryptedMusic, "restore", outDir, null, null), resolver);
        Check(tm2Res.Success && tm2Res.OutputExtension == ".m4a" && File.ReadAllBytes(tm2Res.OutputPath).AsSpan(4, 4).SequenceEqual("ftyp"u8),
            "QQ 音乐 TM2 替换头部还原 M4A 成功");

        // QQ 音乐 STag（无内置密钥）如实报失败原因
        string stagFile = Path.Combine(encDir, "qq_no_key.mgg");
        byte[] stagBytes = new byte[128];
        for (int i = 0; i < 124; i++) stagBytes[i] = (byte)(i ^ 0x5A);
        Encoding.ASCII.GetBytes("STag").CopyTo(stagBytes, 124);
        File.WriteAllBytes(stagFile, stagBytes);
        var stagRes = await service.ConvertAsync(new FormatConvertRequest(stagFile, FormatMediaCategory.EncryptedMusic, "restore", outDir, null, null), resolver);
        Check(!stagRes.Success && stagRes.ErrorMessage.Contains("STag", StringComparison.Ordinal),
            "QQ 音乐 STag 无内置密钥文件如实报失败原因");

        // 5. 酷狗 KGM v3 & VPR & 双扩展名 .kgm.flac
        string kgmFile = Path.Combine(encDir, "kugou_v3.kgm");
        File.WriteAllBytes(kgmFile, BuildSyntheticKgmV3(realFlac, isVpr: false));
        var kgmRes = await service.ConvertAsync(new FormatConvertRequest(kgmFile, FormatMediaCategory.EncryptedMusic, "restore", outDir, null, null), resolver);
        Check(kgmRes.Success && kgmRes.OutputExtension == ".flac" && File.ReadAllBytes(kgmRes.OutputPath).SequenceEqual(realFlac),
            "酷狗 KGM v3 原样无损还原 FLAC 字节完全一致");

        string vprFile = Path.Combine(encDir, "kugou_vip.vpr");
        File.WriteAllBytes(vprFile, BuildSyntheticKgmV3(realMp3, isVpr: true));
        var vprRes = await service.ConvertAsync(new FormatConvertRequest(vprFile, FormatMediaCategory.EncryptedMusic, "restore", outDir, null, null), resolver);
        Check(vprRes.Success && vprRes.OutputExtension == ".mp3" && File.ReadAllBytes(vprRes.OutputPath).SequenceEqual(realMp3),
            "酷狗 VPR 原样无损还原 MP3 字节完全一致");

        // 6. 酷狗 KGG (v5) + 加密 KGMusicV3.db 全链路验证！
        string kggDir = Directory.CreateDirectory(Path.Combine(encDir, "kgg-case")).FullName;
        string kggDbPlain = Path.Combine(kggDir, "plain.db");
        string kggDbEncrypted = Path.Combine(kggDir, "KGMusicV3.db");
        const string sampleHash = "a0ecaf4a296ba889e48f3ffb01d70a8d";
        BuildTestKugouSqliteDb(kggDbPlain, sampleHash, ekeyV2);
        byte[] encDbBytes = KugouDbReader.EncryptDatabaseForTest(File.ReadAllBytes(kggDbPlain));
        File.WriteAllBytes(kggDbEncrypted, encDbBytes);

        string kggFile = Path.Combine(kggDir, "kugou_v5.kgg");
        File.WriteAllBytes(kggFile, BuildSyntheticKggV5(realFlac, sampleHash, rc4Key));
        var kggRes = await service.ConvertAsync(new FormatConvertRequest(
            kggFile, FormatMediaCategory.EncryptedMusic, "restore", outDir, null, null,
            DecryptOptions: new EncryptedMusicDecryptOptions { KggDatabasePath = kggDbEncrypted }), resolver);
        Check(kggRes.Success && kggRes.OutputExtension == ".flac" && File.ReadAllBytes(kggRes.OutputPath).SequenceEqual(realFlac),
            "酷狗 KGG (v5) + AES 页加密 KGMusicV3.db 纯托管解密还原 FLAC 字节完全一致");

        // KGG 缺数据库时如实报失败原因
        var kggMissingDb = await service.ConvertAsync(new FormatConvertRequest(
            kggFile, FormatMediaCategory.EncryptedMusic, "restore", outDir, null, null,
            DecryptOptions: new EncryptedMusicDecryptOptions { KggDatabasePath = Path.Combine(kggDir, "missing.db") }), resolver);
        Check(!kggMissingDb.Success && kggMissingDb.ErrorMessage.Contains("KGMusicV3.db", StringComparison.Ordinal),
            "酷狗 KGG 缺少密钥库时如实报失败原因");

        // 7. 酷我 KWM
        string kwmFile = Path.Combine(encDir, "kuwo_lossless.kwm");
        File.WriteAllBytes(kwmFile, BuildSyntheticKwm(realFlac, 9876543210123UL, "2000flac"));
        var kwmRes = await service.ConvertAsync(new FormatConvertRequest(kwmFile, FormatMediaCategory.EncryptedMusic, "restore", outDir, null, null), resolver);
        Check(kwmRes.Success && kwmRes.OutputExtension == ".flac" && File.ReadAllBytes(kwmRes.OutputPath).SequenceEqual(realFlac),
            "酷我 KWM 原样无损还原 FLAC 字节完全一致");
    }

    private static async Task TestCancellationCleanupAsync(
        FormatConversionService service,
        string workRoot,
        string ffmpeg,
        string? ffprobe,
        string srcWav)
    {
        string cancelDir = Directory.CreateDirectory(Path.Combine(workRoot, "cancel-out")).FullName;
        var resolver = new FormatOutputPathResolver();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var result = await service.ConvertAsync(
            new FormatConvertRequest(srcWav, FormatMediaCategory.Audio, "flac", cancelDir, ffmpeg, ffprobe),
            resolver, null, cts.Token);
        Check(result.Cancelled && !Directory.EnumerateFiles(cancelDir).Any(),
            "任务取消后立即终止且不残留半成品或临时文件");
    }

    private static byte[] BuildSyntheticNcm(byte[] audioPlain, string format, bool extendedCoverFrame)
    {
        byte[] coreKey = { 0x68, 0x7A, 0x48, 0x52, 0x41, 0x6D, 0x73, 0x6F, 0x35, 0x6B, 0x49, 0x6E, 0x62, 0x61, 0x78, 0x57 };
        byte[] metaKey = { 0x23, 0x31, 0x34, 0x6C, 0x6A, 0x6B, 0x5F, 0x21, 0x5C, 0x5D, 0x26, 0x30, 0x55, 0x3C, 0x27, 0x28 };
        byte[] rc4Key = Encoding.ASCII.GetBytes("test-ncm-rc4-key-2026");

        byte[] keyPlain = Encoding.ASCII.GetBytes("neteasecloudmusic").Concat(rc4Key).ToArray();
        byte[] keyEnc = NcmDecryptor.EncryptAesEcbForTest(keyPlain, coreKey);
        for (int i = 0; i < keyEnc.Length; i++) keyEnc[i] ^= 0x64;

        string metaJson = $"music:{{\"musicName\":\"Test\",\"format\":\"{format}\"}}";
        byte[] metaEnc = NcmDecryptor.EncryptAesEcbForTest(Encoding.UTF8.GetBytes(metaJson), metaKey);
        byte[] metaField = Encoding.ASCII.GetBytes("163 key(Don't modify):" + Convert.ToBase64String(metaEnc));
        for (int i = 0; i < metaField.Length; i++) metaField[i] ^= 0x63;

        byte[] keyBox = NcmDecryptor.BuildKeyBox(rc4Key);
        byte[] audioEnc = (byte[])audioPlain.Clone();
        for (int i = 0; i < audioEnc.Length; i++) audioEnc[i] ^= keyBox[i & 0xFF];

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(Encoding.ASCII.GetBytes("CTENFDAM"));
        bw.Write((ushort)0); // 2B gap
        bw.Write((uint)keyEnc.Length);
        bw.Write(keyEnc);
        bw.Write((uint)metaField.Length);
        bw.Write(metaField);
        bw.Write(new byte[5]); // 4B CRC + 1B gap
        byte[] fakeCover = { 0xFF, 0xD8, 0xFF, 0xE0, 0x01, 0x02, 0x03, 0x04 };
        if (extendedCoverFrame)
        {
            bw.Write((uint)(fakeCover.Length + 4)); // frameLen > coverLen
            bw.Write((uint)fakeCover.Length);
            bw.Write(fakeCover);
            bw.Write((uint)0x12345678); // extra trailing bytes inside cover frame
        }
        else
        {
            bw.Write((uint)0); // classic layout: 4 zero bytes + coverLen
            bw.Write((uint)fakeCover.Length);
            bw.Write(fakeCover);
        }
        bw.Write(audioEnc);
        bw.Flush();
        return ms.ToArray();
    }

    private static string BuildSyntheticQmcEKeyV1(byte[] plainKey)
    {
        byte[] simpleKey = QmcDecryptor.SimpleMakeKey(106, 8);
        byte[] teaKey = new byte[16];
        for (int i = 0; i < 8; i++)
        {
            teaKey[i << 1] = simpleKey[i];
            teaKey[(i << 1) + 1] = plainKey[i];
        }
        byte[] teaEnc = QmcDecryptor.EncryptTencentTeaForTest(plainKey.AsSpan(8), teaKey);
        byte[] raw = plainKey.Take(8).Concat(teaEnc).ToArray();
        return Convert.ToBase64String(raw);
    }

    private static string BuildSyntheticQmcEKeyV2(byte[] plainKey)
    {
        string v1B64 = BuildSyntheticQmcEKeyV1(plainKey);
        byte[] k1 = { 0x33, 0x38, 0x36, 0x5A, 0x4A, 0x59, 0x21, 0x40, 0x23, 0x2A, 0x24, 0x25, 0x5E, 0x26, 0x29, 0x28 };
        byte[] k2 = { 0x2A, 0x2A, 0x23, 0x21, 0x28, 0x23, 0x24, 0x25, 0x26, 0x5E, 0x61, 0x31, 0x63, 0x5A, 0x2C, 0x54 };
        byte[] step2 = QmcDecryptor.EncryptTencentTeaForTest(Encoding.ASCII.GetBytes(v1B64), k2);
        byte[] step1 = QmcDecryptor.EncryptTencentTeaForTest(step2, k1);
        byte[] v2Raw = Encoding.ASCII.GetBytes("QQMusic EncV2,Key:").Concat(step1).ToArray();
        return Convert.ToBase64String(v2Raw);
    }

    private static byte[] BuildQmcWithLengthSuffix(byte[] plainAudio, byte[] derivedKey, string ekey)
    {
        byte[] enc = (byte[])plainAudio.Clone();
        QmcDecryptor.CreateCipherFromDerivedKey(derivedKey).Decrypt(enc, 0);
        byte[] ekeyBytes = Encoding.ASCII.GetBytes(ekey);
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(enc);
        bw.Write(ekeyBytes);
        bw.Write((uint)ekeyBytes.Length);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildQmcWithQTagSuffix(byte[] plainAudio, byte[] derivedKey, string ekey)
    {
        byte[] enc = (byte[])plainAudio.Clone();
        QmcDecryptor.CreateCipherFromDerivedKey(derivedKey).Decrypt(enc, 0);
        byte[] metaBytes = Encoding.ASCII.GetBytes($"{ekey},123456,2");
        using var ms = new MemoryStream();
        ms.Write(enc);
        ms.Write(metaBytes);
        Span<byte> lenBe = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(lenBe, (uint)metaBytes.Length);
        ms.Write(lenBe);
        ms.Write(Encoding.ASCII.GetBytes("QTag"));
        return ms.ToArray();
    }

    private static byte[] BuildSyntheticKgmV3(byte[] plainAudio, bool isVpr)
    {
        byte[] header = new byte[0x44];
        (isVpr ? KgmDecryptor.VprMagic : KgmDecryptor.KgmMagic).CopyTo(header, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x10, 4), 0x44);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x14, 4), 3);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x18, 4), 1);
        byte[] cryptoKey = { 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0x11, 0x22 };
        cryptoKey.CopyTo(header, 0x2C);

        byte[] slotBox = KgmDecryptor.KugouMd5(KgmDecryptor.V3Slot1Key);
        byte[] fileBox = new byte[17];
        KgmDecryptor.KugouMd5(cryptoKey).CopyTo(fileBox, 0);
        fileBox[16] = 0x6B;

        byte[] enc = (byte[])plainAudio.Clone();
        for (int i = 0; i < enc.Length; i++)
        {
            uint pos = (uint)i;
            byte b = enc[i];
            b ^= (byte)(pos ^ (pos >> 8) ^ (pos >> 16) ^ (pos >> 24));
            b ^= slotBox[i % slotBox.Length];
            // 逆向 b ^= (b << 4)：高 4 位异或低 4 位（其实 b ^= b<<4 本身就是对合！）
            b ^= (byte)(b << 4);
            b ^= fileBox[i % fileBox.Length];
            enc[i] = b;
        }
        return header.Concat(enc).ToArray();
    }

    private static byte[] BuildSyntheticKggV5(byte[] plainAudio, string audioHash, byte[] derivedKey)
    {
        byte[] hashBytes = Encoding.ASCII.GetBytes(audioHash);
        int audioOffset = 0x48 + hashBytes.Length;
        byte[] header = new byte[audioOffset];
        KgmDecryptor.KgmMagic.CopyTo(header, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x10, 4), (uint)audioOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x14, 4), 5);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x44, 4), (uint)hashBytes.Length);
        hashBytes.CopyTo(header, 0x48);

        byte[] enc = (byte[])plainAudio.Clone();
        QmcDecryptor.CreateCipherFromDerivedKey(derivedKey).Decrypt(enc, 0);
        return header.Concat(enc).ToArray();
    }

    private static void BuildTestKugouSqliteDb(string dbPath, string audioHash, string ekey)
    {
        // 用本机 Python 标准库 sqlite3 生成真实 1024B 页大小的 SQLite 3 数据库
        string pyScript =
            "import sqlite3, sys\n" +
            "con = sqlite3.connect(sys.argv[1])\n" +
            "con.execute('PRAGMA page_size = 1024')\n" +
            "con.execute('CREATE TABLE ShareFileItems (Id INTEGER PRIMARY KEY, FileName TEXT, EncryptionKeyId TEXT, EncryptionKey TEXT)')\n" +
            "con.execute('INSERT INTO ShareFileItems (FileName, EncryptionKeyId, EncryptionKey) VALUES (?, ?, ?)', ('demo.kgg', sys.argv[2], sys.argv[3]))\n" +
            "con.commit()\n" +
            "con.close()\n";
        RunTool("python", "-c", pyScript, dbPath, audioHash, ekey);
    }

    private static byte[] BuildSyntheticKwm(byte[] plainAudio, ulong keyVal, string formatHint)
    {
        byte[] header = new byte[0x400];
        Encoding.ASCII.GetBytes("yeelion-kuwo-tme").CopyTo(header, 0);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(0x18, 8), keyVal);
        Encoding.ASCII.GetBytes(formatHint).CopyTo(header, 0x30);

        byte[] mask = KwmDecryptor.GenerateMask(header.AsSpan(0x18, 8));
        byte[] enc = (byte[])plainAudio.Clone();
        for (int i = 0; i < enc.Length; i++) enc[i] ^= mask[i & 0x1F];
        return header.Concat(enc).ToArray();
    }

    private static void RunTool(string exe, params string[] arguments)
    {
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string arg in arguments) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动工具：" + exe);
        string stdout = process.StandardOutput.ReadToEnd();
        string stderr = process.StandardError.ReadToEnd();
        if (!process.WaitForExit(30000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"工具执行超时：{exe}");
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"工具退出码 {process.ExitCode} ({exe}): {stderr} {stdout}");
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
