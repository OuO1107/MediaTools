#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using MediaTools.Modules.Lut;
using MediaTools.Services.Lut;

/// <summary>
/// 返工自测 B——分离 LUT（#4 拖放 / #5 抽帧 / #6 GPU 与滑杆真生效）。
/// 与 Stage4TimelineLutSelfTest.cs 完全独立（不改它，零冲突）。
/// 参数：0=仓库根、1=证据目录（必须是项目内的新目录）、2=FFmpeg。
/// </summary>
internal static class LutSplitReworkSelfTest
{
    private static int _checks;

    private static void Check(bool value, string label)
    {
        if (!value) throw new InvalidOperationException("FAIL " + label);
        _checks++;
        Console.WriteLine("PASS " + label);
    }

    private static void Note(string label, object value) => Console.WriteLine("NOTE " + label + " = " + value);

    public static int Main(string[] args)
    {
        if (args.Length != 3) throw new ArgumentException("参数：仓库根、证据目录、FFmpeg");
        string root = Path.GetFullPath(args[0]), evidence = Path.GetFullPath(args[1]);
        string archive = root + "-archive" + Path.DirectorySeparatorChar;
        if ((!evidence.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && !evidence.StartsWith(archive, StringComparison.OrdinalIgnoreCase)) || Directory.Exists(evidence))
            throw new ArgumentException("证据目录必须是本项目或其外部归档目录内的新目录");
        Directory.CreateDirectory(evidence);
        string ffmpeg = Path.GetFullPath(args[2]);
        Console.WriteLine($"LutSplitReworkSelfTest 开始 {DateTimeOffset.Now:yyyy-MM-ddTHH:mm:sszzz}");
        Console.WriteLine($"root={root}\nevidence={evidence}\nffmpeg={ffmpeg}");

        StaticChecks(root);
        string cube = CubeChecks(evidence);
        string cache = Path.Combine(evidence, "BuiltInLuts");
        foreach (var preset in BuiltInLuts.All)
        {
            string alias = "builtin:" + preset.Id;
            string foreign = Path.Combine(evidence, preset.FileName);
            File.Copy(cube, foreign);
            Check(BuiltInLuts.IsBuiltInCubePath(alias) && BuiltInLuts.FormatDisplayName(alias) == preset.DisplayName
                && BuiltInLuts.IsBuiltInCubePath(Path.Combine(cache, preset.FileName), cache)
                && !BuiltInLuts.IsBuiltInCubePath(foreign, cache) && BuiltInLuts.FormatDisplayName(foreign, cache) == preset.FileName,
                "已知 ID 和可信缓存保留内置身份，同名目录文件独立 " + preset.Id);
        }
        var generated = new string[12];
        Parallel.For(0, generated.Length, index => generated[index] = BuiltInLuts.EnsureCubeFile(BuiltInLuts.All[index % 2].Id, cache));
        Check(generated.Distinct().Count() == 2 && generated.Distinct().All(path => CubeLut.Load(path).Values.Length == 35937)
            && !Directory.EnumerateFiles(cache, "*.tmp").Any(), "12 路并发冷启动复用两份完整内置 LUT，无临时残留");
        using (FileStream truncated = File.OpenWrite(generated[0])) truncated.SetLength(112000);
        string repaired = BuiltInLuts.EnsureCubeFile(BuiltInLuts.All[0].Id, cache);
        Check(CubeLut.Load(repaired).Values.Length == 35937, "截断至 112000 字节的缓存自动重建为 35937 点");
        PreviewChecks(evidence, cube);
        SizingChecks();
        FrameChecks(evidence, ffmpeg);
        ExportChecks(evidence, cube);

        Console.WriteLine($"LutSplitReworkSelfTest: {_checks} checks PASS at {DateTimeOffset.Now:yyyy-MM-ddTHH:mm:sszzz}");
        return 0;
    }

