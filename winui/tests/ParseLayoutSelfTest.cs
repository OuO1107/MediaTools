#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using MediaTools.Services.AssetParser;
using MediaTools.WinUI.Pages;

public static class ParseLayoutSelfTest
{
    private static int _checks;

    public static int Main(string[] args)
    {
        try
        {
            string repoRoot = args.Length > 0 ? Path.GetFullPath(args[0]) : FindRepoRoot();
            TestAspectRatios();
            TestDefaultAndExtremeAspectRatios();
            TestWrapLayout();
            TestResultGroupDimensionsState();
            TestAutoDownloadMultiSelectFiltering();
            TestUniformHistoryGridLayout();
            TestXamlAndCodeBehindInvariants(repoRoot);
            Console.WriteLine($"PASS ParseLayoutSelfTest: {_checks} assertions; {DateTimeOffset.Now:o}");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("FAIL ParseLayoutSelfTest: " + error);
            return 1;
        }
    }

    private static void TestAspectRatios()
    {
        var portrait916 = AssetParserCardLayout.ComputeForDimensions(1080, 1920);
        Check(!portrait916.UsedDefaultAspect, "9:16 使用实测比例");
        Check(portrait916.CoverHeight > portrait916.CoverWidth, "9:16 封面为竖版");
        Check(Math.Abs((portrait916.CoverWidth / portrait916.CoverHeight) - (9d / 16d)) < 0.01d,
            $"9:16 封面比例误差 < 1%：{portrait916.CoverWidth}x{portrait916.CoverHeight}");
        Check(portrait916.CardWidth >= AssetParserCardLayout.MinCardWidth && portrait916.CardWidth <= AssetParserCardLayout.MaxCardWidth,
            $"9:16 卡片宽度在紧凑范围：{portrait916.CardWidth}");

        var portrait34 = AssetParserCardLayout.ComputeForDimensions(900, 1200);
        Check(portrait34.CoverHeight > portrait34.CoverWidth, "3:4 封面为竖版");
        Check(Math.Abs((portrait34.CoverWidth / portrait34.CoverHeight) - 0.75d) < 0.01d,
            $"3:4 封面比例误差 < 1%：{portrait34.CoverWidth}x{portrait34.CoverHeight}");

        var square = AssetParserCardLayout.ComputeForDimensions(1080, 1080);
        Check(!square.UsedDefaultAspect, "1:1 使用实测比例");
        Check(Math.Abs(square.CoverWidth - square.CoverHeight) < 0.01d,
            $"1:1 封面为方版：{square.CoverWidth}x{square.CoverHeight}");

        var landscape43 = AssetParserCardLayout.ComputeForDimensions(1600, 1200);
        Check(landscape43.CoverWidth > landscape43.CoverHeight, "4:3 封面为横版");
        Check(Math.Abs((landscape43.CoverWidth / landscape43.CoverHeight) - (4d / 3d)) < 0.01d,
            $"4:3 封面比例误差 < 1%：{landscape43.CoverWidth}x{landscape43.CoverHeight}");

        var landscape169 = AssetParserCardLayout.ComputeForDimensions(1920, 1080);
        Check(landscape169.CoverWidth > landscape169.CoverHeight, "16:9 封面为横版");
        Check(Math.Abs((landscape169.CoverWidth / landscape169.CoverHeight) - (16d / 9d)) < 0.01d,
            $"16:9 封面比例误差 < 1%：{landscape169.CoverWidth}x{landscape169.CoverHeight}");

        var ultraWide219 = AssetParserCardLayout.ComputeForDimensions(2520, 1080);
        Check(ultraWide219.CoverWidth > ultraWide219.CoverHeight, "21:9 封面为横版");
        Check(Math.Abs((ultraWide219.CoverWidth / ultraWide219.CoverHeight) - (21d / 9d)) < 0.02d,
            $"21:9 封面比例误差 < 2%：{ultraWide219.CoverWidth}x{ultraWide219.CoverHeight}");

        Check(portrait916.CardWidth < square.CardWidth && square.CardWidth < landscape169.CardWidth,
            $"竖卡 < 方卡 < 横卡宽度递增：{portrait916.CardWidth} < {square.CardWidth} < {landscape169.CardWidth}");
        Check(portrait916.CoverHeight > square.CoverHeight && square.CoverHeight > landscape169.CoverHeight,
            $"竖卡 > 方卡 > 横卡封面高度递减：{portrait916.CoverHeight} > {square.CoverHeight} > {landscape169.CoverHeight}");
    }

