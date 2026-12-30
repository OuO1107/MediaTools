#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using MediaTools.Modules.Resolve;
using MediaTools.Services.Gpu;
using MediaTools.Services.Resolve;
using MediaTools.WinUI.Pages;

namespace MediaTools.Tests;

/// <summary>
/// 时间线返工自测：#7（加密草稿预览自动解密）、#12（分辨率 0×0 根治）、
/// #4（subdraft 子时间线发现 + 重复全盘扫描）的回归断言。
///
/// 夹具优先：不依赖本机装没装剪映也能跑。真样本那一段只在「本机有剪映解密组件 +
/// 草稿库里有加密草稿」时执行，否则打印 SKIP，绝不伪造结论。
/// </summary>
internal static class TimelineReworkSelfTest
{
    private static int _checks;

    private static void Check(bool value, string label)
    {
        if (!value) throw new InvalidOperationException("FAIL " + label);
        _checks++;
        Console.WriteLine("PASS " + label);
    }

    public static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        // 复用入口：`TimelineReworkSelfTest inspect <草稿根目录>`
        // 对真实草稿库做一次只读巡检，打印每条时间线的标题/分辨率/片段数与两次扫描耗时，
        // 既能当验收取证，也能验证「重复全盘扫描」是否真的被缓存住。
        if (args.Length >= 2 && args[0] == "inspect") return Inspect(Path.GetFullPath(args[1]));

        // 隔离时 TEMP 可以独立于 TestRoot，读写夹具必须放在同一个受保护的根目录内。
        string testRoot = MediaTools.Core.AppPaths.TestRoot;
        string evidence = args.Length > 0
            ? Path.GetFullPath(args[0])
            : Path.Combine(testRoot.Length > 0 ? testRoot : Path.GetTempPath(), "MediaTools-TimelineReworkSelfTest-" + Guid.NewGuid().ToString("N"));
        if (testRoot.Length > 0)
        {
            Directory.CreateDirectory(testRoot);
            if (!Path.TrimEndingDirectorySeparator(evidence).Equals(testRoot, StringComparison.OrdinalIgnoreCase)
                && !MediaTools.Core.AppPaths.IsPathWithinTestRoot(evidence))
                throw new InvalidOperationException("隔离自测的证据目录必须在 TestRoot 内且不能包含链接。");
        }
        Directory.CreateDirectory(evidence);
        Console.WriteLine("证据目录：" + evidence);

        Check(TimelinePageSupport.RulerTime(4_004_000, 6, 6) == TimeSpan.FromMilliseconds(4004),
            "预览末刻度 4.004 秒不截成 4.003");
        TimeSpan exactLast = TimelinePageSupport.RulerTime(4_003_499, 6, 6);
        Check(exactLast == TimeSpan.FromTicks(4_003_499 * (TimeSpan.TicksPerMillisecond / 1000))
            && exactLast >= TimeSpan.FromTicks(4_003_499 * 10),
            "短片末刻度等于精确时长且不短于真实时长");
        Check(TimelinePageSupport.FormatRulerTime(TimeSpan.FromMilliseconds(4004), 4.004) == "00:04.004",
            "短片标尺标签保留毫秒");
        Check(TimelinePageSupport.FormatRulerTime(TimeSpan.FromMilliseconds(75432), 75.432) == "01:15.432",
            "长片标尺标签保留毫秒");
        Check(TimelinePageSupport.FormatRulerTime(TimeSpan.FromMilliseconds(3661004), 3661.004) == "01:01:01.004",
            "超一小时标尺标签保留毫秒");
        ConversionFeedbackChecks();
        GpuProbeDoesNotLoadRuntimeCheck();
        ResolutionChecks(evidence);
        bool plaintextOnly = Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_PLAINTEXT_ONLY") == "1";
        if (plaintextOnly)
            Console.WriteLine("SKIP EncryptedDraftChecks, DecryptWorkerTimeoutCheck, encrypted draft fixtures and live samples (MEDIATOOLS_TEST_PLAINTEXT_ONLY=1)");
        else
        {
            EncryptedDraftChecks(evidence);
            DecryptWorkerTimeoutCheck(evidence);
        }
        DiscoveryChecks(evidence);
        DraftInfoAndDetailParsingChecks(evidence);
        TimelineLocalCacheChecks(evidence);
        foreach (string marker in new[] { "subdraft", "Timelines" })
        {
            string library = Path.Combine(evidence, "三层-" + marker);
            string project = Path.Combine(library, "工程甲");
            string parent = Path.Combine(project, "subdraft", "A");
            string leaf = Path.Combine(parent, marker, "B");
            Directory.CreateDirectory(leaf);
            foreach (string folder in new[] { project, parent, leaf })
                File.WriteAllText(Path.Combine(folder, "draft_content.json"), "{\"tracks\":[]}");
            var projects = new DraftDiscoveryService().Scan(project, true);
            var fromLibrary = new DraftDiscoveryService().Scan(library, true);
            Check(fromLibrary.Count == 1 && fromLibrary[0].Drafts.Count == 3, $"从草稿总目录扫描三层 {marker} 保留孙时间线");
            Check(projects.Count == 1 && projects[0].Drafts.Count == 3, $"三层 {marker} 归入同一工程，实际 {projects.Count} 个工程");
            Check(projects[0].Drafts.Single(item => Path.GetDirectoryName(item.JsonPath) == leaf).ParentTimelinePath == parent,
                $"三层 {marker} 保留直接父级 A");
        }
        if (MediaTools.Core.AppPaths.IsTestIsolationEnabled)
        {
            Console.WriteLine("SKIP 隔离运行不发现本机组件、不访问真实草稿。改验明文限制与隔离转换边界。");
            IsolatedDraftChecks(evidence, plaintextOnly);
        }
        else if (!plaintextOnly)
        {
            RealDraftChecks(evidence);
            LegacyGateChecks(evidence);
            ConversionMessageChecks(evidence);
            ConversionDecryptBoundaryChecks(evidence);
        }
        WiringChecks();