    // ——— #4 / #5 / #6 的接线静态证据：确认页面真的接上了服务层，而不是又写回两套实现 ———
    private static void StaticChecks(string root)
    {
        string pages = Path.Combine(root, "winui/src/MediaTools.WinUI/Pages");
        static string Read(string path) => File.ReadAllText(path).Replace("\r\n", "\n");
        string xaml = Read(Path.Combine(pages, "LutSplitPage.xaml"));
        string page = Read(Path.Combine(pages, "LutSplitPage.xaml.cs"));
        string studio = Read(Path.Combine(pages, "LutSplitPage.Studio.cs"));
        Check(studio.Contains("StudioInputFocus.IsEditing(FocusManager.GetFocusedElement") && studio.Contains("args.Handled || _flyoutOpen || InputFocused()"), "下拉框、复合输入、弹窗和已处理键不触发局部播放");
        Check(studio.Contains("PreviewKeyDown += OnStudioPreviewKeyDown") && studio.Contains("args.Key != VirtualKey.Space || !_active || args.Handled || _flyoutOpen || InputFocused()") && !studio.Contains("args.Key == VirtualKey.Space"),
            "空格在页级预览阶段统一接管播放暂停，按钮收不到空格激活");
        Check(xaml.Contains("IsTabStop=\"True\"") && studio.Contains("PointerReleasedEvent") && studio.Contains("Focus(FocusState.Programmatic)"),
            "页根可接收焦点，鼠标点完按钮后焦点归还页面");
        Check(studio.Contains("Task.Run(() => ReadCubeDirectory") && !studio.Contains(".Take(500)"), "后台读完整 LUT 目录，支持超过五百项");
        Check(studio.Contains("_lutDirectoryCache.LoadForRoot") && studio.Contains("cacheStore!.SaveForRoot"),
            "分离 LUT 页已接入 cube 目录持久化缓存（缓存优先+后台刷新）");
        string backupCs = Read(Path.Combine(root, "winui/src/MediaTools.WinUI/Settings/ConfigBackupService.cs"));
        Check(!backupCs.Contains("lut-directory-cache", StringComparison.OrdinalIgnoreCase), "配置导出不包含 LUT 目录缓存");

        // LUT 目录持久化缓存运行时验证（缺失、损坏、schema 不符、命中与 mtime+size 失效）。
        string lutCachePath = Path.Combine(Path.GetTempPath(), "mediatools-lut-dir-cache-" + Guid.NewGuid().ToString("N") + ".json");
        string lutTempDir = Path.Combine(Path.GetTempPath(), "mediatools-lut-dir-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(lutTempDir);
            string sampleCube = Path.Combine(lutTempDir, "sample.cube");
            File.WriteAllText(sampleCube, "LUT_3D_SIZE 33\n0 0 0\n");
            var dirCache = new LutDirectoryCache(lutCachePath);
            Check(dirCache.LoadForRoot(lutTempDir).Count == 0, "LUT 目录缓存缺失时返回空列表");
            File.WriteAllText(lutCachePath, "{broken");
            Check(dirCache.LoadForRoot(lutTempDir).Count == 0, "LUT 目录缓存损坏时静默丢弃");
            File.WriteAllText(lutCachePath, "{\"SchemaVersion\":99,\"SavedAt\":\"2026-12-24T00:00:00+08:00\",\"Payload\":{\"RootPath\":\"C:\\\\x\",\"Entries\":[]}}");
            Check(dirCache.LoadForRoot(lutTempDir).Count == 0, "LUT 目录缓存 schema 不符时静默丢弃");
            Check(LutDirectoryCache.TryStat(sampleCube, out long len, out long ticks), "LUT 目录缓存 TryStat 成功");
            Check(dirCache.SaveForRoot(lutTempDir, new[] { new LutDirectoryCacheEntry(sampleCube, len, ticks, 33) }), "LUT 目录缓存保存成功");
            var loaded = dirCache.LoadForRoot(lutTempDir + Path.DirectorySeparatorChar);
            Check(loaded.Count == 1 && loaded[0].GridSize == 33 && LutDirectoryCache.MatchesFile(loaded[0], len, ticks),
                "LUT 目录缓存重载命中且保留网格尺寸");
            Check(!LutDirectoryCache.MatchesFile(loaded[0], len + 1, ticks) && !LutDirectoryCache.MatchesFile(loaded[0], len, ticks + 1),
                "LUT 目录缓存按 mtime+size 准确判定失效");
        }
        finally
        {
            try { if (File.Exists(lutCachePath)) File.Delete(lutCachePath); } catch (IOException) { }
            try { if (Directory.Exists(lutTempDir)) Directory.Delete(lutTempDir, true); } catch (IOException) { }
        }
        Check(studio.Contains("2 => items.OrderByDescending(item => item.IsFavorite).ThenBy(item => item.RecentRank).ThenBy(item => item.DefaultOrder)"),
            "最近使用排序先将收藏置顶，组内再比较最近使用名次和原顺序");
        int restore = page.IndexOf("_slog3BaseEnabled = previous.Slog3 && !isBuiltIn", StringComparison.Ordinal);
        Check(studio.Contains("audition: (targetMode, _preFlyoutSlog3Base)") && restore > page.IndexOf("_cachedCube = cube;", StringComparison.Ordinal)
            && restore < page.IndexOf("QueuePreview();", restore, StringComparison.Ordinal), "Esc 在版本校验和原 LUT 就绪后、预览前还原前置开关");
        string gpu = Read(Path.Combine(pages, "LutSplitPage.Gpu.cs"));
        string frameRenderer = Read(Path.Combine(root, "winui/src/MediaTools.Services/Lut/LutFrameRenderer.cs"));
        string engine = Read(Path.Combine(root, "winui/src/MediaTools.Services/Lut/GpuLutPreviewEngine.cs"));
        // 服务层按职责拆成引擎 / 帧渲染器 / CUBE 数据 / 参数映射 / 拖放分派 / 抽帧阶梯。
        // 断言跟着职责走，检查项一条不减（拆文件前它们都在 GpuLutPreviewEngine.cs 里）。
        string cubeData = Read(Path.Combine(root, "winui/src/MediaTools.Services/Lut/CubeLut.cs"));
        string frameStair = Read(Path.Combine(root, "winui/src/MediaTools.Services/Lut/LutFrameExtraction.cs"));
        string renderer = Read(Path.Combine(root, "winui/src/MediaTools.Services/Lut/D3D11LutRenderer.cs"));

        // #4：整页/预览区/卡片三处都是拖放靶子，且处理器自己吃掉事件
        Check(xaml.Contains("x:Name=\"PageRoot\"") && xaml.Contains("AllowDrop=\"True\"") && xaml.Contains("Drop=\"OnPageDrop\"")
            && xaml.Contains("DragOver=\"OnPageDragOver\""), "#4 页面根容器挂 AllowDrop + DragOver + Drop");
        Check(xaml.Contains("AllowDrop=\"True\" DragOver=\"OnViewportDragOver\" DragLeave=\"OnPageDragLeave\" Drop=\"OnPageDrop\""),
            "#4 预览区 Border 同样可放置");
        Check(xaml.Contains("x:Name=\"LutDropZone\"") && xaml.Contains("Drop=\"OnLutDrop\""), "#4 LUT 卡片保留独立靶子");
        Check(page.Contains("args.Handled = true;   // 关键"), "#4 Drop 里同步置 Handled，阻断冒泡到壳层");
        Check(page.Contains("private void OnPageDragOver") && page.Contains("args.Handled = true;\n            bool accept"),
            "#4 DragOver 里同步置 Handled");
        Check(page.Contains("LutDropClassifier.Plan(paths)") && page.Contains("await OpenReferenceAsync(plan.MediaPath)"),
            "#4 统一分派：先装 LUT 再装参考素材");
        Check(page.Contains("private async Task OpenReferenceAsync(string path)") && page.Contains("await OpenReferenceAsync(path)"),
            "#4 选择器与拖放共用 OpenReferenceAsync");
        Check(!page.Contains("请拖入一个 .cube 文件"), "#4 旧「只认单个 .cube」提示已删除");

        // #5：位置留安全余量 + 走服务层容错阶梯 + 页面里不再有单发 -ss 命令
        Check(page.Contains("LutFrameExtraction.TailMarginMilliseconds") && page.Contains("Math.Max(3 * VideoStepMilliseconds, LutFrameExtraction.TailMarginMilliseconds)"),
            "#5 MaximumPosition 离片尾留安全余量");
        Check(page.Contains("LutFrameExtraction.TryExtract("), "#5 抽帧改走服务层容错阶梯");
        Check(!page.Contains("\"-hide_banner -loglevel error -nostdin -n -ss \""), "#5 页面里旧的单发 -ss 命令已移除");
        Check(frameStair.Contains("public static long ClampToSafe") && frameStair.Contains("TailMarginMilliseconds = 500"),
            "#5 抽帧时间戳按 500ms 安全余量夹紧");
        Check(frameStair.Contains("-err_detect ignore_err") && frameStair.Contains("+discardcorrupt"), "#5 ffmpeg 命令行带容错参数");

        // #6：模式/滑杆映射只有一份实现；渲染严格校验 + 结果自检 + 如实报后端
        string ownership = Read(Path.Combine(root, "winui/src/MediaTools.Services/Lut/LutFrameOwnership.cs"));
        Check(!gpu.Contains("MapPreviewCube") && frameRenderer.Contains("LutPreviewMapper.Map(source, settings, token)")
            && page.Contains("LutVideoPreview.PlayAsync") && page.Contains("PresentFrameAsync"),
            "#6 播放、暂停和静态预览共用帧渲染器与参数映射");
        Check(gpu.Contains("LutFrameDelivery") && gpu.Contains("LutFrameCacheSlot _frameCache")
            && gpu.Contains("deliveryForUi.TransferToCache(_frameCache)") && gpu.Contains("delivery.Complete()")
            && gpu.Contains("_frameCache.AcquireLoan(lease)") && !gpu.Contains("_cachedFramePool"),
            "帧所有权单槽和唯一转移点：PresentFrameAsync/缓存预览经由 delivery/loan 闭合，无旧原始 pool 提前归还");
        Check(page.Contains("new LutFrameDelivery(frameLease)") && page.Contains("if (!handedOff) delivery.Complete()")
            && page.Contains("handedOff = true;") && page.Contains("long framePositionMs = frame.PositionMs;")
            && page.Contains("_positionMilliseconds = framePositionMs;") && !page.Contains("if (!consumed) lease.Release()")
            && page.IndexOf("long framePositionMs = frame.PositionMs;", StringComparison.Ordinal) < page.IndexOf("handedOff = true;", StringComparison.Ordinal)
            && page.IndexOf("_positionMilliseconds = framePositionMs;", StringComparison.Ordinal) > page.IndexOf("handedOff = true;", StringComparison.Ordinal),
            "播放循环 yield 后交给 delivery，调用 PresentFrameAsync 前异常只 Complete 一次，调用后不再读取 frame 像素");
        Check(ownership.Contains("class LutFrameDelivery") && ownership.Contains("TransferToCache") && ownership.Contains("class LutFrameCacheSlot")
            && ownership.Contains("AcquireTrackedLoan") && ownership.Contains("IsReturned") && ownership.Contains("LutFrameCacheSlot"),
            "LutFrameOwnership 提供 lease/loan/单槽缓存/交付事务与归还后 fail-closed 拒绝");
        int renderAwait = gpu.IndexOf("await renderer.RenderAsync(frame", StringComparison.Ordinal);
        int transferPoint = gpu.IndexOf("deliveryForUi.TransferToCache(_frameCache)", StringComparison.Ordinal);
        Check(renderAwait > 0 && transferPoint > renderAwait && gpu.Contains(".ConfigureAwait(false);")
            && gpu.Contains("using (var loan = delivery.AcquireLoan())") && gpu.Contains("using (var loan = _frameCache.AcquireLoan(lease))"),
            "后台 RenderAsync/UI dispatch 均在 loan 内，TransferToCache 只在 UI 发布成功后执行");
        Check(gpu.IndexOf("oldLease = deliveryForUi.TransferToCache", StringComparison.Ordinal) > 0
            && gpu.IndexOf("oldLease.Release()", StringComparison.Ordinal) > gpu.IndexOf("oldLease = deliveryForUi.TransferToCache", StringComparison.Ordinal),
            "旧缓存 owner 在槽外释放，不在 TransferToCache 内嵌套 Return");
        Check(frameRenderer.Contains("byte[] input = restored ?? frame.Rgba;")
            && frameRenderer.Contains("engine.RenderCore(input, frame.Width, frame.Height, _mapped, 1f,")
            && frameRenderer.Contains("RenderCore(frame.Rgba, frame.Width, frame.Height, baseLut, 1f,"),
            "#6 原始帧与还原帧共用目标映射，两级 strength 显式传 1");
        Check(cubeData.Contains("MaxDeviationFromIdentity") && engine.Contains("GPU 输出与原图逐字节相同"),
            "#6 引擎有「输出等于输入」自检");
        Check(engine.Contains("GPU 回读整帧 alpha 全为 0") && engine.Contains("CPU 回退"), "#6 静默失败即回退 CPU 并如实报后端");
        Check(frameRenderer.Contains("new LutRenderedFrame(original, graded, frame.Width, frame.Height, engine.ShortDisplayBackend)")
            && frameRenderer.Contains("GetEngine().ShortDisplayBackend"), "界面渲染标签走精简后端名，不拼显卡型号");
        string videoPreview = Read(Path.Combine(root, "winui/src/MediaTools.Services/Lut/LutVideoPreview.cs"));
        Check(!videoPreview.Contains("-hwaccel") && !videoPreview.Contains("d3d11va") && !videoPreview.Contains("dxva2"),
            "视频帧解码未启用硬件解码，与界面 FFmpeg 解码标签一致");
        Check(gpu.Contains("FFmpeg 解码") && (gpu.Contains("{rendered.Backend} LUT") || gpu.Contains("{renderedFrame.Backend} LUT")) && !gpu.Contains("AdapterName"),
            "底部标签准确区分 FFmpeg 解码与 LUT GPU 后处理且不显示显卡名");
        Check(xaml.Contains("x:Name=\"PositionSlider\"") && xaml.Contains("MinWidth=\"120\"")
            && xaml.Contains("x:Name=\"RenderMsText\"") && xaml.Contains("Typography.NumeralAlignment=\"Tabular\""),
            "底部时间线设最小宽度，遥测文字使用等宽数字防止抖动");
        Check(page.Contains("LutAudioPreview.TryStart") && page.Contains("_videoHasAudio") && page.Contains("无音轨，已降级为静音视频时钟"),
            "LUT 视频播放接入音频预览及无音轨降级日志");
        Check(renderer.Contains("HRESULT=0x") && Regex.Matches(renderer, @"Check\(|NonNull\(|InvalidOperationException\(").Count >= 20,
            "#6 D3D11 每个返回 HRESULT 的调用都校验");
        Check(!renderer.Contains("Method(_context, 110)") && renderer.Contains("Method(_context, 111)"),
            "#6 不再误用 110(ClearState) 当 Flush");
        Check(renderer.Contains("Grid.Load(int4(") && !renderer.Contains("Grid.SampleLevel"), "#6 着色器手写三线性，对齐 CPU 采样");

        // 1.0.90 五项真机问题回归契约
        string mpv = Read(Path.Combine(root, "winui/src/MediaTools.Services/Lut/MpvSoftwarePlayer.cs"));
        string mainWindow = Read(Path.Combine(root, "winui/src/MediaTools.WinUI/MainWindow.xaml.cs"));
        Check(mpv.Contains("\"hwdec-codecs\", \"all\"") && mpv.Contains("RenderIfReady") && mpv.Contains("HasOpaquePixel"),
            "MPV 启用全编码硬解、按帧更新渲染并拦截首帧未就绪全零缓冲");
        Check(page.Contains("player.Matches(mpvPath!, _videoPath") && page.Contains("player.Pause(true);")
            && page.Contains("_scrubbingPosition") && page.Contains("_resumePlaybackAfterScrub")
            && page.Contains("OnPositionThumbDragStarted") && page.Contains("OnPositionThumbDragCompleted")
            && page.Contains("if (args.Pointer.IsInContact) return;"),
            "LUT 页热复用 MPV 实例防暂停闪黑，并在拖动进度条后恢复拖动前播放状态");
        Check(xaml.Contains("x:Name=\"PreviewBackendBox\"") && xaml.Contains("Placement=\"TopEdgeAlignedLeft\"")
            && xaml.Contains("RadioMenuFlyoutItem"),
            "左下角预览后端选择器向上弹出，避免被窗口底部截断");
        Check(mainWindow.Contains("UpdateTitleBarCentering") && mainWindow.Contains("t.ShowInTitleBar")
            && page.Contains("showInTitleBar: false"),
            "顶部导航岛居中锁定且 LUT 页即时预览/播放不再触发顶栏任务胶囊抖动");
    }

    // ——— 真实生成的 64³ 非单位 .cube ———
    private static void SizingChecks()
    {
        var landscape = LutPreviewSizing.Resolve(3840, 2160, 1600, 900);
        Check(landscape.Width == 1600 && landscape.Height == 900, "4K 横屏按预览区物理像素缩放到 1600x900，不再写死 900");
        var portrait = LutPreviewSizing.Resolve(2160, 3840, 1600, 900);
        Check(portrait.Width == 506 && portrait.Height == 900, "竖屏素材保持竖幅并完整放入预览区");
        var small = LutPreviewSizing.Resolve(1280, 720, 2560, 1440);
        Check(small.Width == 1280 && small.Height == 720, "预览区大于源时不放大，保持源分辨率");
        var huge = LutPreviewSizing.Resolve(7680, 4320, 8000, 5000);
        Check(huge.Width == 3840 && huge.Height == 2160, "超 4K 源长边封顶 3840");
        Check(LutPreviewSizing.NormalizeFps(59.94) == 59.94 && LutPreviewSizing.NormalizeFps(0) == 24, "源帧率保留并夹紧异常值");
        Check(LutPreviewSizing.BuildFilter(506, 900).Contains("scale=506:900", StringComparison.Ordinal)
            && LutPreviewSizing.BuildContainFilter(1600, 900).Contains("min(1600,iw)", StringComparison.Ordinal), "FFmpeg 缩放滤镜按目标尺寸生成");
    }

    private static string CubeChecks(string evidence)
    {
        string path = Path.Combine(evidence, "强偏色黑金64.cube");
        const int size = 64;
        var text = new StringBuilder("TITLE \"强偏色黑金 64³\"\nLUT_3D_SIZE 64\nDOMAIN_MIN 0.000000 0.000000 0.000000\nDOMAIN_MAX 1.000000 1.000000 1.000000\n", 64 * 1024 * 1024);
        for (int blue = 0; blue < size; blue++)
            for (int green = 0; green < size; green++)
                for (int red = 0; red < size; red++)
                {
                    float r = red / (size - 1f), g = green / (size - 1f), b = blue / (size - 1f);
                    text.Append(Format(StrongRed(r, g, b))).Append(' ')
                        .Append(Format(StrongGreen(r, g, b))).Append(' ')
                        .Append(Format(StrongBlue(r, g, b))).Append('\n');
                }
        File.WriteAllText(path, text.ToString(), new UTF8Encoding(false));
        Check(new FileInfo(path).Length > 5_000_000, "真实生成 64³ 非单位 .cube 落盘");

        CubeLut lut = CubeLut.Load(path);
        Check(lut.Size == 64 && lut.Values.Length == 64 * 64 * 64, "64³ 采样点数正确");
        Check(lut.Title.Contains("黑金"), "TITLE 中文解析正确");
        float deviation = lut.MaxDeviationFromIdentity();
        Note("cube MaxDeviationFromIdentity/255", (deviation * 255).ToString("0.0"));
        Check(deviation * 255 > 30, "该 LUT 与恒等 LUT 的偏离 > 30/255（非单位阵）");

        // 恒等 LUT：引擎必须判定「输出等于输入是正确行为」，不能误报警回退
        var identity = new CubeLut(2, Identity(size: 2), "identity", Vector3.Zero, Vector3.One);
        Check(identity.MaxDeviationFromIdentity() == 0, "恒等 LUT 偏离为 0");
        CubeRoundTripChecks(evidence);
        return path;
    }