    private static void TestDefaultAndExtremeAspectRatios()
    {
        var unknown = AssetParserCardLayout.Compute(null);
        Check(unknown.UsedDefaultAspect, "空比例回退默认");
        Check(Math.Abs(unknown.CoverWidth - unknown.CoverHeight) < 0.01d, "默认比例为 1:1 方版避免偏向横版");

        var zero = AssetParserCardLayout.ComputeForDimensions(0, 1080);
        Check(zero.UsedDefaultAspect && Math.Abs(zero.CardWidth - unknown.CardWidth) < 0.01d, "宽度 0 回退默认");

        var negative = AssetParserCardLayout.ComputeForDimensions(1080, -1);
        Check(negative.UsedDefaultAspect && Math.Abs(negative.CoverHeight - unknown.CoverHeight) < 0.01d, "负数尺寸回退默认");

        var nan = AssetParserCardLayout.Compute(double.NaN);
        var inf = AssetParserCardLayout.Compute(double.PositiveInfinity);
        Check(nan.UsedDefaultAspect && inf.UsedDefaultAspect, "NaN / Infinity 回退默认");

        var extremeTall = AssetParserCardLayout.ComputeForDimensions(1000, 4000);
        Check(!extremeTall.UsedDefaultAspect, "超长竖图标记为已测量");
        Check(extremeTall.CardWidth == AssetParserCardLayout.MinCardWidth, "超长竖图宽度钳制到下限");
        Check(extremeTall.CoverHeight == AssetParserCardLayout.MaxCoverHeight, "超长竖图封面高度钳制到上限（靠 Uniform 完整显示）");

        var extremeWide = AssetParserCardLayout.ComputeForDimensions(5000, 1000);
        Check(!extremeWide.UsedDefaultAspect, "超宽横图标记为已测量");
        Check(extremeWide.CardWidth == AssetParserCardLayout.MaxCardWidth, "超宽横图宽度钳制到上限");
        Check(extremeWide.CoverHeight == AssetParserCardLayout.MinCoverHeight, "超宽横图封面高度钳制到下限（靠 Uniform 完整显示）");
    }

    private static void TestWrapLayout()
    {
        // 2 项混合（竖版 9:16 + 横版 16:9），1184px 宽下紧凑同行、顶对齐、不占满整屏
        var twoMixed = AssetParserCardLayout.LayoutWrap(new[] { (200d, 454d), (274d, 274d) }, 1184d, 10d);
        Check(twoMixed.Slots.Count == 2, "2 项输出 2 个槽位");
        Check(twoMixed.Slots[0] == new ParserWrapRect(0d, 0d, 200d, 454d), "第 1 项靠左上角");
        Check(twoMixed.Slots[1] == new ParserWrapRect(210d, 0d, 274d, 274d), "第 2 项紧邻右侧且顶对齐");
        Check(Math.Abs(twoMixed.TotalWidth - 484d) < 0.01d, $"2 项总宽紧凑：{twoMixed.TotalWidth}");
        Check(Math.Abs(twoMixed.TotalHeight - 454d) < 0.01d, $"2 项总高贴合最高卡：{twoMixed.TotalHeight}");

        // 5 张 16:9 横卡在 1184px 下：4 张第一行（1126px），第 5 张自动换行
        var fiveLandscape = AssetParserCardLayout.LayoutWrap(
            new[] { (274d, 274d), (274d, 274d), (274d, 274d), (274d, 274d), (274d, 274d) }, 1184d, 10d);
        Check(fiveLandscape.Slots[3].Y == 0d, "第 4 张横卡仍在第一行");
        Check(fiveLandscape.Slots[4].X == 0d && Math.Abs(fiveLandscape.Slots[4].Y - 284d) < 0.01d, "第 5 张横卡换行到第二行");
        Check(Math.Abs(fiveLandscape.TotalHeight - 558d) < 0.01d, $"2 行横卡总高紧凑：{fiveLandscape.TotalHeight}");

        // 超窄窗口钳制，不发生负值或越界
        var narrow = AssetParserCardLayout.LayoutWrap(new[] { (296d, 249d), (200d, 454d) }, 180d, 10d);
        Check(narrow.Slots[0].Width == 180d && narrow.Slots[1].Width == 180d, "超窄容器钳制卡片宽度至可用宽");
        Check(narrow.Slots[1].Y == 259d, "超窄容器自动单列换行");

        // 空集合与无限宽
        var empty = AssetParserCardLayout.LayoutWrap(Array.Empty<(double, double)>(), 800d, 10d);
        Check(empty.Slots.Count == 0 && empty.TotalWidth == 0d && empty.TotalHeight == 0d, "空集合尺寸为 0");
    }

