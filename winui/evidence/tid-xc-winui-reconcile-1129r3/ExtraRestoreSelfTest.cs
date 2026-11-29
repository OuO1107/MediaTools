#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using MediaTools.Core.Platform;
using MediaTools.Core.Settings;
using MediaTools.Modules.Sorter;
using MediaTools.WinUI.Pages;

internal static class ExtraRestoreSelfTest
{
    private static int _checks;
    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
        _checks++;
        Console.WriteLine("PASS " + name);
    }

    public static void Main()
    {
        // Linux 实扫只能覆盖既有服务的单组分隔符路径；多组展示用真实领域模型单独验证，不修改服务算法。
        var summary = new ScanSummary
        {
            Groups = new List<GroupSummary> {
                new GroupSummary { Name = "组甲" }, new GroupSummary { Name = "组乙" }, new GroupSummary { Name = "空组" } },
            Files = new List<MediaFile> {
                File("组甲", MediaOrientation.Horizontal, 1024), File("组甲", MediaOrientation.Vertical, 2048),
                File("组甲", MediaOrientation.Square, 3072), File("组甲", MediaOrientation.Image, 4096),
                File("组甲", MediaOrientation.Unknown, 512), File("组甲", MediaOrientation.Horizontal, 128, review: true),
                File("组乙", MediaOrientation.Horizontal, 1048576), File("组乙", MediaOrientation.Image, 2048),
                File("组乙", MediaOrientation.Unknown, -1, known: false) }
        };
        var rows = SorterPageSupport.BuildScanGroups(summary);
        Check(rows.Count == 3 && rows.Select(row => row.Name).SequenceEqual(new[] { "组甲", "组乙", "空组" }), "多组顺序与空组保留");
        var first = rows[0];
        Check(first.HorizontalText == "横版  1 个 · 1 KiB", "组甲横版数与体量，不计待确认项");
        Check(first.VerticalText == "竖版  1 个 · 2 KiB", "组甲竖版数与体量");
        Check(first.SquareText == "方版  1 个 · 3 KiB", "组甲方版数与体量");
        Check(first.ImageText == "图片  1 个 · 4 KiB", "组甲图片数与体量");
        Check(first.AttentionText.Contains("2 个 · 640 B"), "无法识别与待确认单列，不混入四类");
        Check(rows[1].HorizontalText == "横版  1 个 · 1 MiB" && rows[1].ImageText == "图片  1 个 · 2 KiB", "组乙不串入组甲文件");
        Check(rows[1].VerticalText == "竖版  0 个 · 0 B" && rows[1].SquareText == "方版  0 个 · 0 B", "缺少类别明确为零");
        Check(rows[1].AttentionText.Contains("1 个 · 0 B") && rows[1].AttentionText.Contains("体量未能确认"), "未知体量不负数并明示未确认");
        Check(rows[2].HorizontalText == "横版  0 个 · 0 B" && rows[2].AttentionText.Length == 0, "空组零计数无伪造告警");
        Check(SorterPageSupport.BuildScanGroups(new ScanSummary()).Count == 0, "空扫描不制造分组");
        Check(SorterPageSupport.FormatBytes(1L << 40) == "1 TiB", "大体量保持64位精度单位");
        var options = new SorterOptions();
        string original = SorterPageSupport.CreateScanSignature(@"C:\素材", options, true, new ToolOptions());
        Check(original != SorterPageSupport.CreateScanSignature(@"C:\素材", options, true, new ToolOptions { FfprobePath = "新ffprobe" }), "ffprobe路径改变作废扫描");
        Check(original != SorterPageSupport.CreateScanSignature(@"C:\素材", options, true, new ToolOptions { FfmpegPath = "新ffmpeg" }), "ffmpeg路径改变作废扫描");
        options.LastRoot = "最近目录索引";
        Check(original == SorterPageSupport.CreateScanSignature(@"C:\素材", options, true, new ToolOptions()), "最近目录索引不影响扫描参数");
        var candidate = new ToolStatus { Found = true, Path = "仅测试判定不执行" };
        Check(!TimelinePageSupport.EvaluatePython(candidate, new ProcessResult { ExitCode = 0, Stdout = "Python 3.13.1", Cancelled = true }).Found, "取消的Python检查不视为可用");
        Check(!TimelinePageSupport.EvaluatePython(new ToolStatus(), new ProcessResult { ExitCode = 0, Stdout = "Python 3.13.1" }).Found, "不存在的Python不能凭版本文本判可用");
        bool cancelled = false;
        try { TimelinePageSupport.ProbePython(new ToolOptions(), () => true); }
        catch (OperationCanceledException) { cancelled = true; }
        Check(cancelled, "Python检查启动前取消不启动进程");
        Console.WriteLine("PASS_EXTRA_RESTORE_SELFTEST checks=" + _checks);
    }

    private static MediaFile File(string group, MediaOrientation category, long size, bool review = false, bool known = true) =>
        new MediaFile { Group = group, Category = category, IsVideo = category != MediaOrientation.Image,
            SourceLength = size, SourceStateKnown = known, Review = review };
}