    private static void CubeRoundTripChecks(string evidence)
    {
        const string header = "LUT_3D_SIZE 2\n";
        const string nodes = "0 0 0\n1 0 0\n0 1 0\n1 1 0\n0 0 1\n1 0 1\n0 1 1\n1 1 1\n";
        var service = new LutSplitService();
        string path = Path.Combine(evidence, "域测试.cube");
        string output = Path.Combine(evidence, "重读.cube");
        foreach (string bad in new[] { "LUT_3D_SIZE", "DOMAIN_MIN 0", "LUT_3D_SIZE 9999999", nodes,
            header + "DOMAIN_MAX 0 1 1\n" + nodes, header + "NaN 0 0\n" + nodes[6..],
            header + nodes + "1 1 1\n", header + nodes[..12] })
        {
            File.WriteAllText(path, bad);
            string message = string.Empty;
            try { CubeLut.Load(path); }
            catch (InvalidDataException error) { message = error.Message; }
            var rejected = service.Run(new("export", path, output));
            Check(message.Contains("行") && !rejected.Success && rejected.Message.Contains(message) && !File.Exists(output),
                "预览与导出同时拒绝无效 CUBE 并报告行号：" + message);
        }
        File.WriteAllText(path, header + "DOMAIN_MAX 2 2 2\n" + nodes);
        var source = CubeLut.Load(path);
        foreach (string mode in LutPreviewMapper.Modes)
        {
            var live = LutPreviewMapper.Map(source, new(mode, 134, 79, 31, true));
            var result = service.Run(new("export", path, output, mode, 134, 79, 31, true, Overwrite: true));
            var reloaded = CubeLut.Load(output);
            Check(result.Success && reloaded.DomainMax == source.DomainMax && new[] { 0f, .75f, 2f }.All(point =>
                Vector3.Distance(GpuLutPreviewEngine.Sample(live, new Vector3(point)),
                    GpuLutPreviewEngine.Sample(reloaded, new Vector3(point))) <= 1e-6f),
                mode + " 非标准定义域端点及内部采样导出重读一致");
        }
    }

    private static float StrongRed(float r, float g, float b) => Math.Clamp(r * 1.35f + 0.10f - b * 0.20f, 0, 1);
    private static float StrongGreen(float r, float g, float b) => Math.Clamp(g * 0.55f + 0.05f + r * 0.10f, 0, 1);
    private static float StrongBlue(float r, float g, float b) => Math.Clamp(b * 0.30f + g * 0.05f, 0, 1);

    private static string Format(float value) => value.ToString("0.000000", CultureInfo.InvariantCulture);

    private static Vector3[] Identity(int size)
    {
        var values = new Vector3[size * size * size];
        for (int b = 0; b < size; b++)
            for (int g = 0; g < size; g++)
                for (int r = 0; r < size; r++)
                    values[(b * size + g) * size + r] = new Vector3(r, g, b) / (size - 1f);
        return values;
    }

