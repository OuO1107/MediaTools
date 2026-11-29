#nullable enable
using System;
using System.IO;
using System.Reflection;
using MediaTools.Core.Platform;
using MediaTools.Core.Settings;
using MediaTools.Modules.Sorter;
using MediaTools.WinUI.Pages;

internal static class ReviewRegressionSelfTest
{
    private static int _failed;
    private static void Check(bool value, string name)
    {
        Console.WriteLine((value ? "PASS " : "FAIL ") + name);
        if (!value) _failed++;
    }
    public static int Main(string[] args)
    {
        string work = args[0];
        Directory.CreateDirectory(work);
        string? oldHome = Environment.GetEnvironmentVariable("PYTHONHOME");
        try
        {
            string badHome = Path.Combine(work, "empty-python-home");
            Directory.CreateDirectory(badHome);
            Environment.SetEnvironmentVariable("PYTHONHOME", badHome);
            var normal = ExternalProcessRunner.Run(args[1], "-c \"print('run')\"", null, 3000, null);
            var probe = TimelinePageSupport.ProbePython(new ToolOptions { PythonPath = args[1] });
            Check(normal.ExitCode != 0 && !probe.Found && probe.Impact.Contains("设置"), "Python预检与实跑同环境，坏PYTHONHOME不能假通过");
        }
        finally { Environment.SetEnvironmentVariable("PYTHONHOME", oldHome); }

        string root = Path.Combine(work, "finish-failure");
        Directory.CreateDirectory(root);
        File.WriteAllBytes(Path.Combine(root, "fixture.jpg"), new byte[] { 1, 2, 3, 4 });
        var sorter = new SorterService();
        bool sabotaged = false, threw = false;
        try
        {
            sorter.Run(root, new SorterOptions { GroupMode = 1, Workers = 1 }, new ToolStatus(), new ToolStatus(), _ => { }, line =>
            {
                if (!sabotaged && line.StartsWith("搬运阶段耗时：", StringComparison.Ordinal))
                {
                    // 只破坏本测试新建夹具的本批清单，让原服务报告已写、清单收尾必失败；原清单仍保存。
                    File.Move(sorter.LastManifestPath, sorter.LastManifestPath + ".saved");
                    Directory.CreateDirectory(sorter.LastManifestPath);
                    sabotaged = true;
                }
            }, () => false);
        }
        catch (Exception) { threw = true; }
        string path = (string?)typeof(SorterService).GetProperty("LastReportPath")?.GetValue(sorter) ?? "";
        bool retained = false;
        if (File.Exists(path))
        {
            using var report = new SorterRunReport();
            report.Start(Path.Combine(work, "logs"));
            report.PreserveFileReport(path, Path.Combine(work, "logs"));
            retained = File.Exists(report.FileReportPath)
                && File.ReadAllBytes(path).AsSpan().SequenceEqual(File.ReadAllBytes(report.FileReportPath));
        }
        Check(sabotaged && threw && retained, "清单收尾异常后仍可按本批确切路径留存原CSV");

        using (var report = new SorterRunReport())
        {
            report.Start(Path.Combine(work, "partial"));
            // 测试层故障注入：关闭已打开的writer，让原Log的I/O异常分支真实执行，不改产品API。
            ((StreamWriter?)typeof(SorterRunReport).GetField("_writer", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(report))?.Dispose();
            report.Log("不能写入的日志");
            bool incomplete = (bool?)typeof(SorterRunReport).GetProperty("LogIncomplete")?.GetValue(report) ?? false;
            Check(report.Error.Length > 0 && incomplete && File.Exists(report.LogPath), "残缺日志保留路径同时明确标记不完整");
        }
        Console.WriteLine("REVIEW_REGRESSION failures=" + _failed);
        return _failed == 0 ? 0 : 1;
    }
}
