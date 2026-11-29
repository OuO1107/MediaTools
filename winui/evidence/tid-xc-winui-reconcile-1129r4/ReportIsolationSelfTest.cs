#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core.Platform;
using MediaTools.Core.Settings;
using MediaTools.Modules.Sorter;
using MediaTools.WinUI.Pages;

internal static class ReportIsolationSelfTest
{
    private static int _assertions;

    private static void Check(bool condition, string message)
    {
        _assertions++;
        if (!condition) throw new InvalidOperationException(message);
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static SortResult Run(SorterService service, string root, string file)
    {
        var missing = new ToolStatus();
        SortResult result = service.Run(root, new SorterOptions { GroupMode = 1, Workers = 1 },
            missing, missing, _ => { }, _ => { }, () => false, new[] { file });
        Check(result.Success && File.Exists(result.ReportPath), "真实服务未生成报告");
        Check(service.LastReportPath == result.ReportPath, "LastReportPath 不属于当前批次");
        return result;
    }

    public static void Main(string[] args)
    {
        string root = Path.GetFullPath(args[0]);
        Directory.CreateDirectory(root);
        bool sameSecond = false;
        for (int attempt = 0; attempt < 10; attempt++)
        {
            // 沿用原反例：同根、两个真实服务、两张不同图片、等到秒边界后连跑两批。
            string first = Path.Combine(root, "first-batch-" + attempt + ".jpg");
            string second = Path.Combine(root, "second-batch-" + attempt + ".jpg");
            File.WriteAllBytes(first, new byte[64]);
            File.WriteAllBytes(second, new byte[96]);
            while (DateTime.Now.Millisecond > 100) Thread.Sleep(10);
            var firstService = new SorterService();
            var secondService = new SorterService();
            SortResult a = Run(firstService, root, first);
            string before = Hash(a.ReportPath);
            SortResult b = Run(secondService, root, second);
            string firstName = Path.GetFileNameWithoutExtension(a.ReportPath);
            string secondName = Path.GetFileNameWithoutExtension(b.ReportPath);
            if (firstName.Substring(0, 32) != secondName.Substring(0, 32)) continue;
            sameSecond = true;
            Check(a.ReportPath != b.ReportPath, "同秒两批仍共用报告路径");
            Check(Hash(firstService.LastReportPath) == before, "第二批覆盖了第一批报告");
            string firstContent = File.ReadAllText(a.ReportPath);
            string secondContent = File.ReadAllText(b.ReportPath);
            Check(firstContent.Contains(Path.GetFileName(first)) && !firstContent.Contains(Path.GetFileName(second)), "第一批 CSV 串批");
            Check(secondContent.Contains(Path.GetFileName(second)) && !secondContent.Contains(Path.GetFileName(first)), "第二批 CSV 串批");
            Check(Hash(b.ReportPath) != before, "不同批次报告内容意外相同");
            Check(File.ReadAllBytes(a.ReportPath).Take(3).SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF }), "CSV 丢失 UTF-8 BOM");
            using var firstReport = new SorterRunReport();
            using var secondReport = new SorterRunReport();
            string logs = Path.Combine(root, "app-logs");
            firstReport.PreserveFileReport(firstService.LastReportPath, logs);
            secondReport.PreserveFileReport(secondService.LastReportPath, logs);
            Check(firstReport.Error.Length == 0 && secondReport.Error.Length == 0, "页面留存失败");
            Check(firstReport.FileReportPath != secondReport.FileReportPath, "页面留存目标相撞");
            Check(Hash(firstReport.FileReportPath) == before, "页面第一批留成了其他批次");
            Check(Hash(secondReport.FileReportPath) == Hash(b.ReportPath), "页面第二批留存内容不一致");
            using var repeated = new SorterRunReport();
            repeated.PreserveFileReport(firstService.LastReportPath, logs);
            Check(repeated.FileReportPath != firstReport.FileReportPath && Hash(repeated.FileReportPath) == before,
                "同一批重复留存覆盖或串批");
            Console.WriteLine("SAME_SECOND_REPORTS_ISOLATED");
            Console.WriteLine("attempt=" + attempt);
            Console.WriteLine("first_path=" + a.ReportPath);
            Console.WriteLine("second_path=" + b.ReportPath);
            Console.WriteLine("first_hash_before=" + before);
            Console.WriteLine("first_hash_after_second_run=" + Hash(a.ReportPath));
            Console.WriteLine("second_hash=" + Hash(b.ReportPath));
            Console.WriteLine("first_preserved_path=" + firstReport.FileReportPath);
            Console.WriteLine("second_preserved_path=" + secondReport.FileReportPath);
            break;
        }
        Check(sameSecond, "十次未碰到同秒，不报通过");

        // 直接调用同一报告写入口，固定既有文件元数据，覆盖同进程高密度与跨实例批次。
        string stressRoot = Path.Combine(root, "stress");
        Directory.CreateDirectory(stressRoot);
        string source = Path.Combine(stressRoot, "stress.jpg");
        File.WriteAllBytes(source, new byte[64]);
        var scan = new SorterService().Scan(stressRoot, new SorterOptions { GroupMode = 1 },
            new ToolStatus(), new ToolStatus(), _ => { }, _ => { }, () => false);
        MethodInfo writeReport = typeof(SorterService).GetMethod("WriteReport", BindingFlags.Static | BindingFlags.NonPublic)!;
        string[] paths = new string[96];
        Parallel.For(0, paths.Length, i => paths[i] = (string)writeReport.Invoke(null, new object[] { stressRoot, scan.Files })!);
        Check(paths.All(path => !string.IsNullOrEmpty(path) && File.Exists(path)), "并发批次报告生成失败");
        Check(paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() == paths.Length, "高密度批次出现重名");
        Check(paths.Select(Hash).Distinct().Count() == 1, "相同输入的 CSV 内容不一致");
        byte[] marker = Encoding.UTF8.GetBytes("既有报告禁止覆盖");
        string occupied = paths[0];
        File.WriteAllBytes(occupied, marker);
        string next = (string)writeReport.Invoke(null, new object[] { stressRoot, scan.Files })!;
        Check(next != occupied && File.ReadAllBytes(occupied).SequenceEqual(marker), "后续批次覆盖既有同目录报告");
        Console.WriteLine("STRESS_UNIQUE_REPORTS=" + paths.Length);
        Console.WriteLine("PASS assertions=" + _assertions);
        Console.WriteLine("真实服务及页面报告留存运行；不等于 Windows WinUI 界面运行。");
    }
}