    // ——— #6 像素实测：GPU 真生效、四模式两两不同、滑杆单调、GPU/CPU ≤ 1 字节 ———
    private static void PreviewChecks(string evidence, string cubePath)
    {
        CubeLut lut = CubeLut.Load(cubePath);
        const int width = 256, height = 192;
        byte[] image = TestImage(width, height);
        SavePpm(Path.Combine(evidence, "测试图-渐变棋盘.ppm"), image, width, height);

        using var engine = new GpuLutPreviewEngine(log: line => Console.WriteLine("[gpu] " + line));
        Note("ActiveBackend", engine.ActiveBackend);
        Check(engine.GpuActive, "D3D11 GPU 路径可用（后端=" + engine.ActiveBackend + "，回退原因=" + (engine.LastFallbackReason ?? "无") + "）");
        Check(engine.ActiveBackend.Contains("D3D11-GPU") && engine.ActiveBackend.Contains("FL "), "后端标签如实带适配器名与特性级别");
        Check(engine.ShortDisplayBackend == "D3D11-GPU", "精简后端标签仅显示 D3D11-GPU（不含显卡名）");

        // 验证池化与非池化 GPU 直出预乘 BGRA 输出一致（含半透明 alpha）
        var frameRenderer = new LutFrameRenderer();
        try
        {
            var probeFrame = new LutVideoFrame(image, width, height, 0);
            var settingsDefault = new LutPreviewSettings("color", 100, 100, 0, false);
            var unpooled = frameRenderer.RenderAsync(probeFrame, lut, settingsDefault, true, default, baseLut: null, poolOutput: false).GetAwaiter().GetResult();
            var pooled = frameRenderer.RenderAsync(probeFrame, lut, settingsDefault, true, default, baseLut: null, poolOutput: true).GetAwaiter().GetResult();
            try
            {
                Check(pooled.Backend == "D3D11-GPU" && unpooled.Backend == "D3D11-GPU", "帧渲染器返回精简后端名 D3D11-GPU");
                Check(MaxAbs(unpooled.OriginalBgra, pooled.OriginalBgra) == 0 && MaxAbs(unpooled.PreviewBgra!, pooled.PreviewBgra!) == 0,
                    "池化 GPU 直出预乘 BGRA 与非池化逐字节一致");
                // 对齐 CPU 预乘 BGRA 参考值（含非全不透明 alpha）
                byte[] alphaImg = (byte[])image.Clone();
                for (int i = 3; i < alphaImg.Length; i += 4) alphaImg[i] = 180;
                var alphaFrame = new LutVideoFrame(alphaImg, width, height, 0);
                var alphaGpu = frameRenderer.RenderAsync(alphaFrame, lut, settingsDefault, true, default, baseLut: null, poolOutput: false).GetAwaiter().GetResult();
                var alphaCpu = frameRenderer.RenderAsync(alphaFrame, lut, settingsDefault, false, default, baseLut: null, poolOutput: false).GetAwaiter().GetResult();
                int alphaDiff = MaxAbs(alphaGpu.PreviewBgra!, alphaCpu.PreviewBgra!);
                Check(alphaDiff <= 1, $"含半透明 alpha 的 GPU 直出预乘 BGRA 与 CPU 误差 ≤ 1（实测 {alphaDiff}）");
            }
            finally
            {
                frameRenderer.ReturnFrameBuffers(pooled);
            }
        }
        finally
        {
            frameRenderer.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        // 1) 原 LUT 效果 vs 原图：必须明显 > 15/255，绝不能是原图直通
        CubeLut originalLut = LutPreviewMapper.Map(lut, new LutPreviewSettings("original", 100, 100, 0, false));
        byte[] original = engine.RenderAsync(image, width, height, originalLut, 1f).GetAwaiter().GetResult();
        double originalDiff = MeanAbs(image, original);
        Note("原LUT效果 vs 原图 meanAbsDiff", originalDiff.ToString("0.000"));
        Check(originalDiff > 15, $"原 LUT 效果 vs 原图平均像素差 > 15/255（实测 {originalDiff:0.0}/255）");
        Check(MaxAbs(image, original) > 40, "至少有一批像素偏移 > 40/255（不是轻微抖动）");

        // 2) 四种模式两两不同（用 C60 L140 P25 让四路真正分叉）
        var settings = new LutPreviewSettings("color", 60, 140, 25, false);
        var outputs = new Dictionary<string, byte[]>();
        foreach (string mode in LutPreviewMapper.Modes)
            outputs[mode] = engine.RenderAsync(image, width, height,
                LutPreviewMapper.Map(lut, settings with { Mode = mode }), 1f).GetAwaiter().GetResult();
        string[] modes = LutPreviewMapper.Modes;
        for (int first = 0; first < modes.Length; first++)
            for (int second = first + 1; second < modes.Length; second++)
            {
                double mean = MeanAbs(outputs[modes[first]], outputs[modes[second]]);
                int max = MaxAbs(outputs[modes[first]], outputs[modes[second]]);
                Note($"{modes[first]} vs {modes[second]} mean/max", mean.ToString("0.00") + "/" + max);
                Check(mean > 5, $"四模式两两不同：{modes[first]} vs {modes[second]} 平均差 > 5/255（实测 {mean:0.0}）");
            }
        // 设计约定：C100/L100 时「颜色+光影重组」与「原 LUT 效果」数学等价，差值 ≤1 属于正确行为
        byte[] plain = engine.RenderAsync(image, width, height,
            LutPreviewMapper.Map(lut, new LutPreviewSettings("original", 100, 100, 0, false)), 1f).GetAwaiter().GetResult();
        byte[] rebuilt = engine.RenderAsync(image, width, height,
            LutPreviewMapper.Map(lut, new LutPreviewSettings("rebuild", 100, 100, 0, false)), 1f).GetAwaiter().GetResult();
        Note("C100L100 original vs rebuild max", MaxAbs(plain, rebuilt));
        Check(MaxAbs(plain, rebuilt) <= 1, "C100/L100 时 重组 ≡ 原 LUT（数学等价，差值 ≤ 1）");

        // 3) 滑杆 0% → 100% → 200% 像素差严格递增
        foreach (string slider in new[] { "color", "light" })
        {
            var diffs = new List<double>();
            foreach (int value in new[] { 0, 100, 200 })
            {
                var current = slider == "color"
                    ? new LutPreviewSettings("color", value, 100, 0, false)
                    : new LutPreviewSettings("rebuild", 100, value, 0, false);
                byte[] rendered = engine.RenderAsync(image, width, height, LutPreviewMapper.Map(lut, current), 1f).GetAwaiter().GetResult();
                diffs.Add(MeanAbs(image, rendered));
            }
            Note($"{slider} 0/100/200 平均差", string.Join(" / ", diffs.Select(value => value.ToString("0.0"))));
            Check(diffs[0] < diffs[1] && diffs[1] < diffs[2],
                $"{slider} 滑杆 0% → 100% → 200% 像素差严格递增（{diffs[0]:0.0} < {diffs[1]:0.0} < {diffs[2]:0.0}）");
        }
        // 保守保护：100% 必须比 0% 更保守（效果更弱）
        byte[] protectOff = engine.RenderAsync(image, width, height,
            LutPreviewMapper.Map(lut, new LutPreviewSettings("color", 200, 100, 0, false)), 1f).GetAwaiter().GetResult();
        byte[] protectOn = engine.RenderAsync(image, width, height,
            LutPreviewMapper.Map(lut, new LutPreviewSettings("color", 200, 100, 100, false)), 1f).GetAwaiter().GetResult();
        Note("保守保护 0% vs 100% 平均差", MeanAbs(image, protectOff).ToString("0.0") + " / " + MeanAbs(image, protectOn).ToString("0.0"));
        Check(MeanAbs(image, protectOff) > MeanAbs(image, protectOn), "保守保护 100% 比 0% 更收敛");

        // 4) GPU vs CPU 最大误差 ≤ 1 字节（四条模式全比）
        using var cpuEngine = new GpuLutPreviewEngine(enableGpu: false);
        foreach (string mode in modes)
        {
            CubeLut mapped = LutPreviewMapper.Map(lut, settings with { Mode = mode });
            byte[] gpuPixels = engine.RenderAsync(image, width, height, mapped, 1f).GetAwaiter().GetResult();
            byte[] cpuPixels = cpuEngine.RenderAsync(image, width, height, mapped, 1f).GetAwaiter().GetResult();
            int max = MaxAbs(gpuPixels, cpuPixels);
            Note($"GPU vs CPU max diff ({mode})", max);
            Check(max <= 1, $"GPU 与 CPU 输出最大误差 ≤ 1 字节（{mode} 实测 {max}）");
        }
        Check(engine.CpuFrameCount == 0, "本轮预览没有任何一帧偷偷回退 CPU（CpuFrameCount=0）");
        Check(engine.GpuFrameCount > 0, "GPU 实际承担了渲染帧（GpuFrameCount=" + engine.GpuFrameCount + "）");

        // 5) 恒等 LUT 不得触发「输出等于输入」误判回退
        using var identityEngine = new GpuLutPreviewEngine();
        byte[] identityOut = identityEngine.RenderAsync(image, width, height,
            new CubeLut(2, Identity(size: 2), "identity", Vector3.Zero, Vector3.One), 1f).GetAwaiter().GetResult();
        Check(identityEngine.GpuActive && MeanAbs(image, identityOut) < 1, "恒等 LUT 走 GPU 且输出等于原图（不误判为失败）");

        // 6) 合法纯黑帧（RGB=0, A=255）+ 非恒等 LUT（黑点映射为黑）不得误杀 GPU 回退 CPU
        byte[] pureBlack = new byte[width * height * 4];
        for (int index = 3; index < pureBlack.Length; index += 4) pureBlack[index] = 255;
        CubeLut slog3 = BuiltInLuts.Get(BuiltInLuts.Slog3ToRec709Id);
        using var blackEngine = new GpuLutPreviewEngine();
        byte[] blackOut = blackEngine.RenderAsync(pureBlack, width, height, slog3, 1f).GetAwaiter().GetResult();
        Check(blackEngine.GpuActive && blackEngine.CpuFrameCount == 0 && blackEngine.LastFallbackReason is null,
            "合法纯黑视频帧在 S-Log3 LUT 下保持 D3D11-GPU 不误回退 CPU");
        byte[] colorAfterBlack = blackEngine.RenderAsync(image, width, height, slog3, 1f).GetAwaiter().GetResult();
        Check(blackEngine.GpuActive && blackEngine.CpuFrameCount == 0 && MeanAbs(image, colorAfterBlack) > 5,
            "纯黑帧之后继续渲染彩色帧仍走 GPU 并真实改变像素");

        // 7) 全透明预乘帧在抬黑 LUT 下输出预乘全 0，不得被误判为 Dispatch 未写输出
        byte[] transparent = new byte[width * height * 4];
        var transparentFrame = new LutVideoFrame(transparent, width, height, 0);
        var transparentRenderer = new LutFrameRenderer();
        try
        {
            var tf = transparentRenderer.RenderAsync(transparentFrame, lut, LutPreviewSettings.Default, true, default, null, false).GetAwaiter().GetResult();
            Check(tf.Backend == "D3D11-GPU" && transparentRenderer.LastFallbackReason is null,
                "全透明帧预乘 BGRA 输出全 0 不误杀 GPU 回退");
        }
        finally
        {
            transparentRenderer.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static byte[] TestImage(int width, int height)
    {
        var rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int offset = (y * width + x) * 4;
                bool patch = (x / 32 + y / 32) % 2 == 0;
                rgba[offset] = (byte)(patch ? x * 255 / (width - 1) : 40 + y * 120 / (height - 1));
                rgba[offset + 1] = (byte)(patch ? y * 255 / (height - 1) : 200 - x * 150 / (width - 1));
                rgba[offset + 2] = (byte)(patch ? (x + y) * 255 / (width + height - 2) : 90);
                rgba[offset + 3] = 255;
            }
        return rgba;
    }

    private static void SavePpm(string path, byte[] rgba, int width, int height)
    {
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        writer.Write(Encoding.ASCII.GetBytes($"P6\n{width} {height}\n255\n"));
        for (int index = 0; index < width * height; index++)
        {
            writer.Write(rgba[index * 4]);
            writer.Write(rgba[index * 4 + 1]);
            writer.Write(rgba[index * 4 + 2]);
        }
    }

    private static double MeanAbs(byte[] left, byte[] right)
    {
        double sum = 0; int count = 0;
        for (int index = 0; index < left.Length; index++)
        {
            if (index % 4 == 3) continue;
            sum += Math.Abs(left[index] - right[index]);
            count++;
        }
        return count == 0 ? 0 : sum / count;
    }

    private static int MaxAbs(byte[] left, byte[] right)
    {
        int max = 0;
        for (int index = 0; index < left.Length; index++)
        {
            if (index % 4 == 3) continue;
            max = Math.Max(max, Math.Abs(left[index] - right[index]));
        }
        return max;
    }

    // ——— #5 长尾视频抽帧：#5 的老命令必失败处，新阶梯必须成功 ———
    private static void FrameChecks(string evidence, string ffmpeg)
    {
        string intact = Path.Combine(evidence, "长尾-完整.mp4");
        Run(ffmpeg, $"-hide_banner -loglevel error -y -f lavfi -i testsrc2=size=640x360:rate=25:duration=4 "
            + "-c:v libx264 -preset veryfast -pix_fmt yuv420p -g 25 -movflags +faststart \"" + intact + "\"");
        Check(File.Exists(intact) && new FileInfo(intact).Length > 10_000, "生成 4 秒 h264 真实视频");
        long duration = 4000;
        long tailPosition = duration - 40;   // 相当于「时长 − 1 帧」的极限位置

        string control = Path.Combine(evidence, "帧-完整-中段.png");
        Check(LutFrameExtraction.TryExtract(ffmpeg, intact, 2000, duration, control, 900, out string controlError),
            "完整视频中段抽帧成功（基线）");
        Check(LutFrameExtraction.IsValidPng(control), "中段抽帧产出了合法 PNG");

        // 逐档截尾，直到旧式「-ss 在 -i 前」的单发命令确实取不到有效帧（复现 NAL 失败）
        long cut = 0;
        bool reproduced = false;
        string broken = Path.Combine(evidence, "长尾-尾部损坏.mp4");
        foreach (long candidate in new long[] { 1200, 2400, 3600, 4800, 6000 })
        {
            File.Copy(intact, broken, overwrite: true);
            using (var stream = new FileStream(broken, FileMode.Open, FileAccess.Write))
                stream.SetLength(Math.Max(2048, stream.Length - candidate));
            string legacy = Path.Combine(evidence, "帧-旧式单发.png");
            if (File.Exists(legacy)) File.Delete(legacy);
            string legacyArgs = "-hide_banner -loglevel error -nostdin -n -ss "
                + (tailPosition / 1000.0).ToString("0.000", CultureInfo.InvariantCulture)
                + " -i \"" + broken + "\" -frames:v 1 -vf \"scale='min(900,iw)':-2\" -threads 1 \"" + legacy + "\"";
            Run(ffmpeg, legacyArgs, throwOnError: false);
            bool legacyValid = LutFrameExtraction.IsValidPng(legacy);
            Note($"截尾 {candidate} 字节后旧式单发是否有有效帧", legacyValid);
            if (!legacyValid) { cut = candidate; reproduced = true; break; }
        }
        Check(reproduced, $"复现成功：截尾 {cut} 字节后，「-ss 在 -i 前 + 时长−1帧」的旧命令取不到有效帧（对应 Invalid NAL unit size / missing picture in access unit）");

        // 新阶梯必须在这个损坏文件上、在同一个极限位置取到有效帧
        string recovered = Path.Combine(evidence, "帧-安全阶梯-尾部.png");
        var attempts = new List<LutFrameAttempt>();
        bool ok = LutFrameExtraction.TryExtract(ffmpeg, broken, tailPosition, duration, recovered, 900,
            out string safeError, onAttempt: attempt => attempts.Add(attempt));
        if (!ok) Console.WriteLine(safeError);
        Check(ok, "损坏尾部的极限位置由安全阶梯取到帧（" + (attempts.Count > 0 ? attempts[^1].Description : "无") + "）");
        Check(LutFrameExtraction.IsValidPng(recovered), "安全阶梯产出合法 PNG");
        for (int index = 0; index < attempts.Count; index++)
            Check(!(attempts[index].Mode is "preroll" or "input" or "output") || attempts[index].SeekMilliseconds <= duration - LutFrameExtraction.TailMarginMilliseconds,
                $"第 {index + 1} 次尝试 ({attempts[index].Description}) 未越过片尾安全余量");

        // 方案本身：safe 夹紧 + -ss 位置 + 阶梯内容
        LutFramePlan plan = LutFrameExtraction.Plan(tailPosition, duration);
        Check(plan.SafeMilliseconds == duration - LutFrameExtraction.TailMarginMilliseconds,
            $"Plan 把 {tailPosition}ms 夹到 {plan.SafeMilliseconds}ms（离片尾留 500ms）");
        Check(plan.Attempts.Count >= 5, "容错阶梯至少 5 级");
        Check(plan.Attempts.Any(attempt => attempt.Mode == "output"), "阶梯包含「-ss 放在 -i 之后」的输出精确定位");
        Check(plan.Attempts.Any(attempt => attempt.Mode == "tail"), "阶梯包含 -sseof 片尾兜底");
        Check(plan.Attempts.Any(attempt => attempt.Mode == "preroll"), "阶梯包含输入定位 + 前滚");
        string prerollArgs = LutFrameExtraction.BuildArguments(new LutFrameAttempt("preroll", 5000), "a.mp4", "b.png", 900, null);
        Check(prerollArgs.IndexOf("-i ", StringComparison.Ordinal) < prerollArgs.LastIndexOf("-ss ", StringComparison.Ordinal),
            "preroll 模式：-ss 前滚定位后再用 -ss 精确推进");
        string outputArgs = LutFrameExtraction.BuildArguments(new LutFrameAttempt("output", 5000), "a.mp4", "b.png", 900, null);
        Check(outputArgs.IndexOf("-i ", StringComparison.Ordinal) < outputArgs.IndexOf("-ss ", StringComparison.Ordinal),
            "output 模式：-ss 在 -i 之后（输出精确定位，绕过坏索引）");
        Check(outputArgs.Contains("-err_detect ignore_err") && outputArgs.Contains("+discardcorrupt"), "容错参数已进命令行");

        // 彻底坏掉的包：必须给人话提示、不挂死
        string junk = Path.Combine(evidence, "彻底损坏.mp4");
        File.WriteAllText(junk, "这不是视频，只是一段文本。");
        var clock = Stopwatch.StartNew();
        bool junkOk = LutFrameExtraction.TryExtract(ffmpeg, junk, 1000, 4000, Path.Combine(evidence, "帧-坏包.png"), 900,
            out string junkError, perAttemptTimeout: TimeSpan.FromSeconds(10));
        clock.Stop();
        Note("坏包失败耗时 ms", clock.ElapsedMilliseconds);
        Check(!junkOk, "彻底损坏的文件不会假装成功");
        Check(junkError.Contains("视频当前帧提取失败") && junkError.Contains("建议"), "坏包给出人话提示（含处理建议）");
        Check(clock.ElapsedMilliseconds < 90_000, "坏包在 90 秒内返回，不卡死界面");

        // 未知时长（duration=0）时不做夹紧，但仍要能出帧
        Check(LutFrameExtraction.ClampToSafe(999_999, 0) == 999_999, "时长未知时不做片尾夹紧");
        Check(LutFrameExtraction.ClampToSafe(5000, 4000) == 3500, "时长 4000 时 5000 → 3500");

        // 音轨探测与预览管线验证（有音轨 / 无音轨）
        string withAudio = Path.Combine(evidence, "含音轨样本.mp4");
        Run(ffmpeg, $"-hide_banner -loglevel error -y -f lavfi -i testsrc2=size=320x180:rate=25:duration=2 "
            + "-f lavfi -i sine=frequency=440:sample_rate=48000:duration=2 "
            + "-c:v libx264 -preset veryfast -pix_fmt yuv420p -c:a aac -ac 2 -movflags +faststart \"" + withAudio + "\"");
        var probeSilent = LutVideoPreview.ProbeAsync(ffmpeg, intact, default).GetAwaiter().GetResult();
        var probeAudio = LutVideoPreview.ProbeAsync(ffmpeg, withAudio, default).GetAwaiter().GetResult();
        Check(!probeSilent.HasAudio && probeAudio.HasAudio, $"ProbeAsync 准确识别无音轨/含音轨（silent={probeSilent.HasAudio}, audio={probeAudio.HasAudio}）");
        var silentLogs = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using (var silentAudio = LutAudioPreview.TryStart(ffmpeg, intact, 0, default, log: m => silentLogs.Enqueue(m)))
        {
            System.Threading.Thread.Sleep(350);
            Check(silentAudio is null || (!silentAudio.IsActive && silentAudio.TryGetPositionMs() is null),
                "无音轨素材静默跳过声卡打开、保持静音时钟且不抛异常");
            Note("silentAudioLogs", string.Join(" | ", silentLogs));
            Check(silentLogs.Any(m => m.Contains("无音轨")), "无音轨素材触发明确降级日志");
        }

        // 模拟真实 winmm.dll waveOutOpen 设备不可用错误（deviceId=9999 -> MMSYSERR_BADDEVICEID=2）：
        // 验证同一条降级分支能回退静音时钟，且视频播放仍能连续出帧不中断。
        var deviceErrLogs = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using (var failedAudio = LutAudioPreview.TryStartOnDevice(ffmpeg, withAudio, 0, default, deviceId: 9999, log: m => deviceErrLogs.Enqueue(m)))
        {
            var deadline = Stopwatch.StartNew();
            while (deadline.ElapsedMilliseconds < 2000 && !deviceErrLogs.Any(m => m.Contains("waveOutOpen=")))
                System.Threading.Thread.Sleep(25);
            Note("deviceErrLogs", string.Join(" | ", deviceErrLogs));
            Check(deviceErrLogs.Any(m => m.Contains("waveOutOpen=")), "无效声卡设备触发真实 winmm waveOutOpen 错误并记录降级日志");
            Check(failedAudio is not null && !failedAudio.IsActive && failedAudio.TryGetPositionMs() is null,
                "声卡打开失败后音频保持非激活并回退 null 音频时钟");
            int videoFrames = 0;
            using (var playCts = new System.Threading.CancellationTokenSource())
            {
                var enumerator = LutVideoPreview.PlayAsync(ffmpeg, withAudio, 0, playCts.Token,
                    audioClockMs: () => failedAudio?.TryGetPositionMs()).GetAsyncEnumerator();
                try
                {
                    while (enumerator.MoveNextAsync().AsTask().GetAwaiter().GetResult())
                    {
                        videoFrames++;
                        if (videoFrames >= 5) { playCts.Cancel(); break; }
                    }
                }
                catch (OperationCanceledException) { }
                finally { enumerator.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            }
            Check(videoFrames >= 5, $"声卡打开失败降级后视频仍连续解码出帧（实测 {videoFrames} 帧）");
        }
        PlaybackRecyclingChecks(evidence, ffmpeg, withAudio);
    }

    private static void PlaybackRecyclingChecks(string evidence, string ffmpeg, string videoPath)
    {
        // 1) 可确定的慢消费者压力：消费 100ms/帧 > 24fps 生产间隔，容量 1 的 DropOldest 通道必然淘汰旧帧。
        var pool = new LutBufferPool();
        var stats = new LutPreviewPipelineStats();
        // 正确的 GC 口径：先强制多轮 GC 收敛，再隔离测量区间；不把 last-GC 的旧 GenerationInfo 当成本轮 LOH 分配量。
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        long allocBefore = GC.GetTotalAllocatedBytes(true);
        long heapBefore = GC.GetTotalMemory(false);
        var memBefore = GC.GetGCMemoryInfo();
        // 强制收敛后读到的 GenerationInfo.SizeAfterBytes 是本轮分配区间之前的 LOH 存活/容量快照，仅作 before 基线。
        long lohBefore = memBefore.GenerationInfo.Length > 3 ? memBefore.GenerationInfo[3].SizeAfterBytes : -1;
        long lohBeforeLastGc = memBefore.GenerationInfo.Length > 3 ? memBefore.GenerationInfo[3].SizeBeforeBytes : -1;
        int g0Before = GC.CollectionCount(0), g1Before = GC.CollectionCount(1), g2Before = GC.CollectionCount(2);
        long pauseBefore = GC.GetTotalPauseDuration().Ticks;
        int consumedSlow = 0;
        int firstFrameBytes = 0;
        long slowThreadAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        var slowClock = Stopwatch.StartNew();
        using (var cts = new System.Threading.CancellationTokenSource())
        {
            var enumerator = LutVideoPreview.PlayAsync(ffmpeg, videoPath, 0, cts.Token,
                audioClockMs: null, bufferPool: pool, stats: stats).GetAsyncEnumerator();
            LutVideoFrame? cached = null;
            try
            {
                while (enumerator.MoveNextAsync().AsTask().GetAwaiter().GetResult())
                {
                    var frame = enumerator.Current;
                    if (firstFrameBytes == 0) firstFrameBytes = frame.Rgba.Length;
                    consumedSlow++;
                    if (cached is not null) pool.Return(cached.Rgba);
                    cached = frame;
                    System.Threading.Thread.Sleep(100);
                }
                if (cached is not null) pool.Return(cached.Rgba);
            }
            finally { enumerator.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        }
        slowClock.Stop();
        long allocAfter = GC.GetTotalAllocatedBytes(true);
        long heapAfter = GC.GetTotalMemory(false);
        int g0After = GC.CollectionCount(0), g1After = GC.CollectionCount(1), g2After = GC.CollectionCount(2);
        long pauseAfter = GC.GetTotalPauseDuration().Ticks;
        long slowThreadAllocAfter = GC.GetAllocatedBytesForCurrentThread();
        long allocDelta = allocAfter - allocBefore;
        long allocatedPerFrame = stats.Produced > 0 ? allocDelta / stats.Produced : 0;
        long threadAllocDelta = slowThreadAllocAfter - slowThreadAllocBefore;
        long estimatedLohAllocated = pool.NewAllocationCount * (long)firstFrameBytes;
        // 区间结束后再强制 GC 收敛，量测存活的 LOH 增量；它只是 live 变化，不能冒充区间 LOH 分配量。
        // 区间 LOH 分配事件按池的新分配次数（每次 NewAllocation 对应一个 >85KB 的 RGBA 数组）估算。
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        var memAfter = GC.GetGCMemoryInfo();
        long lohAfter = memAfter.GenerationInfo.Length > 3 ? memAfter.GenerationInfo[3].SizeAfterBytes : -1;
        long lohAfterLastGc = memAfter.GenerationInfo.Length > 3 ? memAfter.GenerationInfo[3].SizeBeforeBytes : -1;
        long lohLiveDelta = (lohBefore >= 0 && lohAfter >= 0) ? lohAfter - lohBefore : -1;
        int g0AfterGc = GC.CollectionCount(0), g1AfterGc = GC.CollectionCount(1), g2AfterGc = GC.CollectionCount(2);
        Note("drop-oldest stats", $"produced={stats.Produced} consumed={consumedSlow} yielded={stats.Yielded} droppedChannel={stats.DroppedByChannel} droppedAudio={stats.DroppedByAudioCatchUp} writeFail={stats.ReturnedOnWriteFailure} decodeAbort={stats.ReturnedOnDecodeAbort} cancelAfterRead={stats.ReturnedOnCancelAfterRead} drain={stats.ReturnedOnDrain} accounted={stats.Accounted}");
        Note("drop-oldest pool", $"rent={pool.RentCount} return={pool.ReturnCount} outstanding={pool.OutstandingCount} cached={pool.CachedCount} newAlloc={pool.NewAllocationCount} duplicateReturn={pool.DuplicateReturnCount} rentTotalBytes={pool.RentTotalBytes} frameBytes={firstFrameBytes}");
        Note("drop-oldest LOH/GC", $"elapsedMs={slowClock.ElapsedMilliseconds} allocatedBefore={allocBefore} allocatedAfter={allocAfter} allocatedDelta={allocDelta} allocatedPerFrame={allocatedPerFrame} threadAllocatedDelta={threadAllocDelta} lohLiveSizeBeforeForcedGc={lohBefore} lohLiveSizeAfterForcedGc={lohAfter} lohLiveDelta={lohLiveDelta} lohBeforeLastGcBeforeBytes={lohBeforeLastGc} lohAfterLastGcBeforeBytes={lohAfterLastGc} lohAllocatedEstimateBytes={estimatedLohAllocated} lohAllocationEventEstimate={pool.NewAllocationCount} gen0Before={g0Before} gen0AfterMeasure={g0After} gen0AfterConvergeGc={g0AfterGc} gen1Before={g1Before} gen1AfterMeasure={g1After} gen1AfterConvergeGc={g1AfterGc} gen2Before={g2Before} gen2AfterMeasure={g2After} gen2AfterConvergeGc={g2AfterGc} heapBefore={heapBefore} heapAfter={heapAfter} gcPauseMsMeasure={(pauseAfter - pauseBefore) / (double)Stopwatch.Frequency * 1000.0:0.0}");
        Check(stats.DroppedByChannel > 0, $"慢消费者压力下 DropOldest 实际发生（droppedChannel={stats.DroppedByChannel}）");
        Check(consumedSlow == stats.Yielded && stats.Produced == stats.Accounted,
            $"慢消费者压力下帧数守恒：yielded={stats.Yielded}/{consumedSlow} produced={stats.Produced} accounted={stats.Accounted}");
        Check(pool.RentCount == stats.Produced && pool.RentCount == pool.ReturnCount && pool.OutstandingCount == 0 && pool.DuplicateReturnCount == 0,
            $"慢消费者压力下 pooled frame 恰好借出/归还一次：rent={pool.RentCount} return={pool.ReturnCount} outstanding={pool.OutstandingCount}");
        Check(pool.NewAllocationCount < pool.RentCount && allocDelta < pool.RentTotalBytes / 2 && allocatedPerFrame < 85000 && estimatedLohAllocated < pool.RentTotalBytes / 2 && pool.NewAllocationCount < stats.Produced,
            $"帧缓冲复用且无逐帧 LOH：newAlloc={pool.NewAllocationCount} rent={pool.RentCount} allocatedDelta={allocDelta} allocatedPerFrame={allocatedPerFrame} lohEstimate={estimatedLohAllocated} lohEvents={pool.NewAllocationCount} rentTotalBytes={pool.RentTotalBytes}");

        // 2) 显式音画追赶丢帧路径：音频时钟远领先 -> index>0 的帧全部被跳过并立即归还。
        var catchPool = new LutBufferPool();
        var catchStats = new LutPreviewPipelineStats();
        int catchConsumed = 0;
        var catchEnum = LutVideoPreview.PlayAsync(ffmpeg, videoPath, 0, default,
            audioClockMs: () => 10_000, bufferPool: catchPool, stats: catchStats).GetAsyncEnumerator();
        try
        {
            while (catchEnum.MoveNextAsync().AsTask().GetAwaiter().GetResult())
            {
                catchConsumed++;
                catchPool.Return(catchEnum.Current.Rgba);
            }
        }
        finally { catchEnum.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        Note("audio-catchup stats", $"produced={catchStats.Produced} yielded={catchStats.Yielded} droppedAudio={catchStats.DroppedByAudioCatchUp} droppedChannel={catchStats.DroppedByChannel} drain={catchStats.ReturnedOnDrain} accounted={catchStats.Accounted}");
        Note("audio-catchup pool", $"rent={catchPool.RentCount} return={catchPool.ReturnCount} outstanding={catchPool.OutstandingCount} newAlloc={catchPool.NewAllocationCount} duplicateReturn={catchPool.DuplicateReturnCount}");
        Check(catchStats.DroppedByAudioCatchUp > 0, $"音画追赶跳帧实际发生并回收（droppedAudio={catchStats.DroppedByAudioCatchUp}）");
        Check(catchConsumed == catchStats.Yielded && catchStats.Produced == catchStats.Accounted,
            $"音画追赶帧数守恒：yielded={catchStats.Yielded}/{catchConsumed} produced={catchStats.Produced} accounted={catchStats.Accounted}");
        Check(catchPool.RentCount == catchStats.Produced && catchPool.RentCount == catchPool.ReturnCount && catchPool.OutstandingCount == 0 && catchPool.DuplicateReturnCount == 0,
            $"音画追赶 pooled frame 恰好借出/归还一次：rent={catchPool.RentCount} return={catchPool.ReturnCount} outstanding={catchPool.OutstandingCount}");

        // 3) 取消 + 最终 drain + 消费者仍持有的帧绝不提前回收。
        var cancelPool = new LutBufferPool();
        var cancelStats = new LutPreviewPipelineStats();
        LutVideoFrame? held = null;
        using (var cancelCts = new System.Threading.CancellationTokenSource())
        {
            var cancelEnum = LutVideoPreview.PlayAsync(ffmpeg, videoPath, 0, cancelCts.Token,
                bufferPool: cancelPool, stats: cancelStats).GetAsyncEnumerator();
            try
            {
                if (cancelEnum.MoveNextAsync().AsTask().GetAwaiter().GetResult()) held = cancelEnum.Current;
                // 消费者暂停：让生产者写入的残留帧留在容量 1 的通道中，再由取消/Dispose 的 finally drain 回收。
                System.Threading.Thread.Sleep(250);
                cancelCts.Cancel();
            }
            finally { cancelEnum.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        }
        int outstandingWhileHeld = cancelPool.OutstandingCount;
        Check(held is not null && outstandingWhileHeld == 1,
            $"取消后消费者仍持有的帧未被提前回收：outstandingWhileHeld={outstandingWhileHeld}");
        if (held is not null) cancelPool.Return(held.Rgba);
        Note("cancel-drain stats", $"produced={cancelStats.Produced} yielded={cancelStats.Yielded} droppedChannel={cancelStats.DroppedByChannel} droppedAudio={cancelStats.DroppedByAudioCatchUp} decodeAbort={cancelStats.ReturnedOnDecodeAbort} cancelAfterRead={cancelStats.ReturnedOnCancelAfterRead} drain={cancelStats.ReturnedOnDrain} accounted={cancelStats.Accounted}");
        Note("cancel-drain pool", $"rent={cancelPool.RentCount} return={cancelPool.ReturnCount} outstanding={cancelPool.OutstandingCount} newAlloc={cancelPool.NewAllocationCount} duplicateReturn={cancelPool.DuplicateReturnCount}");
        Check(cancelStats.Produced == cancelStats.Accounted && cancelStats.ReturnedOnDrain > 0,
            $"取消后最终 drain 回收残留帧且计数守恒：produced={cancelStats.Produced} accounted={cancelStats.Accounted} drain={cancelStats.ReturnedOnDrain}");
        Check(cancelPool.RentCount == cancelPool.ReturnCount && cancelPool.OutstandingCount == 0 && cancelPool.DuplicateReturnCount == 0,
            $"取消/最终 drain 后缓冲池无泄漏：rent={cancelPool.RentCount} return={cancelPool.ReturnCount} outstanding={cancelPool.OutstandingCount}");
        PlaybackBoundaryAndOwnershipChecks(evidence, ffmpeg, videoPath);
    }

    private static void PlaybackBoundaryAndOwnershipChecks(string evidence, string ffmpeg, string videoPath)
    {
        // A. Lease：后台 loan 未释放前，缓存 owner Release 不得把 RGBA 归还给池；重复 Release 明确抛出。
        var leasePool = new LutBufferPool();
        var leaseBuf = leasePool.Rent(64);
        var lease = new LutFrameLease(new LutVideoFrame(leaseBuf, 4, 4, 0), leasePool);
        var loan = lease.AcquireLoan();
        Check(lease.ReferenceCount == 2 && leasePool.RentCount == 1 && leasePool.ReturnCount == 0, "帧租约：后台 loan 持有期间引用计数为 2");
        lease.Release();
        Check(!lease.IsReturned && lease.ReturnCount == 0 && leasePool.ReturnCount == 0 && leasePool.OutstandingCount == 1,
            "LutFrameLease：缓存 owner 提前 Release 但后台 loan 仍在使用时，池不得提前 Return");
        loan.Dispose();
        Check(lease.IsReturned && lease.ReturnCount == 1 && leasePool.ReturnCount == 1 && leasePool.OutstandingCount == 0 && leasePool.DuplicateReturnCount == 0,
            "LutFrameLease：最后一个 loan 释放后恰好 Return 一次，rent=return");
        bool useAfterReturnRejected = false;
        try { lease.AcquireLoan(); } catch (ObjectDisposedException) { useAfterReturnRejected = true; }
        Check(useAfterReturnRejected, "LutFrameLease：已归还后拒绝再次借出/读取（use-after-return fail closed）");
        bool doubleReleaseRejected = false;
        try { lease.Release(); } catch (InvalidOperationException) { doubleReleaseRejected = true; }
        Check(doubleReleaseRejected && lease.DoubleReleaseCount == 1 && leasePool.DuplicateReturnCount == 0 && leasePool.ReturnCount == 1,
            "LutFrameLease：重复 Release 被拒绝且不产生二次池归还");

        // B. dispatcher 排队等待中 cancel：排队的 UI 动作不得执行，租约由调用方恰好归还一次。
        var queue = new Queue<Action>();
        var cancelDispatchPool = new LutBufferPool();
        var cancelDispatchLease = new LutFrameLease(new LutVideoFrame(cancelDispatchPool.Rent(64), 4, 4, 0), cancelDispatchPool);
        bool queuedActionRan = false;
        using (var dispatchCts = new CancellationTokenSource())
        {
            var task = LutUiDispatch.DispatchAsync(a => { queue.Enqueue(a); return true; },
                () => { queuedActionRan = true; cancelDispatchLease.Release(); }, dispatchCts.Token);
            dispatchCts.Cancel();
            bool canceled = false;
            try { task.GetAwaiter().GetResult(); } catch (OperationCanceledException) { canceled = true; }
            Check(canceled && !queuedActionRan, "LutUiDispatch：dispatcher 等待中 cancel，任务取消且未执行 UI 动作");
            if (!cancelDispatchLease.IsReturned) cancelDispatchLease.Release();
            while (queue.Count > 0) queue.Dequeue()();
        }
        Check(!queuedActionRan && cancelDispatchLease.ReturnCount == 1 && cancelDispatchPool.RentCount == 1 && cancelDispatchPool.ReturnCount == 1
            && cancelDispatchPool.OutstandingCount == 0 && cancelDispatchPool.DuplicateReturnCount == 0,
            "LutUiDispatch：排队取消后迟到回调不执行，帧租约恰好归还一次");
        Note("dispatcher-cancel stats", $"returnCount={cancelDispatchLease.ReturnCount} rent={cancelDispatchPool.RentCount} return={cancelDispatchPool.ReturnCount} duplicate={cancelDispatchPool.DuplicateReturnCount} outstanding={cancelDispatchPool.OutstandingCount}");

        // C. TryPost=false（UI dispatcher 拒绝投递）与 action 抛异常：调用方经 finally 归还恰好一次。
        var rejectPool = new LutBufferPool();
        var rejectLease = new LutFrameLease(new LutVideoFrame(rejectPool.Rent(64), 4, 4, 0), rejectPool);
        bool rejectFaulted = false;
        try { LutUiDispatch.DispatchAsync(_ => false, () => { }, default).GetAwaiter().GetResult(); }
        catch (InvalidOperationException) { rejectFaulted = true; }
        rejectLease.Release();
        Check(rejectFaulted && rejectLease.ReturnCount == 1 && rejectPool.RentCount == 1 && rejectPool.ReturnCount == 1 && rejectPool.OutstandingCount == 0,
            "LutUiDispatch：TryPost=false 失败路径归还帧租约恰好一次");
        var throwPool = new LutBufferPool();
        var throwLease = new LutFrameLease(new LutVideoFrame(throwPool.Rent(64), 4, 4, 0), throwPool);
        var throwQueue = new Queue<Action>();
        bool throwActionRan = false;
        var throwTask = LutUiDispatch.DispatchAsync(a => { throwQueue.Enqueue(a); return true; },
            () => { throwActionRan = true; throw new InvalidOperationException("注入 UI 发布异常"); }, default);
        throwQueue.Dequeue()();
        bool throwFaulted = false;
        try { throwTask.GetAwaiter().GetResult(); } catch (InvalidOperationException) { throwFaulted = true; }
        throwLease.Release();
        Check(throwFaulted && throwActionRan && throwLease.ReturnCount == 1 && throwPool.RentCount == 1 && throwPool.ReturnCount == 1 && throwPool.OutstandingCount == 0,
            "LutUiDispatch：UI 发布动作抛异常后仍恰好归还帧租约一次");

        // D. 读取首帧后立刻 cancel：生产者/通道所有权守恒，消费者持有帧由 lease 释放。
        var immPool = new LutBufferPool();
        var immStats = new LutPreviewPipelineStats();
        LutFrameLease? immLease = null;
        using (var immCts = new CancellationTokenSource())
        {
            var immEnum = LutVideoPreview.PlayAsync(ffmpeg, videoPath, 0, immCts.Token,
                bufferPool: immPool, stats: immStats).GetAsyncEnumerator();
            try
            {
                if (immEnum.MoveNextAsync().AsTask().GetAwaiter().GetResult())
                    immLease = new LutFrameLease(immEnum.Current, immPool);
                immCts.Cancel();
            }
            finally { immEnum.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        }
        Check(immLease is not null && immPool.OutstandingCount == 1, "读取后立刻 cancel：消费者仍持有首帧 lease，未被提前回收");
        if (immLease is not null) immLease.Release();
        Note("immediate-cancel stats", $"produced={immStats.Produced} yielded={immStats.Yielded} droppedChannel={immStats.DroppedByChannel} decodeAbort={immStats.ReturnedOnDecodeAbort} drain={immStats.ReturnedOnDrain} accounted={immStats.Accounted} rent={immPool.RentCount} return={immPool.ReturnCount} duplicate={immPool.DuplicateReturnCount}");
        Check(immStats.Produced == immStats.Accounted && immPool.RentCount == immPool.ReturnCount && immPool.OutstandingCount == 0 && immPool.DuplicateReturnCount == 0,
            "读取后立刻 cancel：produced=accounted 且 rent=return=produced，无泄漏/double-return");

        // E. 枚举器提前 Dispose/drain（不取消 token）时，消费者持有 lease 不提前归还，残余帧由 drain 回收。
        var disposePool = new LutBufferPool();
        var disposeStats = new LutPreviewPipelineStats();
        LutFrameLease? held1 = null, held2 = null;
        var disposeEnum = LutVideoPreview.PlayAsync(ffmpeg, videoPath, 0, default,
            bufferPool: disposePool, stats: disposeStats, previewFps: 30).GetAsyncEnumerator();
        try
        {
            if (disposeEnum.MoveNextAsync().AsTask().GetAwaiter().GetResult())
                held1 = new LutFrameLease(disposeEnum.Current, disposePool);
            // 模拟首帧冷启动；同一测试上文另行核验持续慢消费时仍能丢旧帧。
            System.Threading.Thread.Sleep(350);
            if (disposeEnum.MoveNextAsync().AsTask().GetAwaiter().GetResult())
                held2 = new LutFrameLease(disposeEnum.Current, disposePool);
        }
        finally { disposeEnum.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        Check(disposePool.OutstandingCount == 2, "枚举器 Dispose：消费者持有的 2 帧仍由 lease 持有，未提前归还");
        Check(held1?.Frame.PositionMs == 0 && held2?.Frame.PositionMs == 33 && disposeStats.DroppedTotal == 0,
            "首帧阻塞 350ms 后仍从第 0、1 帧连续交付");
        held1?.Release();
        held2?.Release();
        Note("dispose-drain stats", $"produced={disposeStats.Produced} yielded={disposeStats.Yielded} droppedChannel={disposeStats.DroppedByChannel} decodeAbort={disposeStats.ReturnedOnDecodeAbort} drain={disposeStats.ReturnedOnDrain} accounted={disposeStats.Accounted} rent={disposePool.RentCount} return={disposePool.ReturnCount} duplicate={disposePool.DuplicateReturnCount}");
        Check(disposeStats.Produced == disposeStats.Accounted && disposePool.RentCount == disposePool.ReturnCount && disposePool.OutstandingCount == 0 && disposePool.DuplicateReturnCount == 0,
            "枚举器提前 Dispose/drain：produced=accounted，rent=return，无泄漏");

        // F. 解码错误：缺失/无效输入抛出错误且不泄漏任何池缓冲。
        var errPool = new LutBufferPool();
        var errStats = new LutPreviewPipelineStats();
        bool decodeErrorCaught = false;
        try
        {
            var errEnum = LutVideoPreview.PlayAsync(ffmpeg, Path.Combine(evidence, "decode-error-missing.mp4"), 0, default,
                bufferPool: errPool, stats: errStats).GetAsyncEnumerator();
            try { errEnum.MoveNextAsync().AsTask().GetAwaiter().GetResult(); }
            finally { errEnum.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        }
        catch (Exception error) when (error is IOException or System.Threading.Channels.ChannelClosedException || error.InnerException is IOException)
        {
            decodeErrorCaught = true;
        }
        Note("decode-error stats", $"produced={errStats.Produced} accounted={errStats.Accounted} rent={errPool.RentCount} return={errPool.ReturnCount} outstanding={errPool.OutstandingCount} duplicate={errPool.DuplicateReturnCount}");
        Check(decodeErrorCaught && errStats.Produced == errStats.Accounted && errPool.RentCount == errPool.ReturnCount && errPool.OutstandingCount == 0 && errPool.DuplicateReturnCount == 0,
            "decode error：异常传播且池计数守恒，无泄漏/double-return");

        FrameDeliveryOwnershipChecks(ffmpeg, videoPath);
    }

    private static void FrameDeliveryOwnershipChecks(string ffmpeg, string videoPath)
    {
        // G. LutFrameDelivery 正常缓存转移：transfer 后 Complete 不释放缓存 owner；替换时旧 owner 在槽外恰好释放一次。
        var slotPool = new LutBufferPool();
        var slot = new LutFrameCacheSlot();
        var first = new LutFrameDelivery(new LutFrameLease(new LutVideoFrame(slotPool.Rent(64), 4, 4, 0), slotPool));
        using (var gpuLoan = first.AcquireLoan())
        {
            Check(slotPool.OutstandingCount == 1 && first.ActiveLoans == 1, "交付事务：后台渲染 loan 活跃时池仍借出 1 个缓冲");
            using (var uiLoan = first.AcquireLoan())
                Check(first.ActiveLoans == 2, "交付事务：UI 发布与后台渲染可同时持 loan，引用嵌套正确");
        }
        LutFrameLease? old = first.TransferToCache(slot);
        Check(old is null && first.Transferred && slot.IsOwner(first.Lease) && first.Lease.ReferenceCount == 1 && first.Lease.ReturnCount == 0,
            "交付事务：像素发布成功后唯一转移点把初始引用交给缓存槽");
        Check(!first.Complete() == false && first.Completed && first.Lease.ReturnCount == 0 && slotPool.OutstandingCount == 1 && slotPool.ReturnCount == 0,
            "交付事务：转移后 Complete 仅闭合不释放缓存 owner，缓冲仍可被缓存使用");
        bool doubleCompleteRejected = first.Complete() == false;
        Check(doubleCompleteRejected && first.CompleteCount == 1 && slotPool.DuplicateReturnCount == 0 && slotPool.ReturnCount == 0,
            "交付事务：重复 Complete 被拒绝且不二次归还");
        bool transferAfterCompleteRejected = false;
        try { first.TransferToCache(slot); } catch (InvalidOperationException) { transferAfterCompleteRejected = true; }
        Check(transferAfterCompleteRejected && slotPool.DuplicateReturnCount == 0 && slotPool.ReturnCount == 0,
            "交付事务：Complete 后禁止转移");

        // H. ReleaseCachedFrame 清空槽时后台仍持 loan：不得提前 Return；最后 loan Dispose 后恰好 Return 一次。
        var second = new LutFrameDelivery(new LutFrameLease(new LutVideoFrame(slotPool.Rent(64), 4, 4, 1), slotPool));
        var secondLoan = second.AcquireLoan();
        var oldOnReplace = second.TransferToCache(slot);
        second.Complete();
        Check(oldOnReplace == first.Lease && oldOnReplace is not null && oldOnReplace.ReferenceCount == 1,
            "缓存槽替换返回旧 owner，由调用方在槽外释放");
        oldOnReplace!.Release();
        Check(oldOnReplace.IsReturned && oldOnReplace.ReturnCount == 1 && slotPool.OutstandingCount == 1 && slotPool.ReturnCount == 1,
            "旧缓存 owner 无后台 loan 时替换后立即 Return 一次");
        var taken = slot.Take();
        Check(taken == second.Lease && slot.IsEmpty, "缓存槽清空返回当前 owner 并置空，不代替调用方 Return");
        taken!.Release();
        Check(!taken.IsReturned && taken.ReturnCount == 0 && slotPool.OutstandingCount == 1 && slotPool.ReturnCount == 1,
            "缓存槽清空时后台 loan 仍读取帧：不得提前 Return（outstanding 保持 1）");
        var staleLoan = slot.AcquireLoan(taken);
        Check(staleLoan is null, "缓存槽清空后拒绝按旧 owner 再次借出 loan（不触碰已移出帧）");
        secondLoan.Dispose();
        Check(taken.IsReturned && taken.ReturnCount == 1 && slotPool.OutstandingCount == 0 && slotPool.ReturnCount == 2 && slotPool.DuplicateReturnCount == 0,
            "最后一个后台 loan 释放后才 Return，恰好一次且 rent=return");
        bool secondLoanDoubleDisposeSafe = true;
        try { secondLoan.Dispose(); secondLoan.Dispose(); } catch { secondLoanDoubleDisposeSafe = false; }
        Check(secondLoanDoubleDisposeSafe && taken.ReturnCount == 1 && slotPool.ReturnCount == 2 && slotPool.DuplicateReturnCount == 0,
            "LutFrameLoan 重复 Dispose 幂等，不产生二次池归还");
        bool useAfterReturn = false;
        try { taken.AcquireLoan(); } catch (ObjectDisposedException) { useAfterReturn = true; }
        Check(useAfterReturn, "use-after-return：已归还缓存帧再借 loan 被 ObjectDisposedException 拒绝");

        // I. 后台渲染中取消/异常（未到转移点）：Complete 恰好释放初始引用；后台 loan 释放前池不回收。
        var cancelPool = new LutBufferPool();
        var cancelSlot = new LutFrameCacheSlot();
        var cancelDelivery = new LutFrameDelivery(new LutFrameLease(new LutVideoFrame(cancelPool.Rent(64), 4, 4, 0), cancelPool));
        var cancelLoan = cancelDelivery.AcquireLoan();
        bool renderCancelled = false;
        try
        {
            using var cts = new System.Threading.CancellationTokenSource();
            cts.Cancel();
            cts.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) { renderCancelled = true; }
        finally
        {
            cancelDelivery.Complete();
            Check(renderCancelled && cancelDelivery.Completed && !cancelDelivery.Transferred && cancelDelivery.Lease.ReferenceCount == 1
                && !cancelDelivery.Lease.IsReturned && cancelPool.OutstandingCount == 1 && cancelPool.ReturnCount == 0,
                "后台渲染取消且 loan 未释放：Complete 释放初始引用，loan 仍持有时池不得提前 Return");
            cancelLoan.Dispose();
        }
        Check(cancelDelivery.Lease.IsReturned && cancelDelivery.Lease.ReturnCount == 1 && cancelPool.OutstandingCount == 0
            && cancelPool.RentCount == 1 && cancelPool.ReturnCount == 1 && cancelPool.DuplicateReturnCount == 0 && cancelSlot.IsEmpty,
            "取消路径离场后恰好归还一次，缓存槽未收到任何转移");

        // J. UI dispatcher 等待中 cancel / TryPost 异常 / action 抛异常：与真实 PresentFrameAsync 相同的 finally 顺序。
        var uiCancelPool = new LutBufferPool();
        var uiCancelSlot = new LutFrameCacheSlot();
        var uiCancelDelivery = new LutFrameDelivery(new LutFrameLease(new LutVideoFrame(uiCancelPool.Rent(64), 4, 4, 0), uiCancelPool));
        var uiQueue = new Queue<Action>();
        bool uiActionRan = false;
        using (var uiCts = new System.Threading.CancellationTokenSource())
        {
            Task dispatchTask;
            using (var renderLoan = uiCancelDelivery.AcquireLoan())
            {
                dispatchTask = LutUiDispatch.DispatchAsync(a => { uiQueue.Enqueue(a); return true; },
                    () => { uiActionRan = true; uiCancelDelivery.TransferToCache(uiCancelSlot); }, uiCts.Token);
                uiCts.Cancel();
                bool canceled = false;
                try { dispatchTask.GetAwaiter().GetResult(); } catch (OperationCanceledException) { canceled = true; }
                Check(canceled && !uiActionRan && uiQueue.Count == 1 && uiCancelDelivery.Lease.ReferenceCount == 2 && !uiCancelDelivery.Lease.IsReturned,
                    "dispatcher 等待中 cancel：UI 动作未执行、未转移、后台 loan 仍持有帧");
                uiCancelDelivery.Complete();
                Check(uiCancelDelivery.Lease.ReferenceCount == 1 && uiCancelPool.OutstandingCount == 1 && uiCancelPool.ReturnCount == 0,
                    "dispatcher 等待中 cancel 的 finally Complete：未转移则只释放初始引用，后台 loan 期间池不回收");
            }
            // 迟到回调执行时因 DispatchState 已取消不得触碰 delivery/帧。
            while (uiQueue.Count > 0) uiQueue.Dequeue()();
            Check(!uiActionRan && uiCancelSlot.IsEmpty && uiCancelDelivery.Lease.IsReturned && uiCancelDelivery.Lease.ReturnCount == 1
                && uiCancelPool.RentCount == 1 && uiCancelPool.ReturnCount == 1 && uiCancelPool.OutstandingCount == 0 && uiCancelPool.DuplicateReturnCount == 0,
                "dispatcher 等待中 cancel + 迟到回调：loan 释放后恰好 Return 一次，无 double-return");
        }

        // J2. PresentCachedFrameAsync 等价路径：缓存 owner 已存在，dispatcher 等待中 cancel；
        //     不得释放缓存 owner，也不得提前归还；退出时仅 loan 释放，owner 仍由缓存槽持有，离页 Take/Release 才归还。
        var cachedPool = new LutBufferPool();
        var cachedSlot = new LutFrameCacheSlot();
        var cachedSeed = new LutFrameDelivery(new LutFrameLease(new LutVideoFrame(cachedPool.Rent(64), 4, 4, 0), cachedPool));
        cachedSeed.TransferToCache(cachedSlot);
        cachedSeed.Complete();
        var cachedOwner = cachedSlot.Owner!;
        var cachedQueue = new Queue<Action>();
        bool cachedActionRan = false;
        using (var cachedCts = new System.Threading.CancellationTokenSource())
        {
            Task cachedTask;
            using (var cachedLoan = cachedSlot.AcquireLoan(cachedOwner))
            {
                Check(cachedLoan is not null && cachedOwner.ReferenceCount == 2 && cachedPool.OutstandingCount == 1,
                    "缓存命中取消用例：后台预览持 loan 时引用计数为 2");
                cachedTask = LutUiDispatch.DispatchAsync(a => { cachedQueue.Enqueue(a); return true; },
                    () => { cachedActionRan = true; }, cachedCts.Token);
                cachedCts.Cancel();
                bool canceled = false;
                try { cachedTask.GetAwaiter().GetResult(); } catch (OperationCanceledException) { canceled = true; }
                Check(canceled && !cachedActionRan && cachedQueue.Count == 1, "缓存命中 dispatcher 等待中 cancel：任务取消且 UI 动作未执行");
            }
            while (cachedQueue.Count > 0) cachedQueue.Dequeue()();
            Check(!cachedActionRan && cachedSlot.IsOwner(cachedOwner) && !cachedOwner.IsReturned && cachedOwner.ReturnCount == 0
                && cachedPool.OutstandingCount == 1 && cachedPool.ReturnCount == 0,
                "缓存命中 dispatcher 取消：loan 释放后缓存 owner 仍持有，迟到的 UI 回调不读取也不归还");
        }
        var cachedTaken = cachedSlot.Take()!;
        cachedTaken.Release();
        Check(cachedTaken.IsReturned && cachedTaken.ReturnCount == 1 && cachedPool.RentCount == 1 && cachedPool.ReturnCount == 1
            && cachedPool.OutstandingCount == 0 && cachedPool.DuplicateReturnCount == 0 && cachedSlot.IsEmpty,
            "缓存命中取消后离页：缓存 owner 清空释放一次，rent=return");

        // UI action 在转移前抛异常：Complete 归还未转移的初始引用一次。
        var uiThrowPool = new LutBufferPool();
        var uiThrowSlot = new LutFrameCacheSlot();
        var uiThrowDelivery = new LutFrameDelivery(new LutFrameLease(new LutVideoFrame(uiThrowPool.Rent(64), 4, 4, 0), uiThrowPool));
        var uiThrowQueue = new Queue<Action>();
        var uiThrowTask = LutUiDispatch.DispatchAsync(a => { uiThrowQueue.Enqueue(a); return true; }, () =>
        {
            throw new InvalidOperationException("注入 UI 发布异常");
        }, default);
        uiThrowQueue.Dequeue()();
        bool uiThrowFaulted = false;
        try { uiThrowTask.GetAwaiter().GetResult(); } catch (InvalidOperationException) { uiThrowFaulted = true; }
        uiThrowDelivery.Complete();
        Check(uiThrowFaulted && uiThrowDelivery.Lease.ReturnCount == 1 && uiThrowPool.RentCount == 1 && uiThrowPool.ReturnCount == 1
            && uiThrowPool.OutstandingCount == 0 && uiThrowPool.DuplicateReturnCount == 0 && uiThrowSlot.IsEmpty,
            "UI 发布动作抛异常且未转移：Complete 恰好释放一次，无泄漏/double-return");

        // K. 真实 PlayAsync + delivery + 缓存槽的慢消费者确定性压力：逐帧经 delivery 转移缓存，
        //    最后关页清空缓存；验证 produced=consumed+returned+dropped、rent=return、缓存替换不泄漏。
        var uiPool = new LutBufferPool();
        var uiStats = new LutPreviewPipelineStats();
        var uiCacheSlot = new LutFrameCacheSlot();
        int delivered = 0, completedDeliveries = 0, transfers = 0, earlyReturnFailures = 0, useAfterReturnFailures = 0, doubleReturnFailures = 0;
        var liveOwners = new List<LutFrameLease>();
        var uiEnum = LutVideoPreview.PlayAsync(ffmpeg, videoPath, 0, default,
            bufferPool: uiPool, stats: uiStats).GetAsyncEnumerator();
        try
        {
            while (uiEnum.MoveNextAsync().AsTask().GetAwaiter().GetResult())
            {
                var delivery = new LutFrameDelivery(new LutFrameLease(uiEnum.Current, uiPool));
                try
                {
                    using (var renderLoan = delivery.AcquireLoan())
                    {
                        System.Threading.Thread.Sleep(40);
                        using (var publishLoan = delivery.AcquireLoan())
                        {
                            if (delivered == 0)
                                Check(delivery.Lease.Pool == uiPool && delivery.Lease.ReferenceCount == 3,
                                    "真实播放帧交付：后台+发布 loan 并存时引用计数为 3（首帧检查）");
                            // 缓存槽中旧 owner 在替换前仍不得被提前归还：即使它可能正被其他 loann 持有，由池统一验证 outstanding。
                            var replacedOwner = delivery.TransferToCache(uiCacheSlot);
                            transfers++;
                            if (replacedOwner is not null)
                            {
                                if (replacedOwner.IsReturned) doubleReturnFailures++;
                                replacedOwner.Release();
                                if (!replacedOwner.IsReturned || replacedOwner.ReturnCount != 1) earlyReturnFailures++;
                            }
                            liveOwners.Add(delivery.Lease);
                        }
                    }
                    delivered++;
                }
                finally
                {
                    if (delivery.Complete()) completedDeliveries++;
                }
            }
        }
        finally { uiEnum.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        // 已在缓存中被替换的旧 owner 应已 Return；当前槽 owner 尚未清空，仍可读且未归还。
        int returnedOwnersBeforeTake = liveOwners.Count(x => x.IsReturned);
        var currentOwnerBeforeTake = uiCacheSlot.Owner;
        Check(currentOwnerBeforeTake is not null && !currentOwnerBeforeTake.IsReturned && currentOwnerBeforeTake.ReferenceCount == 1
            && returnedOwnersBeforeTake == Math.Max(0, delivered - 1) && earlyReturnFailures == 0 && doubleReturnFailures == 0,
            $"真实播放每帧缓存替换：仅被替换的旧 owner 各 Return 一次，当前缓存仍持有（delivered={delivered} returnedOld={returnedOwnersBeforeTake}）");
        var playbackEndLease = uiCacheSlot.Take();
        playbackEndLease?.Release();
        Check(transfers == delivered && completedDeliveries == delivered && delivered == uiStats.Yielded
            && uiStats.Produced == delivered + uiStats.DroppedTotal + uiStats.ReturnedByPipeline
            && uiStats.Produced == uiStats.Accounted,
            $"真实 PlayAsync+delivery+缓存槽守恒：produced={uiStats.Produced} consumed={delivered} pipelineReturned={uiStats.ReturnedByPipeline} dropped={uiStats.DroppedTotal} accounted={uiStats.Accounted}");
        Check(uiPool.RentCount == uiPool.ReturnCount && uiPool.OutstandingCount == 0 && uiPool.DuplicateReturnCount == 0
            && uiCacheSlot.IsEmpty && uiCacheSlot.ReplaceCount == delivered
            && currentOwnerBeforeTake!.IsReturned && currentOwnerBeforeTake.ReturnCount == 1
            && liveOwners.All(x => x.IsReturned && x.ReturnCount == 1),
            $"真实 PlayAsync+缓存槽替换/清空后 rent=return 且无泄漏/double-return：rent={uiPool.RentCount} return={uiPool.ReturnCount} outstanding={uiPool.OutstandingCount} replace={uiCacheSlot.ReplaceCount}");
        // 已全部归还后，逐个尝试再借出 loan 必须被拒绝（use-after-return fail closed）。
        foreach (var returnedOwner in liveOwners)
        {
            try { returnedOwner.AcquireLoan(); useAfterReturnFailures++; } catch (ObjectDisposedException) { }
        }
        Check(useAfterReturnFailures == 0 && liveOwners.All(x => x.DoubleReleaseCount == 0),
            $"真实播放结束：所有 pooled frame 归还后拒绝再借出，无 use-after-return/double-release（owners={liveOwners.Count}）");

        // L. 缓存命中重渲染路径（PresentCachedFrameAsync 的 loan）：清页释放缓存 owner，但后台 loan 未退回前不 Return。
        var hitPool = new LutBufferPool();
        var hitSlot = new LutFrameCacheSlot();
        var hitDelivery = new LutFrameDelivery(new LutFrameLease(new LutVideoFrame(hitPool.Rent(64), 4, 4, 0), hitPool));
        hitDelivery.TransferToCache(hitSlot);
        hitDelivery.Complete();
        var hitOwner = hitSlot.Owner!;
        var hitLoan = hitSlot.AcquireLoan(hitOwner);
        Check(hitLoan is not null && hitOwner.ReferenceCount == 2 && hitPool.OutstandingCount == 1, "缓存命中：槽内原子借 loan 引用计数为 2");
        var hitTaken = hitSlot.Take()!;
        hitTaken.Release();
        Check(!hitOwner.IsReturned && hitPool.OutstandingCount == 1 && hitPool.ReturnCount == 0,
            "缓存命中 + 离页 Take：后台仍持 loan 时不提前归还帧缓冲");
        var hitSecondLoan = hitSlot.AcquireLoan(hitOwner);
        Check(hitSecondLoan is null, "缓存命中：离页后槽为空，迟到预览不能再借出旧帧");
        bool doubleOwnerReleaseRejectedWhileLoanActive = false;
        try { hitOwner.Release(); } catch (InvalidOperationException) { doubleOwnerReleaseRejectedWhileLoanActive = true; }
        Check(doubleOwnerReleaseRejectedWhileLoanActive && hitOwner.ReferenceCount == 1 && !hitOwner.IsReturned && hitPool.OutstandingCount == 1
            && hitPool.DuplicateReturnCount == 0,
            "缓存命中离页：重复 owner Release 即使 loan 未释放也被拒绝，不误吞 loan 引用");
        hitLoan!.Dispose();
        Check(hitOwner.IsReturned && hitOwner.ReturnCount == 1 && hitPool.OutstandingCount == 0 && hitPool.ReturnCount == 1 && hitPool.DuplicateReturnCount == 0,
            "缓存命中离页：最后一个 loan 释放后 Return 一次，rent=return");
        Check(hitOwner.DoubleReleaseCount == 1, "缓存命中离页：owner 重复释放被计数且不产生池 duplicate-return");
    }



    private static void Run(string executable, string arguments, bool throwOnError = true)
    {
        using var process = Process.Start(new ProcessStartInfo(executable, arguments)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        }) ?? throw new IOException("无法启动 " + executable);
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(120_000)) { process.Kill(true); throw new TimeoutException("进程超时：" + executable); }
        string text = output.GetAwaiter().GetResult() + error.GetAwaiter().GetResult();
        if (throwOnError && process.ExitCode != 0) throw new InvalidOperationException($"{executable} 退出码 {process.ExitCode}：{text}");
        if (process.ExitCode != 0) Console.WriteLine($"[run] exit={process.ExitCode} {Trim(text)}");
    }

    private static string Trim(string text)
    {
        string single = text.Replace("\r", " ").Replace("\n", " ").Trim();
        return single.Length <= 400 ? single : single[^400..];
    }

    // ——— C# 导出格式：UTF-8 无 BOM、6 位小数、原式误差 ≤ 1e-6 ———
    private static void ExportChecks(string evidence, string cubePath)
    {
        CubeLut source = CubeLut.Load(cubePath);
        string output = Path.Combine(evidence, "导出");
        var result = new LutSplitService().Run(new LutSplitRequest("export", cubePath, output, "all",
            ColorStrength: 100, LightStrength: 100, Protect: 0));
        Check(result.Success, "C# LUT 服务真实导出 4 种模式（" + result.Message + "）");
        Check(result.Outputs.Count == 4, "C# 导出产物 4 份");
        Check(result.Size == 64, "导出尺寸仍是 64³");

        foreach (string path in result.Outputs)
        {
            byte[] bytes = File.ReadAllBytes(path);
            string text = new UTF8Encoding(false, true).GetString(bytes);
            Check(!bytes.Take(3).SequenceEqual(new byte[] { 239, 187, 191 }) && text.Contains("强偏色黑金"),
                "UTF-8 无 BOM 且中文 TITLE 完好：" + Path.GetFileName(path));
            Check(text.Contains("DOMAIN_MIN 0.000000 0.000000 0.000000") && text.Contains("DOMAIN_MAX 1.000000 1.000000 1.000000"),
                "DOMAIN 六位小数：" + Path.GetFileName(path));
            string[] samples = text.Split('\n').Select(line => line.TrimEnd('\r'))
                .Where(line => Regex.IsMatch(line, @"^\d")).ToArray();
            Check(samples.Length == 64 * 64 * 64, "采样行数 64³：" + Path.GetFileName(path));
            Check(samples.All(line => Regex.IsMatch(line, @"^\d\.\d{6} \d\.\d{6} \d\.\d{6}$")),
                "全部采样六位小数：" + Path.GetFileName(path));

            if (!Path.GetFileName(path).Contains("_original_")) continue;
            double worst = 0;
            for (int index = 0; index < samples.Length; index++)
            {
                string[] parts = samples[index].Split(' ');
                for (int channel = 0; channel < 3; channel++)
                {
                    double expected = channel switch
                    {
                        0 => source.Values[index].X, 1 => source.Values[index].Y, _ => source.Values[index].Z
                    };
                    worst = Math.Max(worst, Math.Abs(double.Parse(parts[channel], CultureInfo.InvariantCulture) - expected));
                }
            }
            Note("原 LUT 导出最大误差", worst.ToString("0.0000000"));
            Check(worst <= 1e-6, "原 LUT 导出与原式误差 ≤ 1e-6（实测 " + worst.ToString("0.0e+0") + "）");
        }
    }
}