    private static void TestResultGroupDimensionsState()
    {
        var v1080 = new ParserMediaItem
        {
            GroupKey = "videos:1",
            Name = "竖版视频",
            Type = "视频",
            Quality = "1080p",
            Url = "https://media.example.invalid/v1080.mp4",
            ThumbnailUrl = "https://media.example.invalid/cover-a.jpg"
        };
        var v720 = new ParserMediaItem
        {
            GroupKey = "videos:1",
            Name = "竖版视频",
            Type = "视频",
            Quality = "720p",
            Url = "https://media.example.invalid/v720.mp4",
            ThumbnailUrl = "https://media.example.invalid/cover-b.jpg"
        };
        var group = new ParserResultGroup("entry-1", new[] { v1080, v720 }, v1080, "竖版视频");
        var changedProps = new List<string>();
        group.PropertyChanged += (_, args) => { if (args.PropertyName is not null) changedProps.Add(args.PropertyName); };

        Check(!group.HasMeasuredCoverAspect && group.CardWidth == 186d && group.CoverHeight == 168d, "初始未测量时使用 1:1 默认尺寸");

        group.UpdateThumbnailDimensions(v1080.ThumbnailUrl, 1080, 1920);
        Check(group.HasMeasuredCoverAspect && group.CardWidth == 180d && group.CoverHeight == 176d, "测量 9:16 封面后切换为竖卡尺寸");
        Check(changedProps.Contains(nameof(ParserResultGroup.CardWidth)) && changedProps.Contains(nameof(ParserResultGroup.CoverHeight)),
            "测量后触发 CardWidth/CoverHeight 属性变更通知");

        // 同 URL 重入不丢失已测量比例
        group.ResetThumbnailDimensionsIfUrlChanged(v1080.ThumbnailUrl);
        Check(group.HasMeasuredCoverAspect && group.CoverHeight == 176d, "同封面 URL 不重置比例");

        // 切换清晰度时组级 ThumbnailUrl 仍解析为首个有效封面，因此保留已测量比例不跳动
        changedProps.Clear();
        group.SelectedVariant = v720;
        Check(group.ThumbnailUrl == v1080.ThumbnailUrl && group.HasMeasuredCoverAspect && group.CoverHeight == 176d,
            "切换清晰度但组级封面 URL 未变时保留已测量比例");

        // 解析后的封面 URL 发生变化时自动重置为默认
        group.ResetThumbnailDimensionsIfUrlChanged("https://media.example.invalid/cover-b.jpg");
        Check(!group.HasMeasuredCoverAspect && group.CardWidth == 186d && group.CoverHeight == 168d,
            "封面 URL 变化后重置比例为 1:1 默认");

        // 失败/空尺寸清理回退默认
        group.UpdateThumbnailDimensions(v720.ThumbnailUrl, 1920, 1080);
        Check(group.HasMeasuredCoverAspect && group.CardWidth == 242d && group.CoverHeight == 126d, "测量 16:9 封面后切换为横卡尺寸");
        group.ClearThumbnailDimensions();
        Check(!group.HasMeasuredCoverAspect && group.CardWidth == 186d && group.CoverHeight == 168d, "ClearThumbnailDimensions 回退 1:1 默认");
    }

