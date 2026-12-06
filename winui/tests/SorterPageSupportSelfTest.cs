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

    public static void Main()
    {
        var options = new SorterOptions
        {
            OrientationMode = 1, GroupMode = 2, Workers = 7,
            AccurateSamples = 8, DeleteOriginalsAfterVerify = true
        };
        string description = SorterPageSupport.DescribeOptions(options);
        foreach (string word in new[] { "准确", "按日期分组", "7", "8", "开启" })
            Require(description.Contains(word), "摘要遗漏：" + word);
        Require(options.Workers == 7 && options.DeleteOriginalsAfterVerify, "摘要不得改选项");
        options.OrientationMode = 0;
        options.GroupMode = 0;
        options.DeleteOriginalsAfterVerify = false;
        description = SorterPageSupport.DescribeOptions(options);
        Require(description.Contains("快速") && description.Contains("自动识别日期文件夹")
            && description.Contains("关闭") && description.Contains("仅准确模式"), "快速模式说明不完整");
        options.GroupMode = 1;
        Require(SorterPageSupport.DescribeOptions(options).Contains("整个选中目录一组"), "组别映射错误");

        var files = new List<MediaFile>
        {
            new MediaFile { IsVideo = true, Category = MediaOrientation.Horizontal },
            new MediaFile { IsVideo = true, Category = MediaOrientation.Vertical },
            new MediaFile { IsVideo = true, Category = MediaOrientation.Square },
            new MediaFile { IsVideo = true, Category = MediaOrientation.Unknown },
            new MediaFile { IsVideo = true, Category = MediaOrientation.Review, Review = true },
            new MediaFile { IsVideo = false, Category = MediaOrientation.Image },
            // 分类识别数不能伪装为成功搬运数；即使文件后续搬运失败，分类仍按服务数据展示。
            new MediaFile { IsVideo = true, Category = MediaOrientation.Horizontal, Error = "复制失败" }
        };
        string categories = SorterPageSupport.DescribeCategories(files);
        foreach (string word in new[] { "横版 2", "竖版 1", "方版 1", "图片 1", "无法识别 1", "待确认分类 1", "识别统计" })
            Require(categories.Contains(word), "分类计数错误：" + word);
        Require(SorterPageSupport.DescribeCategories(new List<MediaFile>()).Contains("横版 0"), "空统计不得沿用旧计数");

        var result = new SortResult { Success = true, Copied = 4, Skipped = 2, Review = 3, Message = "服务返回消息" };
        string summary = SorterPageSupport.DescribeResult(result);
        foreach (string word in new[] { "复制 4", "跳过 2", "需人工确认 3" })
            Require(summary.Contains(word), "结果不得重算服务返回计数：" + word);
        Require(SorterPageSupport.ResolveResultState(result, true) == SorterViewState.Completed,
            "取消请求晚于最后一次服务取消点时，应以服务成功为终态，自动打开另行禁止");
        result.Message = "完成：复制 4，跳过 2，需人工确认 3";
        summary = SorterPageSupport.DescribeResult(result);
        Require(summary.IndexOf("复制 4", StringComparison.Ordinal) == summary.LastIndexOf("复制 4", StringComparison.Ordinal),
            "服务摘要与页面计数不得重复两行");
        int[] counts = SorterPageSupport.GetCategoryCounts(files);
        Require(counts[0] == 2 && counts[1] == 1 && counts[2] == 1 && counts[3] == 1 && counts[4] == 2,
            "比例带独立使用识别分类，未定分类单列，不冒充复制成功数量");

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
        result.ReportPath = "服务报告.csv";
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
        var progress = new SortProgress { Percent = 27, Message = "处理 27 / 100" };
        feedback.ReportProgress(progress);
        progress.Percent = 88;
        Require(feedback.TakeProgress()!.Percent == 54, "处理27/100应映射到搬运阶段，不保留可变服务对象");
        Require(feedback.TakeProgress() is null, "进度只消费一次");
        feedback.ReportProgress(new SortProgress { Percent = 30, Message = "旧" });
        feedback.ReportProgress(new SortProgress { Percent = 0, Message = "下一阶段" });
        Require(feedback.TakeProgress()!.Message == "下一阶段", "未知阶段只呈现真实上游文字，不猜阶段或百分比");
        var accurate = new SorterFeedback(accurate: true, deleteOriginals: true);
        accurate.ReportProgress(new SortProgress { Percent = 100, Message = "识别 62 / 62；会话复用 0" });
        Require(accurate.TakeProgress()!.Percent == 5, "准确模式预检完成不等于内容识别完成");
        accurate.ReportProgress(new SortProgress { Percent = 100, Message = "识别方向 62/62：样本.mp4" });
        Require(accurate.TakeProgress()!.Percent == 40, "内容识别结束保留搬运、核验与清理区间");
        accurate.Log("识别阶段耗时：12ms");
        Require(accurate.TakeProgress()!.Message.Contains("准备搬运"), "第一份复制回调前就应退出识别状态");
        accurate.Log("启动 Python 准确模式：只读夹具");
        accurate.TakeProgress();
        accurate.ReportProgress(new SortProgress { Percent = 0, Message = "扫描完成：找到62个待处理视频" });
        Require(accurate.TakeProgress()!.Percent == 40, "Python执行扫描不能把整批进度清零");
        accurate.ReportProgress(new SortProgress { Percent = 90, Message = "复制分类 31/62：样本.mp4" });
        Require(accurate.TakeProgress()!.Percent == 57, "搬运按真实31/62而非子进程局部percent换算");
        accurate.ReportProgress(new SortProgress { Percent = 100, Message = "识别 60 / 62；会话复用 0" });
        Require(accurate.TakeProgress() is null, "迟到的识别回调不能覆盖搬运阶段");
        accurate.ReportProgress(new SortProgress { Percent = 100, Message = "复制分类 62/62：样本.mp4" });
        Require(accurate.TakeProgress()!.Percent == 75, "搬运结束仍未完成核验");
        accurate.ReportProgress(new SortProgress { Percent = 100, Message = "校验副本 62/62：样本.mp4" });
        Require(accurate.TakeProgress()!.Percent == 85, "删除前核验结束仍未清理");
        accurate.ReportProgress(new SortProgress { Percent = 100, Message = "删除原位置素材 62/62：样本.mp4" });
        Require(accurate.TakeProgress()!.Percent == 94, "清理结束后仍需写入报告并完成清单收尾");
        accurate.ReportProgress(new SortProgress { Percent = 100, Message = "写入整理报告：服务.csv" });
        var reportProgress = accurate.TakeProgress()!;
        Require(reportProgress.Percent == 99 && reportProgress.Message.Contains("报告已写入"),
            "实际服务在报告写完后才回调；不得伪造删除后复核阶段，也不能提前100");
        accurate.ReportProgress(new SortProgress { Percent = 100, Message = "未知协议阶段" });
        Require(accurate.TakeProgress()!.IsIndeterminate, "未知上游阶段必须用不定条，不造进度");
        var native = new SorterFeedback();
        native.ReportProgress(new SortProgress { Percent = 100, Message = "识别 62 / 62；会话复用 0" });
        Require(native.TakeProgress()!.Percent == 40, "快速识别完成仅占识别区间");
        native.Log("识别阶段耗时：20ms");
        Require(native.TakeProgress()!.Percent == 40, "快速模式首文件搬运时文字及时切换");
        native.ReportProgress(new SortProgress { Percent = 100, Message = "处理 62 / 62" });
        Require(native.TakeProgress()!.Percent == 95, "快速搬运含核验后尚需报告与清单收尾");
        native.Log("搬运阶段耗时：10ms");
        Require(native.TakeProgress()!.Message.Contains("报告与清单"), "搬运结束不能继续显示搬运中");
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
