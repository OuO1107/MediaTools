#nullable enable
// 平台替身只隔离系统色读取与资源容器；颜色算法、任务与设置使用真实生产源码。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;
using MediaTools.WinUI;
using MediaTools.WinUI.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

internal static class StudioShellSelfTest
{
    private static int _checks;
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        _checks++;
    }

    public static async Task<int> Main(string[] args)
    {
        var root = new ResourceDictionary(); var studio = new ResourceDictionary();
        var light = new ResourceDictionary(); var dark = new ResourceDictionary(); var hc = new ResourceDictionary();
        root.MergedDictionaries.Add(studio);
        light["StudioAccentBrush"] = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
        studio.ThemeDictionaries["Light"] = light; studio.ThemeDictionaries["Default"] = dark;
        studio.ThemeDictionaries["HighContrast"] = hc; hc["sentinel"] = "系统高对比";
        var accent = new AccentResources(root);
        var settings = new WinUiSettings { FollowAccentColor = false, CustomAccentColor = "#EAB308" };
        UISettings.Accent = Color.FromArgb(255, 255, 235, 0); accent.Apply(settings);
        var brush = (SolidColorBrush)light["StudioAccentBrush"];
        Check(brush.Color == Color.FromArgb(255, 234, 179, 8), "自定义强调色覆盖系统色");
        Check(accent.CurrentColor == "#EAB308", "当前颜色使用已选自定义色");
        Check(((SolidColorBrush)light["StudioTextOnAccentBrush"]).Color == Microsoft.UI.Colors.Black, "明黄自动黑字");
        Check(((SolidColorBrush)light["TextOnAccentFillColorPrimaryBrush"]).Color == Microsoft.UI.Colors.Black, "WinUI 主按钮文字明黄自动黑字");
        Check(((SolidColorBrush)dark["StudioTextOnAccentBrush"]).Color == Microsoft.UI.Colors.Black, "深主题明黄自动黑字");
        Check(((SolidColorBrush)light["StudioAccentSubtleBrush"]).Opacity == .08, "柔和底 8%");
        Check(((SolidColorBrush)light["StudioAccentBorderBrush"]).Opacity == .45, "描边 45%");
        Check(((Color)light["StudioAccentGlowColor"]).A == 97, "光晕 38%");
        settings.FollowAccentColor = true;
        UISettings.Accent = Color.FromArgb(255, 0, 30, 90); accent.Apply(settings);
        Check(ReferenceEquals(brush, light["StudioAccentBrush"]), "更新复用画刷实例");
        Check(brush.Color == UISettings.Accent && accent.CurrentColor == "#001E5A", "跟随系统色实时变色");
        Check(((SolidColorBrush)light["StudioTextOnAccentBrush"]).Color == Microsoft.UI.Colors.White, "深蓝自动白字");
        UISettings.Accent = Color.FromArgb(255, 117, 117, 117); accent.Apply(settings);
        Check(((SolidColorBrush)light["StudioTextOnAccentBrush"]).Color == Microsoft.UI.Colors.White, "0.179 阈值下沿");
        Check(((SolidColorBrush)light["TextOnAccentFillColorPrimaryBrush"]).Color == Microsoft.UI.Colors.White, "WinUI 主按钮文字阈值下沿自动白字");
        UISettings.Accent = Color.FromArgb(255, 118, 118, 118); accent.Apply(settings);
        Check(((SolidColorBrush)light["StudioTextOnAccentBrush"]).Color == Microsoft.UI.Colors.Black, "0.179 阈值上沿");
        Check(((SolidColorBrush)light["TextOnAccentFillColorPrimaryBrush"]).Color == Microsoft.UI.Colors.Black, "WinUI 主按钮文字阈值上沿自动黑字");
        Check(hc.Count == 1 && (string)hc["sentinel"] == "系统高对比", "高对比字典完全未写入");
        Check(StudioToast.Infer("设置未保存：请检查权限") == ToastSeverity.Error, "保存错误不能画成成功");
        Check(StudioToast.Infer("已完成") == ToastSeverity.Success, "完成语义");
        Check(StudioToast.Infer("请先选择目录") == ToastSeverity.Warning, "缺少前提语义");
        Check(new StudioToast("错误", ToastSeverity.Error).Glyph != new StudioToast("成功", ToastSeverity.Success).Glyph, "错误与成功图标不同");
        Check(new StudioToast("警告", ToastSeverity.Warning).BrushKey == "StudioWarningBrush", "警告语义颜色");
        Check(StudioVersionLabel.Compact("1.0.0+1234567890123456789012345678901234567890") == "v1.0.0", "版本胶囊移除完整提交号");

        var hub = new StudioTaskHub();
        using (var task = hub.Begin("sorter", "素材整理"))
        {
            task.Report(140, "分类"); Check(hub.Snapshot.Single().Percent == 100, "上限钳制");
            task.Report(double.NaN); Check(hub.Snapshot.Single().Percent is null, "未知进度安全处理");
            Parallel.For(0, 100, i => task.Report(i));
            Check(hub.Snapshot.Length == 1, "并发上报不增加任务");
            using (hub.Begin("timeline", "转换")) Check(hub.Snapshot.Length == 2, "并行任务独立");
            Check(hub.Snapshot.Length == 1, "关闭单个任务不影响其他任务");
            task.Dispose(); task.Report(50); Check(hub.Snapshot.Length == 0, "关闭后迟到进度不复活");
        }
        var store = new JsonSettingsStore(args[0]); var service = new SettingsService(store);
        var favorites = service.Snapshot;
        string offline = Path.Combine(Path.GetFullPath(args[0]), "离线", "film.cube");
        favorites.Workspace.FavoriteLuts = [offline, Path.Combine(args[0], "离线", ".", "FILM.cube"), "", "bad\0path", "builtin:unknown", "builtin:sony-slog3-rec709", "relative.cube", "X:\\无效?路径.cube"];
        favorites.Normalize();
        Check(favorites.Workspace.FavoriteLuts.SequenceEqual(new[] { offline, "builtin:sony-slog3-rec709" }), "收藏路径规范化，保留离线绝对路径与已知内置身份");
        var candidate = service.Snapshot;
        candidate.Shell.LastPage = "watermark";
        service.Save(candidate);
        Check(new SettingsService(store).Snapshot.Shell.LastPage == "watermark", "批量水印支持重启恢复");
        candidate.Shell.LastPage = "lut"; candidate.Shell.Width = 700; candidate.ThemeMode = "Light";
        service.Save(candidate);
        var restored = new SettingsService(store).Snapshot;
        Check(restored.Shell.LastPage == "lut" && restored.Shell.Width == 700 && restored.ThemeMode == "Light", "外壳偏好重启往返");
        byte[] before = File.ReadAllBytes(store.FilePath); bool refused = false;
        using (var locked = new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            candidate.Shell.LastPage = "home";
            try { service.Save(candidate); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { refused = true; }
        }
        Check(refused && service.Snapshot.Shell.LastPage == "lut", "保存失败保留会话快照");
        Check(before.SequenceEqual(File.ReadAllBytes(store.FilePath)), "保存失败保留原文件");
        Check(!Directory.EnumerateFiles(args[0], ".settings-*").Any(), "失败临时文件清理");

        ShellContracts(args.Length > 1 ? args[1] : null);
        TopNavDockMotionChecks();
        UiFontAndInstallerChecks(args[0], args.Length > 1 ? args[1] : null);
        await DeferredSettingsChecks(args[0]);
        SorterPageSupportSelfTest.Run();
        Console.WriteLine($"PASS_STUDIO_SHELL checks={_checks}; 平台资源替身不代替 WinUI 真机验收");
        return 0;
    }

    private static async Task DeferredSettingsChecks(string directory)
    {
        string migration = Directory.CreateDirectory(Path.Combine(directory, "versions")).FullName;
        var legacy = new JsonSettingsStore(migration);
        File.WriteAllText(legacy.FilePath, "{\"ThemeMode\":\"Dark\"}");
        Check(legacy.Load().Workspace.FavoriteLuts.Count == 0 && legacy.Load().ThemeMode == "Dark", "旧配置缺字段时补默认值");
        File.WriteAllText(legacy.FilePath, "{\"Version\":99}");
        bool rejected = false;
        try { legacy.Load(); } catch (InvalidDataException) { rejected = true; }
        Check(rejected && File.ReadAllText(legacy.FilePath) == "{\"Version\":99}", "未知版本不改写");
        var store = new JsonSettingsStore(directory);
        var delayed = new SettingsService(store);
        string favorite = Path.Combine(Path.GetFullPath(directory), "offline", "film.cube");
        var first = delayed.Snapshot;
        first.ThemeMode = "Light";
        first.Workspace.FavoriteLuts.Add(favorite);
        var external = new SettingsService(store);
        var outsideEdit = external.Snapshot;
        outsideEdit.Shell.Width = 777;
        external.Save(outsideEdit);
        using (var lease = new FileStream(Path.Combine(directory, ".settings.lock"), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
        {
            delayed.SaveDeferred(first);
            await Task.Delay(190);
            var second = delayed.Snapshot;
            second.Shell.LastPage = "timeline";
            second.Workspace.FavoriteLuts.Add("builtin:" + MediaTools.Services.Lut.BuiltInLuts.Slog3ToRec709Id);
            var independent = second.Copy();
            independent.Workspace.FavoriteLuts.Clear();
            Check(second.Workspace.FavoriteLuts.Count == 2 && delayed.Snapshot.Workspace.FavoriteLuts.Count == 1, "设置快照深拷贝不共用收藏集合");
            delayed.SaveDeferred(second);
        }
        await delayed.FlushAsync();
        var latest = new JsonSettingsStore(directory).Load();
        Check(latest.ThemeMode == "Light" && latest.Shell.LastPage == "timeline" && latest.Shell.Width == 777
            && latest.Workspace.FavoriteLuts.SequenceEqual(new[] { favorite, "builtin:" + MediaTools.Services.Lut.BuiltInLuts.Slog3ToRec709Id }),
            "延迟合并保留外部快照及后续收藏、主题和页面编辑");

        int notifications = 0;
        delayed.DeferredSaveFailed += error => { if (error is IOException or UnauthorizedAccessException) notifications++; };
        int failures = 0;
        using (var lockedFile = new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var failing = delayed.Snapshot;
                failing.ThemeMode = "Dark";
                delayed.SaveDeferred(failing);
                try { await delayed.FlushAsync(); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { failures++; }
            }
        }
        Check(notifications == 2 && failures == 2 && delayed.Snapshot.ThemeMode == "Light"
            && new JsonSettingsStore(directory).Load().ThemeMode == "Light", "延迟提交失败通知并保留内存、磁盘最新快照");
        var retry = delayed.Snapshot;
        retry.ThemeMode = "Dark";
        delayed.SaveDeferred(retry);
        await delayed.FlushAsync();
        Check(new JsonSettingsStore(directory).Load().ThemeMode == "Dark", "失败解除后下一次延迟保存并退出 Flush 持久化");
    }

    /// <summary>
    /// 返工 6 项的回归契约。这里断言的是"生产源码里必须存在/必须不存在什么"，
    /// 因为 #1/#2/#10/拖放/老板键的真实效果要 WinUI 真机（截图+点击）才能验；
    /// 静态契约负责的是"别把根因改回去"。
    /// </summary>
    private static void ShellContracts(string? rootHint)
    {
        string root = RepositoryRoot(rootHint);
        string visuals = Source(root, @"winui\src\MediaTools.WinUI\MainWindow.Visuals.cs");
        // StudioAccessibility（Win32 SPI 读高对比度/动画开关）同样独立成文件：
        // 断言指向真实文件，检查项不变。
        string accessibility = Source(root, @"winui\src\MediaTools.WinUI\Accessibility\StudioAccessibility.cs");
        string shell = Source(root, @"winui\src\MediaTools.WinUI\MainWindow.xaml.cs");
        string commands = Source(root, @"winui\src\MediaTools.WinUI\MainWindow.Commands.cs");
        string titleBar = Source(root, @"winui\src\MediaTools.WinUI\MainWindow.TitleBar.cs");
        string xaml = Source(root, @"winui\src\MediaTools.WinUI\MainWindow.xaml");
        string app = Source(root, @"winui\src\MediaTools.WinUI\App.xaml.cs");
        string tokens = Source(root, @"winui\src\MediaTools.WinUI\Themes\StudioTokens.xaml");
        string tray = Source(root, @"winui\src\MediaTools.WinUI\TrayApplicationIcon.cs");
        string settings = Source(root, @"winui\src\MediaTools.WinUI\Pages\SettingsPage.xaml.cs");
        string agent = Source(root, @"winui\src\MediaTools.BossKeyAgent\BossKeyAgentLoop.cs");
        string controller = Source(root, @"winui\src\MediaTools.Windows\BossKeyController.cs");
        string protocol = Source(root, @"winui\src\MediaTools.Windows\BossKeyProtocol.cs");
        string launch = Source(root, @"winui\src\MediaTools.Windows\BossKeyLaunch.cs");

        // ── #1 切页闪烁：缓存页绝不再被重置成 Opacity=0 ──
        Check(visuals.Contains("if (!_revealedPages.Add(page.GetType())) return;", StringComparison.Ordinal),
            "#1 缓存页回切直接返回，不再重放整页淡入");
        Check(!visuals.Contains("Reveal(area, 40);", StringComparison.Ordinal),
            "#1 页面容器不再用 450ms 整页 Reveal");
        Check(visuals.Contains("internal static void Reveal(FrameworkElement element, int delay, int duration = 220, float y = 6",
            StringComparison.Ordinal), "#1 入场动效默认降到 220ms/6px");
        Check(tokens.Contains(@"Color=""#FFFAFAFA""", StringComparison.Ordinal)
            && tokens.Contains(@"Color=""#FF0C0C0E""", StringComparison.Ordinal),
            "#1 外壳底色改为不透明实色，切换空隙不透出 Mica/桌面");

        // ── #2 浅色主题拼花：亮度验收 + 三处同步 ──
        var lightWindow = ThemeColor(tokens, "Light", "StudioWindowBrush");
        var darkWindow = ThemeColor(tokens, "Default", "StudioWindowBrush");
        Check(lightWindow.A == 255 && darkWindow.A == 255, "#2 反差底色均为不透明");
        Check(Brightness(lightWindow) > 220, $"#2 浅色外壳底色亮度 {Brightness(lightWindow):0.0} > 220");
        Check(Brightness(darkWindow) < 40, $"#2 深色外壳底色亮度 {Brightness(darkWindow):0.0} < 40");
        int applyAt = visuals.IndexOf("internal void ApplyShellSurfaces()", StringComparison.Ordinal);
        Check(applyAt >= 0, "#2 新增 ApplyShellSurfaces 显式重设外壳底色");
        string applyBody = visuals.Substring(applyAt, Math.Min(900, visuals.Length - applyAt));
        Check(applyBody.Contains("ShellRoot.Background = window;", StringComparison.Ordinal)
            && applyBody.Contains("Navigation.PaneBackground = window;", StringComparison.Ordinal),
            "#2 根视觉树与导航轨底色同源同刷");
        Check(shell.Contains("ShellRoot.ActualThemeChanged += OnShellActualThemeChanged;", StringComparison.Ordinal)
            && titleBar.Contains("ApplyShellSurfaces();", StringComparison.Ordinal), "#2 主题变化刷新外壳表面");
        Check(shell.Contains("SystemBackdrop = null;", StringComparison.Ordinal)
            && !shell.Contains("new MicaBackdrop", StringComparison.Ordinal), "#2 纯色外壳保持关闭窗口级背景");
        Check(app.Contains("_window.ApplyShellSurfaces();", StringComparison.Ordinal), "#2 运行期切主题同步外壳底色");
        Check(titleBar.Contains("StudioAccessibility.HighContrast", StringComparison.Ordinal)
            && titleBar.Contains("bar.ButtonForegroundColor = primary;", StringComparison.Ordinal),
            "#2 系统三键前景/悬浮色按主题显式给值");

        // ── #10 Ctrl+K 面板鼠标点击 ──
        Check(!commands.Contains("PointerMoved +=", StringComparison.Ordinal),
            "#10 悬停不再改 SelectedIndex");
        Check(commands.Contains("CommandResults.AddHandler(UIElement.TappedEvent", StringComparison.Ordinal),
            "#10 点击改走不依赖容器复用的 Tapped 路径");
        Check(!xaml.Contains("ItemClick=", StringComparison.Ordinal),
            "#10 不再依赖会被容器重建吃掉的手势");
        int selectionChangedAt = commands.IndexOf("private void OnCommandSelectionChanged", StringComparison.Ordinal);
        string selectionBody = commands.Substring(selectionChangedAt, Math.Min(500, commands.Length - selectionChangedAt));
        Check(!selectionBody.Contains("ItemsSource =", StringComparison.Ordinal),
            "#10 SelectionChanged 不再重建 ItemsSource");
        Check(selectionBody.Contains("index++ == selected", StringComparison.Ordinal),
            "#10 ↵ 标志按选中下标原地更新");
        Check(commands.Contains("_commandsClosing", StringComparison.Ordinal)
            && commands.Contains("args.TrySetNewFocusedElement(CommandQuery)", StringComparison.Ordinal)
            && commands.Contains("if (args.Key == VirtualKey.Escape || commandShortcut) { CloseCommands();", StringComparison.Ordinal)
            && commands.Contains("!IsWithin(target, CommandPanel)) CloseCommands();", StringComparison.Ordinal),
            "#10 焦点留在面板，Esc、快捷键或点击遮罩均关闭面板");
        Check(commands.Contains("Math.Max(titleHeight + 16", StringComparison.Ordinal),
            "#10 面板上沿避开系统非客户区");

        // ── #4/#11 壳层拖放不越权 ──
        Check(!shell.Contains("ShowToast(\"请拖入一个文件夹\")", StringComparison.Ordinal),
            "#4 壳层不再弹「请拖入一个文件夹」");
        Check(shell.Contains("if (args.Handled || !ShellOwnsDrop || !args.DataView.Contains(", StringComparison.Ordinal)
            && shell.Contains("private void OnShellDragOver", StringComparison.Ordinal),
            "#4/#11 壳层拖放处理尊重已处理标记与接管范围");
        Check(shell.Contains("private bool ShellOwnsDrop => CommandOverlay.Visibility != Visibility.Visible", StringComparison.Ordinal)
            && shell.Contains("ContentFrame.Content is Pages.HomePage;", StringComparison.Ordinal),
            "#4/#11 壳层当前仅为概览页接管目录投放");
        Check(shell.Contains("NavigateTo(\"sorter\", folder.Path)", StringComparison.Ordinal),
            "#4 概览页拖入文件夹仍正常载入素材整理");
        Check(StudioPages.Order.SequenceEqual(new[] { "home", "ingest", "sorter", "timeline", "lut", "watermark", "bosskey", "settings", "assetparser", "photolayout", "convert" })
            && StudioPages.Order[7] == "settings"
            && StudioPages.IsKnown("photolayout") && StudioPages.IsKnown("assetparser") && StudioPages.IsKnown("convert")
            && StudioPages.Title("watermark") == "批量水印" && StudioPages.Title("bosskey") == "老板键"
            && StudioPages.Title("photolayout") == "照片拼版" && StudioPages.Title("convert") == "格式转换",
            "命令面板保留 Alt+8 设置，覆盖全部 11 页（含格式转换、媒体解析与照片拼版）");
        var navButtons = XDocument.Parse(xaml).Descendants().Where(node => node.Name.LocalName == "ToggleButton");
        string[] NavTags(string click) => navButtons.Where(node => (string?)node.Attribute("Click") == click)
            .Select(node => (string?)node.Attribute("Tag") ?? "").ToArray();
        string[] expectedRail = { "home", "ingest", "sorter", "timeline", "lut", "watermark", "photolayout", "convert", "assetparser", "bosskey", "settings" };
        string[] expectedTop = { "home", "ingest", "sorter", "timeline", "lut", "watermark", "photolayout", "convert", "assetparser", "bosskey" };
        Check(NavTags("OnRailClick").SequenceEqual(expectedRail)
            && NavTags("OnTopNavClick").SequenceEqual(expectedTop), "侧栏和顶栏各自保留既有入口并加入格式转换与媒体解析");
        Check(!xaml.Contains("BreadcrumbGroup", StringComparison.Ordinal)
            && !xaml.Contains("BreadcrumbText", StringComparison.Ordinal)
            && !shell.Contains("BreadcrumbText", StringComparison.Ordinal)
            && xaml.Contains("x:Name=\"BrandCapsule\"", StringComparison.Ordinal),
            "顶栏已去掉页名药丸，全页面统一仅保留 MediaTools 品牌药丸");
        int topNavCanvasStart = xaml.IndexOf("x:Name=\"TopNavCanvas\"", StringComparison.Ordinal);
        int topNavCanvasEnd = topNavCanvasStart > 0 ? xaml.IndexOf("</Canvas>", topNavCanvasStart, StringComparison.Ordinal) : -1;
        string topNavCanvasBlock = topNavCanvasStart > 0 && topNavCanvasEnd > topNavCanvasStart
            ? xaml[topNavCanvasStart..topNavCanvasEnd]
            : string.Empty;
        Check(xaml.Contains("x:Name=\"TopNavActivePill\"", StringComparison.Ordinal)
            && xaml.Contains("x:Name=\"TopNavCanvas\"", StringComparison.Ordinal)
            && xaml.Contains("x:Name=\"TopNavCapsuleOutline\"", StringComparison.Ordinal)
            && xaml.Contains("x:Name=\"CenterNavCapsule\"", StringComparison.Ordinal)
            && xaml.Contains("IsHitTestVisible=\"False\" />", StringComparison.Ordinal)
            && xaml.Contains("x:Name=\"TopNavGrid\" Grid.Column=\"1\" Canvas.ZIndex=\"21\"", StringComparison.Ordinal)
            && !string.IsNullOrEmpty(topNavCanvasBlock)
            && !topNavCanvasBlock.Contains("TextLineBounds=\"Tight\"", StringComparison.Ordinal)
            && visuals.Contains("TopNavDockLayout", StringComparison.Ordinal)
            && visuals.Contains("capsuleVisual.Clip = null;", StringComparison.Ordinal)
            && !visuals.Contains("CreateGeometricClip", StringComparison.Ordinal)
            && visuals.Contains("HitTestStable(hitFrom, dest, _topNavHoveredIndex, canvasX)", StringComparison.Ordinal)
            && visuals.Contains("_topNavHitFrom = move ? from : null;", StringComparison.Ordinal)
            && visuals.Contains("if (from is not null && previousOpacity <= 0)", StringComparison.Ordinal)
            && visuals.Contains("var spring = StudioInteractionMotion.Selection;", StringComparison.Ordinal)
            && visuals.Contains("spring.Move(geometry, \"Offset\", offset);", StringComparison.Ordinal)
            && visuals.Contains("StudioInteractionMotion.LabelRevealStart", StringComparison.Ordinal)
            && visuals.Contains("StudioInteractionMotion.LabelRevealEnd", StringComparison.Ordinal)
            && !visuals.Contains("OnTopNavMotionFrame", StringComparison.Ordinal)
            && visuals.Contains("button.IsHitTestVisible = false;", StringComparison.Ordinal)
            && visuals.Contains("ElementCompositionPreview.SetIsTranslationEnabled(button, true);", StringComparison.Ordinal),
            "顶部坞保留无裁切交互层，按切换前布局稳住当前悬停项，切换与侧栏共用合成器弹簧并延后显字");
        Check(visuals.Contains("StudioMotion.AnimatePressMotion(pressHost, StudioInteractionMotion.ButtonScale, pressed,", StringComparison.Ordinal)
            && visuals.Contains("StudioMotion.Brush(button, \"StudioTopBarCapsulePressedOverlayBrush\")", StringComparison.Ordinal)
            && visuals.Contains("StudioInteractionMotion.FadeForeground(labelText,", StringComparison.Ordinal),
            "顶栏点击反馈与侧栏一致：按压底色、共享按压回弹与文字渐变");
        Check(visuals.Contains("CornerRadius radius = ButtonCornerRadius(button);", StringComparison.Ordinal)
            && visuals.Contains("clip.TopLeftRadius = Corner(radius.TopLeft);", StringComparison.Ordinal)
            && visuals.Contains("shadowVisual.Clip = clip;", StringComparison.Ordinal),
            "按压底块按按钮 CornerRadius 同形裁切");
        string interaction = Source(root, @"winui\src\MediaTools.WinUI\StudioInteractionMotion.cs");
        Check(interaction.Contains("SpringProfile Selection = new(.80f, TimeSpan.FromMilliseconds(68))", StringComparison.Ordinal)
            && interaction.Contains("SpringProfile ButtonRelease = new(.72f, TimeSpan.FromMilliseconds(58))", StringComparison.Ordinal)
            && interaction.Contains("ButtonPress = TimeSpan.FromMilliseconds(26)", StringComparison.Ordinal)
            && interaction.Contains("FromMilliseconds(63 + 10.5 * distance)", StringComparison.Ordinal)
            && interaction.Contains("PageSlide = TimeSpan.FromMilliseconds(92)", StringComparison.Ordinal)
            && !visuals.Contains("PressPeriodMs = 24f", StringComparison.Ordinal)
            && visuals.Contains("PressPeriodMs => (float)StudioInteractionMotion.ButtonPress.TotalMilliseconds", StringComparison.Ordinal)
            && visuals.Contains("ClearButtonShadow(button);", StringComparison.Ordinal)
            && visuals.Contains("shadowVisual.Opacity = 0;", StringComparison.Ordinal)
            && !visuals.Contains("shadow.Opacity = pressed ? .12f : .28f;", StringComparison.Ordinal),
            "127 动效基准减半、壳层按压跟共享层同一套参数，按压阴影抬手即清");
        Check(commands.Contains("args.Key <= VirtualKey.Number9", StringComparison.Ordinal)
            && commands.Contains("VirtualKey.Number0", StringComparison.Ordinal)
            && commands.Contains("(VirtualKey)189", StringComparison.Ordinal)
            && xaml.Contains("Alt + 1 ~ 9 / 0 / -", StringComparison.Ordinal)
            && shell.Contains("ContentFrame.Content is Pages.HomePage;", StringComparison.Ordinal),
            "Alt+1~9/0/- 覆盖十一页直达，壳层拖放范围对准当前首页判定");
        var home = XDocument.Load(Path.Combine(root, @"winui\src\MediaTools.WinUI\Pages\HomePage.xaml"));
        var entries = home.Descendants().Where(node => (string?)node.Attribute("Tag") == "watermark").ToList();
        Check(entries.Count == 2 && entries.All(node => (string?)node.Attribute("Click") == "OnNavigate")
            && entries.Any(node => (string?)node.Attribute("Drop") == "OnWatermarkDrop"), "概览流程与卡片可进入水印，卡片支持拖放");

        // ── #3 老板键守护进程 ──
        Check(!protocol.Contains("await stream.ReadExactlyAsync", StringComparison.Ordinal),
            "#3 不再用 ReadExactlyAsync 把取消伪装成 EOF");
        Check(protocol.Contains("ReadExactAsync", StringComparison.Ordinal)
            && protocol.Contains("throw new EndOfStreamException", StringComparison.Ordinal),
            "#3 取消与对端关闭分开处理");
        Check(agent.Contains("catch (EndOfStreamException)", StringComparison.Ordinal)
            && agent.Contains("catch (OperationCanceledException)", StringComparison.Ordinal),
            "#3 握手异常不再冒到 catch-all 变成退出码 1");
        Check(agent.Contains("BossKeyAgentExitException.HandshakeTimeoutExitCode", StringComparison.Ordinal),
            "#3 握手超时有独立退出码 3");
        Check(agent.Contains("RegisterScheduledTask(handoffDirectory)", StringComparison.Ordinal)
            && launch.Contains("/RL", StringComparison.Ordinal) && launch.Contains("HIGHEST", StringComparison.Ordinal),
            "#3 提权后自动按最高权限注册计划任务");
        int agentBudget = SecondsNear(agent, "HelloBudget");
        int controllerBudget = SecondsNear(controller, "HandshakeBudget");
        Check(agentBudget >= 30 && controllerBudget > agentBudget,
            $"#3 握手预算对齐：守护 {agentBudget}s < 控制器 {controllerBudget}s");
        Check(controller.Contains("ResolveAgentPath()", StringComparison.Ordinal)
            && controller.Contains("\"bosskey-agent\", \"MediaTools.BossKeyAgent.exe\"", StringComparison.Ordinal)
            && controller.Contains("缺少bosskey-agent", StringComparison.Ordinal),
            "#3 守护进程定位有多重兜底且保留可诊断文案");

        // ── 运行日志三条失败 ──
        Check(!app.Contains("new AccessibilitySettings()", StringComparison.Ordinal)
            && !visuals.Contains("new global::Windows.UI.ViewManagement.AccessibilitySettings()", StringComparison.Ordinal),
            "日志 高对比度不再在无窗口期创建/订阅 WinRT 事件源");
        Check(accessibility.Contains("SystemParametersInfo", StringComparison.Ordinal)
            && accessibility.Contains("SpiGetHighContrast", StringComparison.Ordinal),
            "日志 高对比度改用 Win32 SPI + UI 线程轮询");
        int activateAt = app.IndexOf("App.Activate", StringComparison.Ordinal);
        int trayAt = app.IndexOf("App.TrayApplicationIcon", StringComparison.Ordinal);
        Check(activateAt > 0 && trayAt > activateAt, "日志 托盘创建移到主窗 Activate 之后");
        Check(app.Contains("primary.Activated += (_, _) => ActivatePrimaryWindow();", StringComparison.Ordinal)
            && app.Contains("AllowSetForegroundWindow(primary.ProcessId);", StringComparison.Ordinal)
            && app.Contains("window.ShowFromTray();", StringComparison.Ordinal)
            && shell.Contains("SetForegroundWindow(handle);", StringComparison.Ordinal),
            "再次启动经单实例转发复用托盘恢复并置前主窗口");
        Check(titleBar.Contains("HandleCloseRequest();", StringComparison.Ordinal)
            && !titleBar.Contains("Close();", StringComparison.Ordinal)
            && shell.ReplaceLineEndings("\n").Contains("args.Cancel = true;\n        HandleCloseRequest();", StringComparison.Ordinal)
            && tray.Contains("LeftClickCommand = showCommand,", StringComparison.Ordinal),
            "自定义关闭钮复用关窗进托盘策略，单击托盘图标恢复窗口");
        foreach (bool start in new[] { false, true })
        foreach (bool available in new[] { false, true })
        {
            var startup = new MediaTools.Core.Settings.StartupOptions { StartMinimized = start };
            Check(MediaTools.WinUI.Settings.ShellBehavior.StartHidden(startup, available, new[] { "MediaTools.WinUI.exe", "--startup" }) == (start && available),
                "开机自启按设置最小化到托盘");
            Check(!MediaTools.WinUI.Settings.ShellBehavior.StartHidden(startup, available, new[] { "MediaTools.WinUI.exe" })
                && !MediaTools.WinUI.Settings.ShellBehavior.StartHidden(startup, available, new[] { "MediaTools.WinUI.exe", "--minimized" }),
                "手动启动一律显示主界面");
        }
        Check(Source(root, @"winui\src\MediaTools.WinUI\Settings\StartupRegistration.cs").Contains("ShellBehavior.AutoStartArgument", StringComparison.Ordinal)
            && Source(root, @"winui\src\MediaTools.WinUI\Pages\SettingsPage.xaml").Contains("Text=\"开机自启后最小化到托盘\"", StringComparison.Ordinal),
            "自启计划任务写入自启参数，设置项标明仅开机自启生效");
        Check(tray.Contains("ExtractAssociatedIcon", StringComparison.Ordinal)
            && tray.Contains("if (!File.Exists(path)) continue;", StringComparison.Ordinal),
            "日志 托盘图标多重兜底，不再依赖固定 .ico");
        string fixedTrayId = "36676754-123C-4A4A-B0B0-3A8BEE33E66B";
        Check(!tray.Contains(fixedTrayId, StringComparison.Ordinal)
            && tray.Contains("TrayRegistrationId.FromExecutable", StringComparison.Ordinal),
            "托盘注册标识由当前程序路径生成，不在不同安装路径间冲突");
        string trayPath = Path.GetFullPath(Path.Combine(root, "MediaTools.WinUI.exe")).ToUpperInvariant();
        byte[] trayHash = SHA256.HashData(Encoding.UTF8.GetBytes(trayPath));
        byte[] secondTrayHash = SHA256.HashData(Encoding.UTF8.GetBytes(trayPath));
        trayHash[6] = (byte)((trayHash[6] & 0x0F) | 0x80);
        trayHash[8] = (byte)((trayHash[8] & 0x3F) | 0x80);
        secondTrayHash[6] = (byte)((secondTrayHash[6] & 0x0F) | 0x80);
        secondTrayHash[8] = (byte)((secondTrayHash[8] & 0x3F) | 0x80);
        Guid trayId = new Guid(trayHash.AsSpan(0, 16));
        Check(trayId == TrayRegistrationId.FromExecutable(Path.Combine(root, "MediaTools.WinUI.exe")),
            "产品托盘标识与 SHA256 路径算法一致");
        Check(trayId == new Guid(secondTrayHash.AsSpan(0, 16)), "同一托盘程序路径重复计算获得稳定标识");
        byte[] liteHash = SHA256.HashData(Encoding.UTF8.GetBytes(Path.Combine(Path.GetDirectoryName(trayPath)!, "lite", "MediaTools.WinUI.exe").ToUpperInvariant()));
        liteHash[6] = (byte)((liteHash[6] & 0x0F) | 0x80);
        liteHash[8] = (byte)((liteHash[8] & 0x3F) | 0x80);
        Check(trayId != new Guid(liteHash.AsSpan(0, 16)), "独立轻量包路径获得独立托盘标识");
        Check(!settings.Contains("UseShellExecute = true", StringComparison.Ordinal)
            && settings.Contains("explorer.exe", StringComparison.Ordinal)
            && settings.Contains("throw new FileNotFoundException", StringComparison.Ordinal),
            "日志 打开目录改用 explorer.exe 且路径不存在时给准确提示");
        XDocument bossKeyPage = XDocument.Load(Path.Combine(root, @"winui\src\MediaTools.WinUI\Pages\BossKeyPage.xaml"));
        XNamespace xamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";
        string bossKeyCode = Source(root, @"winui\src\MediaTools.WinUI\Pages\BossKeyPage.xaml.cs");
        Check(bossKeyCode.Contains("OnWindowPickerItemClick", StringComparison.Ordinal)
            && !bossKeyCode.Contains("WindowPickerList.SelectedItems", StringComparison.Ordinal)
            && !bossKeyCode.Contains("OnWindowPickerSelectionChanged", StringComparison.Ordinal),
            "老板键选择器点击原地更新勾选，不再回写 SelectedItems");
        foreach (string name in new[] { "PresetNameBox", "SavePresetButton", "RenamePresetButton", "DeletePresetButton" })
        {
            XElement? control = bossKeyPage.Root!.DescendantsAndSelf()
                .SingleOrDefault(element => (string?)element.Attribute(xamlNamespace + "Name") == name);
            Check(control is not null && !control.Ancestors().Any(ancestor =>
                    string.Equals((string?)ancestor.Attribute("Visibility"), "Collapsed", StringComparison.Ordinal)),
                "老板键场景管理入口保持可见：" + name);
        }
        string sorterPage = Source(root, @"winui\src\MediaTools.WinUI\Pages\SorterPage.xaml");
        string ingestMarkup = Source(root, @"winui\src\MediaTools.WinUI\Pages\IngestPage.xaml");
        string ingestCode = Source(root, @"winui\src\MediaTools.WinUI\Pages\IngestPage.xaml.cs");
        Check(ingestMarkup.Contains("OnMetricsSizeChanged") && ingestCode.Contains("Grid.SetRow(TransferDetails, wrap ? 1 : 0)"), "窄屏收卡体量换行");
        Check(ingestCode.IndexOf("_lastBatchElapsedSeconds = _copyClock.Elapsed", StringComparison.Ordinal) < ingestCode.IndexOf("private void EndOperation", StringComparison.Ordinal)
            && ingestCode.Contains("_lastCopyPeakMbps = _peakSpeedMbps") && ingestCode.Contains("Math.Max(avgMbps, _lastCopyPeakMbps)"), "校验和整理不覆盖拷贝性能快照");
        string sorterCode = Source(root, @"winui\src\MediaTools.WinUI\Pages\SorterPage.xaml.cs");
        int dropHandlerStart = sorterCode.IndexOf("private async void OnPageDrop", StringComparison.Ordinal);
        int dropHandlerEnd = dropHandlerStart < 0 ? -1 : sorterCode.IndexOf("private void OnPageDragLeave", dropHandlerStart, StringComparison.Ordinal);
        string dropHandler = dropHandlerEnd > dropHandlerStart ? sorterCode[dropHandlerStart..dropHandlerEnd] : string.Empty;
        int busyGuardAt = dropHandler.IndexOf("if (IsLocked)", StringComparison.Ordinal);
        int payloadCheckAt = dropHandler.IndexOf("if (!args.DataView.Contains(StandardDataFormats.StorageItems))", StringComparison.Ordinal);
        string busyDropBranch = busyGuardAt >= 0 && payloadCheckAt > busyGuardAt
            ? dropHandler[busyGuardAt..payloadCheckAt] : string.Empty;
        Check(busyGuardAt >= 0 && payloadCheckAt > busyGuardAt
            && busyDropBranch.Contains("AppLog.Info(\"素材整理\", \"拖放已拒绝：整理页正忙，等待当前操作完成\")", StringComparison.Ordinal)
            && busyDropBranch.Contains("ShowPageError(\"正在处理中\", \"整理页正在忙，暂时无法载入；请等待当前操作完成后再拖入素材。\")", StringComparison.Ordinal)
            && busyDropBranch.Contains("return;", StringComparison.Ordinal),
            "忙时拖放在载入前记录日志、显示内联提示并拒绝处理");
        Check(sorterCode.Contains("bool accepted = !IsLocked && args.DataView.Contains(StandardDataFormats.StorageItems);", StringComparison.Ordinal)
            && sorterCode.Contains("args.AcceptedOperation = accepted ? DataPackageOperation.Copy : DataPackageOperation.None;", StringComparison.Ordinal)
            && sorterCode.Contains("args.DragUIOverride.Caption = \"整理页正忙，请稍后再拖入素材\";", StringComparison.Ordinal),
            "忙时拖动预览提示原因且仍拒绝载入");
        Check(sorterCode.Contains("FileCountSortOption.IsEnabled = _viewMode == 1") && sorterCode.Contains("GroupSortBox.SelectedIndex == 1) GroupSortBox.SelectedIndex = 0"), "按文件数仅用于分组视图，平铺时重置");
        Check(sorterCode.Contains("candidate.Sorter.GroupMode = GroupSelector.SelectedIndex")
            && sorterCode.Contains("SavePageOptions(candidate, modeChanged: true)")
            && sorterCode.Contains("if (modeChanged) ShowState(SorterViewState.Waiting)"), "切换分组时重置统计与预览");
        Check(sorterPage.Contains("SizeChanged=\"OnFilterHeaderSizeChanged\"") && sorterCode.Contains("Grid.SetRow(FilterActions, stack ? 1 : 0)")
            && sorterCode.Contains("Grid.SetColumnSpan(FilterButtons, stack ? 2 : 1)"), "窄面板筛选占整行，排序视图移到下一行");
        foreach (string name in new[] { "SamplesSelector", "FixRotationPanel", "DeleteOriginalsToggle" })
            Check(!sorterPage.Contains($"x:Name=\"{name}\"", StringComparison.Ordinal), "整理页不显示废弃控件：" + name);
        string sorterSupport = Source(root, @"winui\src\MediaTools.WinUI\Pages\SorterPageSupport.cs");
        Check(!sorterSupport.Contains("options.AccurateSamples", StringComparison.Ordinal),
            "扫描签名不依赖未接入的抽帧设置");
        int migrateStart = sorterCode.IndexOf("private void TryMigrateSorterRoot", StringComparison.Ordinal);
        int migrateEnd = migrateStart < 0 ? -1 : sorterCode.IndexOf("private bool SelectRoot", migrateStart, StringComparison.Ordinal);
        string migrateBody = migrateEnd > migrateStart ? sorterCode[migrateStart..migrateEnd] : string.Empty;
        int busySkipAt = migrateBody.IndexOf("if (IsBusy || _tasks.IsMutating) return;", StringComparison.Ordinal);
        int missingRootAt = migrateBody.IndexOf("if (!Directory.Exists(root)) return;", StringComparison.Ordinal);
        int migrateCallAt = migrateBody.IndexOf("SorterStateMigration.TryMigrate(root)", StringComparison.Ordinal);
        int markAt = migrateBody.IndexOf("_migratedRoot = root;", StringComparison.Ordinal);
        Check(busySkipAt >= 0 && missingRootAt > busySkipAt && migrateCallAt > missingRootAt && markAt > migrateCallAt,
            "D1 迁移在忙碌或根目录不可用时不打标，成功调用后才记录已尝试");
        Check(sorterCode.Contains("RefreshOptions();\n            TryMigrateSorterRoot(_root);", StringComparison.Ordinal)
            || sorterCode.Contains("RefreshOptions();\r\n            TryMigrateSorterRoot(_root);", StringComparison.Ordinal),
            "D1 整理任务结束后补一次迁移");
        string parserCode = Source(root, @"winui\src\MediaTools.WinUI\Pages\AssetParserPage.xaml.cs");
        Check(parserCode.Contains("await OpenSavedTextFileAsync(path)", StringComparison.Ordinal)
            && parserCode.Contains("Launcher.LaunchFileAsync(file)", StringComparison.Ordinal),
            "保存文案成功后打开该文件");
        string timelineStudio = Source(root, @"winui\src\MediaTools.WinUI\Pages\TimelinePage.Studio.cs");
        Check(timelineStudio.Contains("TimelinePageSupport.FormatRulerTime(elapsed, duration)", StringComparison.Ordinal)
            && timelineStudio.Contains("TimelinePageSupport.FormatRulerTime(posSpan, duration)", StringComparison.Ordinal)
            && !timelineStudio.Contains("duration < 10 ? @\"mm\\:ss\\.fff\"", StringComparison.Ordinal),
            "B2 预览标尺长短片都走带毫秒的时间格式");
        string bossKeyUiCheck = Source(root, @"winui\tools\verify_bosskey_ui_v2.py");
        Check(bossKeyUiCheck.Contains("PresetManagementBorder", StringComparison.Ordinal)
            && bossKeyUiCheck.Contains("SavePresetButton", StringComparison.Ordinal)
            && bossKeyUiCheck.Contains("RenamePresetButton", StringComparison.Ordinal)
            && bossKeyUiCheck.Contains("DeletePresetButton", StringComparison.Ordinal),
            "老板键接线检查覆盖场景管理控件");
    }

    private static void TopNavDockMotionChecks()
    {
        var specs = new[]
        {
            new TopNavDockItemSpec(40, 26),
            new TopNavDockItemSpec(40, 39),
            new TopNavDockItemSpec(40, 52),
            new TopNavDockItemSpec(40, 65),
            new TopNavDockItemSpec(50, 39, LabelGap: 6, ExpandedExtraPadding: 4)
        };
        var dock = new TopNavDockLayout(specs, spacing: 2);
        Check(Math.Abs(dock.CollapsedTotalWidth - (40 * 4 + 50 + 2 * 4)) < 0.01, "顶部图标坞常态总宽准确");
        Check(Math.Abs(dock.MaxInnerWidth - Math.Ceiling(dock.CollapsedTotalWidth + specs[3].ExpandedDelta)) < 0.01,
            "顶部图标坞容器按最大展开项预留固定宽度");
        Check(Math.Abs(dock.MaxCapsuleWidth - Math.Ceiling(dock.MaxInnerWidth + TopNavDockLayout.CapsuleHorizontalPadding)) < 0.01,
            "毛玻璃外框总宽包含左右对称留白，绝不裁切两侧");

        // 1) 选中第 0 项且无悬停：选中页常驻展开，其余收起，ActivePill 覆盖第 0 项
        TopNavDockTargetState activeHome = dock.ComputeTarget(activeIndex: 0, hoveredIndex: -1);
        Check(activeHome.ExpandedIndex == 0
            && Math.Abs(activeHome.ItemWidths[0] - specs[0].ExpandedWidth) < 0.01
            && activeHome.LabelOpacities[0] == 1d
            && activeHome.LabelClipRightInsets[0] == 0d
            && activeHome.ItemWidths[3] == 40d
            && activeHome.LabelOpacities[3] == 0d
            && activeHome.ActivePillOpacity == 1d
            && Math.Abs(activeHome.ActivePillX - activeHome.ItemOffsets[0]) < 0.01
            && Math.Abs(activeHome.ActivePillWidth - activeHome.ItemWidths[0]) < 0.01
            && activeHome.HoverPillOpacity == 0d,
            "选中页常驻展开图标+名称，其余图标收起，ActivePill 精确贴合选中项");

        // 2) 选中第 0 项同时悬停第 3 项：第 3 项展开预览 + HoverPill 显形，第 0 项收起但仍保留 ActivePill 高亮
        TopNavDockTargetState hoverTimeline = dock.ComputeTarget(activeIndex: 0, hoveredIndex: 3);
        Check(hoverTimeline.ExpandedIndex == 3
            && Math.Abs(hoverTimeline.ItemWidths[3] - specs[3].ExpandedWidth) < 0.01
            && hoverTimeline.LabelOpacities[3] == 1d
            && hoverTimeline.ItemWidths[0] == 40d
            && hoverTimeline.LabelOpacities[0] == 0d
            && hoverTimeline.ActivePillOpacity == 1d
            && Math.Abs(hoverTimeline.ActivePillX - hoverTimeline.ItemOffsets[0]) < 0.01
            && Math.Abs(hoverTimeline.ActivePillWidth - 40d) < 0.01
            && hoverTimeline.HoverPillOpacity == 1d
            && Math.Abs(hoverTimeline.HoverPillX - hoverTimeline.ItemOffsets[3]) < 0.01
            && Math.Abs(hoverTimeline.HoverPillWidth - hoverTimeline.ItemWidths[3]) < 0.01,
            "悬停其他图标时预览展开该项并显示 HoverPill，原选中页仍保留 ActivePill 指示");

        TopNavDockTargetState midway = TopNavDockTargetState.Interpolate(activeHome, hoverTimeline, .5d);
        Check(midway.LabelOpacities[0] == .5d && midway.LabelOpacities[3] == .5d
            && Math.Abs(midway.ItemWidths[3] - (activeHome.ItemWidths[3] + hoverTimeline.ItemWidths[3]) / 2d) < .01d
            && dock.HitTestCanvasX(midway, midway.ItemOffsets[3] + midway.ItemWidths[3] / 2d) == 3,
            "坞切换中保持实际宽度、展开权重与命中位置同步");
        var continued = TopNavDockTargetState.Interpolate(midway, activeHome, 0d);
        Check(continued.ItemOffsets.SequenceEqual(midway.ItemOffsets) && continued.ItemWidths.SequenceEqual(midway.ItemWidths)
            && continued.LabelOpacities.SequenceEqual(midway.LabelOpacities), "连续切换沿用当前姿态");

        // 时间线为当前页时，指针落在「分离 LUT」旧右缘：终点布局会误判到「批量水印」，稳定命中必须仍留在 LUT。
        var tenSpecs = new[]
        {
            new TopNavDockItemSpec(40, 28),
            new TopNavDockItemSpec(40, 39),
            new TopNavDockItemSpec(40, 52),
            new TopNavDockItemSpec(40, 65),
            new TopNavDockItemSpec(40, 56),
            new TopNavDockItemSpec(40, 52),
            new TopNavDockItemSpec(40, 52),
            new TopNavDockItemSpec(40, 52),
            new TopNavDockItemSpec(40, 52),
            new TopNavDockItemSpec(50, 39)
        };
        var tenDock = new TopNavDockLayout(tenSpecs, spacing: 2);
        TopNavDockTargetState timelineIdle = tenDock.ComputeTarget(activeIndex: 3, hoveredIndex: -1);
        TopNavDockTargetState lutHover = tenDock.ComputeTarget(activeIndex: 3, hoveredIndex: 4);
        double lutIdleRight = timelineIdle.ItemOffsets[4] + timelineIdle.ItemWidths[4] - 0.5d;
        Check(tenDock.HitTestCanvasX(timelineIdle, lutIdleRight) == 4
            && tenDock.HitTestCanvasX(lutHover, lutIdleRight) == 5
            && tenDock.HitTestStable(timelineIdle, lutHover, hoveredIndex: 4, lutIdleRight) == 4,
            "分离 LUT 旧右缘在终点布局会落到下一项，稳定命中保持当前悬停项，避免阴影右移或被清掉");
        Check(tenDock.HitTestStable(timelineIdle, lutHover, hoveredIndex: 4, lutHover.ItemOffsets[5] + lutHover.ItemWidths[5] * 0.5d) == 5,
            "指针真正移入下一项终点范围后，稳定命中才切换到下一项");
        Check(tenDock.HitTestStable(null, lutHover, hoveredIndex: 4, lutIdleRight) == 5,
            "弹簧结束后改回终点布局命中，避免悬停粘在旧项上");

        // 3) 鼠标移开恢复选中态
        TopNavDockTargetState restored = dock.ComputeTarget(activeIndex: 0, hoveredIndex: -1);
        Check(restored.ExpandedIndex == 0 && Math.Abs(restored.ItemWidths[0] - specs[0].ExpandedWidth) < 0.01
            && restored.HoverPillOpacity == 0d, "鼠标移开后准确恢复当前选中页常驻展开态");

        // 4) 设置页等非坞页无悬停时全收起，无 ActivePill
        TopNavDockTargetState settingsIdle = dock.ComputeTarget(activeIndex: -1, hoveredIndex: -1);
        Check(settingsIdle.ExpandedIndex == -1
            && settingsIdle.ActivePillOpacity == 0d
            && settingsIdle.HoverPillOpacity == 0d
            && settingsIdle.LabelOpacities.All(o => o == 0d),
            "非图标坞页面无悬停时全部图标收起且胶囊平滑居中收缩");

        // 5) 穷举所有 (active, hovered) 组合：验证零重叠、严格等距、左右绝不越界被裁切，且静止坐标命中稳定
        Check(Math.Abs(dock.HostWidth - (dock.MaxCapsuleWidth + TopNavDockLayout.HostSafetyMargin * 2d)) < 0.01,
            "前景宿主层包含两侧 8px 安全边距，描边与圆角永不削边");
        for (int a = -1; a < specs.Length; a++)
        {
            for (int h = -1; h < specs.Length; h++)
            {
                TopNavDockTargetState st = dock.ComputeTarget(a, h);
                Check(st.ItemOffsets[0] >= -0.001
                    && st.ItemOffsets[^1] + st.ItemWidths[^1] <= st.MaxInnerWidth + 0.001
                    && st.CapsuleLeft >= -0.001
                    && st.CapsuleLeft + st.CapsuleWidth <= st.MaxCapsuleWidth + 0.001
                    && st.CapsuleScaleX > 0.2 && st.CapsuleScaleX <= 1.001,
                    $"状态({a},{h})左右边界与背景缩放均在容器内零裁切");
                for (int i = 0; i < specs.Length; i++)
                {
                    double centerX = st.ItemOffsets[i] + st.ItemWidths[i] * 0.5d;
                    Check(dock.HitTestCanvasX(st, centerX) == i, $"状态({a},{h})中心点精确命中第 {i} 项");
                }
                for (int i = 0; i < specs.Length - 1; i++)
                {
                    double gap = st.ItemOffsets[i + 1] - (st.ItemOffsets[i] + st.ItemWidths[i]);
                    Check(Math.Abs(gap - 2d) < 0.001, $"状态({a},{h})第 {i} 与 {i + 1} 项间距精确 2px");
                    double midGap = st.ItemOffsets[i] + st.ItemWidths[i] + 1d;
                    int gapHit = dock.HitTestCanvasX(st, midGap);
                    Check(gapHit == i || gapHit == i + 1, $"状态({a},{h})2px 缝隙无死区抖动（命中 {gapHit}）");
                }
                Check(dock.HitTestCanvasX(st, st.ItemOffsets[0] - 10d) == -1
                    && dock.HitTestCanvasX(st, st.ItemOffsets[^1] + st.ItemWidths[^1] + 10d) == -1,
                    $"状态({a},{h})越出胶囊两侧返回 -1");
            }
        }
    }

    private static void UiFontAndInstallerChecks(string directory, string? rootHint)
    {
        // 最近可用字重匹配（确定性、对称性、边界）
        var exact = UiFontCatalog.ResolveNearestWeight(600, new[] { 300, 400, 600, 700 });
        Check(exact.ExactMatch && exact.ResolvedWeight == 600, "字重精确命中 600");
        var single = UiFontCatalog.ResolveNearestWeight(700, new[] { 400 });
        Check(!single.ExactMatch && single.ResolvedWeight == 400, "单字重字体 700 回退到 400");
        var yahei = new[] { 700, 290, 400, 400 };
        Check(UiFontCatalog.ResolveNearestWeight(300, yahei).ResolvedWeight == 290, "YaHei 300 最近为 290");
        Check(UiFontCatalog.ResolveNearestWeight(400, yahei).ResolvedWeight == 400, "YaHei 400 精确命中");
        Check(UiFontCatalog.ResolveNearestWeight(500, yahei).ResolvedWeight == 400, "YaHei 500 最近为 400");
        Check(UiFontCatalog.ResolveNearestWeight(600, yahei).ResolvedWeight == 700, "YaHei 600 最近为 700");
        Check(UiFontCatalog.ResolveNearestWeight(400, new[] { 300, 500 }).ResolvedWeight == 300, "等距且 <500 取较细");
        Check(UiFontCatalog.ResolveNearestWeight(500, new[] { 400, 600 }).ResolvedWeight == 600, "等距且 >=500 取较粗");
        Check(UiFontCatalog.ResolveNearestWeight(600, Array.Empty<int>()).ExactMatch
            && UiFontCatalog.ResolveNearestWeight(600, Array.Empty<int>()).ResolvedWeight == 600, "空字重集合原样回退");
        Check(UiFontCatalog.BuildWeightMap(new[] { 400, 700 })[600].ResolvedWeight == 700, "字重映射表 600→700");
        Check(UiFontCatalog.BuildFontFamilyFallback("", "text") == UiFontCatalog.DefaultTextFamily, "空字体使用系统默认回退");
        Check(UiFontCatalog.BuildFontFamilyFallback("KaiTi", "text") == "KaiTi, Segoe UI, Microsoft YaHei UI", "自定义字体附带系统兜底");
        Check(UiFontCatalog.BuildFontFamilyFallback("KaiTi", "canvas") == "KaiTi", "Win2D 画布直接使用字体族名");
        Check(UiFontCatalog.NormalizeFontFamily("  KaiTi  ") == "KaiTi", "字体名去除首尾空白");
        Check(UiFontCatalog.NormalizeFontFamily("Bad\nFont") == string.Empty, "拒绝控制字符字体名");
        var summary = UiFontCatalog.FormatWeightSummary(new UiFontOption("KaiTi", "楷体 (KaiTi)", new[] { 400 }));
        Check(summary.Contains("400", StringComparison.Ordinal) && summary.Contains("半粗600→400", StringComparison.Ordinal), "字重摘要如实显示映射");

        var relaunch = UiFontCatalog.ResolveRelaunchArgs(new[] { "MediaTools.WinUI.exe", "--startup", "--minimized", "--unelevated-relaunch", "--studio-test-root=C:\\tmp\\t" });
        Check(relaunch.SequenceEqual(new[] { "--studio-test-root=C:\\tmp\\t", "--no-start-hidden" }), "重启参数保留隔离路径并移除自动最小化");

        // 实机 Windows DirectWrite 系统字体枚举
        if (OperatingSystem.IsWindows())
        {
            var systemFonts = UiFontCatalog.EnumerateSystemFonts();
            Check(systemFonts.Count > 5, $"DirectWrite 枚举到系统字体 {systemFonts.Count} 项");
            Check(systemFonts.All(f => f.FamilyName.Length > 0 && f.Weights.Length > 0 && f.Weights.All(w => w >= 100 && w <= 900)),
                "系统字体均含合法非空字重");
        }

        // UiFontFamily 持久化与旧 JSON 兼容
        string fontDir = Directory.CreateDirectory(Path.Combine(directory, "font-settings")).FullName;
        var fontStore = new JsonSettingsStore(fontDir);
        File.WriteAllText(fontStore.FilePath, "{\"Version\":1,\"ThemeMode\":\"Light\"}");
        var legacyFont = fontStore.Load();
        Check(legacyFont.UiFontFamily == string.Empty, "旧配置缺少 UiFontFamily 时默认系统字体");
        var fontService = new SettingsService(fontStore);
        var updated = fontService.Snapshot;
        updated.UiFontFamily = "  Microsoft YaHei UI  ";
        fontService.Save(updated);
        var reloaded = new SettingsService(fontStore).Snapshot;
        Check(reloaded.UiFontFamily == "Microsoft YaHei UI", "界面字体保存后重读一致且已规范化");

        // 源码静态契约
        string root = RepositoryRoot(rootHint);
        string settingsXaml = Source(root, @"winui\src\MediaTools.WinUI\Pages\SettingsPage.xaml");
        string settingsCode = Source(root, @"winui\src\MediaTools.WinUI\Pages\SettingsPage.xaml.cs");
        string appCode = Source(root, @"winui\src\MediaTools.WinUI\App.xaml.cs");
        string tokens = Source(root, @"winui\src\MediaTools.WinUI\Themes\StudioTokens.xaml");
        string launcher = Source(root, @"tools\StudioLauncher.cs");
        string mainCode = Source(root, @"winui\src\MediaTools.WinUI\MainWindow.xaml.cs");
        Check(settingsXaml.Contains("SettingsUiFontComboBox", StringComparison.Ordinal)
            && settingsXaml.Contains("FontFamily=\"{Binding PreviewFontFamily}\"", StringComparison.Ordinal)
            && settingsXaml.Contains("SettingsVersionBadge", StringComparison.Ordinal)
            && settingsXaml.Contains("SettingsBuildTimeText", StringComparison.Ordinal)
            && settingsCode.Contains("HeaderTimeText.Text", StringComparison.Ordinal), "设置页包含逐项字体预览、版本徽标与可见时间");
        Check(settingsCode.Contains("\"确认重启\"", StringComparison.Ordinal)
            && settingsCode.Contains("\"稍后重启\"", StringComparison.Ordinal)
            && settingsCode.Contains("StudioPrimaryButtonStyle", StringComparison.Ordinal)
            && settingsCode.Contains("immediate: true", StringComparison.Ordinal)
            && settingsCode.Contains("RequestRestartAsync()", StringComparison.Ordinal)
            && settingsCode.Contains("MediaTools {dialogVersion} · {dialogStamp}", StringComparison.Ordinal), "设置页选字体后同步保存并弹含版本时间的确认/稍后重启框");
        Check(appCode.IndexOf("UiFontRuntime.ApplyStartupFont", StringComparison.Ordinal) > 0
            && appCode.IndexOf("UiFontRuntime.ApplyStartupFont", StringComparison.Ordinal) < appCode.IndexOf("new MainWindow()", StringComparison.Ordinal),
            "启动时在创建 MainWindow 前应用字体");
        Check(mainCode.Contains("Task<bool> RequestRestartAsync()", StringComparison.Ordinal)
            && mainCode.Contains("--wait-relaunch", StringComparison.Ordinal), "主窗支持安全等待父进程退出的重启交接");
        Check(launcher.Contains("--wait-relaunch", StringComparison.Ordinal)
            && !launcher.Contains("Process.GetProcessesByName(\"MediaTools.WinUI\")", StringComparison.Ordinal),
            "启动器支持 --wait-relaunch 并交由 WinUI 单实例转发唤醒");
        Check(tokens.Contains("StudioMonoFontFamily", StringComparison.Ordinal)
            && !tokens.Contains("x:Key=\"SymbolThemeFontFamily\"", StringComparison.Ordinal), "未覆盖图标字体且保留等宽字体");
    }


    private static int SecondsNear(string source, string field)
    {
        int start = source.IndexOf(field, StringComparison.Ordinal);
        if (start < 0) throw new Exception("源码缺少 " + field);
        var match = System.Text.RegularExpressions.Regex.Match(source.Substring(start),
            @"TimeSpan\.FromSeconds\((\d+)\)");
        if (!match.Success) throw new Exception(field + " 不是 FromSeconds(常量)");
        return int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string Source(string root, string relative)
    {
        string path = Path.Combine(root, relative);
        if (!File.Exists(path)) throw new Exception("缺少生产源码：" + path);
        return File.ReadAllText(path);
    }

    private static string RepositoryRoot(string? hint)
    {
        var starts = new List<string>();
        if (!string.IsNullOrWhiteSpace(hint)) starts.Add(hint!);
        starts.Add(AppContext.BaseDirectory);
        starts.Add(Directory.GetCurrentDirectory());
        foreach (string start in starts)
        {
            DirectoryInfo? directory;
            try { directory = new DirectoryInfo(Path.GetFullPath(start)); }
            catch (Exception error) when (error is ArgumentException or PathTooLongException or NotSupportedException) { continue; }
            for (int depth = 0; depth < 12 && directory is not null; depth++, directory = directory.Parent)
                if (File.Exists(Path.Combine(directory.FullName, "winui", "src", "MediaTools.WinUI", "MainWindow.Visuals.cs")))
                    return directory.FullName;
        }
        throw new Exception("找不到仓库根（需含 winui/src/MediaTools.WinUI/MainWindow.Visuals.cs）；可用第二个参数显式指定。");
    }

    /// <summary>主题字典里取指定键的颜色；只接受 #AARRGGBB 八位，半透明底色会直接越过 Check。</summary>
    private static Color ThemeColor(string xamlText, string themeKey, string resourceKey)
    {
        int start = xamlText.IndexOf("<ResourceDictionary x:Key=\"" + themeKey + "\"", StringComparison.Ordinal);
        if (start < 0) throw new Exception("缺少主题字典 " + themeKey);
        int end = xamlText.IndexOf("</ResourceDictionary>", start, StringComparison.Ordinal);
        if (end < 0) throw new Exception("主题字典 " + themeKey + " 未闭合");
        string block = xamlText[start..end];
        var match = System.Text.RegularExpressions.Regex.Match(block,
            "<SolidColorBrush x:Key=\"" + resourceKey + "\" Color=\"#([0-9A-Fa-f]{8})\"");
        if (!match.Success) throw new Exception($"{themeKey} 缺少八位不透明 {resourceKey}");
        string hex = match.Groups[1].Value;
        return Color.FromArgb(Convert.ToByte(hex[..2], 16), Convert.ToByte(hex[2..4], 16),
            Convert.ToByte(hex[4..6], 16), Convert.ToByte(hex[6..8], 16));
    }

    /// <summary>与 MainWindow.Visuals.cs 里 StudioSurfaceTone 同口径的 Rec.709 亮度（0–255）。</summary>
    private static double Brightness(Color color) => 0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B;
}

namespace Windows.UI
{
    public readonly record struct Color(byte A, byte R, byte G, byte B)
    {
        public static Color FromArgb(byte a, byte r, byte g, byte b) => new(a, r, g, b);
    }
}
namespace Windows.UI.ViewManagement
{
    public enum UIColorType { Accent, AccentLight1, AccentLight2, AccentLight3, AccentDark1, AccentDark2, AccentDark3 }
    public sealed class UISettings
    {
        public static Color Accent;
        public Color GetColorValue(UIColorType type) => Accent;
    }
}
namespace Microsoft.UI
{
    public static class Colors
    {
        public static Color Black => Color.FromArgb(255, 0, 0, 0);
        public static Color White => Color.FromArgb(255, 255, 255, 255);
    }
}
namespace Microsoft.UI.Xaml
{
    public sealed class ResourceDictionary : Dictionary<string, object>
    {
        public List<ResourceDictionary> MergedDictionaries { get; } = new();
        public Dictionary<string, object> ThemeDictionaries { get; } = new();
    }
}
namespace Microsoft.UI.Xaml.Media
{
    public sealed class SolidColorBrush
    {
        public Color Color { get; set; }
        public double Opacity { get; set; } = 1;
        public SolidColorBrush(Color color) => Color = color;
    }
}