    private static void TestAutoDownloadMultiSelectFiltering()
    {
        var entry = new ParserHistoryEntry
        {
            Id = "auto-multi-1",
            Title = "全类型素材",
            Text = "这是一段示例文案",
            MediaItems = new List<ParserMediaItem>
            {
                new() { GroupKey = "videos:0", Type = "视频", Quality = "1080p", Url = "https://media.example.invalid/v1080.mp4" },
                new() { GroupKey = "videos:0", Type = "视频", Quality = "720p", Url = "https://media.example.invalid/v720.mp4" },
                new() { GroupKey = "images:0", Type = "图片", Quality = "原图", Url = "https://media.example.invalid/p1.jpg" },
                new() { GroupKey = "audios:0", Type = "音频", Quality = "320k", Url = "https://media.example.invalid/a1.mp3" }
            }
        };
        List<ParserResultGroup> groups = AssetParserQueueCoordinator.BuildResultGroups(entry);

        var onlyAudioAndText = new ParserAppOptions { AutoDownloadAudio = true, AutoDownloadVideo = false, AutoDownloadImage = false, AutoDownloadText = true };
        ParserMediaItem[] selected1 = AssetParserQueueCoordinator.SelectAutoDownloadItems(groups, onlyAudioAndText);
        Check(selected1.Length == 1 && selected1[0].Type == "音频" && AssetParserQueueCoordinator.ShouldAutoSaveText(entry, onlyAudioAndText),
            "仅勾选音频+文案时只自动下载音频并保存文案");

        var onlyVideoAndImage = new ParserAppOptions { AutoDownloadAudio = false, AutoDownloadVideo = true, AutoDownloadImage = true, AutoDownloadText = false };
        ParserMediaItem[] selected2 = AssetParserQueueCoordinator.SelectAutoDownloadItems(groups, onlyVideoAndImage);
        Check(selected2.Length == 2 && selected2[0].Quality == "1080p" && selected2[1].Type == "图片" && !AssetParserQueueCoordinator.ShouldAutoSaveText(entry, onlyVideoAndImage),
            "勾选视频+图片时自动下最高画质视频与图片、不保存文案");

        var noneChecked = new ParserAppOptions { AutoDownloadAudio = false, AutoDownloadVideo = false, AutoDownloadImage = false, AutoDownloadText = false };
        ParserMediaItem[] selected3 = AssetParserQueueCoordinator.SelectAutoDownloadItems(groups, noneChecked);
        Check(selected3.Length == 0 && !AssetParserQueueCoordinator.ShouldAutoSaveText(entry, noneChecked),
            "四项全不勾时不触发任何自动下载");
    }

    private static void TestUniformHistoryGridLayout()
    {
        var wide = UniformHistoryGridLayout.Compute(5, 1140d);
        Check(wide.Columns == 3 && wide.CardHeight == 118d
            && Math.Abs(wide.SlotWidth - Math.Floor((1140d - 20d) / 3d)) < 0.01
            && Math.Abs(wide.TotalHeight - (118d * 2 + 10d)) < 0.01,
            "宽屏历史网格等宽 3 列、统一 118px 卡高");

        var medium = UniformHistoryGridLayout.Compute(3, 720d);
        Check(medium.Columns == 2 && Math.Abs(medium.SlotWidth - 355d) < 0.01
            && Math.Abs(medium.TotalHeight - (118d * 2 + 10d)) < 0.01,
            "中屏历史网格等宽 2 列、统一 118px 卡高");

        var narrow = UniformHistoryGridLayout.Compute(2, 460d);
        Check(narrow.Columns == 1 && Math.Abs(narrow.SlotWidth - 460d) < 0.01
            && Math.Abs(narrow.TotalHeight - (118d * 2 + 10d)) < 0.01,
            "窄屏历史网格单列等宽铺满、统一 118px 卡高");
    }