        Console.WriteLine($"TimelineReworkSelfTest: {_checks} checks PASS at {DateTimeOffset.Now:yyyy-MM-ddTHH:mm:sszzz}");
        return 0;
    }

    /// <summary>
    /// 目标机器「只装了剪映 11.7/11.8、没有任何 ≤11.6 组件」时，预览必须给出
    /// 看得懂、能行动的原因（说清是剪映 11.7+ 的白名单拒绝外部进程，而不是草稿坏了）。
    /// 用 MEDIATOOLS_JIANYING_COMPONENTS 把候选目录收窄成单个新版组件来复现，
    /// 不去改动用户机器上的任何安装。
    /// </summary>
    private static void LegacyGateChecks(string evidence)
    {
        string? gated = Stage4DraftReader.AllComponents
            .FirstOrDefault(directory => DirectoryVersion(directory) is { } version
                && (version.Major > 11 || (version.Major == 11 && version.Minor >= 7)));
        if (gated is null) { Console.WriteLine("SKIP 本机没有 11.7+ 的剪映组件，无法复现白名单场景"); return; }
        string? sample = FindEncryptedDraft();
        if (sample is null) { Console.WriteLine("SKIP 本机没有加密草稿样本，无法复现白名单场景"); return; }

        string copy = Path.Combine(evidence, "只装新版组件", "sample_draft_content.json");
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.Copy(sample, copy, true);

        string? previous = Environment.GetEnvironmentVariable("MEDIATOOLS_JIANYING_COMPONENTS");
        try
        {
            Environment.SetEnvironmentVariable("MEDIATOOLS_JIANYING_COMPONENTS", gated);
            Stage4Timeline blocked = Stage4Timeline.Read(copy);
            Check(blocked.Error.Length > 0, "只装新版组件时预览明确失败而不是静默");
            Check(blocked.Error.Contains("11.7"), "错误说明点出剪映 11.7 起的变化");
            Check(blocked.Error.Contains("宿主进程白名单"), "错误说明点出宿主进程白名单这个原因");
            Check(blocked.Error.Contains("11.6"), "错误说明给出可执行的处置（装 11.6 或另存明文）");
            Check(blocked.Error.Contains("不是草稿坏了"), "错误说明明确排除「草稿坏了」的误判");
            Check(blocked.Error.Contains(Path.GetFileName(gated)), "错误说明列出了实际尝试过的组件版本");
            Check(blocked.Error.Contains("返回空结果"), "错误说明列出每个组件的具体结果");
            Check(!blocked.Error.Contains("Python 退出码"), "预览侧提示不再只有「Python 退出码」");
            Check(!blocked.Error.Contains("is an invalid start of a value"), "预览侧不再是 JSON 起始字节错误");
            Console.WriteLine($"只装新版组件时的预览提示：{blocked.Error}");

            var entry = new DraftEntry { JsonPath = copy, ProjectPath = Path.GetDirectoryName(copy)!, Title = "白名单样本" };
            HomeDraft card = HomePageSupport.ReadDraft(entry);
            Check(card.Detail.Contains("剪映拒绝外部解密"), "首页卡片给出「剪映拒绝外部解密」而不是「暂不可读」：" + card.Detail);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MEDIATOOLS_JIANYING_COMPONENTS", previous);
        }
    }

    private static void IsolatedDraftChecks(string evidence, bool plaintextOnly)
    {
        string dir = Path.Combine(evidence, "隔离读写");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "draft_content.json");
        string output = Path.Combine(MediaTools.Core.AppPaths.TestRoot, "TimelineOutput", Guid.NewGuid().ToString("N"));
        var service = new ResolveConversionService();
        var request = new ResolveConversionRequest { InputPath = path, OutputDirectory = output };
        if (!plaintextOnly)
        {
            File.WriteAllText(path, "encrypted-fixture");
            var log = new List<string>();
            var rejected = service.Convert(request, log: log.Add);
            Check(!rejected.Success && log.Any(line => line.Contains("不加载剪映组件")), "隔离转换不加载本机组件");
            Check(!Directory.Exists(output) && File.ReadAllText(path) == "encrypted-fixture", "隔离拒绝后没有发布且原件不变");
        }
        File.WriteAllText(path, """{"fps":25,"tracks":[null]}""");
        var stamp = File.GetLastWriteTimeUtc(path);
        var discovery = new DraftDiscoveryService();
        var draft = discovery.Scan(dir).Single().Drafts.Single();
        var before = Stage4Timeline.Read(path);
        Check(before.Error.Contains("轨道") && HomePageSupport.ReadDraft(draft).Detail.Contains("轨道"), "坏轨道只影响该草稿");
        File.WriteAllText(path, """{"fps":30,"tracks":[null]}""");
        File.SetLastWriteTimeUtc(path, stamp);
        draft = discovery.Scan(dir, true).Single().Drafts.Single();
        Check(before.Fps == 25 && Stage4DraftDisplay.Create(draft).Timeline.Fps == 30, "同长度同时间戳的显式重扫会重新读取");
        Check(!service.Convert(request).Success && !Directory.Exists(output), "无有效内容不发布空序列");
        File.WriteAllText(path, """{"tracks":[{"type":"video","segments":[{"target_timerange":{"duration":4004000}}]}]}""");
        var missing = Stage4DraftDisplay.Create(draft);
        Check(!missing.IsConvertible && missing.StatusBadgeText == "缺素材" && !service.Convert(request).Success,
            "仅有无素材视频片段的草稿不列为可转换");
        File.WriteAllText(path, """{"tracks":[{"type":"text","segments":[{"target_timerange":{"duration":4004000}}]}]}""");
        Check(Stage4DraftDisplay.Create(draft).IsConvertible, "纯标记草稿仍可转换");
        var first = service.Convert(request);
        Check(first.Success && File.Exists(first.SummaryPath) && File.Exists(first.Summary.Report)
            && File.Exists(first.Summary.FinalXml), "仅有可保留标记时仍可发布完整版本");
        var hashes = Directory.GetFiles(first.OutputDirectory).ToDictionary(f => f, f => System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f)));
        bool cancel = false;
        var cancelled = service.Convert(request, p => cancel = p.Percent == 90, isCancelled: () => cancel);
        Check(!cancelled.Success && cancelled.Message.Contains("已取消") && Directory.GetDirectories(output).Length == 1,
            "提交前取消不留下第二个版本或暂存");
        Check(hashes.All(pair => pair.Value.SequenceEqual(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(pair.Key)))),
            "同名取消后旧 XML、报告和摘要哈希不变");
        var second = service.Convert(request);
        Check(second.Success && second.OutputDirectory != first.OutputDirectory, "同名重试发布不同版本");
        SourceBoundaryChecks(dir, request, service);
        File.WriteAllText(request.InputPath, JsonSerializer.Serialize(new {
            fps = 25, materials = new { videos = new[] { new { id = "g", is_compound = true, draft_id = "child" } } },
            tracks = new[] { new { type = "video", segments = new[] { new { id = "嵌套镜头", material_id = "g",
                target_timerange = new { start = 0, duration = 1000000 } } } } }
        }));
        var compound = service.Convert(request);
        Check(compound.Success && File.ReadAllText(compound.Summary.Report).Contains("无法等效还原复合片段")
            && System.Xml.Linq.XDocument.Load(compound.Summary.FinalXml).Descendants("marker").Any(m => m.Value.Contains("复合片段")),
            "复合片段缺媒体时在报告和 XML 中说明无法还原");
        request.Timeline.IncludeMarkers = false;
        var empty = service.Convert(request);
        Check(!empty.Success && empty.Message.Contains("复合片段") && empty.Message.Contains("嵌套镜头"),
            "关闭标记后没有可发布内容仍提示复合片段");
    }

    private static void SourceBoundaryChecks(string dir, ResolveConversionRequest request, ResolveConversionService service)
    {
        // 空媒体专验探测失效时的草稿时长上限，不能从片段出点反推文件长度。
        string media = Path.Combine(dir, "限长.mp4");
        File.WriteAllBytes(media, Array.Empty<byte>());
        object Shot(string id, long start, long source) => new {
            id, material_id = "m", target_timerange = new { start, duration = 2002000 },
            source_timerange = new { start = source, duration = 2002000 }
        };
        void WriteShots(long lastSource) => File.WriteAllText(request.InputPath, JsonSerializer.Serialize(new {
            fps = 59.94, materials = new { videos = new[] { new { id = "m", path = media, duration = 4004000 } } },
            tracks = new[] { new { type = "video", segments = new[] { Shot("开场", 0, 0), Shot("末镜", 2002000, lastSource) } } }
        }));
        WriteShots(2002000);
        var valid = service.Convert(request);
        Check(valid.Success, "源出点恰好等于总帧数时允许发布");
        var xml = System.Xml.Linq.XDocument.Load(valid.Summary.FinalXml);
        var shots = xml.Descendants("clipitem").ToArray();
        Check(shots.Length == 2 && (long)xml.Root!.Element("sequence")!.Element("duration")! == 240, "两段目标保留完整 240 帧");
        for (int i = 0; i < shots.Length; i++)
        {
            var clip = shots[i];
            Check((long)clip.Element("start")! == i * 120 && (long)clip.Element("end")! == (i + 1) * 120
                && (long)clip.Element("in")! == i * 120 && (long)clip.Element("out")! == (i + 1) * 120
                && (long)clip.Element("file")!.Element("duration")! == 240, $"镜头 {i + 1} 的目标切点、源入出点和文件时长");
        }
        var before = Directory.GetFiles(valid.OutputDirectory).ToDictionary(f => f, File.ReadAllBytes);
        var versions = Directory.GetDirectories(request.OutputDirectory).OrderBy(x => x).ToArray();
        WriteShots(3003000);
        var rejected = service.Convert(request);
        Check(!rejected.Success && string.IsNullOrEmpty(rejected.SummaryPath) && rejected.Message.Contains("末镜")
            && rejected.Message.Contains("越界") && rejected.Message.Contains("300") && rejected.Message.Contains("240"),
            "第二个镜头源出点越界时拒绝整批并指明片段和帧数");
        Check(versions.SequenceEqual(Directory.GetDirectories(request.OutputDirectory).OrderBy(x => x))
            && before.All(pair => pair.Value.SequenceEqual(File.ReadAllBytes(pair.Key))), "末镜失败不改同名旧版本、不留暂存");
    }

    private static void ConversionDecryptBoundaryChecks(string evidence)
    {
        string root = Path.Combine(evidence, "解密入口边界");
        Directory.CreateDirectory(root);
        string input = Path.Combine(root, "encrypted.json");
        File.WriteAllText(input, "encrypted-fixture", Encoding.ASCII);
        byte[] original = File.ReadAllBytes(input);
        string emptyComponents = Path.Combine(root, "empty-components");
        Directory.CreateDirectory(emptyComponents);
        var request = new ResolveConversionRequest
        {
            InputPath = input, OutputDirectory = Path.Combine(root, "out"),
            JianyingAppsDirectory = emptyComponents, OutputTypes = "audio_df"
        };
        var service = new ResolveConversionService();
        ConvertResult missing = service.Convert(request);
        Check(!missing.Success && missing.Message.Contains("没找到剪映解密组件"),
            "显式空组件目录不回退到本机已安装组件");
        Check(original.SequenceEqual(File.ReadAllBytes(input)), "组件缺失时密文原件字节不变");
        Check(!Directory.Exists(request.OutputDirectory) || !Directory.EnumerateFileSystemEntries(request.OutputDirectory).Any(), "解密失败不生成虚假明文或 XML");
        ConvertResult cancelled = service.Convert(request, isCancelled: () => true);
        Check(!cancelled.Success && cancelled.Message.Contains("已取消"), "转换取消保留取消语义");
        try
        {
            using (var stream = new FileStream(input, FileMode.Create, FileAccess.Write))
            {
                stream.WriteByte((byte)'g');
                stream.SetLength(256L * 1024 * 1024 + 1);
            }
            byte[] before;
            using (FileStream stream = File.OpenRead(input)) before = System.Security.Cryptography.SHA256.HashData(stream);
            ConvertResult oversized = service.Convert(request);
            Check(!oversized.Success && oversized.Message.Contains("256 MiB"), "大密文在读取和原生组件加载前拒绝");
            using (FileStream stream = File.OpenRead(input))
                Check(before.SequenceEqual(System.Security.Cryptography.SHA256.HashData(stream)), "大密文拒绝后原件哈希不变");
        }
        finally
        {
            File.Delete(input);
        }
    }

    private static Version? DirectoryVersion(string path)
    {
        var digits = new List<string>();
        foreach (string chunk in Path.GetFileName(path).Split('.', '_'))
        {
            var builder = new StringBuilder();
            foreach (char character in chunk) if (char.IsDigit(character)) builder.Append(character);
            if (builder.Length > 0) digits.Add(builder.ToString());
        }
        return digits.Count >= 2 && int.TryParse(digits[0], out int major) && int.TryParse(digits[1], out int minor)
            ? new Version(major, minor) : null;
    }

    private static void ConversionFeedbackChecks()
    {
        const string summary = "基础 XML 已生成；片段 2，标记 0，警告 0。";
        var feedback = new TimelineFeedback();
        feedback.Log(summary);
        Check(feedback.FirstProblem.Length == 0 && feedback.DescribeLog().Contains(summary),
            "中文零警告摘要保留在日志中，不触发异常提示");
        feedback.Log("基础 XML 已生成；片段 2，标记 0，警告 1。");
        Check(feedback.FirstProblem.Contains("警告 1"), "后续真实警告仍可见");
        var mixed = new TimelineFeedback();
        mixed.Log(summary + "警告：媒体路径不存在。");
        Check(mixed.FirstProblem.Contains("媒体路径不存在"), "同一行后面的警告仍可见");
    }

    private static void ConversionMessageChecks(string evidence)
    {
        string? gated = Stage4DraftReader.AllComponents
            .FirstOrDefault(directory => DirectoryVersion(directory) is { } version
                && (version.Major > 11 || (version.Major == 11 && version.Minor >= 7)));
        if (gated is null) { Console.WriteLine("SKIP 本机没有 11.7+ 剪映组件，跳过转换侧提示验证"); return; }
        string? sample = FindEncryptedDraft();
        if (sample is null) { Console.WriteLine("SKIP 本机没有加密草稿样本，跳过转换侧提示验证"); return; }

        string copy = Path.Combine(evidence, "转换侧白名单", "sample_draft_content.json");
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.Copy(sample, copy, true);
        string output = Path.Combine(evidence, "转换侧白名单", "out");

        string? previous = Environment.GetEnvironmentVariable("MEDIATOOLS_JIANYING_COMPONENTS");
        try
        {
            Environment.SetEnvironmentVariable("MEDIATOOLS_JIANYING_COMPONENTS", gated);
            var result = new MediaTools.Modules.Resolve.ResolveConversionService().Convert(new MediaTools.Modules.Resolve.ResolveConversionRequest
            {
                InputPath = copy, OutputDirectory = output, OutputTypes = "audio_df"
            });
            Check(!result.Success, "只装新版组件时转换明确失败");
            string reason = result.Message;
            Check(reason.Length > 0, "C# 转换服务返回失败原因");
            Check(reason.Contains("11.7"), "转换侧原因点出剪映 11.7 起的变化");
            Check(reason.Contains("宿主进程白名单"), "转换侧原因点出宿主进程白名单");
            Check(reason.Contains("11.6"), "转换侧原因给出可执行处置（装 11.6 或另存明文）");
            Check(reason.Contains(Path.GetFileName(gated)), "转换侧原因列出实际尝试过的组件版本");
            string shown = MediaTools.WinUI.Pages.TimelinePageSupport.DescribeFailure(reason);
            Check(shown.Contains("11.7") && shown.Contains("明文"), "界面明确给出版本和处理方式");
            Console.WriteLine("转换侧界面提示：" + shown);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MEDIATOOLS_JIANYING_COMPONENTS", previous);
        }
    }


    /// <summary>
    /// 接线守卫：加密草稿必须在四条读草稿的路径上都走统一解密入口。
    /// 只看源码文本是因为首页/时间线页读草稿的入口会把整页 WinUI 依赖拖进来，
    /// 这里守的是「别再有人改回 File.ReadAllText + JsonDocument.Parse」。
    /// </summary>
    private static void WiringChecks()
    {
        string? pages = FindPagesDirectory();
        if (pages is null) { Console.WriteLine("SKIP 找不到 WinUI Pages 目录，跳过接线守卫"); return; }
        string home = File.ReadAllText(Path.Combine(pages, "HomePageSupport.cs"));
        Check(File.ReadAllText(Path.Combine(pages, "TimelinePage.xaml")).Contains("AutomationProperties.Name=\"转换所选时间线\""), "转换按钮显式读屏名称");
        string timelineStudio = File.ReadAllText(Path.Combine(pages, "TimelinePage.Studio.cs"));
        Check(timelineStudio.Contains("TimelineNotice.Text = _hiddenLanes + detail;"), "展开收起同步刷新轨道提示并保留波形信息");
        Check(home.Contains("Stage4DraftReader.Read("), "首页 03 时间线卡片走统一解密读取入口");
        Check(!home.Contains("File.ReadAllText(draft.JsonPath)"), "首页不再直接整读草稿原文");
        Check(home.Contains("已解密"), "首页卡片会标出加密草稿已自动解密");
        // 草稿解密/解析已归位到服务层（Pages/Stage4Interaction.cs 只剩 UI 交互助手），
        // 守卫跟着真实文件走，检查项不变：仍必须走统一解密入口、不得直接解析原文。
        string? services = FindServicesResolveFile("DraftTimelineReader.cs");
        if (services is null) { Console.WriteLine("SKIP 找不到 Services/Resolve/DraftTimelineReader.cs，跳过时间线侧接线守卫"); return; }
        string timeline = File.ReadAllText(services);
        Check(timeline.Contains("Stage4DraftReader.Read("), "时间线页 Stage4Timeline.Read 走统一解密读取入口");
        Check(!timeline.Contains("JsonDocument.Parse(stream)"), "时间线页不再直接解析草稿原文流");
        string? native = FindServicesResolveFile("JianyingDecryptNative.cs");
        if (native is not null)
        {
            string nativeSrc = File.ReadAllText(native);
            Check(nativeSrc.Contains("DecryptSymbol", StringComparison.Ordinal)
                && nativeSrc.Contains("DecryptPlainSymbol", StringComparison.Ordinal)
                && nativeSrc.Contains("InvokeDecryptDetailed", StringComparison.Ordinal),
                "原生解密层支持带 bool& 标志与 4 参双解密入口");
        }
        string timelineXaml = File.ReadAllText(Path.Combine(pages, "TimelinePage.xaml"));
        Check(timelineXaml.Contains("<Expander x:Name=\"TimelineDetailSection\"", StringComparison.Ordinal)
            && timelineXaml.Contains("Style=\"{StaticResource StudioExpanderStyle}\"", StringComparison.Ordinal)
            && timelineXaml.Contains("TimelineDetailFilterSpeed", StringComparison.Ordinal)
            && timelineXaml.Contains("TimelineDetailFilterTransition", StringComparison.Ordinal)
            && timelineXaml.Contains("TimelineDetailFilterEffect", StringComparison.Ordinal)
            && timelineXaml.Contains("TimelineDetailFilterKeyframe", StringComparison.Ordinal)
            && timelineXaml.Contains("TimelineDetailList", StringComparison.Ordinal),
            "时间线页包含变速/转场/特效/关键帧拆解明细面板与筛选 AX ID");
        Check(timelineXaml.Contains("TimelineDraftRefreshText", StringComparison.Ordinal)
            && timelineXaml.Contains("正在更新…", StringComparison.Ordinal),
            "时间线页包含不挡操作的后台刷新小字提示");
        string timelineCs = File.ReadAllText(Path.Combine(pages, "TimelinePage.xaml.cs"));
        Check(timelineCs.Contains("_draftCache.LoadForRoot", StringComparison.Ordinal)
            && timelineCs.Contains("private bool IsLocked => IsBusy || _scanning || _selecting || _opening || _verifyingBeforeConvert || Shutdown.IsCancellationRequested;", StringComparison.Ordinal)
            && timelineCs.Contains("!selectedDisplay.MatchesDisk(diskLen, diskTicks)", StringComparison.Ordinal),
            "时间线页缓存优先渲染、后台刷新不锁操作且转换前单稿校验加锁");
        Check(timelineStudio.Contains("ObservableCollection<DraftEntry>", StringComparison.Ordinal)
            && timelineStudio.Contains("SyncVisibleDrafts", StringComparison.Ordinal)
            && timelineStudio.Contains("ReconcileDraftsInPlace", StringComparison.Ordinal),
            "时间线列表使用差量原地更新而非整表重建");
        string? backupServicePath = FindWinUiFile(Path.Combine("Settings", "ConfigBackupService.cs"));
        if (backupServicePath is not null)
        {
            string backupSrc = File.ReadAllText(backupServicePath);
            Check(!backupSrc.Contains("timeline-drafts-cache", StringComparison.OrdinalIgnoreCase)
                && !backupSrc.Contains("LocalJsonCache", StringComparison.OrdinalIgnoreCase)
                && !backupSrc.Contains("\"cache\"", StringComparison.OrdinalIgnoreCase),
                "配置导出包不包含本地时间线缓存");
        }
    }

    private static string? FindWinUiFile(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            string candidate = Path.Combine(directory.FullName, "winui", "src", "MediaTools.WinUI", relativePath);
            if (File.Exists(candidate)) return candidate;
            directory = directory.Parent;
        }
        return null;
    }

    /// <summary>校验可复用本地缓存：schema 版本、损坏丢弃、mtime+size 失效、原地刷新与清理。</summary>
    private static void TimelineLocalCacheChecks(string evidence)
    {
        string root = Path.Combine(evidence, "本地缓存测试");
        string projectDir = Path.Combine(root, "草稿甲");
        Directory.CreateDirectory(projectDir);
        string draftFile = Path.Combine(projectDir, "draft_content.json");
        File.WriteAllText(draftFile, """{"fps":25,"duration":2000000,"canvas_config":{"width":1920,"height":1080},"materials":{"videos":[{"id":"v1","path":"clip.mp4"}]},"tracks":[{"type":"video","segments":[{"material_id":"v1","target_timerange":{"start":0,"duration":2000000},"speed":2}]}]}""", new UTF8Encoding(false));

        string cacheFile = Path.Combine(evidence, "cache", "timeline-drafts-cache.json");
        var cache = new TimelineDraftCache(cacheFile);

        // 1. 首次无缓存
        Check(cache.LoadForRoot(root).Count == 0, "首次无缓存返回空列表");

        // 2. 损坏 JSON 静默丢弃不报错
        Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!);
        File.WriteAllText(cacheFile, "{broken json", new UTF8Encoding(false));
        Check(cache.LoadForRoot(root).Count == 0, "损坏缓存静默丢弃不抛异常");

        // 3. schema 版本不符静默丢弃不报错
        File.WriteAllText(cacheFile, """{"SchemaVersion":999,"SavedAt":"2026-12-24T00:00:00+08:00","Payload":{"RootPath":"x","ScannedAt":"2026-12-24T00:00:00+08:00","Entries":[]}}""", new UTF8Encoding(false));
        Check(cache.LoadForRoot(root).Count == 0, "schema 版本不符静默丢弃不抛异常");

        // 4. 正常写入与回读（保留列表摘要字段与解密组件信息）
        var draft = new DraftEntry
        {
            Title = "草稿甲",
            JsonPath = draftFile,
            ProjectPath = projectDir,
            OutputDirectory = Path.Combine(projectDir, "resolve_output"),
            Subtitle = "主草稿",
            Modified = File.GetLastWriteTime(draftFile)
        };
        var display = Stage4DraftDisplay.Create(draft);
        Check(!display.IsFromCache && display.ClipCount == 1 && display.HasFlags, "首次解析获得完整列表字段");
        Check(cache.SaveForRoot(root, new[] { display.ToCacheEntry() }), "缓存原子写入成功");
        Check(cache.LoadForRoot(Path.Combine(evidence, "其他根目录")).Count == 0, "不同根目录不串用缓存");

        var loadedEntries = cache.LoadForRoot(root);
        Check(loadedEntries.Count == 1, "同根目录命中缓存");
        Check(loadedEntries[0].ContentComplete && loadedEntries[0].Segments is { Count: > 0 },
            "缓存保存完整度标记与首页缩略条片段摘要");
        var cachedDisplay = Stage4DraftDisplay.CreateFromCache(loadedEntries[0]);
        Check(cachedDisplay.IsFromCache
            && cachedDisplay.DurationSeconds == display.DurationSeconds
            && cachedDisplay.ClipCount == 1
            && cachedDisplay.HasFlags
            && cachedDisplay.IsConvertible
            && cachedDisplay.Timeline.Resolution == "1920×1080"
            && cachedDisplay.StatusBadgeText == display.StatusBadgeText,
            "缓存恢复完整列表摘要且可筛选/可转换");
        HomeDraft[] cachedHome = HomePageSupport.ReadDrafts(root, cache);
        Check(cachedHome.Length == 1 && cachedHome[0].Segments.Length > 0,
            "首页命中时间线缓存后仍绘制缩略条");

        // 4b. 摘要态再次回写缓存不得清零 ClipCount / FlagCount / SpeedCount 等计数
        TimelineDraftCacheEntry resaved = cachedDisplay.ToCacheEntry();
        Check(resaved.ClipCount == 1 && resaved.FlagCount == display.Timeline.Flags.Count
            && resaved.SpeedCount == 1 && resaved.HasExportableSegment,
            "摘要态 ToCacheEntry 保留原计数不归零");
        var fallbackDisp = Stage4DraftDisplay.CreateFallback(draft, "磁盘读取失败");
        Check(fallbackDisp.HasError && fallbackDisp.ErrorMessage == "磁盘读取失败",
            "CreateFallback 错误摘要通过 ErrorMessage 暴露不为空");

        // 5. mtime + size 失效判定（不做全量哈希）
        Check(TimelineDraftCache.TryStat(draftFile, out long len1, out long ticks1), "读取草稿文件状态");
        Check(TimelineDraftCache.MatchesFile(loadedEntries[0], len1, ticks1), "未变动时 mtime+size 命中缓存");
        Check(!TimelineDraftCache.MatchesFile(loadedEntries[0], len1 + 1, ticks1), "文件大小变化时缓存失效");
        Check(!TimelineDraftCache.MatchesFile(loadedEntries[0], len1, ticks1 + 10_000), "修改时间变化时缓存失效");

        // 6. 原地更新触发 PropertyChanged，不换实例
        File.WriteAllText(draftFile, """{"fps":30,"duration":5000000,"canvas_config":{"width":3840,"height":2160},"materials":{"videos":[{"id":"v1","path":"clip.mp4"}]},"tracks":[{"type":"video","segments":[{"material_id":"v1","target_timerange":{"start":0,"duration":5000000}}]}]}""", new UTF8Encoding(false));
        bool notified = false;
        cachedDisplay.PropertyChanged += (_, _) => notified = true;
        var refreshed = Stage4DraftDisplay.Create(draft);
        cachedDisplay.ApplyFresh(refreshed);
        Check(notified && !cachedDisplay.IsFromCache && cachedDisplay.DurationSeconds == 5 && cachedDisplay.Timeline.Resolution == "3840×2160",
            "原地 ApplyFresh 通知属性变更并刷新最新元数据");

        // 7. 清理后重新返回空
        cache.Clear();
        Check(cache.LoadForRoot(root).Count == 0, "清理缓存后返回空触发重扫");

        // 8. 通用 LocalJsonCache<T> 可直接被其他模块复用
        var customCache = new MediaTools.Shared.Cache.LocalJsonCache<List<string>>(
            "reusable-test.json", 2, Path.Combine(evidence, "cache", "reusable-test.json"));
        Check(customCache.Save(new List<string> { "alpha", "beta" })
            && customCache.Load()?.Payload.SequenceEqual(new[] { "alpha", "beta" }) == true,
            "通用 LocalJsonCache<T> 可复用存取");
        var wrongVer = new MediaTools.Shared.Cache.LocalJsonCache<List<string>>(
            "reusable-test.json", 3, Path.Combine(evidence, "cache", "reusable-test.json"));
        Check(wrongVer.Load() is null, "通用 LocalJsonCache<T> 版本不符返回 null");

        // 9. 默认剪映路径由环境变量拼接，禁写死用户名，多根去重且记住路径优先
        string defaultRoot = DraftDiscoveryService.DefaultJianyingDraftRoot();
        Check(!string.IsNullOrWhiteSpace(defaultRoot)
            && defaultRoot.EndsWith(Path.Combine("JianyingPro", "User Data", "Projects", "com.lveditor.draft"), StringComparison.OrdinalIgnoreCase),
            "默认剪映路径由 LocalApplicationData 拼接");
        string srcDiscovery = File.ReadAllText(FindServicesResolveFile("DraftDiscoveryService.cs")!);
        Check(!srcDiscovery.Contains("Administrator", StringComparison.OrdinalIgnoreCase)
            && !srcDiscovery.Contains("11829", StringComparison.OrdinalIgnoreCase),
            "默认剪映路径禁止写死用户名");
        string customRootA = Path.Combine(evidence, "默认根A");
        string customRootB = Path.Combine(evidence, "默认根B");
        Directory.CreateDirectory(customRootA);
        Directory.CreateDirectory(customRootB);
        var onlyDefault = TimelinePageSupport.ResolveInitialDraftRoots("", customRootB);
        Check(onlyDefault.Count == 1 && onlyDefault[0].Equals(customRootB, StringComparison.OrdinalIgnoreCase),
            "首次打开无记住路径时自动使用默认路径");
        var deduped = TimelinePageSupport.ResolveInitialDraftRoots(customRootB + Path.DirectorySeparatorChar, customRootB);
        Check(deduped.Count == 1, "记住路径与默认路径相同时去重只扫一次");
        var orderedBoth = TimelinePageSupport.ResolveInitialDraftRoots(customRootA, customRootB);
        Check(orderedBoth.Count == 2 && orderedBoth[0].Equals(customRootA, StringComparison.OrdinalIgnoreCase)
            && orderedBoth[1].Equals(customRootB, StringComparison.OrdinalIgnoreCase),
            "记住路径与默认路径并存时记住路径优先且均保留");
        var fallbackDefault = TimelinePageSupport.ResolveInitialDraftRoots(Path.Combine(evidence, "不存在目录"), customRootB);
        Check(fallbackDefault.Count == 1 && fallbackDefault[0].Equals(customRootB, StringComparison.OrdinalIgnoreCase),
            "记住路径失效时回退自动扫描默认路径");
        Check(TimelinePageSupport.ResolveInitialDraftRoots(Path.Combine(evidence, "不存在1"), Path.Combine(evidence, "不存在2")).Count == 0,
            "两路径均不存在时返回空列表触发手动引导");
        string multiKey = TimelineDraftCache.NormalizeRootsKey(new[] { customRootA, customRootB, customRootA + Path.DirectorySeparatorChar });
        Check(multiKey.Split('|').Length == 2, "多根缓存键去重且保留优先级");
        Check(TimelineDraftCache.NormalizeRoot(customRootA + Path.DirectorySeparatorChar + "|" + customRootB + Path.DirectorySeparatorChar) == multiKey,
            "NormalizeRoot 对多根复合键逐段归一化");
        Check(cache.SaveForRoot(multiKey, new[] { cachedDisplay.ToCacheEntry() })
            && cache.LoadForRoot(multiKey).Count == 1, "多根复合缓存键存取一致");

        // 首页冷扫描回写缓存；深层目录新增草稿能击穿旧缓存，不依赖根目录 mtime。
        string coldRoot = Path.Combine(evidence, "首页冷扫描深层检测");
        string deepDirectory = Path.Combine(coldRoot, "深层");
        string firstDirectory = Path.Combine(deepDirectory, "旧草稿");
        Directory.CreateDirectory(firstDirectory);
        string firstDraft = Path.Combine(firstDirectory, "draft_content.json");
        File.WriteAllText(firstDraft, """{"fps":25,"duration":1000000,"canvas_config":{"width":1920,"height":1080},"tracks":[{"type":"video","segments":[{"target_timerange":{"start":0,"duration":1000000}}]}]}""", new UTF8Encoding(false));
        var coldCache = new TimelineDraftCache(Path.Combine(evidence, "cache", "home-cold-cache.json"));
        HomeDraft[] coldFirst = HomePageSupport.ReadDrafts(coldRoot, coldCache);
        Check(coldFirst.Length == 1 && coldFirst[0].Segments.Length > 0,
            "首页冷扫描返回缩略条并回写缓存");
        Check(coldCache.LoadForRoot(coldRoot).Any(entry => entry.ContentComplete),
            "首页冷扫描把首条完整摘要写入持久化缓存");
        string secondDirectory = Path.Combine(deepDirectory, "新草稿");
        Directory.CreateDirectory(secondDirectory);
        string secondDraft = Path.Combine(secondDirectory, "draft_content.json");
        File.WriteAllText(secondDraft, """{"fps":30,"duration":2000000,"canvas_config":{"width":1080,"height":1920},"tracks":[{"type":"video","segments":[{"target_timerange":{"start":0,"duration":2000000}}]}]}""", new UTF8Encoding(false));
        HomeDraft[] coldSecond = HomePageSupport.ReadDrafts(coldRoot, coldCache);
        Check(coldSecond.Length == 2,
            "深层子目录新增草稿后首页缓存失效并重新发现");
    }

    /// <summary>校验 draft_info.json 发现兼容 + 变速/转场/特效/关键帧深度解析与明细构建。</summary>
    private static void DraftInfoAndDetailParsingChecks(string evidence)
    {
        string infoRoot = Path.Combine(evidence, "draft_info兼容");
        string onlyInfo = Path.Combine(infoRoot, "仅有info");
        string bothDir = Path.Combine(infoRoot, "两者兼有");
        Directory.CreateDirectory(onlyInfo);
        Directory.CreateDirectory(bothDir);
        string richJson = """
        {
          "fps": 30,
          "duration": 6000000,
          "canvas_config": { "width": 1080, "height": 1920 },
          "materials": {
            "videos": [
              { "id": "v1", "name": "主镜头A", "path": "a.mp4", "width": 1080, "height": 1920 },
              { "id": "v2", "name": "慢镜B", "path": "b.mp4", "width": 1080, "height": 1920 }
            ],
            "speeds": [
              { "id": "sp1", "type": "speed", "speed": 2.0 },
              {
                "id": "sp2",
                "type": "speed",
                "speed": 0.62,
                "curve_speed": {
                  "name": "英雄时刻",
                  "speed_points": [
                    { "x": 0.0, "y": 1.0 },
                    { "x": 0.5, "y": 0.25 },
                    { "x": 1.0, "y": 2.0 }
                  ]
                }
              }
            ],
            "transitions": [
              { "id": "tr1", "name": "未来光谱", "category_name": "热门", "duration": 366666, "is_overlap": true, "resource_id": "717689" }
            ],
            "effects": [
              { "id": "ef1", "type": "brightness", "value": 0.48, "resource_id": "r1" }
            ],
            "video_effects": [
              { "id": "ve1", "name": "胶片颗粒", "category_name": "复古", "type": "video_effect", "resource_id": "r2" }
            ],
            "filters": [
              { "id": "fl1", "name": "青橙", "type": "filter", "value": 0.8 }
            ],
            "material_animations": [
              { "id": "ma_empty", "type": "sticker_animation" },
              { "id": "ma_real", "type": "sticker_animation", "animations": [ { "id": "a1", "name": "渐显", "type": "in", "duration": 500000 } ] }
            ]
          },
          "keyframes": {
            "videos": [
              { "id": "legacy_kf1", "property_type": "KFTypeVolume", "keyframe_list": [ { "time_offset": 0, "values": [ 1.0 ] }, { "time_offset": 1000000, "values": [ 0.2 ] } ] }
            ]
          },
          "tracks": [
            {
              "type": "video",
              "segments": [
                {
                  "material_id": "v1",
                  "target_timerange": { "start": 0, "duration": 2000000 },
                  "source_timerange": { "start": 1000000, "duration": 4000000 },
                  "speed": 2.0,
                  "reverse": true,
                  "extra_material_refs": [ "sp1", "tr1", "ef1", "ma_empty", "ma_real" ],
                  "common_keyframes": [
                    {
                      "property_type": "KFTypeScaleX",
                      "keyframe_list": [
                        { "values": [ 1.0 ], "left_control": { "x": 0.2, "y": 0.0 }, "right_control": { "x": 0.0, "y": 0.0 } },
                        { "time_offset": 2000000, "values": [ 1.5 ] }
                      ]
                    },
                    {
                      "property_type": "KFTypeAlpha",
                      "keyframe_list": [
                        { "time_offset": 1000000, "values": [ 1.0 ] },
                        { "time_offset": 5000000, "values": [ 0.0 ] }
                      ]
                    }
                  ],
                  "keyframe_refs": [ "legacy_kf1" ]
                },
                {
                  "material_id": "v2",
                  "target_timerange": { "start": 2000000, "duration": 3000000 },
                  "source_timerange": { "start": 0, "duration": 1860000 },
                  "extra_material_refs": [ "sp2", "ve1" ]
                }
              ]
            },
            {
              "type": "adjust",
              "segments": [
                {
                  "material_id": "fl1",
                  "target_timerange": { "start": 0, "duration": 3000000 }
                }
              ]
            }
          ]
        }
        """;
        File.WriteAllText(Path.Combine(onlyInfo, "draft_info.json"), richJson, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(bothDir, "draft_content.json"), richJson, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(bothDir, "draft_info.json"), """{"tracks":[]}""", new UTF8Encoding(false));

        var discovery = new DraftDiscoveryService();
        var projects = discovery.Scan(infoRoot, true);
        Check(projects.Count == 2, "扫描识别 draft_info.json 与 draft_content.json 两个工程");
        Check(projects.SelectMany(p => p.Drafts).Count() == 2, "同目录两者兼有时只保留一份不重复");
        Check(projects.Single(p => p.Name == "仅有info").Drafts.Single().JsonPath.EndsWith("draft_info.json", StringComparison.OrdinalIgnoreCase),
            "仅含 draft_info.json 的工程正常被发现");
        Check(projects.Single(p => p.Name == "两者兼有").Drafts.Single().JsonPath.EndsWith("draft_content.json", StringComparison.OrdinalIgnoreCase),
            "同时存在时优先选择 draft_content.json");

        Stage4Timeline parsed = Stage4Timeline.Read(Path.Combine(onlyInfo, "draft_info.json"));
        Check(parsed.Error.Length == 0, "draft_info.json 解析无错误");
        Check(parsed.Speeds.Count == 2, $"变速明细去重后应为 2 条（实际 {parsed.Speeds.Count}）");
        Check(parsed.Speeds.Any(s => !s.IsCurve && Math.Abs(s.Speed - 2.0) < 0.001 && s.IsReverse && s.Summary.Contains("倒放")),
            "恒定变速与倒放合并成一条明细");
        Check(parsed.Speeds.Any(s => s.IsCurve && s.CurveName == "英雄时刻" && s.CurvePointCount == 3 && s.Summary.Contains("0.25x–2x")),
            "曲线变速提取预设名、控制点数与速度范围");

        Check(parsed.Transitions.Count == 1 && parsed.Transitions[0].Name == "未来光谱"
            && parsed.Transitions[0].Category == "热门" && parsed.Transitions[0].IsOverlap
            && Math.Abs(parsed.Transitions[0].TransitionDuration - 0.366666) < 0.001,
            "转场提取名称、分类、重叠标记与时长");

        Check(parsed.Effects.Count == 4, $"特效明细应为 4 条（亮度+胶片颗粒+渐显动画+调节层青橙，跳过空动画占位，实际 {parsed.Effects.Count}）");
        Check(parsed.Effects.Any(e => e.Name == "亮度" && e.Value is > 0.47 and < 0.49), "内置 effects 映射中文类型与数值");
        Check(parsed.Effects.Any(e => e.Name == "胶片颗粒" && e.Category == "画面特效"), "video_effects 提取名称与分类");
        Check(parsed.Effects.Any(e => e.Name == "渐显" && e.Category == "动画"), "material_animations 提取非空入场动画");
        Check(parsed.Effects.Any(e => e.Name == "青橙" && e.Category == "滤镜"), "独立 adjust 轨主引用滤镜提取");

        Check(parsed.Keyframes.Count == 3, $"关键帧属性组应为 3 组（ScaleX+Alpha+legacy Volume，实际 {parsed.Keyframes.Count}）");
        var scaleKf = parsed.Keyframes.Single(k => k.PropertyType == "KFTypeScaleX");
        Check(scaleKf.PropertyLabel == "缩放 X" && scaleKf.Points.Count == 2 && scaleKf.Points[0].CurveType == "贝塞尔"
            && scaleKf.Points[0].TimeOffset == 0,
            "关键帧缺省 time_offset 归零并识别贝塞尔控制点");
        var alphaKf = parsed.Keyframes.Single(k => k.PropertyType == "KFTypeAlpha");
        Check(alphaKf.Points.Count == 2 && alphaKf.Points[0].TimelineTime is double t0 && Math.Abs(t0 - 0) < 0.01
            && alphaKf.Points[1].TimelineTime is double t1 && Math.Abs(t1 - 2.0) < 0.01,
            "source_timerange 相对偏移正确映射到时间线绝对秒数");
        Check(parsed.Keyframes.Any(k => k.PropertyType == "KFTypeVolume" && k.PropertyLabel == "音量"),
            "旧版 keyframe_refs 顶层关键帧兼容提取");
        Check(parsed.Flags.Any(f => f.Label == "关键帧"), "Win2D 标记带同步加入关键帧标签");

        var items = TimelinePageSupport.BuildDetails(parsed);
        Check(items.Count == parsed.DetailCount && items.Count == 10, $"明细列表项总数应为 10（实际 {items.Count}）");
        Check(items.Select(i => i.Kind).Distinct().Order().SequenceEqual(new[] { "effect", "keyframe", "speed", "transition" }),
            "明细列表包含全部 4 类拆解维度");

        // 空 curve_speed 占位对象（name 为空且无控制点）不得误报为曲线变速
        string emptyCurveJson = """
        {
          "fps": 30,
          "duration": 2000000,
          "materials": {
            "videos": [ { "id": "v1", "name": "常速镜头", "path": "a.mp4" } ],
            "speeds": [ { "id": "sp_empty", "type": "speed", "speed": 1.0, "curve_speed": { "name": "", "speed_points": [] } } ]
          },
          "tracks": [
            { "type": "video", "segments": [ { "material_id": "v1", "target_timerange": { "start": 0, "duration": 2000000 }, "extra_material_refs": [ "sp_empty" ] } ] }
          ]
        }
        """;
        using var emptyCurveDoc = JsonDocument.Parse(emptyCurveJson);
        Stage4Timeline emptyCurveParsed = Stage4Timeline.Parse(emptyCurveDoc.RootElement);
        Check(emptyCurveParsed.Speeds.Count == 0 && emptyCurveParsed.Flags.Count == 0,
            "空 curve_speed 占位不误判为曲线变速");
    }

    private static string? FindServicesResolveFile(string name)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            string candidate = Path.Combine(directory.FullName, "winui", "src", "MediaTools.Services", "Resolve", name);
            if (File.Exists(candidate)) return candidate;
            directory = directory.Parent;
        }
        return null;
    }

    private static string? FindPagesDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            string candidate = Path.Combine(directory.FullName, "winui", "src", "MediaTools.WinUI", "Pages");
            if (Directory.Exists(candidate)) return candidate;
            directory = directory.Parent;
        }
        return null;
    }

    private static int Inspect(string root)
    {
        var discovery = new DraftDiscoveryService();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        List<ProjectEntry> first = discovery.Scan(root, true);
        watch.Stop();
        long cold = watch.ElapsedMilliseconds;
        watch.Restart();
        List<ProjectEntry> second = discovery.Scan(root, false);
        watch.Stop();
        long warm = watch.ElapsedMilliseconds;

        int timelines = first.Sum(project => project.Drafts.Count);
        Console.WriteLine($"工程 {first.Count} 个 / 时间线 {timelines} 条；首次扫描 {cold}ms，第二次（缓存）{warm}ms");
        foreach (ProjectEntry project in first)
        {
            Console.WriteLine($"[工程] {project.Name}  子时间线 {project.Drafts.Count(draft => draft.IsSubTimeline)}/{project.Drafts.Count}");
            foreach (DraftEntry draft in project.Drafts)
            {
                Stage4Timeline timeline = Stage4Timeline.Read(draft.JsonPath);
                string state = timeline.Error.Length > 0 ? "错误：" + timeline.Error
                    : $"分辨率 {timeline.Resolution} / 时长 {timeline.DurationText} / 帧率 {(timeline.Fps > 0 ? timeline.Fps.ToString("0.##") : "未知")} / 片段 {timeline.Clips.Count} / 标记 {timeline.Flags.Count}"
                        + (timeline.Note.Length > 0 ? " / " + timeline.Note : "");
                Console.WriteLine($"  {(draft.IsSubTimeline ? "└" : " ")} {draft.Title}  ::  {state}");
            }
        }
        Console.WriteLine($"一致性：两次扫描 {first.Count}/{timelines} vs {second.Count}/{second.Sum(project => project.Drafts.Count)}");
        return 0;
    }

    /// <summary>#12：子草稿 canvas_config 全 0 时必须回溯父工程，绝不再显示 0×0。</summary>
    private static void ResolutionChecks(string evidence)
    {
        string project = Path.Combine(evidence, "工程甲");
        string sub = Path.Combine(project, "subdraft", "19C89C8B-D671-4bc4-B871-9F38967EBF14");
        Directory.CreateDirectory(sub);
        File.WriteAllText(Path.Combine(project, "draft_content.json"),
            "{\"canvas_config\":{\"width\":1920,\"height\":1080},\"fps\":30,\"duration\":222766666,\"tracks\":[]}", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(sub, "draft_content.json"),
            "{\"canvas_config\":{\"background\":null,\"height\":0,\"ratio\":\"original\",\"width\":0},"
            + "\"fps\":30,\"duration\":16000000,\"tracks\":[{\"type\":\"video\",\"segments\":["
            + "{\"target_timerange\":{\"start\":0,\"duration\":16000000}}]}]}", new UTF8Encoding(false));

        Stage4Timeline child = Stage4Timeline.Read(Path.Combine(sub, "draft_content.json"));
        Check(child.Error.Length == 0, "子草稿明文可读且无错误");
        Check(child.Resolution == "1920×1080", "子草稿 canvas 为 0×0 时回溯父工程得到 1920×1080");
        Check(child.Duration == 16 && child.Fps == 30, "子草稿真实时长与帧率");
        Check(child.Clips.Count == 1 && child.Clips[0].Lane == "V1", "子草稿解析出真实轨道片段");

        using (var emptyTrack = JsonDocument.Parse("""{"tracks":[{"type":"video"},{"type":"video","segments":[{"target_timerange":{"duration":1000000}}]}]}"""))
        {
            var preview = Stage4Timeline.Parse(emptyTrack.RootElement);
            Check(preview.Error.Length == 0 && preview.Clips.Count == 1 && preview.Duration == 1,
                "空视频轨省略 segments 时保留后续有效片段");
        }
        foreach (string badTrack in new[] { "null", "{}", "{\"type\":\"video\",\"segments\":null}", "{\"type\":\"video\",\"segments\":{}}" })
        {
            using var damaged = JsonDocument.Parse("{\"tracks\":[" + badTrack + "]}");
            Check(Stage4Timeline.Parse(damaged.RootElement).Error.Contains("无效轨道"), "损坏轨道仍然报错：" + badTrack);
        }

        using (JsonDocument text = JsonDocument.Parse("{\"canvas_config\":{\"width\":\"3840\",\"height\":\"2160\"}}"))
            Check(Stage4Timeline.Parse(text.RootElement).Resolution == "3840×2160", "字符串画布宽高按数字解析");
        using (JsonDocument zero = JsonDocument.Parse(
            "{\"canvas_config\":{\"width\":0,\"height\":0},\"materials\":{\"videos\":[{\"width\":1080,\"height\":1920}]}}"))
            Check(Stage4Timeline.Parse(zero.RootElement).Resolution == "1080×1920", "画布为 0 时回退主视频素材分辨率");
        using (JsonDocument none = JsonDocument.Parse("{\"canvas_config\":{\"width\":0,\"height\":0},\"materials\":{\"videos\":[]}}"))
            Check(Stage4Timeline.Parse(none.RootElement).Resolution == "未知", "取不到尺寸时显示未知而不是 0×0");
        using (JsonDocument nested = JsonDocument.Parse(
            "{\"draft_canvas_config\":{\"draft_canvas_config\":{\"width\":2560,\"height\":1440}}}"))
            Check(Stage4Timeline.Parse(nested.RootElement).Resolution == "2560×1440", "嵌套画布结构也能取到");
        using (JsonDocument fps = JsonDocument.Parse("{\"fps\":\"29.97\",\"duration\":\"1000000\"}"))
        {
            Stage4Timeline parsed = Stage4Timeline.Parse(fps.RootElement);
            Check(Math.Abs(parsed.Fps - 29.97) < 0.001 && parsed.Duration == 1, "字符串帧率与时长按数字解析");
        }
    }

    /// <summary>#7：加密草稿不能被当成坏 JSON —— 要么解出真实时间线，要么给出可执行的具体错误。</summary>
    private static void EncryptedDraftChecks(string evidence)
    {
        string encrypted = Path.Combine(evidence, "encrypted_draft_content.json");
        var payload = new byte[4096];
        new Random(20261209).NextBytes(payload);
        File.WriteAllText(encrypted, Convert.ToBase64String(payload), new UTF8Encoding(false));

        Stage4Timeline unreadable = Stage4Timeline.Read(encrypted);
        Check(unreadable.Error.Length > 0, "加密草稿不会伪造出时间线");
        Check(!unreadable.Error.Contains("is an invalid start of a value"), "加密草稿不再报 JSON 起始字节错误");
        if (MediaTools.Core.AppPaths.IsTestIsolationEnabled)
            Check(unreadable.Error.Contains("隔离") && unreadable.Error.Contains("明文 JSON") && unreadable.Error.Contains("不会加载"),
                "隔离模式明确拒绝非明文且不走本机组件");
        else Check(unreadable.Error.Contains("加密"), "加密草稿错误说明点明「加密」");
        Check(unreadable.Error.Contains("剪映"), "加密草稿错误说明指向剪映解密组件");
        Check(unreadable.Resolution == "未知" && unreadable.Clips.Count == 0, "加密草稿不伪造分辨率与轨道");
        Check(Stage4DraftReader.LooksLikeJson(File.ReadAllBytes(encrypted)) == false, "加密判定：base64 密文不算 JSON");
        Check(Stage4DraftReader.LooksLikeJson(new byte[] { 0xEF, 0xBB, 0xBF, (byte)'{', (byte)'}' }) == true, "加密判定：带 BOM 的明文算 JSON");
        Check(Stage4DraftReader.LooksLikeJson(new byte[] { (byte)' ', (byte)'[', (byte)']' }) == true, "加密判定：数组明文算 JSON");
    }

    private static void DecryptWorkerTimeoutCheck(string evidence)
    {
        string? previousHang = Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_DECRYPT_WORKER_HANG");
        TimeSpan previousTimeout = JianyingDecryptClient.RequestTimeout;
        try
        {
            JianyingDecryptClient.ShutdownWorker();
            int spawnsBefore = JianyingDecryptClient.TotalSpawns;
            Environment.SetEnvironmentVariable("MEDIATOOLS_TEST_DECRYPT_WORKER_HANG", "1");
            JianyingDecryptClient.RequestTimeout = TimeSpan.FromMilliseconds(200);
            bool timedOut = false;
            try
            {
                JianyingDecryptClient.InvokeDecryptDetailed(evidence, new byte[] { 1, 2, 3 }, null);
            }
            catch (IOException error)
            {
                timedOut = error.Message.Contains("超时", StringComparison.Ordinal);
            }
            Check(timedOut, "Worker 不响应时单请求按硬超时失败，不再永久占住 gate");
            Check(JianyingDecryptClient.TotalSpawns == spawnsBefore + 1 && JianyingDecryptClient.ActiveWorkerProcessId == 0,
                "Worker 请求超时后已终止子进程并清空管道，可重建下一次请求");
        }
        finally
        {
            JianyingDecryptClient.RequestTimeout = previousTimeout;
            Environment.SetEnvironmentVariable("MEDIATOOLS_TEST_DECRYPT_WORKER_HANG", previousHang);
            JianyingDecryptClient.ShutdownWorker();
        }
    }

    private static void GpuProbeDoesNotLoadRuntimeCheck()
    {
        static bool RuntimeLoaded()
        {
            using Process current = Process.GetCurrentProcess();
            return current.Modules.Cast<ProcessModule>().Any(module =>
                module.ModuleName.Contains("onnxruntime", StringComparison.OrdinalIgnoreCase));
        }

        bool loadedBefore = RuntimeLoaded();
        _ = new GpuAccelerationService { EnableGpuAcceleration = true }.Probe();
        bool loadedAfter = RuntimeLoaded();
        Check(loadedBefore || !loadedAfter, "设置页 GPU 探测不加载也不常驻 onnxruntime.dll");
    }

    /// <summary>#4：subdraft 归父工程、标题取 sub_draft_config.json、结果缓存不污染下一轮。</summary>
    private static void DiscoveryChecks(string evidence)
    {
        string tree = Path.Combine(evidence, "扫描树");
        string timeline = Path.Combine(tree, "Timelines", "00E2874F-3CFF-415a-9109-E45BB109A035");
        string sub = Path.Combine(tree, "subdraft", "4862015C-3E4E-4135-B854-960813D99DA6");
        Directory.CreateDirectory(timeline);
        Directory.CreateDirectory(sub);
        File.WriteAllText(Path.Combine(tree, "Timelines", "project.json"),
            "{\"timelines\":[{\"id\":\"00E2874F-3CFF-415a-9109-E45BB109A035\",\"name\":\"时间线01\"}]}", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(timeline, "draft_content.json"), "{\"tracks\":[]}", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(sub, "draft_content.json"), "{\"tracks\":[]}", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(sub, "sub_draft_config.json"),
            "{\"name\":\"复合片段4\",\"id\":\"4862015C-3E4E-4135-B854-960813D99DA6\"}", new UTF8Encoding(false));

        var discovery = new DraftDiscoveryService();
        List<ProjectEntry> first = discovery.Scan(tree, true);
        Check(first.Count == 1, "subdraft 不再被算成独立工程");
        Check(first[0].Drafts.Count == 2, "两种子时间线布局都收到同一次扫描");
        Check(first[0].Drafts.All(draft => draft.IsSubTimeline), "Timelines 与 subdraft 都识别为子时间线");
        Check(first[0].Drafts.Any(draft => draft.Title == "时间线01"), "Timelines 标题来自 project.json");
        Check(first[0].Drafts.Any(draft => draft.Title == "复合片段4"), "subdraft 标题来自 sub_draft_config.json");
        Check(first[0].Drafts.All(draft => string.Equals(draft.ProjectPath, tree, StringComparison.OrdinalIgnoreCase)),
            "子时间线都归到父工程，输出目录不再落进 GUID 目录");
        Check(first[0].Drafts.All(draft => draft.OutputDirectory.EndsWith("resolve_output", StringComparison.OrdinalIgnoreCase)), "输出目录为父工程 resolve_output");

        List<ProjectEntry> cached = discovery.Scan(tree, false);
        Check(cached.Count == first.Count && cached[0].Drafts.Count == first[0].Drafts.Count, "重复扫描结果一致（命中缓存）");
        Check(!ReferenceEquals(cached[0], first[0]) && !ReferenceEquals(cached[0].Drafts[0], first[0].Drafts[0]),
            "缓存返回副本，展示层替换 Drafts 不会污染下一次扫描");
        cached[0].Drafts.Clear();
        Check(discovery.Scan(tree, false)[0].Drafts.Count == 2, "调用方清空列表不影响缓存内容");
    }

    /// <summary>真样本：本机有剪映解密组件 + 草稿库里有加密草稿时才执行；原件必须字节不变。</summary>
    private static void RealDraftChecks(string evidence)
    {
        if (Stage4DraftReader.ComponentCount == 0)
        {
            Console.WriteLine("SKIP 本机未检测到剪映解密组件（videoeditor.dll）");
            return;
        }
        string? sample = FindEncryptedDraft();
        if (sample is null)
        {
            Console.WriteLine("SKIP 本机草稿库里没有加密草稿样本");
            return;
        }

        byte[] original = File.ReadAllBytes(sample);
        string copy = Path.Combine(evidence, "真实加密样本", "sample_draft_content.json");
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.Copy(sample, copy, true);

        Stage4DraftText draft;
        Stage4DraftReader.ShutdownDecryptWorker();
        Check(JianyingDecryptClient.ActiveWorkerProcessId == 0, "测试前解密子进程已处于关闭状态");
        int spawnsBefore = JianyingDecryptClient.TotalSpawns;
        using (Stage4DraftReader.BeginDecryptBatch())
        {
            try { draft = Stage4DraftReader.Read(copy); }
            catch (Stage4DraftReadException error)
            {
                Console.WriteLine("真实加密样本解密失败：" + error.Message);
                Check(false, "真实加密草稿自动解密成功");
                return;
            }
        }
        Check(draft.Decrypted, "真实加密草稿走了解密通道");
        Check(draft.Text.TrimStart().StartsWith('{'), "真实加密草稿解出明文 JSON");
        Check(draft.Component.Length > 0, "解密组件版本已记录：" + draft.Component);
        Check(JianyingDecryptClient.TotalSpawns == spawnsBefore + 1, "真实加密草稿经短生命周期独立子进程解密（TotalSpawns 精确 +1）");
        Check(JianyingDecryptClient.ActiveWorkerProcessId == 0, "批量解密作用域退出后子进程已立即退出");
        using (var currentProc = System.Diagnostics.Process.GetCurrentProcess())
        {
            bool loadedJianying = false;
            foreach (System.Diagnostics.ProcessModule mod in currentProc.Modules)
            {
                string modName = mod.ModuleName ?? string.Empty;
                if (modName.Equals("videoeditor.dll", StringComparison.OrdinalIgnoreCase)
                    || modName.Equals("cccreator.dll", StringComparison.OrdinalIgnoreCase))
                {
                    loadedJianying = true;
                    break;
                }
            }
            Check(!loadedJianying, "主进程未加载 videoeditor.dll / cccreator.dll（解密已彻底隔离）");
        }

        Stage4Timeline timeline = Stage4Timeline.Read(copy);
        if (timeline.Error.Length > 0)
        {
            Console.Error.WriteLine($"真实加密草稿预览失败（已解析 {timeline.Clips.Count} 个片段）：{timeline.Error}");
            using var document = JsonDocument.Parse(draft.Text, new JsonDocumentOptions { MaxDepth = 1024 });
            if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("tracks", out var tracks)
                && tracks.ValueKind == JsonValueKind.Array)
            {
                int index = 0;
                foreach (var track in tracks.EnumerateArray())
                {
                    index++;
                    if (track.ValueKind != JsonValueKind.Object) { Console.Error.WriteLine($"第 {index} 轨为 {track.ValueKind}"); continue; }
                    if (track.TryGetProperty("segments", out var segments) && segments.ValueKind == JsonValueKind.Array) continue;
                    track.TryGetProperty("type", out var type);
                    Console.Error.WriteLine($"第 {index} 轨类型 {type}，segments 为 {segments.ValueKind}");
                }
            }
        }
        Check(timeline.Error.Length == 0, "真实加密草稿预览无错误");
        Check(timeline.Clips.Count > 0, "真实加密草稿解析出真实片段");
        Check(timeline.Resolution != "0×0" && timeline.Resolution != "未知", "真实加密草稿分辨率可读");
        Check(timeline.Duration > 0, "真实加密草稿时长可读");
        Console.WriteLine($"真实样本 {sample}");
        Console.WriteLine($"  组件 {draft.Component} / 分辨率 {timeline.Resolution} / 片段 {timeline.Clips.Count} / 时长 {timeline.DurationText} / 变速 {timeline.Speeds.Count} / 转场 {timeline.Transitions.Count} / 特效 {timeline.Effects.Count} / 关键帧 {timeline.Keyframes.Count}");
        Check(File.ReadAllBytes(sample).SequenceEqual(original) && original[0] != (byte)'{', "加密原件字节未变，绝未改写用户草稿");

        // 首页 03 时间线卡片：走的是 HomePageSupport.ReadDraft 这条真实入口。
        var entry = new DraftEntry { JsonPath = copy, ProjectPath = Path.GetDirectoryName(copy)!, Title = "首页卡片样本" };
        HomeDraft card = HomePageSupport.ReadDraft(entry);
        Check(card.Detail.Contains("已解密"), "首页卡片标出加密草稿已自动解密：" + card.Detail);
        Check(card.Duration > 0, "首页卡片显示真实时长");
        Check(card.Segments.Length > 0, "首页卡片画出真实片段条");
        Check(!card.Detail.Contains("暂不可读"), "首页卡片不再是「草稿预览暂不可读」");
        Console.WriteLine($"  首页卡片：{card.Detail} / 片段条 {card.Segments.Length}");

        // P0-1 回归：HomePageSupport.ReadDrafts 命中本地 TimelineDraftCache 时不拉起解密子进程。
        string homeRoot = Path.Combine(evidence, "首页缓存复用");
        string draftDir = Path.Combine(homeRoot, "EncryptedDraft");
        Directory.CreateDirectory(draftDir);
        string homeCopy = Path.Combine(draftDir, "draft_content.json");
        File.Copy(sample, homeCopy, true);
        Check(TimelineDraftCache.TryStat(homeCopy, out long hLen, out long hTicks), "首页缓存回归样本 stat 成功");
        var homeCache = new TimelineDraftCache(Path.Combine(evidence, "home-cache-reuse.json"));
        var homeEntry = new DraftEntry
        {
            Title = "缓存命中样本",
            JsonPath = homeCopy,
            ProjectPath = draftDir,
            OutputDirectory = draftDir,
            Modified = File.GetLastWriteTime(homeCopy)
        };
        homeCache.SaveForRoot(homeRoot, new[] { TimelineDraftCache.BuildEntry(homeEntry, timeline, hLen, hTicks, null) });
        int spawnsBeforeHome = JianyingDecryptClient.TotalSpawns;
        HomeDraft[] homeDrafts = HomePageSupport.ReadDrafts(homeRoot, homeCache);
        Check(homeDrafts.Length == 1 && homeDrafts[0].Entry.Title == "缓存命中样本" && homeDrafts[0].Detail.Contains("已解密"),
            "首页 ReadDrafts 优先复用 TimelineDraftCache 返回解密摘要");
        Check(JianyingDecryptClient.TotalSpawns == spawnsBeforeHome,
            "首页 ReadDrafts 命中缓存时零解密子进程启动");

        // P1-4 回归：Stage4DraftReader.Cache 受 CacheMaxTotalBytes 字节上限约束且可清空。
        Stage4DraftReader.ClearCache();
        Check(Stage4DraftReader.CacheStats == (0, 0), "Stage4DraftReader.ClearCache 清零缓存统计");
        string budgetDir = Path.Combine(evidence, "缓存字节上限");
        Directory.CreateDirectory(budgetDir);
        string bigPayload = "{\"tracks\":[],\"pad\":\"" + new string('A', 3 * 1024 * 1024) + "\"}"; // ~3M chars = ~6 MiB UTF-16
        for (int i = 0; i < 4; i++)
        {
            string p = Path.Combine(budgetDir, $"big_{i}.json");
            File.WriteAllText(p, bigPayload);
            _ = Stage4DraftReader.Read(p);
        }
        var (cachedCount, cachedBytes) = Stage4DraftReader.CacheStats;
        Check(cachedBytes <= Stage4DraftReader.CacheMaxTotalBytes && cachedCount <= 2,
            $"Stage4DraftReader.Cache 严格遵守 {Stage4DraftReader.CacheMaxTotalBytes / (1024 * 1024)} MiB 字节上限（当前 {cachedCount} 条 / {cachedBytes / (1024.0 * 1024.0):0.0} MiB）");
        Stage4DraftReader.ClearCache();
    }

    /// <summary>先看草稿库根目录的 root_meta_info.json（记录了所有工程真实路径），再退回整目录搜索。</summary>
    private static string? FindEncryptedDraft()
    {
        // 隔离运行不探测个人草稿库，也不读取外部指定的加密草稿。
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_ROOT"))) return null;
        string? supplied = Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_DRAFT");
        if (!string.IsNullOrWhiteSpace(supplied)) return File.Exists(supplied) ? supplied : throw new FileNotFoundException("指定的测试草稿不存在", supplied);
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "JianyingPro", "User Data", "Projects", "com.lveditor.draft");
        var candidates = new List<string>();
        string meta = Path.Combine(root, "root_meta_info.json");
        try
        {
            if (File.Exists(meta))
                using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(meta)))
                    if (document.RootElement.TryGetProperty("all_draft_store", out JsonElement store)
                        && store.ValueKind == JsonValueKind.Array)
                        foreach (JsonElement item in store.EnumerateArray())
                            if (item.TryGetProperty("draft_json_file", out JsonElement file) && file.ValueKind == JsonValueKind.String)
                            {
                                string path = (file.GetString() ?? "").Replace('/', Path.DirectorySeparatorChar);
                                if (path.Length > 0 && File.Exists(path)) candidates.Add(path);
                            }
        }
        catch (Exception error) when (error is IOException || error is JsonException || error is UnauthorizedAccessException) { }
        if (Directory.Exists(root)) candidates.AddRange(Directory.EnumerateFiles(root, "draft_content.json", SearchOption.AllDirectories));

        foreach (string file in candidates)
        {
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var head = new byte[3];
                if (stream.Read(head, 0, 3) == 3
                    && !(head[0] == (byte)'{' || (head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF)))
                    return file;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return null;
    }
}
