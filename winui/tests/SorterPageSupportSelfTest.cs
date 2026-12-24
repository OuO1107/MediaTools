#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using MediaTools.Core.Settings;
using MediaTools.Modules.Sorter;
using MediaTools.WinUI.Pages;
using MediaTools.WinUI.Win2D;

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
        string partialUndo = SorterPageSupport.DescribeUndo(true, 3, "跳过 2 项", 2);
        Require(partialUndo.Contains("恢复原件 3") && partialUndo.Contains("跳过 2")
            && partialUndo.Contains("失败批次 0") && partialUndo.Contains("跳过 2 项"), "逐项跳过撤销数量与原因展示");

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

        RunFlightFeedbackAndEngineTests();

        Console.WriteLine("PASS_SORTER_PAGE_SUPPORT checks=" + _checks);
        Console.WriteLine("只验证真实展示/反馈代码；未执行整理或撤销文件操作，未运行 WinUI。");
    }

    private static void RunFlightFeedbackAndEngineTests()
    {
        // 1. SorterFeedback 增量排空：直接按方向识别走 identify，按后缀或复用扫描走 copy
        var dirFb = new SorterFeedback();
        dirFb.ReportProgress(new SortProgress { Stage = "identify", CompletedSlot = 0, TotalPlanned = 12, Percent = 8, IsBatchProgress = true });
        dirFb.ReportProgress(new SortProgress { Stage = "identify", CompletedSlot = 1, TotalPlanned = 12, Percent = 16, IsBatchProgress = true });
        dirFb.ReportProgress(new SortProgress { Stage = "identify", CompletedSlot = 0, TotalPlanned = 12, Percent = 25, IsBatchProgress = true });
        dirFb.ReportProgress(new SortProgress { Stage = "identify", CompletedSlot = 4, TotalPlanned = 12, Percent = 33, IsBatchProgress = true });
        // 原已在待确认的项在 copy 阶段复报 (PreviousSlot=4, CompletedSlot=4) 不得重复计数
        dirFb.ReportProgress(new SortProgress { Stage = "copy", CompletedSlot = 4, PreviousSlot = 4, TotalPlanned = 12, Percent = 42, IsBatchProgress = true });
        // 原为横版在 copy 阶段失败新转入待确认 (PreviousSlot=0, CompletedSlot=4) 应补发一次
        dirFb.ReportProgress(new SortProgress { Stage = "copy", CompletedSlot = 4, PreviousSlot = 0, TotalPlanned = 12, Percent = 50, IsBatchProgress = true });
        // report 阶段的 TotalPlanned=1 不得覆盖真实待处理总数 12
        dirFb.ReportProgress(new SortProgress { Stage = "report", TotalPlanned = 1, Percent = 98, IsBatchProgress = true });
        SorterFlightBatch dirBatch = dirFb.TakeFlightBatch(preferCopyStage: false);
        Require(dirBatch.HasDeltas && dirBatch.Deltas[0] == 2 && dirBatch.Deltas[1] == 1 && dirBatch.Deltas[4] == 2 && dirBatch.TotalPlanned == 12,
            "直接按方向模式不重复计入原待确认项、正确补发新转入待确认项且 report 阶段不覆盖总文件数");
        Require(!dirFb.TakeFlightBatch(preferCopyStage: false).HasDeltas, "增量排空后不再重复发射");

        // 复用预扫描时(preferCopyStage=true)，copy 阶段保留全部待确认项计数
        var reuseFb = new SorterFeedback();
        reuseFb.ReportProgress(new SortProgress { Stage = "copy", CompletedSlot = 0, PreviousSlot = 0, TotalPlanned = 5, Percent = 40, IsBatchProgress = true });
        reuseFb.ReportProgress(new SortProgress { Stage = "copy", CompletedSlot = 4, PreviousSlot = 4, TotalPlanned = 5, Percent = 60, IsBatchProgress = true });
        SorterFlightBatch reuseBatch = reuseFb.TakeFlightBatch(preferCopyStage: true);
        Require(reuseBatch.HasDeltas && reuseBatch.Deltas[0] == 1 && reuseBatch.Deltas[4] == 1 && reuseBatch.TotalPlanned == 5,
            "复用预扫描走 copy 阶段时完整保留全部待确认项");

        var extFb = new SorterFeedback();
        extFb.ReportProgress(new SortProgress { Stage = "copy", CompletedDeltas = new[] { 3, 0, 0, 2, 0 }, TotalPlanned = 50, Percent = 10, IsBatchProgress = true });
        SorterFlightBatch extBatch = extFb.TakeFlightBatch(preferCopyStage: true);
        Require(extBatch.HasDeltas && extBatch.Deltas[0] == 3 && extBatch.Deltas[3] == 2 && extBatch.TotalPlanned == 50,
            "按后缀模式正确排空节流周期内的 CompletedDeltas");

        // 2. SorterFlightEngine：单项飞入 + 并发多类同时飞入 + 轨迹起终点校验
        var engine = new SorterFlightEngine();
        static (Vector2 Start, Vector2 Control, Vector2 Target) FakePath(CategoryBlockKind kind, int cursor, int batch)
        {
            var start = new Vector2(200 + (cursor % 5) * 20, 40);
            var target = new Vector2(80 + (int)kind * 110, 260);
            var control = new Vector2((start.X + target.X) * 0.5f, 120);
            return (start, control, target);
        }

        engine.EnqueueDeltas(new[] { 1, 0, 0, 0, 0 }, nowMs: 100, animationsEnabled: true, FakePath);
        Require(engine.ActiveFlights.Count == 1 && engine.ActiveFlights[0].Kind == CategoryBlockKind.Horizontal && engine.ActiveFlights[0].Weight == 1,
            "单个横版完成时发射 1 个横版块");
        Require(engine.InFlightCount(0) == 1 && engine.SettledCount(0) == 0, "在途未着陆前计入 InFlight");

        SorterFlightEngine.Evaluate(engine.ActiveFlights[0], 100, out Vector2 p0, out _, out float op0, out _);
        SorterFlightEngine.Evaluate(engine.ActiveFlights[0], 280, out Vector2 pMid, out float scMid, out float opMid, out _);
        SorterFlightEngine.Evaluate(engine.ActiveFlights[0], 100 + engine.ActiveFlights[0].DurationMs, out Vector2 pEnd, out float scEnd, out float opEnd, out float rotEnd);
        Require(Vector2.Distance(p0, engine.ActiveFlights[0].Start) < 0.01f && op0 == 0f, "起飞初帧位于起点");
        Require(opMid == 1f && scMid >= 0.84f && scMid <= 1.05f && pMid.Y > p0.Y && pMid.Y < pEnd.Y, "飞行中段沿拱形轨迹平滑移动");
        Require(Vector2.Distance(pEnd, engine.ActiveFlights[0].Target) < 0.01f && Math.Abs(scEnd - 1f) < 0.01f && opEnd == 1f && Math.Abs(rotEnd) < 0.001f,
            "着陆终帧精确命中目标槽位并回正");

        // 并发多类型同时飞来
        engine.EnqueueDeltas(new[] { 2, 2, 1, 2, 0 }, nowMs: 140, animationsEnabled: true, FakePath);
        Require(engine.ActiveFlights.Count == 8 && !engine.IsAggregating, "并发 7 项完成时同时在空独立飞向各自目标区");
        Require(engine.TotalAccounted == 8, "并发发射后总账严格守恒");

        // 推进到全部着陆
        bool stillFlying = engine.Advance(1000);
        Require(!stillFlying && engine.ActiveFlights.Count == 0 && engine.TotalSettled == 8
            && engine.SettledCount(0) == 3 && engine.SettledCount(1) == 2 && engine.SettledCount(2) == 1 && engine.SettledCount(3) == 2,
            "全部着陆后分类区计数精确一致");
        Require(engine.LandingPulse(0, 1020) > 0f && engine.LandingPulse(0, 1300) == 0f, "着陆微反馈在 160ms 内柔和回落");

        // 3. 大批量自动降级聚合 + 5000 项压力并发不破上限且零丢数
        var bulk = new SorterFlightEngine();
        bulk.EnqueueDeltas(new[] { 1800, 1200, 300, 1650, 50 }, nowMs: 500, animationsEnabled: true, FakePath);
        Require(bulk.IsAggregating, "大批量突增自动触发聚合降级");
        Require(bulk.ActiveFlights.Count <= SorterFlightEngine.MaxActiveFlights && bulk.ActiveFlights.Count >= 5,
            $"同屏飞行数严格受控且覆盖五类：{bulk.ActiveFlights.Count}");
        Require(bulk.ActiveFlights.Any(t => t.Weight > 1), "聚合包携带 Weight>1 合并权重");
        Require(bulk.TotalAccounted == 5000, $"5000 项突发后总计数零丢失：{bulk.TotalAccounted}");

        // 连续多波超高频并发冲击，验证任何时刻 ActiveFlights 不突破硬上限
        for (int wave = 1; wave <= 12; wave++)
        {
            bulk.EnqueueDeltas(new[] { 40, 35, 10, 25, 2 }, nowMs: 500 + wave * 30, animationsEnabled: true, FakePath);
            Require(bulk.ActiveFlights.Count <= SorterFlightEngine.MaxActiveFlights,
                $"第 {wave} 波连续突发仍不超过 MaxActiveFlights");
        }
        bulk.Advance(3000);
        Require(!bulk.HasActiveFlights && bulk.TotalSettled == 5000 + 12 * 112
            && bulk.SettledCount(0) == 1800 + 12 * 40
            && bulk.SettledCount(1) == 1200 + 12 * 35
            && bulk.SettledCount(2) == 300 + 12 * 10
            && bulk.SettledCount(3) == 1650 + 12 * 25
            && bulk.SettledCount(4) == 50 + 12 * 2,
            "连续大批量冲击结束后五桶计数完全守恒");

        // 4. 关闭动画时零飞行粒子直接落位
        var reduced = new SorterFlightEngine();
        reduced.EnqueueDeltas(new[] { 5, 3, 1, 2, 0 }, nowMs: 100, animationsEnabled: false, FakePath);
        Require(!reduced.HasActiveFlights && reduced.TotalSettled == 11, "系统关闭动画时直接静默落位不生成飞行块");
    }
}