    private static void TestXamlAndCodeBehindInvariants(string repoRoot)
    {
        string xaml = File.ReadAllText(Path.Combine(repoRoot, "winui/src/MediaTools.WinUI/Pages/AssetParserPage.xaml"));
        string cs = File.ReadAllText(Path.Combine(repoRoot, "winui/src/MediaTools.WinUI/Pages/AssetParserPage.xaml.cs"));
        string mainWindow = File.ReadAllText(Path.Combine(repoRoot, "winui/src/MediaTools.WinUI/MainWindow.xaml.cs"));
        string settingsXaml = File.ReadAllText(Path.Combine(repoRoot, "winui/src/MediaTools.WinUI/Pages/SettingsPage.xaml"));
        string props = File.ReadAllText(Path.Combine(repoRoot, "winui/Directory.Build.props"));

        Check(props.Contains("<VersionPrefix>1.0.132</VersionPrefix>", StringComparison.Ordinal), "版本号已递增至 1.0.132");
        Check(!xaml.Contains("Height=\"116\"", StringComparison.Ordinal), "已移除写死横版封面高度 116");
        Check(!xaml.Contains("UniformToFill", StringComparison.Ordinal), "已移除裁切封面的 UniformToFill");
        Check(xaml.Contains("Stretch=\"Uniform\"", StringComparison.Ordinal), "封面图片使用 Stretch=Uniform 完整显示不裁切");
        Check(xaml.Contains("Width=\"{Binding CardWidth}\"", StringComparison.Ordinal), "卡片宽度绑定 CardWidth");
        Check(xaml.Contains("Height=\"{Binding CoverHeight}\"", StringComparison.Ordinal), "封面高度绑定 CoverHeight");
        Check(xaml.Contains("ParserResultWrapPanel", StringComparison.Ordinal), "使用顶对齐流式面板 ParserResultWrapPanel");
        Check(xaml.Contains("ResultsScrollViewer", StringComparison.Ordinal), "外层使用 ResultsScrollViewer 承载多行滚动");
        Check(!xaml.Contains("ItemsWrapGrid", StringComparison.Ordinal), "已移除锁死统一格高的 ItemsWrapGrid");
        Check(!cs.Contains("CurrentResultPanel.VerticalAlignment = VerticalAlignment.Stretch", StringComparison.Ordinal), "有结果时容器不再撑满整屏");
        Check(cs.Contains("UpdateThumbnailDimensions(group.ThumbnailUrl, bitmap.PixelWidth, bitmap.PixelHeight)", StringComparison.Ordinal),
            "ImageOpened 时读取实测 PixelWidth/PixelHeight 更新卡片尺寸");
        Check(xaml.Contains("AutomationId=\"ParserMediaSelect\"", StringComparison.Ordinal)
            && xaml.Contains("AutomationId=\"ParserMediaQuality\"", StringComparison.Ordinal)
            && xaml.Contains("AutomationId=\"ParserMediaCopyLink\"", StringComparison.Ordinal)
            && xaml.Contains("AutomationId=\"ParserMediaDownload\"", StringComparison.Ordinal),
            "选择框、清晰度下拉、复制链接、下载此项按钮完整保留");
        Check(xaml.Contains("AutomationId=\"ParserSourceParseVideo\"", StringComparison.Ordinal)
            && xaml.Contains("AutomationId=\"ParserSourceFlyparse\"", StringComparison.Ordinal)
            && cs.Contains("ParseVideoCliClient", StringComparison.Ordinal),
            "解析页保留 parse-video / flyparse 显式解析源选择与本地引擎调用");
        Check(xaml.Contains("AutomationId=\"ParserAutoAudio\"", StringComparison.Ordinal)
            && xaml.Contains("AutomationId=\"ParserAutoVideo\"", StringComparison.Ordinal)
            && xaml.Contains("AutomationId=\"ParserAutoImage\"", StringComparison.Ordinal)
            && xaml.Contains("AutomationId=\"ParserAutoText\"", StringComparison.Ordinal),
            "自动模式包含音频/视频/图片/文案四项多选");
        Check(!xaml.Contains("HistoryDrawer", StringComparison.Ordinal)
            && !xaml.Contains("HistoryToggleButton", StringComparison.Ordinal)
            && !xaml.Contains("ParserHistoryItemTemplate", StringComparison.Ordinal)
            && !cs.Contains("HistoryDrawer", StringComparison.Ordinal),
            "已彻底移除重复的右上角历史记录抽屉与按钮，仅保留底部解析历史");
        int inlineHistoryAt = xaml.IndexOf("x:Name=\"InlineHistoryScroll\"", StringComparison.Ordinal);
        string inlineHistorySection = inlineHistoryAt > 0 ? xaml[inlineHistoryAt..] : string.Empty;
        Check(xaml.Contains("x:Name=\"InlineHistoryCard\"", StringComparison.Ordinal)
            && inlineHistoryAt > 0
            && inlineHistorySection.Contains("VerticalContentAlignment=\"Top\"", StringComparison.Ordinal)
            && inlineHistorySection.Contains("x:Name=\"InlineHistoryList\"", StringComparison.Ordinal)
            && inlineHistorySection.Contains("VerticalAlignment=\"Top\"", StringComparison.Ordinal)
            && xaml.Contains("ParserInlineHistoryItemTemplate", StringComparison.Ordinal)
            && xaml.Contains("UniformHistoryGridPanel", StringComparison.Ordinal)
            && xaml.Contains("Height=\"118\"", StringComparison.Ordinal),
            "解析页底部空区嵌入顶对齐等宽等高内滚动解析历史控件并带统一卡片模板（标题下无宽空带）");
        int resultTemplateAt = xaml.IndexOf("ParserResultCardTemplate", StringComparison.Ordinal);
        string historyTemplates = resultTemplateAt > 0 ? xaml[..resultTemplateAt] : xaml;
        Check(!historyTemplates.Contains("StudioGhostButtonStyle", StringComparison.Ordinal)
            && historyTemplates.Contains("StudioCompactButtonStyle", StringComparison.Ordinal)
            && historyTemplates.Contains("StudioCompactDangerButtonStyle", StringComparison.Ordinal)
            && historyTemplates.Contains("MaxLines=\"2\"", StringComparison.Ordinal)
            && historyTemplates.Contains("VerticalAlignment=\"Bottom\"", StringComparison.Ordinal),
            "历史条目采用统一标准按钮、两行标题截断与按钮底对齐");
        Check(!cs.Contains("InputConfigCard.Visibility = Visibility.Collapsed", StringComparison.Ordinal)
            && cs.Contains("InputConfigCard.Visibility = Visibility.Visible", StringComparison.Ordinal),
            "解析输入区常驻：出结果后不收起 InputConfigCard，可在顶部继续粘贴解析下一条");
        string historyTemplateSection = historyTemplates;
        Check(historyTemplateSection.Contains("<ColumnDefinition Width=\"84\" />", StringComparison.Ordinal)
            && historyTemplateSection.Contains("Width=\"84\"", StringComparison.Ordinal)
            && historyTemplateSection.Contains("Height=\"96\"", StringComparison.Ordinal)
            && !historyTemplateSection.Contains("{Binding InlineThumbWidth}", StringComparison.Ordinal)
            && !historyTemplateSection.Contains("{Binding InlineThumbHeight}", StringComparison.Ordinal)
            && historyTemplateSection.Contains("HorizontalAlignment=\"Center\"", StringComparison.Ordinal),
            "解析历史卡封面列固定 84px、封面居中且 Uniform 不裁切，各卡文字与按钮左边缘对齐");
        Check(settingsXaml.Contains("SettingsParserThumbCacheStatus", StringComparison.Ordinal)
            && settingsXaml.Contains("SettingsClearParserThumbCache", StringComparison.Ordinal),
            "设置页提供解析历史缩略图缓存大小查看与一键清理按钮");
        Check(cs.Contains("await OpenSavedTextFileAsync(path)", StringComparison.Ordinal)
            && cs.Contains("Launcher.LaunchFileAsync(file)", StringComparison.Ordinal)
            && cs.Contains("OpenContainingFolder(path)", StringComparison.Ordinal),
            "保存文案成功后打开该文件，失败时回落到资源管理器定位");
        Check(cs.Contains("空结果时中间区域显示空态提示", StringComparison.Ordinal)
            && cs.Contains("空结果时结果列表不占位", StringComparison.Ordinal)
            && cs.Contains("结果只在中间区域，历史在右侧", StringComparison.Ordinal)
            && !cs.Contains("Check(_hasVisibleResults && ResultsScrollViewer.Visibility == Visibility.Visible, \"结果区处于可见态\")", StringComparison.Ordinal),
            "解析布局专项同时覆盖空结果与有结果，不再把 results=0 当成定位失败");
        Check(mainWindow.Contains("FindWindowW(\"Shell_TrayWnd\", null)", StringComparison.Ordinal)
            && mainWindow.Contains("BLOCKED_ENVIRONMENT:", StringComparison.Ordinal)
            && mainWindow.Contains("真机复核点：在带 Explorer 的交互桌面启动同一构建", StringComparison.Ordinal),
            "隔离桌面无 Shell_TrayWnd 时托盘 TryCreate 失败归类为环境不适用并写明真机复核点");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "winui/MediaTools.WinUI.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("未能定位仓库根目录。");
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException("断言失败：" + name);
        _checks++;
    }
}
