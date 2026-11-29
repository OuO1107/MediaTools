#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core.Platform;
using MediaTools.Core.Settings;
using MediaTools.Modules.Sorter;
using MediaTools.WinUI.Ingest;

internal static class CoordinatorSeamSelfTest
{
    private static int _checks;
    private static void Check(bool value, string label)
    {
        if (!value) throw new InvalidOperationException(label);
        _checks++;
        Console.WriteLine("PASS " + label);
    }

    private static SorterOptions Options() => new() { GroupMode = 1, Workers = 2, AccurateSamples = 5 };

    public static async Task Main(string[] args)
    {
        string work = Path.GetFullPath(args[0]);
        string input = Path.Combine(work, "source");
        Directory.CreateDirectory(input);
        Directory.CreateDirectory(Path.Combine(work, "destination"));
        string original = Path.Combine(input, "sample.mp4");
        File.Copy(args[1], original);
        File.SetLastWriteTimeUtc(original, DateTime.UtcNow.AddSeconds(-10));
        var card = new CardIngestService(Path.Combine(work, "destination"),
            () => new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.FromHours(8)),
            _ => "coordinator-seam-card", dataDirectory: Path.Combine(work, "app-data"));
        string root = card.GetDestination(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.FromHours(8)));
        IngestSession session = await card.StartAsync(input, root, _ => { }, CancellationToken.None,
            options: new IngestOptions(false, false));
        Check(session.AllCopied && session.Files.Count == 1, "真实收卡先生成本批原始记录");
        var tasks = new IngestTaskCoordinator();
        tasks.Register(card, session);
        // 服务明确不缓存两秒内刚写完的文件；本夹具用稳定源状态验证实例复用。
        File.SetLastWriteTimeUtc(session.Files.Single().CopyDestination, DateTime.UtcNow.AddSeconds(-10));
        var sorter = new SorterService();
        var tools = new ToolOptions();
        var python = ToolLocator.LocatePython(tools, probeVersion: false);
        var ffprobe = ToolLocator.LocateFfprobe(tools, probeVersion: false);
        Check(ffprobe.Found, "进程内 PATH 定位现有 ffprobe，不改生产工具定位");
        ScanSummary scan = sorter.Scan(root, Options(), python, ffprobe, _ => { });
        Check(scan.TotalFiles == 1 && scan.Files[0].IsVideo, "页面同口径真实预扫描一个视频");
        Check(sorter.LastManifestPath.Length == 0 && sorter.LastReportPath.Length == 0, "仅扫描不创建整理清单和 CSV");
        var logs = new List<string>();
        SortResult result = await tasks.SortAsync(sorter, root, Options(), null, _ => { }, logs.Add, CancellationToken.None);
        Check(result.Success && result.Copied == 1, "预扫描实例经新协调器重载真实完成整理");
        Check(result.Files.Single().CacheHit, "传入服务的扫描缓存在共享协调器实跑中真实命中");
        Check(sorter.LastManifestPath == result.ManifestPath && File.Exists(sorter.LastManifestPath), "实际运行的同一服务接收本批清单");
        Check(sorter.LastReportPath == result.ReportPath && File.Exists(sorter.LastReportPath), "实际运行的同一服务接收本批 CSV");
        Check(tasks.Revision == 1 && tasks.RecentManifest == result.ManifestPath && tasks.RecentRoot == root,
            "新重载仍更新 Recent 与 Revision");
        Check(session.SortManifestPaths.Contains(result.ManifestPath), "新重载保留收卡检查点清单关联");
        Check(session.Files.Single().FinalPaths.Any(File.Exists), "新重载收尾刷新收卡最终路径");
        Check(!tasks.IsMutating && session.ManifestError.Length == 0, "新重载释放写租约并保留持久化收尾");
        int revision = tasks.Revision;
        string absent = Path.Combine(work, "absent.mp4");
        SortResult empty = await tasks.SortAsync(root, Options(), Array.Empty<string>(), _ => { }, _ => { }, CancellationToken.None);
        Check(empty.Files.Count == 0 && tasks.Revision == revision + 1, "旧入口与空白名单零项语义继续有效");
        Check(!File.Exists(absent), "空白名单没有创建额外素材");

        string failureRoot = Path.Combine(work, "failure");
        Directory.CreateDirectory(failureRoot);
        File.Copy(original, Path.Combine(failureRoot, "sample.mp4"));
        var failingTasks = new IngestTaskCoordinator();
        var failingSorter = new SorterService();
        failingSorter.Scan(failureRoot, Options(), python, ffprobe, _ => { });
        bool injected = false;
        failingTasks.Changed += () =>
        {
            if (!injected && failingTasks.Revision > 0)
            {
                injected = true;
                throw new IOException("本单注入 Recent 通知异常，发生在报告生成之后");
            }
        };
        bool failed = false;
        try
        {
            await failingTasks.SortAsync(failingSorter, failureRoot, Options(), null, _ => { }, _ => { }, CancellationToken.None);
        }
        catch (IOException error) { failed = error.Message.Contains("本单注入"); }
        Check(failed && injected, "报告生成后注入真实异常，协调器没有假返回成功");
        Check(File.Exists(failingSorter.LastReportPath) && File.Exists(failingSorter.LastManifestPath),
            "异常路径可从同一实例读取本批确切 CSV 和清单");
        Check(!failingTasks.IsMutating, "报告后异常也释放共享写租约");
        Check(failingTasks.RecentManifest == failingSorter.LastManifestPath && failingTasks.Revision == 1,
            "报告后异常仍保留本批 Recent/Revision");
        Console.WriteLine("PASS_COORDINATOR_SEAM checks=" + _checks);
    }
}
