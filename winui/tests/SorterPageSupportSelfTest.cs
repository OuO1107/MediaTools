#nullable enable

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MediaTools.Core.Settings;
using MediaTools.Modules.Sorter;
using MediaTools.WinUI.Pages;

internal static class SorterPageSupportSelfTest
{
    private static int _checks;

    private static void Require(bool value, string message)
    {
        _checks++;
        if (!value) throw new InvalidOperationException(message);
    }

    public static void Run()
    {
        var options = new SorterOptions
        {
            SortByOrientation = true, OrientationMode = 1, GroupMode = 2, Workers = 7,
            AccurateSamples = 8, DeleteOriginalsAfterVerify = true
        };
        string description = SorterPageSupport.DescribeOptions(options);
        foreach (string word in new[] { "准确", "按日期分组" })
            Require(description.Contains(word), "摘要遗漏：" + word);
        Require(options.Workers == 7 && options.DeleteOriginalsAfterVerify, "摘要不得改选项");
        Require(SorterPageSupport.DescribeAdvancedOptions(options).Contains("7")
            && SorterPageSupport.DescribeAdvancedOptions(options).Contains("最多三帧"), "高级摘要遗漏并发或准确模式说明");
        string initialSignature = SorterPageSupport.CreateScanSignature("C:\\素材", options, true);
        options.AccurateSamples = 3;
        Require(SorterPageSupport.CreateScanSignature("C:\\素材", options, true) == initialSignature,
            "未接入的旧抽帧设置不影响扫描缓存签名");
        options.AccurateSamples = 8;
        options.OrientationMode = 0;
        options.GroupMode = 0;
        options.DeleteOriginalsAfterVerify = false;
        description = SorterPageSupport.DescribeOptions(options);
        Require(description.Contains("快速") && description.Contains("自动识别日期文件夹"), "快速模式说明不完整");
        options.GroupMode = 1;
        Require(SorterPageSupport.DescribeOptions(options).Contains("整个选中目录一组"), "组别映射错误");

        var files = new List<MediaFile>
        {
            new MediaFile { IsVideo = true, Category = MediaOrientation.Horizontal, ProbeSource = "extension-only" },
            new MediaFile { IsVideo = true, Category = MediaOrientation.Vertical, ProbeSource = "extension-only" },
            new MediaFile { IsVideo = true, Category = MediaOrientation.Square, ProbeSource = "extension-only" },
            new MediaFile { IsVideo = true, Category = MediaOrientation.Unknown, ProbeSource = "extension-only" },
            new MediaFile { IsVideo = true, Category = MediaOrientation.Review, Review = true, ProbeSource = "extension-only" },
            new MediaFile { IsVideo = false, Category = MediaOrientation.Image },
            // 分类识别数不能伪装为成功搬运数；即使文件后续搬运失败，分类仍按服务数据展示。
            new MediaFile { IsVideo = true, Category = MediaOrientation.Horizontal, Error = "复制失败", ProbeSource = "extension-only" }
        };
        var result = new SortResult { Success = true, Copied = 4, Skipped = 2, Review = 3, Message = "服务返回消息" };
        string summary = SorterPageSupport.DescribeResult(result);
        foreach (string word in new[] { "已整理 4", "跳过 2", "需人工确认 3" })
            Require(summary.Contains(word), "结果不得重算服务返回计数：" + word);
        Require(SorterPageSupport.ResolveResultState(result, true) == SorterViewState.Completed,
            "取消请求晚于最后一次服务取消点时，应以服务成功为终态，自动打开另行禁止");
        result.Message = "完成：复制 4，跳过 2，需人工确认 3";
        summary = SorterPageSupport.DescribeResult(result);
        Require(summary.IndexOf("复制 4", StringComparison.Ordinal) == summary.LastIndexOf("复制 4", StringComparison.Ordinal),
            "服务摘要与页面计数不得重复两行");
        int[] counts = SorterPageSupport.GetCategoryCounts(files);
        Require(counts[0] == 4 && counts[1] == 0 && counts[2] == 0 && counts[3] == 1 && counts[4] == 2,
            "后缀模式按视频/图片/待处理统计，不把旧方向标签当分类");

        var groupFiles = new List<MediaFile>
        {
            new MediaFile { Path = "clip.mp4", Group = "20261216", IsVideo = true, Category = MediaOrientation.Horizontal, SourceLength = 1024, SourceStateKnown = true },
            new MediaFile { Path = "photo.jpg", Group = "20261216", IsVideo = false, Category = MediaOrientation.Image, SourceLength = 2048, SourceStateKnown = true }
        };
        var groupRows = SorterPageSupport.BuildScanGroups(new ScanSummary
        {
            Files = groupFiles,
            Groups = new List<GroupSummary> { new GroupSummary { Name = "20261216", Status = "按后缀整理", VideoCount = 1, ImageCount = 1 } }
        });
        Require(groupRows.Count == 1 && groupRows[0].SummaryText.Contains("视频") && groupRows[0].SummaryText.Contains("图片")
            && groupRows[0].SummaryText.Contains("1 个"), "压缩千行列表视觉元素后仍完整绑定视频与图片摘要");
        var directionRows = SorterPageSupport.BuildScanGroups(new ScanSummary
        {
            Files = groupFiles,
            Groups = new List<GroupSummary> { new GroupSummary { Name = "20261216", Status = "按方向整理", VideoCount = 1, ImageCount = 1 } }
        });
        Require(directionRows.Single().SummaryText.Contains("横版") && directionRows.Single().SummaryText.Contains("待确认")
            && directionRows.Single().AttentionText.Length == 0
            && directionRows.Single().SummaryText.Split("待确认", StringSplitOptions.None).Length - 1 == 1,
            "紧凑方向摘要保留五类计数且待确认提示只显示一次");

        files.Add(new MediaFile { IsVideo = false, Category = MediaOrientation.Image, Review = true, Error = "待核对" });
        counts = SorterPageSupport.GetCategoryCounts(files);
        Require(counts[3] == 1 && counts[4] == 3, "需确认的图片不能塞进已分类图片占比");
        result.Success = false;
        Require(SorterPageSupport.ResolveResultState(result, true) == SorterViewState.Stopped
            && SorterPageSupport.ResolveResultState(result, false) == SorterViewState.Failed,
            "服务未完成时区分停止与失败，不留成功状态");
        result.Copied = 0;
        result.Skipped = 0;
        result.Review = 0;
        result.Message = "已取消。";
        summary = SorterPageSupport.DescribeResult(result);
        Require(summary.Contains("计数未知") && summary.Contains("清单") && !summary.Contains("复制 0"),
            "准确模式中断时默认零不能伪装成实际执行数量");
        Require(SorterPageSupport.ReportWarning(result).Length == 0, "失败已有原因时不能另造报告失败");
        result.Success = true;
        Require(SorterPageSupport.DescribeResult(result).Contains("报告未生成"), "成功但报告缺失不能报无条件完成");
        Require(SorterPageSupport.ReportWarning(result).Contains("具体原因"), "不能编造服务未提供的报告失败原因");
        result.ReportPath = "服务报告.json";
        Require(SorterPageSupport.ReportWarning(result).Length == 0, "有效报告不应误报缺失");
        Require(SorterPageSupport.DescribeFileProblems(files).Contains("复制失败"), "不能只依赖日志关键词而漏掉文件错误");
        var conflict = new List<MediaFile> { new MediaFile { Path = "测试素材", Error = "原素材归置同名冲突，保留原件" } };
        Require(SorterPageSupport.DescribeFileProblems(conflict).Contains("原素材归置同名冲突"), "同名冲突必须直接展示");
        Require(SorterPageSupport.DescribeFileProblems(new List<MediaFile>()).Length == 0, "无错误文件不能假造冲突");

        string undone = SorterPageSupport.DescribeUndo(true, 5, "完成");
        Require(undone.Contains("恢复原件 5") && undone.Contains("失败批次 0"), "撤销成功计数错误");
        string stopped = SorterPageSupport.DescribeUndo(false, 2, "同名冲突，拒绝覆盖");
        Require(stopped.Contains("恢复原件 2") && stopped.Contains("失败/停止批次 1")
            && stopped.Contains("逐文件失败数未提供") && stopped.Contains("同名冲突"), "不能伪造逐文件失败数或吞掉原因");

        var identifyOnly = new SorterFeedback();
        identifyOnly.ReportProgress(new SortProgress { Percent = 100, Message = "识别 62 / 62；会话复用 0" });
        Require(identifyOnly.TakeProgress()!.Percent < 100, "识别62/62后尚未搬运，整批进度不得满格");

        var feedback = new SorterFeedback();
        Require(feedback.TakeProgress() is null, "不得造初始百分比");
        var progress = new SortProgress { Percent = 27, Message = "处理 27 / 100", IsBatchProgress = true };
        feedback.ReportProgress(progress);
        progress.Percent = 88;
        Require(feedback.TakeProgress()!.Percent == 27, "不保留可变服务对象的事后变更");
        Require(feedback.TakeProgress() is null, "进度只消费一次");
        var moving = new SortProgress { IsBatchProgress = true, Percent = 37, Counts = new[] { 15, 10, 5, 14, 2 }, Copied = 3 };
        feedback.ReportProgress(moving);
        moving.Counts[4] = 20;
        moving.Copied = 9;
        var snapshot = feedback.TakeProgress()!;
        Require(snapshot.Copied == 3 && snapshot.Counts![4] == 2 && snapshot.Percent == 37, "已整理、待确认和百分比必须来自同一帧");
        feedback.ReportProgress(new SortProgress { Message = "正在写报告" });
        Require(feedback.TakeProgress()!.Copied == 3, "纯消息不能抹掉已整理数");
        Require(SorterPageSupport.ResolveResultState(new SortResult { Cancelled = true }, false) == SorterViewState.Stopped,
            "已确认取消的批次不能显示为普通失败");
        feedback.ReportProgress(new SortProgress { Percent = 30, Message = "旧" });
        feedback.ReportProgress(new SortProgress { Percent = 0, Message = "下一阶段" });
        Require(feedback.TakeProgress()!.Message == "下一阶段", "未知阶段只呈现真实上游文字，不猜阶段或百分比");
        var accurate = new SorterFeedback();
        accurate.ReportProgress(new SortProgress { Percent = 100, Message = "识别 62 / 62；会话复用 0" });
        Require(accurate.TakeProgress()!.IsIndeterminate, "无整批比例的阶段仅显示不定条");
        accurate.ReportProgress(new SortProgress { Percent = 100, Message = "识别方向 62/62：样本.mp4" });
        Require(accurate.TakeProgress()!.IsIndeterminate, "方向识别消息不再被虚构成整批比例");
        accurate.ReportProgress(new SortProgress { Percent = 0, Message = "扫描完成：找到62个待处理视频" });
        Require(accurate.TakeProgress()!.Percent == 0, "阶段日志不再推算整批扫描比例");
        accurate.ReportProgress(new SortProgress { Percent = 57, Message = "方向分类阶段进度" });
        Require(accurate.TakeProgress()!.IsIndeterminate && accurate.TakeProgress() is null,
            "未标记为整批的进度不采信局部百分比");
        accurate.ReportProgress(new SortProgress { Percent = 100, Message = "识别 60 / 62；会话复用 0" });
        Require(accurate.TakeProgress()!.IsIndeterminate, "延迟阶段仍使用不定条");
        accurate.ReportProgress(new SortProgress { Percent = 100, Message = "校验副本 62/62：样本.mp4", IsBatchProgress = true });
        Require(accurate.TakeProgress()!.Percent == 99, "仅采信服务显式标记的整批百分比并留出结束边界");
        var native = new SorterFeedback();
        native.ReportProgress(new SortProgress { Percent = 100, Message = "识别 62 / 62；会话复用 0" });
        Require(native.TakeProgress()!.IsIndeterminate, "快速识别阶段不伪造整批比例");
        native.Log("识别阶段耗时：20ms");
        Require(native.TakeProgress() is null, "无上游回调日志不改写进度状态");
        native.ReportProgress(new SortProgress { Percent = 40, Message = "已执行 2/5", IsBatchProgress = true });
        Require(native.TakeProgress()!.Percent == 40, "带整批标记的服务进度保持百分比");
        feedback.Log("复制失败：原始原因必须保留");
        Parallel.For(0, 300, i => feedback.Log("普通消息 " + i));
        string log = feedback.DescribeLog();
        Require(log.Contains("原始原因必须保留"), "日志截断不能吞掉最早失败原因");
        Require(log.Contains("省略") && log.Contains("最近"), "日志上限必须明确提示");
        Require(feedback.FirstProblem.Contains("原始原因必须保留"), "错误必须直接可见");
        Require(feedback.RetainedLineCount <= SorterFeedback.LineLimit, "日志内存不应无界增长");
        Require(log.Length < 30000, "日志不能无界增长");
        feedback.Log(new string('长', 100000));
        Require(feedback.DescribeLog().Length < 30000, "单条日志也要设上限");

        Console.WriteLine("PASS_SORTER_PAGE_SUPPORT checks=" + _checks);
        Console.WriteLine("只验证真实展示/反馈代码；未执行整理或撤销文件操作，未运行 WinUI。");
    }
}
