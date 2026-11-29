#nullable enable
using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using MediaTools.Core.Platform;
using MediaTools.Core.Settings;
using MediaTools.Modules.Sorter;
using MediaTools.WinUI.Pages;

internal static class ReportCollisionRepro
{
    public static void Main(string[] args)
    {
        string root = Path.GetFullPath(args[0]);
        Directory.CreateDirectory(root);
        for (int attempt = 0; attempt < 10; attempt++)
        {
            string first = Path.Combine(root, "first-batch-" + attempt + ".jpg");
            string second = Path.Combine(root, "second-batch-" + attempt + ".jpg");
            File.WriteAllBytes(first, new byte[64]);
            File.WriteAllBytes(second, new byte[96]);
            // 只在夹具进程等待下一个秒边界，避免把“没碰上”误报成安全；不改生产时钟。
            while (DateTime.Now.Millisecond > 100) Thread.Sleep(10);
            var firstService = new SorterService();
            var secondService = new SorterService();
            var options = new SorterOptions { GroupMode = 1, Workers = 1 };
            var missing = new ToolStatus();
            SortResult a = firstService.Run(root, options, missing, missing, _ => { }, _ => { }, () => false, new[] { first });
            if (!a.Success || !File.Exists(a.ReportPath)) throw new IOException("第一批夹具未成功运行");
            string firstContent = File.ReadAllText(a.ReportPath);
            string firstHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(a.ReportPath)));
            SortResult b = secondService.Run(root, new SorterOptions { GroupMode = 1, Workers = 1 }, missing, missing,
                _ => { }, _ => { }, () => false, new[] { second });
            if (!b.Success || !File.Exists(b.ReportPath)) throw new IOException("第二批夹具未成功运行");
            if (a.ReportPath != b.ReportPath) continue;
            string after = File.ReadAllText(firstService.LastReportPath);
            string afterHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(firstService.LastReportPath)));
            using var report = new SorterRunReport();
            report.PreserveFileReport(firstService.LastReportPath, Path.Combine(root, "app-logs"));
            string preserved = File.ReadAllText(report.FileReportPath);
            if (firstHash == afterHash || !firstContent.Contains(Path.GetFileName(first))
                || after.Contains(Path.GetFileName(first)) || !after.Contains(Path.GetFileName(second))
                || !preserved.Contains(Path.GetFileName(second)) || preserved.Contains(Path.GetFileName(first)))
                throw new InvalidOperationException("未按预期复现精确路径指向后批内容，不能报确认");
            Console.WriteLine("REPRODUCED_WRONG_BATCH_CSV");
            Console.WriteLine("attempt=" + attempt);
            Console.WriteLine("same_path=" + a.ReportPath);
            Console.WriteLine("first_hash_before=" + firstHash);
            Console.WriteLine("first_path_hash_after_second_run=" + afterHash);
            Console.WriteLine("first_instance_path_unchanged=" + (firstService.LastReportPath == a.ReportPath));
            Console.WriteLine("first_batch_preserved_actual_second_batch=" + report.FileReportPath);
            Console.WriteLine("此为真实服务及报告留存运行；不等于 Windows 页面并发复现。");
            return;
        }
        throw new InvalidOperationException("十次未碰到同秒，结果不确定，不报通过或确认");
    }
}
