using MediaTools.Core.Settings;
using MediaTools.Modules.Sorter;
using MediaTools.WinUI.Ingest;
using MediaTools.WinUI.Pages;
using MediaTools.WinUI.Settings;
using MediaTools.WinUI.Win2D;

internal static class StudioOverhaulSelfTest
{
    private static int _checks;
    private static void Check(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
        Console.WriteLine("通过：" + message);
        _checks++;
    }

    public static async Task Main(string[] args)
    {
        string fixture = Path.GetFullPath(args.Single());
        Directory.CreateDirectory(fixture);
        Environment.SetEnvironmentVariable("MEDIATOOLS_SORTER_STATE", Path.Combine(fixture, "sorter-state"));
        DateTimeOffset clock = new(2026, 12, 11, 20, 0, 0, TimeSpan.FromHours(8));
        Check(!IngestResultPresentation.HasProblem(new IngestFile()), "等待中的文件不是终态问题");
        Check(new IngestFile { State = IngestState.Cancelled }.ResultText.Contains("已取消"), "取消状态中文显示");
        foreach (bool sort in new[] { false, true })
        {
            string label = sort ? "自动整理开启" : "自动整理关闭";
            string root = Path.Combine(fixture, sort ? "on" : "off");
            string source = Path.Combine(root, "source");
            Directory.CreateDirectory(source);
            Directory.CreateDirectory(Path.Combine(root, "output"));
            File.WriteAllBytes(Path.Combine(source, "big.mp4"), new byte[8 * 1024 * 1024]);
            File.WriteAllBytes(Path.Combine(source, "small.jpg"), new byte[37]);
            var service = new CardIngestService(Path.Combine(root, "output"), () => clock, _ => "fixture-A", dataDirectory: Path.Combine(root, "state"));
            string destination = service.GetDestination(clock);
            Check(destination.EndsWith(Path.Combine("2612", "261211")), label + "日期目录无年份层");
            var progress = new List<IngestProgress>();
            IngestSession session = await service.StartAsync(source, destination, progress.Add, CancellationToken.None, options: new IngestOptions(CopyAndSort: sort));
            Check(session.AllCopied, label + "真实文件拷贝结束");
            Check(IngestResultPresentation.RetainedCopyPercent(session) == 100, label + "结果百分比按本批真实拷入计算");
            var transfer = progress.Where(item => item.BatchTotalBytes > 0).ToArray();
            Check(transfer.Length > 1 && transfer.All(item => item.BatchTotalBytes == 8 * 1024 * 1024 + 37), label + "整批字节分母一致");
            Check(transfer.Zip(transfer.Skip(1)).All(pair => pair.First.BatchCopiedBytes <= pair.Second.BatchCopiedBytes), label + "进度单调递增");
            await new IngestBatchProcessor(service).CompleteAsync(session, new SorterOptions { GroupMode = 1 }, progress.Add, CancellationToken.None);
            Check(session.VerificationState == IngestVerificationState.Skipped, label + "后处理跳过校验");
            Check(session.Files.All(file => file.SourceSha256.Length == 0 && file.DestinationSha256.Length == 0), label + "没有计算媒体SHA");
            Check(IngestResultPresentation.IsSuccessful(session), label + "未校验也正常成功");
            Check(session.Files.All(file => File.Exists(file.Destination)), label + "最终文件位置真实存在");
            IngestSession restoredSession = await service.LoadManifestAsync(session.ManifestPaths.Last());
            Check(restoredSession.VerificationState == IngestVerificationState.Skipped && IngestResultPresentation.IsSuccessful(restoredSession), label + "重开收卡记录保留完成态");
            Check(Directory.GetFiles(source).Length == 2, label + "原卡保留完整");
            Check(!sort || session.Files.All(file => file.SortHandled), label + "整理完成状态一致");
        }
        string sorterRoot = Path.Combine(fixture, "suffix");
        Directory.CreateDirectory(sorterRoot);
        File.WriteAllBytes(Path.Combine(sorterRoot, "clip.MOV"), new byte[123]);
        File.WriteAllBytes(Path.Combine(sorterRoot, "photo.JPG"), new byte[77]);
        var sorter = new SorterService();
        var options = new SorterOptions { GroupMode = 1, OrientationMode = 1 };
        ScanSummary scan = sorter.Scan(sorterRoot, options, null, null, _ => { }, null, null);
        Check(scan.Files.Count == 2 && scan.Files.All(file => file.SourceStateKnown) && scan.Files.Sum(file => file.SourceLength) == 200, "不解码也能读取正确体积");
        Check(SorterPageSupport.GetCategoryCounts(scan.Files).SequenceEqual(new[] { 1, 0, 0, 1, 0 }), "未知方向视频按后缀计入视频");
        Check(CategoryBlockProjection.GroupFiles(scan.Files).All(group => group.Target.Length > 0) && CategoryBlockProjection.Project(scan.Files.First(file => file.IsVideo)) != CategoryBlockKind.Review, "分组目标路径和视频色块正确");
        Check(sorter.Scan(sorterRoot, options, null, null, _ => { }, null, null, Array.Empty<string>()).Files.Count == 0, "空白名单扫描不读取全目录");
        Check(sorter.Scan(sorterRoot, options, null, null, _ => { }, null, null, new[] { Path.Combine(sorterRoot, "photo.JPG") }).Files.Single().SourceLength == 77, "白名单扫描只显示所选文件");
        SortResult empty = sorter.Run(sorterRoot, options, null, null, null, _ => { }, null, Array.Empty<string>());
        Check(empty.Files.Count == 0 && File.Exists(Path.Combine(sorterRoot, "clip.MOV")), "空白名单不退化为全目录");
        SortResult moved = sorter.Run(sorterRoot, options, null, null, null, _ => { }, null, new[] { Path.Combine(sorterRoot, "clip.MOV") });
        Check(moved.Success && moved.Copied == 1 && File.Exists(Path.Combine(sorterRoot, "photo.JPG")), "白名单真实整理不动未选文件");
        Check(sorter.LastPythonLaunchAttempts == 0, "旧准确模式设置不启动方向识别");
        string conflictRoot = Path.Combine(fixture, "261211 - 副本");
        Directory.CreateDirectory(Path.Combine(conflictRoot, "261211mp4"));
        string conflictSource = Path.Combine(conflictRoot, "same.mp4");
        string conflictTarget = Path.Combine(conflictRoot, "261211mp4", "same.mp4");
        File.WriteAllBytes(conflictSource, new byte[11]);
        File.WriteAllBytes(conflictTarget, new byte[23]);
        SortResult conflict = sorter.Run(conflictRoot, options, null, null, null, _ => { }, null);
        Check(!conflict.Success && conflict.Copied == 0 && new FileInfo(conflictSource).Length == 11 && new FileInfo(conflictTarget).Length == 23, "同名冲突不覆盖也不删除源文件");
        Check(conflict.Files.Single().TargetPath == conflictTarget, "目标目录复用既有批次名清理规则");
        string cancelRoot = Path.Combine(fixture, "cancel");
        Directory.CreateDirectory(Path.Combine(cancelRoot, "source"));
        Directory.CreateDirectory(Path.Combine(cancelRoot, "output"));
        File.WriteAllBytes(Path.Combine(cancelRoot, "source", "cancel.mp4"), new byte[8 * 1024 * 1024]);
        var cancelService = new CardIngestService(Path.Combine(cancelRoot, "output"), () => clock, _ => "cancel-card", dataDirectory: Path.Combine(cancelRoot, "state"));
        using var cancellation = new CancellationTokenSource();
        IngestSession stopped = await cancelService.StartAsync(Path.Combine(cancelRoot, "source"), cancelService.GetDestination(clock), item => { if (item.BatchCopiedBytes > 0) cancellation.Cancel(); }, cancellation.Token);
        Check(stopped.Cancelled && stopped.Files.Single().State == IngestState.Cancelled, "真实拷贝首块后取消并返回取消状态");
        Check(stopped.Files.Single().ResultText.Contains("已取消") && !IngestResultPresentation.IsSuccessful(stopped), "取消批次中文显示且不会误报成功");
        Check(IngestResultPresentation.RetainedCopyPercent(stopped) == 0, "取消未发布文件不沿用前一批100%进度");
        Check(!Directory.GetFiles(Path.Combine(cancelRoot, "output"), "*.tmp", SearchOption.AllDirectories).Any() && !File.Exists(stopped.Files.Single().Destination), "取消时清理自有临时文件且不发布半份正式文件");
        Check(TimelinePageSupport.DescribeFailure("转换失败：videoeditor.dll，" + new string('路', 500)).Length < 100, "加密草稿失败摘要简短且可行动");
        string settingsDirectory = Path.Combine(fixture, "settings");
        var settings = new SettingsService(new JsonSettingsStore(settingsDirectory));
        WinUiSettings candidate = settings.Snapshot;
        candidate.Workspace.DraftRoot = "D:\\草稿";
        candidate.Workspace.LastSelectedDraft = "D:\\草稿\\draft_content.json";
        candidate.Workspace.LutPath = "D:\\调色.cube";
        candidate.Workspace.ReferencePath = "D:\\参考.mp4";
        settings.Save(candidate);
        var restarted = new SettingsService(new JsonSettingsStore(settingsDirectory)).Snapshot;
        Check(restarted.Workspace.LastSelectedDraft == candidate.Workspace.LastSelectedDraft && restarted.Workspace.LutPath == candidate.Workspace.LutPath && restarted.Workspace.ReferencePath == candidate.Workspace.ReferencePath, "新设置服务实例恢复草稿和LUT路径");
        Console.WriteLine($"全部通过：{_checks} 项；夹具与输出：{fixture}");
    }
}
