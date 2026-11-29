#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using MediaTools.Core.Platform;
using MediaTools.Core.Settings;
using MediaTools.Modules.Sorter;
using MediaTools.WinUI.Pages;

internal static class RestoreSelfTest
{
    private static int _checks;
    private static void Check(bool value, string name)
    {
        _checks++;
        if (!value) throw new InvalidOperationException(name);
        Console.WriteLine("PASS " + name);
    }

    public static void Main(string[] args)
    {
        string work = Path.GetFullPath(args[0]);
        string root = Path.Combine(work, "scan-run");
        var options = new SorterOptions { GroupMode = 0, Workers = 2, AccurateSamples = 5 };
        var ffprobe = new ToolStatus { Path = args[1], Found = true };
        var python = new ToolStatus();
        var service = new SorterService();
        var logs = new List<string>();
        ScanSummary scan = service.Scan(root, options, python, ffprobe, logs.Add);
        // 当前 Linux 仅作服务逻辑夹具；既有服务的日期分组分隔符是 Windows '\\'，所以此处只断言真实扫描结果，Windows 分组留给真机。
        Check(scan.TotalFiles == 6 && scan.Groups.Count == 1, "真实扫描：6个文件/1个分组（Linux夹具）");
        Check(!Directory.Exists(Path.Combine(root, "_orientation_sort_reports")), "事前扫描不创建报告与分类目录");
        Check(scan.Files.Count(file => file.Category == MediaOrientation.Horizontal) == 2
            && scan.Files.Count(file => file.Category == MediaOrientation.Vertical) == 1
            && scan.Files.Count(file => file.Category == MediaOrientation.Square) == 1
            && scan.Files.Count(file => !file.IsVideo) == 2, "真实视频三种方向与图片分类");
        var before = SorterPageSupport.BuildScanGroups(scan);
        Check(before.Count == 1, "按组展示真实扫描分组");
        foreach (MediaFile file in scan.Files)
            Check(file.SourceStateKnown && file.SourceLength == new FileInfo(file.Path).Length, "体量来自服务保存的源状态：" + file.RelativePath);
        foreach (GroupSummary group in scan.Groups)
        {
            SorterScanGroup row = before.Single(item => item.Name == group.Name);
            foreach (var spec in new[] {
                (MediaOrientation.Horizontal, row.HorizontalText), (MediaOrientation.Vertical, row.VerticalText),
                (MediaOrientation.Square, row.SquareText), (MediaOrientation.Image, row.ImageText) })
            {
                var files = scan.Files.Where(file => file.Group == group.Name && file.Category == spec.Item1).ToArray();
                Check(spec.Item2.Contains(files.Length.ToString("N0") + " 个 · " + SorterPageSupport.FormatBytes(files.Sum(file => file.SourceLength))),
                    "分组个数与体量：" + group.Name + "/" + spec.Item1);
            }
        }

        string directory = Path.Combine(work, "logs");
        using var report = new SorterRunReport();
        report.Start(directory);
        var feedback = new SorterFeedback();
        var expectedLines = new List<string>();
        void Log(string line) { expectedLines.Add(line); feedback.Log(line); report.Log(line); }
        for (int i = 0; i < 125; i++) Log("服务日志 " + i + ",引号\"\n第二行");
        SortResult result = service.Run(root, options, python, ffprobe, _ => { }, Log, () => false);
        Check(result.Success && result.Copied == 6, "扫描后真实整理：复制6个");
        Check(result.Files.Where(file => file.IsVideo).All(file => file.CacheHit), "扫描后Run真正命中4个视频会话缓存");
        Check(logs.Any(line => line.Contains("会话缓存：")), "扫描缓存日志存在");
        var after = SorterPageSupport.BuildScanGroups(new ScanSummary { Groups = scan.Groups, Files = result.Files });
        Check(before.SequenceEqual(after), "扫描统计与实跑分组/体量逐项完全一致");
        report.PreserveFileReport(result.ReportPath, directory);
        Check(File.Exists(report.FileReportPath)
            && SHA256.HashData(File.ReadAllBytes(report.FileReportPath)).SequenceEqual(SHA256.HashData(File.ReadAllBytes(result.ReportPath))),
            "原版逐文件CSV原字节留存到日志目录");
        Log("本次结果：" + result.Message);
        report.Dispose();
        File.WriteAllText(Path.Combine(work, "expected-log.json"), JsonSerializer.Serialize(expectedLines));
        File.WriteAllText(Path.Combine(work, "report-paths.json"), JsonSerializer.Serialize(new { report.LogPath, report.FileReportPath, result.ReportPath }));
        Check(feedback.RetainedLineCount == 80 && expectedLines.Count > 125, "页面80行有界，CSV保存完整服务日志");
        Check(report.Error.Length == 0, "报告写入无错误");
        using (var second = new SorterRunReport())
        {
            second.Start(directory);
            Check(second.LogPath != report.LogPath, "同一时刻连续运行报告名不冲突");
        }
        using (var failure = new SorterRunReport())
        {
            failure.Start(result.ReportPath);
            Check(failure.Error.Length > 0 && failure.LogPath.Length == 0, "日志目录不可写明示失败、不伪造路径");
            failure.PreserveFileReport(Path.Combine(work, "missing.csv"), directory);
            Check(failure.Error.Contains("留存失败") && failure.FileReportPath.Length == 0, "原报告丢失时留存错误可见");
        }
        using (var burst = new SorterRunReport())
        {
            burst.Start(directory);
            Parallel.For(0, 1000, i => burst.Log("并发日志 " + i));
            burst.Dispose();
            File.WriteAllText(Path.Combine(work, "burst-path.txt"), burst.LogPath);
        }

        string signature = SorterPageSupport.CreateScanSignature(root, options, true);
        foreach (string changed in new[] { "OrientationMode", "GroupMode", "Workers", "AccurateSamples", "DeleteOriginalsAfterVerify" })
        {
            var changedOptions = new SorterOptions { GroupMode = 0, Workers = 2, AccurateSamples = 5 };
            switch (changed)
            {
                case "OrientationMode": changedOptions.OrientationMode = 1; break;
                case "GroupMode": changedOptions.GroupMode = 1; break;
                case "Workers": changedOptions.Workers = 3; break;
                case "AccurateSamples": changedOptions.AccurateSamples = 8; break;
                case "DeleteOriginalsAfterVerify": changedOptions.DeleteOriginalsAfterVerify = true; break;
            }
            Check(signature != SorterPageSupport.CreateScanSignature(root, changedOptions, true), "扫描失效：" + changed);
        }
        Check(signature != SorterPageSupport.CreateScanSignature(root + "other", options, true), "扫描失效：目标目录改变");
        Check(signature != SorterPageSupport.CreateScanSignature(root, options, false), "扫描失效：打开目录选项改变");
        Check(SorterPageSupport.CreateScanSignature(root, options, true, new ToolOptions())
            != SorterPageSupport.CreateScanSignature(root, options, true, new ToolOptions { PythonPath = args[2] }), "扫描失效：工具路径改变");
        options.LastManifestPath = "另一个清单";
        Check(signature == SorterPageSupport.CreateScanSignature(root, options, true), "最近清单索引不误伤扫描");

        string changedRoot = Path.Combine(work, "changed");
        var changedService = new SorterService();
        ScanSummary changedScan = changedService.Scan(changedRoot, options, python, ffprobe, _ => { });
        File.AppendAllText(changedScan.Files[0].Path, "changed-source");
        File.SetLastWriteTimeUtc(changedScan.Files[0].Path, DateTime.UtcNow.AddSeconds(-10));
        SortResult changedResult = changedService.Run(changedRoot, options, python, ffprobe, _ => { }, _ => { }, () => false);
        Check(changedResult.Success && !changedResult.Files[0].CacheHit && changedService.LastCacheInvalidations > 0,
            "源文件改变：旧识别缓存失效，Run重新核验");
        var direct = new SorterService().Run(Path.Combine(work, "direct"), options, python, ffprobe, _ => { }, _ => { }, () => false);
        Check(direct.Success && direct.Copied == 1, "未扫描直接整理保持可用");

        var ready = new ToolStatus { Found = true, Path = args[2] };
        foreach (var spec in new[] { ("Python 3.10.0", true), ("Python 3.13.1", true), ("Python 3.9.20", false),
            ("Python 2.7.18", false), ("其他程序", false), ("Python 3.13.1\n多余输出", false) })
            Check(TimelinePageSupport.EvaluatePython(ready, new ProcessResult { ExitCode = 0, Stdout = spec.Item1 }).Found == spec.Item2,
                "Python版本/输出判定：" + spec.Item1.Replace('\n', ' '));
        foreach (var failed in new[] {
            new ProcessResult { ExitCode = 1, Stdout = "Python 3.13.1", Failure = ProcessFailureReason.NonZeroExit },
            new ProcessResult { TimedOut = true, Failure = ProcessFailureReason.TimedOut },
            new ProcessResult { Failure = ProcessFailureReason.LaunchFailed, LaunchError = "拒绝执行" } })
            Check(!TimelinePageSupport.EvaluatePython(ready, failed).Found, "Python不可用：" + failed.Failure);
        ToolStatus missing = TimelinePageSupport.ProbePython(new ToolOptions { PythonPath = Path.Combine(work, "missing-python") });
        Check(!missing.Found && missing.Impact.Contains("设置中的 Python 路径不存在"), "指定Python路径缺失，不偷偷回退自动定位");
        ToolStatus usable = TimelinePageSupport.ProbePython(new ToolOptions { PythonPath = args[2] });
        Check(usable.Found && usable.Version.StartsWith("Python 3."), "按Tools.PythonPath真启动现有Python");
        ToolStatus wrongExe = TimelinePageSupport.ProbePython(new ToolOptions { PythonPath = args[1] });
        Check(!wrongExe.Found && wrongExe.Impact.Contains("设置"), "文件存在但不是Python：明确提示去设置");
        Check(TimelinePageSupport.PythonLocationHint.Contains("外部工具") && TimelinePageSupport.PythonLocationHint.Contains("不会下载或安装"), "Python引导用语已对接外部工具组");
        Console.WriteLine("PASS_RESTORE_SELFTEST checks=" + _checks);
    }
}
