#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using MediaTools.Services.Resolve;
using MediaTools.Core.Settings;
using MediaTools.Modules.Resolve;
using MediaTools.WinUI.Pages;

internal static class TimelinePageSupportSelfTest
{
    private static int _assertions;

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException("FAIL " + message);
        _assertions++;
        Console.WriteLine("PASS " + message);
    }

    public static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        if (args.Length != 1 || Directory.Exists(args[0]))
            throw new ArgumentException("必须传一个尚不存在的隔离夹具目录。");
        string root = Path.GetFullPath(args[0]);
        Directory.CreateDirectory(root);
        TestPresentation();
        TestFeedback();
        TestDiscovery(root);
        TestServiceRefusal(root);
        Console.WriteLine($"PASS 合计 {_assertions} 条断言；未执行 Python 转换、剪映 DLL 或 WinUI。");
        return 0;
    }

    private static void TestPresentation()
    {
        var draft = new DraftEntry { Title = "子时间线中文长名", IsSubTimeline = true,
            JsonPath = "草稿路径", OutputDirectory = "默认输出" };
        var project = new ProjectEntry { Drafts = new List<DraftEntry> { draft } };
        Check(TimelinePageSupport.Flatten(new[] { project }).Single() == draft, "收平列表不复制分叉领域模型");
        Check(TimelinePageSupport.Flatten(Array.Empty<ProjectEntry>()).Count == 0, "空工程列表");
        Check(draft.DisplayTitle == "  └ 子时间线中文长名", "子时间线 DisplayTitle 仅一层前缀");
        TimelinePageSupport.Flatten(new[] { project });
        Check(draft.Title == "子时间线中文长名" && draft.DisplayTitle == "  └ 子时间线中文长名", "反复收平不改写 Title");
        var options = TimelinePageSupport.CreateOptions("草稿根", 1, "  自定义输出  ", false);
        Check(options.TimecodeMode == 1 && options.OutputDirectory == "自定义输出", "NDF 与可编辑输出参数");
        Check(options.DraftRoot == "草稿根" && !options.OpenOutputAfterConvert, "来源与打开选项快照");
        Check(TimelinePageSupport.CreateOptions("", 19, "", true).TimecodeMode == 0, "未知模式回到首项 DF");
        Check(TimelinePageSupport.OutputFor(draft, "   ") == "默认输出", "空白输出回到草稿默认目录");
        Check(TimelinePageSupport.OutputFor(draft, "  自定  ") == "自定", "手动输出覆盖默认值");
        Check(TimelinePageSupport.NormalizeOutputForService(@"C:\") == @"C:\.", "盘符根目录保持原目录且不以反斜杠结束");
        Check(TimelinePageSupport.NormalizeOutputForService(@"\\服务器\共享\") == @"\\服务器\共享\.", "UNC 根目录保持原共享路径");
        Check(TimelinePageSupport.NormalizeOutputForService(@"C:\中文 path\") == @"C:\中文 path\.", "中文空格尾分隔符安全适配");
        Check(TimelinePageSupport.NormalizeOutputForService(@"C:\输出") == @"C:\输出", "无尾反斜杠不改路径");
        Check(TimelinePageSupport.RulerTime(4_004_000, 6, 6) == TimeSpan.FromMilliseconds(4004), "预览末刻度 4.004 秒不截成 4.003");
        TimeSpan exactLast = TimelinePageSupport.RulerTime(4_003_499, 6, 6);
        Check(exactLast == TimeSpan.FromTicks(4_003_499 * (TimeSpan.TicksPerMillisecond / 1000))
            && exactLast >= TimeSpan.FromTicks(4_003_499 * 10),
            "短片末刻度等于精确时长且不短于真实时长");
        Check(TimelinePageSupport.RulerTime(3_000, 1, 2).TotalMilliseconds == 2, "中间刻度按毫秒四舍五入");
        Check(TimelinePageSupport.FormatRulerTime(TimeSpan.FromMilliseconds(75432), 75.432) == "01:15.432",
            "长片标尺标签保留毫秒");
        Check(TimelinePageSupport.FormatRulerTime(TimeSpan.FromMilliseconds(3661004), 3661.004) == "01:01:01.004",
            "超一小时标尺标签保留毫秒");
        var clips = Enumerable.Range(1, 10).Select(index => new Stage4Clip("V" + index, 0, 1, "片段", [])).ToArray();
        var preview = TimelinePageSupport.PreviewLanes(clips);
        Check(preview.Rows.Distinct().Count() == 8 && preview.Hidden == 2, "超出画布的两条轨道明确计数");
        Check(TimelinePageSupport.PreviewLanes(clips.Take(3)).Rows.Contains("V3"), "第三条视频轨道单独显示");
        options.OutputDirectory = "改后";
        Check(draft.OutputDirectory == "默认输出", "选项快照不改草稿默认路径");
        var success = new ConvertResult { Success = true, Message = "完成" };
        var failure = new ConvertResult { Message = "转换失败：videoeditor.dll 版本不匹配" };
        Check(TimelinePageSupport.DescribeResult(success, false, "目录甲").Contains("需在达芬奇中检查"), "服务成功仍需达芬奇验收");
        Check(TimelinePageSupport.DescribeResult(success, true, "目录甲").Contains("较晚的取消请求"), "晚取消不抹掉真实成功");
        string failed = TimelinePageSupport.DescribeResult(failure, false, "目录乙");
        Check(failed.Contains("转换失败") && failed.Contains("未发布"), "失败明确说明未发布");
        Check(TimelinePageSupport.DescribeFailure(failure.Message).Contains("导出不加密的草稿"), "转换失败给出可执行建议");
        string cancelled = TimelinePageSupport.DescribeResult(failure, true, "目录丙");
        Check(cancelled.Contains("已取消") && cancelled.Contains("未发布"), "取消状态明确");
    }

    private static void TestFeedback()
    {
        var feedback = new TimelineFeedback();
        Check(feedback.TakeProgress() is null, "无回调不伪造进度");
        var progress = new ConvertProgress { Percent = 35, Message = "生成基础 XML" };
        feedback.ReportProgress(progress);
        progress.Percent = 100;
        progress.Message = "改后";
        var actual = feedback.TakeProgress();
        Check(actual is not null && actual.Percent == 35 && actual.Message == "生成基础 XML", "进度回调取值快照");
        Check(feedback.TakeProgress() is null, "进度消费后不重放");
        feedback.ReportProgress(new ConvertProgress { Percent = 5, Message = "读取" });
        feedback.ReportProgress(new ConvertProgress { Percent = 20, Message = "解密" });
        Check(feedback.TakeProgress()?.Percent == 20, "高频进度只保留最新阶段");
        feedback.Log("转换失败：缺少草稿");
        Parallel.For(0, 1000, i => feedback.Log("普通日志 " + i));
        Check(feedback.RetainedLineCount == TimelineFeedback.LineLimit, "并行日志队列有界");
        Check(feedback.FirstProblem == "转换失败：缺少草稿", "首条错误不被新日志挤掉");
        Check(feedback.DescribeLog().Contains("已省略 921 条"), "省略日志明确计数");
        Check(feedback.DescribeLog().Contains("首条异常提示：转换失败"), "日志区保留首条错误");
        var pathLog = new TimelineFeedback();
        pathLog.Log("推荐导入：D:/warning-已验收/error/失败.xml");
        pathLog.Log("转换完成：D:/异常/缺失");
        Check(pathLog.FirstProblem.Length == 0, "成功日志中的路径不参与错误判断");
        pathLog.Log("警告：素材时间码读取失败");
        Check(pathLog.FirstProblem.StartsWith("警告"), "真实警告前缀仍可见");
        var zeroWarnings = new TimelineFeedback();
        zeroWarnings.Log("Warnings:0");
        Check(zeroWarnings.FirstProblem.Length == 0, "转换器零警告摘要不升级异常");
        Check(zeroWarnings.RetainedLineCount == 1 && zeroWarnings.DescribeLog().Contains("Warnings:0"), "零警告摘要仍保留原始日志");
        var spacedZero = new TimelineFeedback();
        spacedZero.Log("  wArNiNgS: 0  ");
        Check(spacedZero.FirstProblem.Length == 0, "零警告摘要允许大小写与空格");
        zeroWarnings.Log("Warnings:2");
        Check(zeroWarnings.FirstProblem == "Warnings:2", "零摘要之后的正数警告不能被吞掉");
        var positiveWarnings = new TimelineFeedback();
        positiveWarnings.Log("Warnings:12");
        Check(positiveWarnings.FirstProblem == "Warnings:12", "多位正数警告仍升级异常");
        var warningAfterZero = new TimelineFeedback();
        warningAfterZero.Log("Warnings:0");
        warningAfterZero.Log("WARNING: version mismatch");
        Check(warningAfterZero.FirstProblem == "WARNING: version mismatch", "零摘要之后的真实英文告警仍可见");
        var mixedWarning = new TimelineFeedback();
        mixedWarning.Log("Warnings:0 WARNING: version mismatch");
        Check(mixedWarning.FirstProblem.Contains("WARNING: version mismatch"), "零计数前缀不能屏蔽同条真实告警");
        var mixedError = new TimelineFeedback();
        mixedError.Log("Warnings:0 error: missing videoeditor.dll");
        Check(mixedError.FirstProblem.Contains("error:"), "零计数前缀不能屏蔽同条工具错误");
        var english = new TimelineFeedback();
        english.Log("WARNING: version mismatch");
        Check(english.FirstProblem.Contains("WARNING"), "英文工具异常不忽略");
        english.Log("\n");
        Check(english.RetainedLineCount == 1, "不积压空日志");
        english.Log(new string('长', 5000));
        Check(english.DescribeLog().Length < 3000 && english.DescribeLog().Contains("已截断"), "过长日志有界且告知截断");
    }

    private static void TestDiscovery(string fixture)
    {
        string root = Path.Combine(fixture, "发现");
        string project = Path.Combine(root, "工程甲");
        string main = Put(project, "draft_content.json", "{}");
        string timeline = Put(Path.Combine(project, "Timelines", "clip-id"), "draft_content.json", "{}");
        Put(Path.Combine(project, "Timelines"), "project.json", "{\"timelines\":[{\"id\":\"clip-id\",\"name\":\"命名子时间线\"}]}");
        Put(Path.Combine(root, "Resources"), "draft_content.json", "{}");
        string depth = root;
        for (int i = 1; i <= 5; i++)
        {
            depth = Path.Combine(depth, "层" + i);
            if (i >= 4) Put(depth, "draft_content.json", "{}");
        }
        var originals = Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(p => p, p => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p))));
        var service = new DraftDiscoveryService();
        var drafts = TimelinePageSupport.Flatten(service.Scan(root));
        Check(drafts.Count == 3, "真实发现包含主稿、子稿、深度4并排除深度5与跳过目录");
        Check(drafts.Any(d => d.JsonPath == main) && drafts.Any(d => d.JsonPath == timeline), "发现完整来源路径");
        Check(drafts.Single(d => d.IsSubTimeline).DisplayTitle == "  └ 命名子时间线", "真实 project.json 子时间线名");
        Check(drafts.All(d => !Directory.Exists(d.OutputDirectory)), "发现不创建转换输出目录");
        Check(service.Scan(main).Single().DraftCount == 1, "直接拖入 draft_content.json 只发现一条");
        try { service.Scan(Path.Combine(fixture, "不存在")); Check(false, "缺失路径必须明确拒绝"); }
        catch (DirectoryNotFoundException) { Check(true, "缺失路径明确拒绝"); }
        Check(service.Scan(string.Empty).Count == 0, "旧发现服务空路径");
        Check(originals.All(p => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p.Key))) == p.Value), "发现前后草稿文件字节不变");
        Check(TimelinePageSupport.Flatten(service.Scan(root)).Single(d => d.IsSubTimeline).DisplayTitle == "  └ 命名子时间线", "重复扫描不叠加前缀");
    }

    private static void TestServiceRefusal(string fixture)
    {
        string output = Path.Combine(fixture, "拒绝不应创建");
        var feedback = new TimelineFeedback();
        var service = new ResolveConversionService();
        var result = service.Convert(new DraftEntry { OutputDirectory = output }, new ResolveOptions(),
            feedback.ReportProgress, feedback.Log, () => false);
        Check(!result.Success && result.Message.Contains("请先选择"), "服务拒绝空草稿路径");
        Check(!Directory.Exists(output) && result.OutputDirectory.Length == 0, "拒绝时不创建目录");
        Check(feedback.TakeProgress() is null && feedback.FirstProblem.Contains("转换失败"), "服务拒绝可见且不报成功进度");
        var empty = service.Convert(null!, new ResolveOptions(), feedback.ReportProgress, feedback.Log, () => false);
        Check(!empty.Success && empty.Message.Contains("请先选择"), "服务拒绝空草稿");
    }

    private static string Put(string directory, string name, string text)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, name);
        File.WriteAllText(path, text);
        return path;
    }
}
