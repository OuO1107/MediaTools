using MediaTools.Core.Settings;
using MediaTools.Services;
using MediaTools.Services.Gpu;
using MediaTools.Modules.Sorter;
using MediaTools.Modules.Lut;
using MediaTools.Modules.Resolve;
using MediaTools.Windows.BossKey;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using MediaTools.WinUI.Ingest;
using MediaTools.WinUI.Pages;
using MediaTools.WinUI.Settings;
using MediaTools.WinUI.Win2D;

internal static class StudioOverhaulSelfTest
{
    private static int _checks;
    private static bool Isolated => MediaTools.Core.AppPaths.IsTestIsolationEnabled;
    private static string TestFolder(string name) => Path.Combine(MediaTools.Core.AppPaths.TestRoot, name);
    private static string SortInput(string fixture, string name) => Isolated ? TestFolder("SorterInput") : Path.Combine(fixture, name);

    private static void PreserveSortInput(string fixture, string name)
    {
        if (Isolated) Directory.Move(TestFolder("SorterInput"), Path.Combine(fixture, name));
    }
    private sealed class NoDownload : IProgress<string>
    {
        public void Report(string message) => throw new InvalidOperationException("已缓存的文件不应重新下载。" + message);
    }
    private static void Check(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
        Console.WriteLine("通过：" + message);
        _checks++;
    }

    public static async Task Main(string[] args)
    {
        string fixture = Path.GetFullPath(args[0]);
        Directory.CreateDirectory(fixture);
        if (args.Length == 2 && args[1] == "--download")
        {
            var paths = await MediaDependencies.DownloadAsync(new(true, true, true), fixture,
                new Progress<string>(Console.WriteLine), CancellationToken.None);
            var downloaded = new ToolOptions { FfmpegPath = paths.Ffmpeg!, FfprobePath = paths.Ffprobe! };
            Check(SettingsPageSupport.Probe(downloaded, "ffmpeg").Found, "下载并启动 FFmpeg");
            Check(SettingsPageSupport.Probe(downloaded, "ffprobe").Found, "下载并启动 ffprobe");
            using var classifier = new OnnxOrientationClassifier(paths.Model!, false);
            Check(classifier.ModelPath == paths.Model, "下载并加载方向识别模型");
            var cached = await MediaDependencies.DownloadAsync(new(true, true, true), fixture, new NoDownload(), CancellationToken.None);
            Check(cached == paths, "缓存三份哈希匹配后直接复用");
            var dependencyStore = new JsonSettingsStore(Path.Combine(fixture, "settings"));
            var dependencyService = new SettingsService(dependencyStore);
            var configured = dependencyService.Snapshot;
            configured.Tools = downloaded;
            configured.OnnxModelPath = paths.Model!;
            dependencyService.Save(configured);
            var reloadedTools = new SettingsService(dependencyStore).CreateSorterOptions();
            Check(reloadedTools.FfmpegPath == paths.Ffmpeg && reloadedTools.FfprobePath == paths.Ffprobe && reloadedTools.OnnxModelPath == paths.Model,
                "配置保存后重读，方向整理拿到三个实际路径");
            return;
        }
        if (args.Length != 1) throw new ArgumentException("请指定测试目录。");
        string tools = Path.Combine(fixture, "local-tools");
        Directory.CreateDirectory(Path.Combine(tools, "bin"));
        Check(MediaDependencies.FindLocal(tools).Empty, "空目录不会覆盖已配置工具");
        string probeFile = Path.Combine(tools, "bin", "ffprobe.exe");
        File.WriteAllText(probeFile, "");
        Check(MediaDependencies.FindLocal(tools) == new MediaPaths(Ffprobe: probeFile), "仅选择目录中找到的工具");
#if MEDIATOOLS_LITE_SELFTEST
        Check(!File.Exists(Path.Combine(AppContext.BaseDirectory, "Assets", "Models", "orientation.onnx")), "轻量测试输出不携带方向模型");
        Check(!Directory.Exists(Path.Combine(AppContext.BaseDirectory, "ffmpeg-shared")), "轻量测试输出不携带 FFmpeg 共享库目录");
#else
        Check(MediaDependencies.FindLocal(AppContext.BaseDirectory).Model is not null, "识别原版的模型目录");
#endif
        Check((await MediaDependencies.DownloadAsync(new(false, false, false), tools, null, CancellationToken.None)).Empty,
            "依赖齐全时不联网、不下载");
        try
        {
            await MediaDependencies.DownloadAsync(new(true, true, true), tools, null, new CancellationToken(true));
            throw new InvalidOperationException("取消未生效");
        }
        catch (OperationCanceledException) { Check(!Directory.EnumerateFiles(tools).Any(), "撤销下载没有残留文件"); }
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
            var target = Isolated ? Directory.CreateDirectory(Path.Combine(TestFolder("CardDestination"), label)).FullName : Path.Combine(root, "output");
            var service = new CardIngestService(target, () => clock, _ => "fixture-A", dataDirectory: Path.Combine(root, "state"));
            string destination = service.GetDestination(clock);
            Check(destination.EndsWith(Path.Combine("2612", "261211")), label + "日期目录无年份层");
            var progress = new List<IngestProgress>();
            IngestSession session = await service.StartAsync(source, destination, progress.Add, CancellationToken.None, options: new IngestOptions(CopyAndSort: sort));
            Check(session.AllCopied, label + "真实文件拷贝结束");
            Check(IngestResultPresentation.RetainedCopyPercent(session) == 100, label + "结果百分比按本批真实拷入计算");
            var transfer = progress.Where(item => item.BatchTotalBytes > 0).ToArray();
            Check(transfer.Length > 1 && transfer.All(item => item.BatchTotalBytes == 8 * 1024 * 1024 + 37), label + "整批字节分母一致");
            Check(transfer.Length > 2 && transfer[0].BatchCopiedBytes == 0 && transfer[1].BatchCopiedBytes > 0
                && transfer.Last().BatchCopiedBytes == 8 * 1024 * 1024 + 37, label + "首条进度及时启动、随后增长并达到整批总字节");
            Check(transfer.Zip(transfer.Skip(1)).All(pair => pair.First.BatchCopiedBytes <= pair.Second.BatchCopiedBytes), label + "进度单调递增");
            await new IngestBatchProcessor(service).CompleteAsync(session, new SorterOptions { GroupMode = 1, SortByOrientation = true }, progress.Add, CancellationToken.None);
            Check(session.Files.All(file => sort ? file.Destination != file.CopyDestination : file.Destination == file.CopyDestination), label + "独立于手动方向模式");
            Check(session.VerificationState == IngestVerificationState.Skipped, label + "后处理跳过校验");
            Check(session.Files.All(file => file.SourceSha256.Length == 0 && file.DestinationSha256.Length == 0), label + "没有计算媒体SHA");
            Check(IngestResultPresentation.IsSuccessful(session), label + "未校验也正常成功");
            Check(session.Files.All(file => File.Exists(file.Destination)), label + "最终文件位置真实存在");
            IngestSession restoredSession = await service.LoadManifestAsync(session.ManifestPaths.Last());
            Check(restoredSession.VerificationState == IngestVerificationState.Skipped && IngestResultPresentation.IsSuccessful(restoredSession), label + "重开收卡记录保留完成态");
            Check(Directory.GetFiles(source).Length == 2, label + "原卡保留完整");
            Check(!sort || session.Files.All(file => file.SortHandled), label + "整理完成状态一致");
        }
        string sorterRoot = SortInput(fixture, "suffix");
        Directory.CreateDirectory(sorterRoot);
        File.WriteAllBytes(Path.Combine(sorterRoot, "clip.MOV"), new byte[123]);
        File.WriteAllBytes(Path.Combine(sorterRoot, "photo.JPG"), new byte[77]);
        var sorter = new SorterService();
        var options = new SorterOptions { GroupMode = 1, OrientationMode = 1 };
        ScanSummary scan = sorter.Scan(sorterRoot, options, _ => { });
        Check(scan.Files.Count == 2 && scan.Files.All(file => file.SourceStateKnown) && scan.Files.Sum(file => file.SourceLength) == 200, "不解码也能读取正确体积");
        Check(SorterPageSupport.GetCategoryCounts(scan.Files).SequenceEqual(new[] { 1, 0, 0, 1, 0 }), "未知方向视频按后缀计入视频");
        Check(CategoryBlockProjection.GroupFiles(scan.Files).All(group => group.Target.Length > 0) && CategoryBlockProjection.Project(scan.Files.First(file => file.IsVideo)) != CategoryBlockKind.Review, "分组目标路径和视频色块正确");
        Check(sorter.Scan(sorterRoot, options, _ => { }, selectedFiles: Array.Empty<string>()).Files.Count == 0, "空白名单扫描不读取全目录");
        Check(sorter.Scan(sorterRoot, options, _ => { }, selectedFiles: new[] { Path.Combine(sorterRoot, "photo.JPG") }).Files.Single().SourceLength == 77, "白名单扫描只显示所选文件");
        SortResult empty = sorter.Run(sorterRoot, options, null, _ => { }, null, Array.Empty<string>());
        Check(empty.Files.Count == 0 && File.Exists(Path.Combine(sorterRoot, "clip.MOV")), "空白名单不退化为全目录");
        SortResult moved = sorter.Run(sorterRoot, options, null, _ => { }, null, new[] { Path.Combine(sorterRoot, "clip.MOV") });
        Check(moved.Success && moved.Copied == 1 && File.Exists(Path.Combine(sorterRoot, "photo.JPG")), "白名单真实整理不动未选文件");
        Check(moved.MarkdownReportPath.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
            && File.ReadAllText(moved.MarkdownReportPath).StartsWith("# 素材整理报告", StringComparison.Ordinal), "按后缀整理也生成可读 MD 报告");
        string extensionRecord = ((ExtensionSortResult)moved).LocationRecordPath;
        Check(extensionRecord.Length > 0 && File.Exists(extensionRecord), "按后缀整理生成本批位置结果记录");
        using (JsonDocument record = JsonDocument.Parse(File.ReadAllText(extensionRecord)))
        {
            Check(record.RootElement.GetProperty("RecordType").GetString() == "ExtensionSortResult"
                && record.RootElement.GetProperty("UndoSupported").GetBoolean()
                && record.RootElement.GetProperty("Entries").GetArrayLength() == 1
                && record.RootElement.GetProperty("Files").GetArrayLength() >= 1
                && record.RootElement.GetProperty("Entries")[0].GetProperty("Kind").GetString() == "Archive",
                "按后缀位置记录复用 locations JSON 结构并声明可撤销");
        }
        Check(new SortUndoService().CanUndo(extensionRecord, out string suffixUndoReason) && suffixUndoReason.Length == 0,
            "按后缀整理完成后即刻可撤销");
        string movedClipTarget = moved.Files.Single(file => Path.GetFileName(file.Path) == "clip.MOV").TargetPath;
        SortUndoResult suffixUndone = new SortUndoService().Undo(extensionRecord, _ => { }, () => false);
        Check(suffixUndone.Success && suffixUndone.RestoredCount == 1 && suffixUndone.SkippedCount == 0
            && File.Exists(Path.Combine(sorterRoot, "clip.MOV")) && !File.Exists(movedClipTarget)
            && File.Exists(Path.Combine(sorterRoot, "photo.JPG")), "按后缀撤销把本批移动文件移回原位 " + suffixUndone.Message);
        Check(!new SortUndoService().CanUndo(extensionRecord, out string suffixDoneReason) && suffixDoneReason.Contains("已经撤销"),
            "按后缀撤销后重读同一记录识别为已撤销，不重复移动");
        using (JsonDocument record = JsonDocument.Parse(File.ReadAllText(extensionRecord)))
        {
            Check(record.RootElement.GetProperty("State").GetString() == "Undone"
                && record.RootElement.GetProperty("Entries")[0].GetProperty("UndoState").GetString() == "Applied",
                "按后缀撤销结果写回同一位置记录，重启后仍可读取");
        }
        PreserveSortInput(fixture, "suffix");
        string undoRoot = SortInput(fixture, "suffix-undo");
        Directory.CreateDirectory(undoRoot);
        File.WriteAllBytes(Path.Combine(undoRoot, "keep.jpg"), new byte[] { 1, 2, 3 });
        File.WriteAllBytes(Path.Combine(undoRoot, "clash.jpg"), new byte[] { 4, 5, 6 });
        File.WriteAllBytes(Path.Combine(undoRoot, "gone.jpg"), new byte[] { 7, 8, 9 });
        SortResult undoBatch = new SorterService().Run(undoRoot, new SorterOptions { GroupMode = 1 }, null, _ => { }, () => false);
        string undoRecord = ((ExtensionSortResult)undoBatch).LocationRecordPath;
        string keepTarget = undoBatch.Files.Single(file => Path.GetFileName(file.Path) == "keep.jpg").TargetPath;
        string clashTarget = undoBatch.Files.Single(file => Path.GetFileName(file.Path) == "clash.jpg").TargetPath;
        string goneTarget = undoBatch.Files.Single(file => Path.GetFileName(file.Path) == "gone.jpg").TargetPath;
        byte[] goneBytes = File.ReadAllBytes(goneTarget);
        File.Delete(goneTarget);
        byte[] conflictBytes = { 99, 88, 77, 66 };
        File.WriteAllBytes(Path.Combine(undoRoot, "clash.jpg"), conflictBytes);
        SortUndoResult partial = new SortUndoService().Undo(undoRecord, _ => { }, () => false);
        Check(undoBatch.Success && undoBatch.Copied == 3 && partial.Success && partial.RestoredCount == 1 && partial.SkippedCount == 2
            && partial.SkippedItems.Count == 2
            && File.Exists(Path.Combine(undoRoot, "keep.jpg")) && !File.Exists(keepTarget)
            && File.ReadAllBytes(Path.Combine(undoRoot, "clash.jpg")).SequenceEqual(conflictBytes)
            && File.Exists(clashTarget) && !File.Exists(goneTarget) && !File.Exists(Path.Combine(undoRoot, "gone.jpg")),
            "按后缀撤销逐项跳过原位冲突与目标缺失，不覆盖不删除 " + partial.Message);
        Check(partial.Message.Contains("原位置已有文件") && partial.Message.Contains("已不存在")
            && partial.Message.Contains("clash.jpg") && partial.Message.Contains("gone.jpg"),
            "撤销结果逐项报告每条跳过原因");
        Check(new SortUndoService().CanUndo(undoRecord, out _), "部分跳过保留记录，处理后仍可再次撤销");
        File.Delete(Path.Combine(undoRoot, "clash.jpg"));
        File.WriteAllBytes(goneTarget, goneBytes);
        SortUndoResult retried = new SortUndoService().Undo(undoRecord, _ => { }, () => false);
        Check(retried.Success && retried.RestoredCount == 2 && retried.SkippedCount == 0
            && File.ReadAllBytes(Path.Combine(undoRoot, "clash.jpg")).SequenceEqual(new byte[] { 4, 5, 6 })
            && File.ReadAllBytes(Path.Combine(undoRoot, "gone.jpg")).SequenceEqual(goneBytes)
            && !File.Exists(clashTarget) && !File.Exists(goneTarget)
            && !new SortUndoService().CanUndo(undoRecord, out _),
            "冲突解除后重试撤销补齐剩余文件并标记已撤销");
        PreserveSortInput(fixture, "suffix-undo");
        string conflictRoot = SortInput(fixture, "261211 - 副本");
        Check(SortBatchNaming.BaseName("261211 - 副本") == "261211", "目标目录复用批次名清理规则");
        string conflictFolder = Isolated ? "SorterInputmp4" : "261211mp4";
        Directory.CreateDirectory(Path.Combine(conflictRoot, conflictFolder));
        string conflictSource = Path.Combine(conflictRoot, "same.mp4");
        string conflictTarget = Path.Combine(conflictRoot, conflictFolder, "same.mp4");
        File.WriteAllBytes(conflictSource, new byte[11]);
        File.WriteAllBytes(conflictTarget, new byte[23]);
        SortResult conflict = sorter.Run(conflictRoot, options, null, _ => { }, null);
        Check(!conflict.Success && conflict.Copied == 0 && new FileInfo(conflictSource).Length == 11 && new FileInfo(conflictTarget).Length == 23, "同名冲突不覆盖也不删除源文件");
        Check(conflict.Files.Single().TargetPath == conflictTarget, "目标目录复用既有批次名清理规则");
        PreserveSortInput(fixture, "261211 - 副本");
        string burst = Path.Combine(fixture, "burst");
        string burstSource = Directory.CreateDirectory(Path.Combine(burst, "source")).FullName;
        string burstTarget = Directory.CreateDirectory(Path.Combine(burst, "target")).FullName;
        for (int index = 0; index < 324; index++) File.WriteAllBytes(Path.Combine(burstSource, index + ".jpg"), new byte[128]);
        var burstService = new CardIngestService(burstTarget, () => clock, _ => "burst", dataDirectory: Path.Combine(burst, "state"));
        var callbacks = new List<IngestProgress>();
        var buffer = new IngestProgressBuffer();
        using var afterLast = new CancellationTokenSource();
        int published = 0;
        var batch = await burstService.StartAsync(burstSource, burstService.GetDestination(clock), update =>
        {
            callbacks.Add(update);
            buffer.Report(update);
            if (update.FileCompleted && ++published == 324) afterLast.Cancel();
            if (callbacks.Count % 19 == 0) Thread.Sleep(2);
        }, afterLast.Token, options: new IngestOptions(CopyAndSort: false));
        var recentEvents = buffer.DrainCompleted();
        int regressions = callbacks.Zip(callbacks.Skip(1)).Count(pair => pair.First.BatchCopiedBytes > pair.Second.BatchCopiedBytes);
        Console.WriteLine($"P2-08 regressions={regressions} P2-09 published={published} retained={recentEvents.Length}");
        Check(regressions == 0 && callbacks.Last().BatchCopiedBytes == 324 * 128, "四路小文件拷贝回调单调递增且总字节准确");
        Check(recentEvents.Length == 240 && recentEvents.Last().Index == published && published == 324, "切页期间队列只留240项，累计已落盘仍为324项");
        using var partialVerify = new CancellationTokenSource();
        await burstService.VerifyAsync(batch, update => { if (update.FileCompleted) partialVerify.Cancel(); }, partialVerify.Token);
        string retryNotice = batch.VerificationError;
        int rechecked = 0;
        await burstService.VerifyAsync(batch, update => { if (update.FileCompleted) rechecked++; }, CancellationToken.None);
        Console.WriteLine($"P2-07 verified={batch.AllVerified} cancelled={batch.Cancelled} successful={IngestResultPresentation.IsSuccessful(batch)} P2-10 {retryNotice} rechecked={rechecked}");
        Check(afterLast.IsCancellationRequested && batch.AllVerified && IngestResultPresentation.IsSuccessful(batch), "末件取消后完整校验通过恢复完成状态");
        Check(retryNotice.Contains("重新校验全批") && rechecked == 324, "中断提示与全批重新校验范围一致");
        using (var damagedCopy = File.OpenWrite(batch.Files.First().Destination)) damagedCopy.WriteByte(1);
        var checkedFiles = new List<IngestProgress>();
        await burstService.VerifyAsync(batch, update => { if (update.FileCompleted) checkedFiles.Add(update); }, CancellationToken.None);
        Check(checkedFiles.Count == 324 && checkedFiles[0].VerifiedCount == 0 && checkedFiles.Last().VerifiedCount == 323,
            "混合副本复验仅统计本轮通过项，已处理324项，已通过323项");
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
        await cancelService.RetryAsync(stopped, stopped.Files.Single(), _ => { }, CancellationToken.None);
        var damaged = stopped.Files.Single();
        using (var copy = File.OpenWrite(damaged.Destination)) copy.WriteByte(1);
        await cancelService.VerifyAsync(stopped, _ => { }, CancellationToken.None);
        var hashes = (damaged.SourceSha256, damaged.DestinationSha256);
        using var interrupt = new CancellationTokenSource();
        await cancelService.VerifyAsync(stopped, _ => interrupt.Cancel(), interrupt.Token);
        var reopened = await cancelService.LoadManifestAsync(stopped.ManifestPaths.Single());
        var retainedCopy = reopened.Files.Single();
        Check(interrupt.IsCancellationRequested && reopened.VerificationState == IngestVerificationState.Incomplete
            && retainedCopy.State == IngestState.Corrupt && retainedCopy.CanRetry && hashes.Item1 != hashes.Item2
            && hashes == (retainedCopy.SourceSha256, retainedCopy.DestinationSha256), "坏件复验取消后重开仍可补拷且保留双摘要");
        await cancelService.RetryAsync(reopened, retainedCopy, _ => { }, CancellationToken.None);
        await cancelService.VerifyAsync(reopened, _ => { }, CancellationToken.None);
        Check(reopened.AllVerified, "坏件重开单项补拷后完整复验通过");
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
        Check(!restarted.Sorter.SortByOrientation, "旧配置和新用户默认按后缀");
        Check(!restarted.Updates.AutoInstallUpdates && restarted.Updates.CheckIntervalHours == 6
            && restarted.Workspace.IngestPathTemplate == WorkspaceOptions.DefaultIngestPathTemplate
            && restarted.Sorter.HorizontalFolderName == "横版素材"
            && restarted.Sorter.VerticalFolderName == "竖版素材",
            "收卡模板、横竖分类夹名与自动更新新字段具备兼容默认值");
        candidate.Sorter.SortByOrientation = true;
        candidate.Sorter.OrientationMode = 1;
        candidate.Sorter.DeleteOriginalsAfterVerify = true;
        candidate.Sorter.HorizontalFolderName = "横屏成片";
        candidate.Sorter.VerticalFolderName = "竖屏成片";
        candidate.Workspace.IngestPathTemplate = @"素材\{年份}\{月份}\{日期}_{项目}";
        candidate.Updates.AutoInstallUpdates = true;
        candidate.Updates.CheckIntervalHours = 12;
        settings.Save(candidate);
        var retained = new SettingsService(new JsonSettingsStore(settingsDirectory)).CreateSorterOptions();
        Check(retained.SortByOrientation && retained.OrientationMode == 1 && retained.DeleteOriginalsAfterVerify
            && retained.HorizontalFolderName == "横屏成片" && retained.VerticalFolderName == "竖屏成片",
            "方向模式、核验后删原开关与横竖分类夹名均可记忆");
        var retainedSettings = new SettingsService(new JsonSettingsStore(settingsDirectory)).Snapshot;
        Check(retainedSettings.Workspace.IngestPathTemplate == @"素材\{年份}\{月份}\{日期}_{项目}"
            && retainedSettings.Updates.AutoInstallUpdates && retainedSettings.Updates.CheckIntervalHours == 12,
            "收卡路径模板、自动安装和检查间隔均可记忆");
        await CheckTaskCoordination();
        CheckDirection(fixture);
        CheckExports(fixture);
        CheckLegacy(fixture);
        CheckOrientationCacheAndVote(fixture);
        Console.WriteLine($"全部通过：{_checks} 项；夹具与输出：{fixture}");
    }

    private static (int ExitCode, string Output, string Error) RunMediaTool(string tool, params string[] arguments)
    {
        var start = new ProcessStartInfo(tool)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("无法启动本机媒体工具：" + tool);
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30000))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit(3000);
            throw new TimeoutException("媒体夹具生成超时。" + tool);
        }
        return (process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
    }

    private static async Task CheckTaskCoordination()
    {
        var tasks = new IngestTaskCoordinator();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> sorting = tasks.MutateAsync(async () =>
        {
            entered.SetResult();
            await release.Task;
            return 1;
        }, CancellationToken.None, "素材整理");
        await entered.Task;
        Check(tasks.IsMutating && tasks.ActiveTaskName == "素材整理", "素材整理期间收卡写锁和任务名可见");
        bool ingestStarted = false;
        Task<int> ingest = tasks.MutateAsync(() =>
        {
            ingestStarted = true;
            return Task.FromResult(2);
        }, CancellationToken.None, "收卡拷贝");
        Check(tasks.IsMutating && tasks.ActiveTaskName == "素材整理" && !ingestStarted,
            "整理持锁时收卡排队且不会并行写入");
        release.SetResult();
        Check(await sorting == 1 && await ingest == 2 && !tasks.IsMutating && tasks.ActiveTaskName.Length == 0,
            "前一任务完成后收卡顺序取得写锁并释放");
    }

    private static void CheckDirection(string fixture)
    {
        string root = Directory.CreateDirectory(SortInput(fixture, "方向")).FullName;
        var sorter = new SorterService();
        var options = new SorterOptions { SortByOrientation = true, EnableDirectMl = false, GroupMode = 1, Workers = 2 };
        string camera = Path.Combine(root, "320x180.mp4");
        foreach (string size in new[] { "320x180", "180x320", "180x180" })
        {
            string path = Path.Combine(root, size + ".mp4");
            var arguments = new List<string> { "-nostdin", "-v", "error", "-f", "lavfi", "-i", "testsrc2=size=" + size + ":rate=5", "-t", "1" };
            if (size == "320x180") arguments.AddRange(new[] { "-c:v", "libx264", "-profile:v", "high422", "-pix_fmt", "yuv422p10le" });
            arguments.Add(path);
            var generated = RunMediaTool("ffmpeg", arguments.ToArray());
            Check(generated.ExitCode == 0, "生成独立视频样本 " + size + " " + generated.Error);
        }
        var cameraFormat = RunMediaTool("ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=profile,pix_fmt",
            "-of", "default=noprint_wrappers=1", camera);
        Check(cameraFormat.ExitCode == 0 && cameraFormat.Output.Contains("pix_fmt=yuv422p10le", StringComparison.OrdinalIgnoreCase),
            "ffprobe 确认相机样本为真实 10bit 4:2:2 MP4");
        string rotatedPath = Path.Combine(root, "rotated.mp4");
        var rotatedGeneration = RunMediaTool("ffmpeg", "-nostdin", "-v", "error", "-display_rotation:v:0", "90", "-i", camera,
            "-map", "0:v:0", "-c", "copy", "-movflags", "+faststart", rotatedPath);
        Check(rotatedGeneration.ExitCode == 0, "生成带 90 度容器显示矩阵的 MP4 " + rotatedGeneration.Error);
        var rotationProbe = RunMediaTool("ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries", "stream_side_data=rotation",
            "-of", "default=noprint_wrappers=1", rotatedPath);
        Check(rotationProbe.ExitCode == 0 && rotationProbe.Output.Contains("rotation=90", StringComparison.Ordinal), "ffprobe 确认相机样本容器旋转矩阵为 90 度");
        var contentDecision = MediaTools.Modules.Sorter.OrientationRecognitionPolicy.DecideVisual("vertical", 270,
            new MediaTools.Modules.Sorter.OrientationContentResult(false, 0, 0.93, string.Empty, 3, true), true);
        Check(contentDecision is { Category: "horizontal", RequiresRotationFix: true, TargetRotation: 0 }
            && contentDecision.OrientationSource == MediaTools.Modules.Sorter.OrientationRecognitionPolicy.OnnxCorrectsMetadata,
            "准确模式三帧一致高置信横版结论要求改旋转标记并按真实方向收纳");
        var lowDecision = MediaTools.Modules.Sorter.OrientationRecognitionPolicy.DecideVisual("vertical", 270,
            new MediaTools.Modules.Sorter.OrientationContentResult(false, 0, 0.88, string.Empty, 3, true), true);
        var disagreeDecision = MediaTools.Modules.Sorter.OrientationRecognitionPolicy.DecideVisual("vertical", 270,
            new MediaTools.Modules.Sorter.OrientationContentResult(false, 0, 0.95, string.Empty, 3, false), true);
        Check(lowDecision.Category == "review" && disagreeDecision.Category == "review",
            "低置信或帧间不一致继续原位待人工确认，不乱改方向");
        Check(MediaTools.Modules.Sorter.OrientationRecognitionPolicy.InheritedRejectionReason(
            MediaTools.Modules.Sorter.OrientationDetectionMode.Accurate, "horizontal",
            MediaTools.Modules.Sorter.OrientationRecognitionPolicy.OnnxAgreesMetadata, 0, false).Length > 0
            && MediaTools.Modules.Sorter.OrientationRecognitionPolicy.InheritedRejectionReason(
                MediaTools.Modules.Sorter.OrientationDetectionMode.Accurate, "horizontal",
                MediaTools.Modules.Sorter.OrientationRecognitionPolicy.OnnxCorrectsMetadata, 1, true).Length > 0,
            "继承识别清单仍强制 FramesUsed>=1，旋转修正强制三帧");

        static string Digest(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        var original = Directory.GetFiles(root).ToDictionary(path => path, Digest);
        var scan = sorter.Scan(root, options, Console.WriteLine);
        MediaFile rotated = scan.Files.Single(file => Path.GetFileName(file.Path) == "rotated.mp4");
        Console.WriteLine("快速扫描分类=" + string.Join(",", SorterPageSupport.GetCategoryCounts(scan.Files))
            + "；旋转源=" + rotated.ProbeSource + "；角度=" + rotated.Rotation + "；显示尺寸=" + rotated.DisplayWidth + "x" + rotated.DisplayHeight
            + "；错误=" + rotated.Error);
        Check(SorterPageSupport.GetCategoryCounts(scan.Files).SequenceEqual(new[] { 1, 2, 1, 0, 0 })
            && rotated.Rotation == 90 && rotated.DisplayWidth == 180 && rotated.DisplayHeight == 320 && original.Keys.All(File.Exists),
            "快速扫描按容器旋转将横竖方正确归类，且原件完整保留");
        var liveProgress = new List<SortProgress>();
        var result = sorter.Run(root, options, liveProgress.Add, Console.WriteLine, () => false);
        Check(result.Success && result.Copied == 4 && result.Files.All(file => Digest(file.TargetPath) == original[file.Path]
            && file.OriginalArchivePath.Length == 0 && !File.Exists(file.Path) && file.FfprobeProcesses == 0), "同卷直接重命名，内容 SHA256 不变且未启动 ffprobe " + result.Message);
        var countedUpdates = liveProgress.Where(item => item.Counts is { Length: >= 5 } counts && counts.Sum() > 0).ToArray();
        Check(countedUpdates.Length > 0 && countedUpdates[0].Counts!.Sum() == 1 && countedUpdates[^1].Counts!.Sum() == 4,
            "整理过程从首条素材起实时报告五项计数");
        Check(result.MarkdownReportPath.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
            && File.ReadAllText(result.MarkdownReportPath).StartsWith("# 方向整理报告", StringComparison.Ordinal), "方向整理生成结构化 Markdown 报告");
        Check(File.Exists(result.ManifestPath) && File.Exists(result.ReportPath) && !Directory.EnumerateDirectories(root, "_*", SearchOption.TopDirectoryOnly).Any(), "清单和明细报告保存在应用记录目录");
        var undoService = new SortUndoService();
        string conflictPath = original.Keys.First();
        byte[] conflictBytes = { 7, 3, 1, 9 };
        File.WriteAllBytes(conflictPath, conflictBytes);
        var rejectedUndo = undoService.Undo(result.ManifestPath, Console.WriteLine, () => false);
        Check(!rejectedUndo.Success && rejectedUndo.RestoredCount == 0 && File.ReadAllBytes(conflictPath).SequenceEqual(conflictBytes)
            && result.Files.All(file => File.Exists(file.TargetPath)), "同名原路径出现外部文件时撤销前置校验拒绝覆盖且完整保留分类件");
        File.Delete(conflictPath);
        Check(undoService.CanUndo(result.ManifestPath, out _) && sorter.Scan(root, options, Console.WriteLine).TotalFiles == 0,
            "清除合成冲突后可撤销，重复扫描跳过分类目录");
        var undo = undoService.Undo(result.ManifestPath, Console.WriteLine, () => false);
        Check(undo.Success && undo.RestoredCount == 4 && original.All(pair => Digest(pair.Key) == pair.Value)
            && result.Files.All(file => !File.Exists(file.TargetPath)), "按同卷重命名清单撤销并复核全部源哈希 " + undo.Message);

        string rotationRoot = Directory.CreateDirectory(Path.Combine(root, "rotation-undo")).FullName;
        string rotationFile = Path.Combine(rotationRoot, "rotation-marker.mp4");
        File.Copy(rotatedPath, rotationFile, true);
        long markerLength = new FileInfo(rotationFile).Length;
        MediaTools.Modules.Sorter.SortFileIdentity markerBefore = MediaTools.Modules.Sorter.SortManifestStore.ReadIdentity(rotationFile);
        Check(MediaTools.Modules.Sorter.IsoBmffRotationWriter.TryPrepare(rotationFile, 270, out var rotationEdit)
            && rotationEdit is not null, "定位 MP4 视频轨 tkhd 旋转矩阵用于原位修正");
        var markerIdentities = MediaTools.Modules.Sorter.IsoBmffRotationWriter.ComputeIdentities(rotationFile, rotationEdit!);
        string rotationManifestPath;
        using (var rotationManifest = MediaTools.Modules.Sorter.SortManifestSession.Create(rotationRoot))
        {
            int rotationEntry = rotationManifest.BeginRotation(rotationFile, rotationEdit!.OriginalRotation,
                rotationEdit.TargetRotation, rotationEdit.OriginalMatrix, markerIdentities.Before, markerIdentities.After);
            MediaTools.Modules.Sorter.IsoBmffRotationWriter.Apply(rotationFile, rotationEdit);
            rotationManifest.Mark(rotationEntry, "Applied");
            rotationManifest.Finish(true);
            rotationManifestPath = rotationManifest.ManifestPath;
            Check(new FileInfo(rotationFile).Length == markerLength
                && MediaTools.Modules.Sorter.IsoBmffRotationWriter.TryReadRotation(rotationFile, out int fixedRotation)
                && fixedRotation == rotationEdit.TargetRotation,
                "方向修正只改 36 字节矩阵，文件长度不变且复核角度正确");
        }
        MediaTools.Modules.Sorter.SortUndoResult markerUndo = new MediaTools.Modules.Sorter.SortUndoService()
            .Undo(rotationManifestPath, null, null);
        Check(markerUndo.Success && markerUndo.RotationRestoredCount == 1
            && MediaTools.Modules.Sorter.SortManifestStore.ReadIdentity(rotationFile) == markerBefore
            && MediaTools.Modules.Sorter.IsoBmffRotationWriter.TryReadRotation(rotationFile, out int restoredRotation)
            && restoredRotation == rotationEdit.OriginalRotation,
            "一键撤销还原文件位置与旋转矩阵，原始 SHA256 完全一致 " + markerUndo.Message);

        var selected = new[] { camera };
        options.OrientationMode = 1;
#if MEDIATOOLS_LITE_SELFTEST
        Check(!File.Exists(Path.Combine(AppContext.BaseDirectory, "Assets", "Models", "orientation.onnx"))
            && !File.Exists(Path.Combine(AppContext.BaseDirectory, "ffmpeg-shared", "avcodec-62.dll")), "轻量模式运行目录缺少模型和 FFmpeg 共享库");
        var noModel = sorter.Scan(root, options, Console.WriteLine, selectedFiles: selected).Files.Single();
        Check(noModel.ProbeSource == "accurate_unavailable_review" && noModel.Review && noModel.AiConfidence == 0
            && noModel.Error.Contains("模型不存在", StringComparison.Ordinal), "轻量包缺模型时只标人工确认，不猜方向");
        var unavailable = sorter.Run(root, options, null, Console.WriteLine, () => false, selected);
        Check(unavailable.Review == 1 && unavailable.Copied == 0 && File.Exists(camera), "轻量包缺模型执行准确整理时原件留在原位");
        string runtimeGateModel = Path.Combine(root, "model-runtime-unavailable.onnx");
        File.WriteAllBytes(runtimeGateModel, Array.Empty<byte>());
        options.OnnxModelPath = runtimeGateModel;
        var noRuntime = sorter.Scan(root, options, Console.WriteLine, selectedFiles: selected).Files.Single();
        Console.WriteLine($"轻量包无框架 ONNX runtime {noRuntime.ProbeSource} score={noRuntime.AiConfidence} {noRuntime.Error}");
        Check(noRuntime.ProbeSource == "accurate_unavailable_review" && noRuntime.Review && noRuntime.AiConfidence == 0
            && noRuntime.Error.Contains("Windows 应用框架", StringComparison.Ordinal), "轻量模式缺运行库时回退人工确认，不分类、不搬动");
#else
        var accurate = sorter.Scan(root, options, Console.WriteLine, selectedFiles: selected).Files.Single();
        Console.WriteLine($"ONNX {accurate.ProbeSource} score={accurate.AiConfidence} {accurate.Error}");
        Check(accurate.ProbeSource is "onnx_agrees_metadata_v1" or "visual_conflict_review" or "visual_low_confidence_review"
            && accurate.AiConfidence > 0, "准确模式对真实相机 10bit 4:2:2 MP4 实际推理");
        string liveFixRoot = Directory.CreateDirectory(Path.Combine(root, "rotation-live")).FullName;
        string liveFixFile = Path.Combine(liveFixRoot, "rotated-270.mp4");
        string liveFrame = Path.Combine(liveFixRoot, "stable-frame.png");
        string liveStatic = Path.Combine(liveFixRoot, "stable-3s.mp4");
        var frameGeneration = RunMediaTool("ffmpeg", "-nostdin", "-v", "error", "-ss", "0.5", "-i", camera,
            "-frames:v", "1", liveFrame);
        var staticGeneration = RunMediaTool("ffmpeg", "-nostdin", "-v", "error", "-loop", "1", "-framerate", "5",
            "-i", liveFrame, "-t", "3", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-movflags", "+faststart", liveStatic);
        var latestGeneration = RunMediaTool("ffmpeg", "-nostdin", "-v", "error", "-display_rotation:v:0", "270",
            "-i", liveStatic, "-map", "0:v:0", "-c", "copy", "-movflags", "+faststart", liveFixFile);
        Check(frameGeneration.ExitCode == 0 && staticGeneration.ExitCode == 0 && latestGeneration.ExitCode == 0
            && MediaTools.Modules.Sorter.IsoBmffRotationWriter.TryReadRotation(liveFixFile, out int liveFixBefore)
            && liveFixBefore == 270, "生成元数据误判竖版、画面实际横版的三帧实证样本");
        byte[] liveFixOriginalBytes = File.ReadAllBytes(liveFixFile);
        var livePlan = sorter.Scan(liveFixRoot, options, Console.WriteLine, selectedFiles: new[] { liveFixFile }).Files.Single();
        Console.WriteLine($"准确模式旋转修正：source={livePlan.ProbeSource} category={livePlan.Category} score={livePlan.AiConfidence:0.00} frames={livePlan.FramesUsed}");
        Check(livePlan.ProbeSource == "onnx_corrects_metadata_v1"
            && livePlan.Category == MediaTools.Modules.Sorter.MediaOrientation.Horizontal
            && livePlan.FramesUsed >= 3 && livePlan.AiConfidence >= 0.90,
            "准确模式三帧一致高置信 CONTENTS 横版改判并准备修正旋转标记");
        var liveRun = sorter.Run(liveFixRoot, options, null, Console.WriteLine, () => false, new[] { liveFixFile });
        string liveTarget = liveRun.Files.Single().TargetPath;
        Check(liveRun.Success && liveRun.Copied == 1 && liveTarget.Contains("横版素材", StringComparison.Ordinal)
            && MediaTools.Modules.Sorter.IsoBmffRotationWriter.TryReadRotation(liveTarget, out int liveFixAfter)
            && liveFixAfter is 0 or 180,
            "准确模式先把文件旋转标记改成真实横版，再按横版收纳");
        var liveUndo = new SortUndoService().Undo(liveRun.ManifestPath, null, () => false);
        Check(liveUndo.Success && liveUndo.RotationRestoredCount == 1 && File.Exists(liveFixFile)
            && File.ReadAllBytes(liveFixFile).SequenceEqual(liveFixOriginalBytes),
            "准确模式方向修正一键撤销后位置与原始旋转字节完整恢复");
        if (Isolated)
        {
            // 隔离模式对工具实施固定路径检查，直接验证随包库，不把缺失路径交给系统搜索。
            Check(MediaTools.Services.Orientation.InProcessMediaProbe.TryProbe(camera, out var probe)
                && probe.Width == accurate.Width && probe.Height == accurate.Height, "随包库读取 10-bit 尺寸");
            var frame = new MediaTools.Services.Orientation.FastKeyframeExtractor().Extract(camera, .5);
            Check(frame.Rgb.Length == 384 * 384 * 3 && frame.Rgb.Any(value => value != 0), "随包库抽取真实 10-bit 图像");
            using var classifier = new OnnxOrientationClassifier(TestFolder("Tools/orientation.onnx"), false);
            var tensor = new float[frame.Rgb.Length];
            float[] means = { .485f, .456f, .406f }, deviations = { .229f, .224f, .225f };
            for (int i = 0; i < 384 * 384; i++)
                for (int c = 0; c < 3; c++) tensor[c * 384 * 384 + i] = (frame.Rgb[3 * i + c] / 255f - means[c]) / deviations[c];
            Check(classifier.Predict(tensor).Confidence > 0, "随包解码图像的实际 ONNX 推理");
        }
        else
        {
        var offline = new OrientationSortOptions { OrientationMode = OrientationDetectionMode.Accurate,
            FfprobePath = Path.Combine(root, "无探测器.exe"), FfmpegPath = Path.Combine(root, "无抽帧器.exe"),
            EnableDirectMl = false, Log = Console.WriteLine };
        var native = new OrientationSortService().Identify(root, offline, selected).Single();
        Console.WriteLine($"随包库 ONNX {native.OrientationSource} score={native.VisualScore} ffprobe={native.FfprobeProcesses} {native.Error}");
        Check(native.FfprobeProcesses == 0 && native.Width == accurate.Width && native.Height == accurate.Height && native.VisualScore > 0,
            "无外部命令时随包库可读取 10bit 422 尺寸并抽帧推理");
        }
        options.OnnxModelPath = Path.Combine(root, "不存在.onnx");
        var unavailable = sorter.Run(root, options, null, Console.WriteLine, () => false, selected);
        if (Isolated)
        {
            Check(!unavailable.Success && unavailable.Copied == 0 && Digest(camera) == original[camera]
                && unavailable.Message.Contains("orientation.onnx"), "隔离模式拒绝未授权模型，明确原因且原件不变");
            return;
        }
        Check(unavailable.Review == 1 && unavailable.Copied == 0 && File.Exists(camera), "缺少模型时原件留在原位");
#endif
        Check(unavailable.ReviewCount == 1 && unavailable.Skipped == 0, "人工确认项不重复计入已跳过");
        Check(!new SortUndoService().CanUndo(unavailable.ManifestPath, out _), "整批待确认不显示撤销");
    }


    private static void CheckExports(string fixture)
    {
        string cube = Path.Combine(fixture, "input.cube");
        File.WriteAllText(cube, "LUT_3D_SIZE 2\n0 0 0\n1 0 0\n0 1 0\n1 1 0\n0 0 1\n1 0 1\n0 1 1\n1 1 1\n");
        var split = new LutSplitService().Run(new LutSplitRequest("export", cube, Path.Combine(fixture, "exports"), "all"));
        Check(split.Success && split.Outputs.Count == 4 && split.Outputs.All(File.Exists), "LUT 四路导出 " + split.Message);
        string draft = Path.Combine(fixture, "draft_content.json");
        File.WriteAllText(draft, """{"fps":25,"width":0,"height":0,"tracks":[],"materials":{}}""");
        var request = new ResolveConversionRequest { InputPath = draft,
            OutputDirectory = Isolated ? TestFolder("TimelineOutput") : Path.Combine(fixture, "xml"), OutputTypes = "audio_df,audio_comp,video_df",
            FfprobePath = Isolated ? TestFolder("Tools/ffprobe.exe") : "ffprobe" };
        Check(!new ResolveConversionService().Convert(request).Success, "空轨不能冒充成功导出");
        var range = new { start = 0, duration = 400000 };
        var media = new { id = "v", type = "video", path = Path.Combine(SortInput(fixture, "方向"), "320x180.mp4"), width = 320, height = 180, duration = 400000 };
        var clip = new { id = "c", material_id = "v", target_timerange = range, source_timerange = range, speed = 1.0 };
        string music = Path.Combine(fixture, "music.wav");
        Check(RunMediaTool("ffmpeg", "-nostdin", "-v", "error", "-f", "lavfi", "-i", "sine=duration=1", music).ExitCode == 0, "生成独立配乐");
        var audio = new { id = "a", type = "audio", path = music, duration = 1000000 };
        var videoTrack = new { type = "video", segments = new[] { clip } };
        var musicTrack = new { type = "audio", segments = new[] { new { id = "music", material_id = "a", target_timerange = range, source_timerange = range } } };
        void WriteDraft(params object[] tracks) => File.WriteAllText(draft, JsonSerializer.Serialize(new {
            fps = 29.97, duration = 400000, draft_canvas_config = new { width = 1080, height = 1920 },
            materials = new { videos = new[] { media }, audios = new[] { audio } }, tracks }));
        WriteDraft(videoTrack, musicTrack);
        var conversion = new ResolveConversionService().Convert(request);
        Check(conversion.Success && File.Exists(conversion.SummaryPath) && File.Exists(conversion.Summary.FinalXml)
            && File.Exists(conversion.Summary.BackupXml) && File.Exists(conversion.Summary.PureVideoXml), "明文草稿导出三种 XML 和摘要 " + conversion.Message);
        static System.Xml.Linq.XElement SequenceMedia(string path) => System.Xml.Linq.XDocument.Load(path).Root!.Element("sequence")!.Element("media")!;
        static int Clips(System.Xml.Linq.XElement sequence, string kind) => sequence.Element(kind)!.Elements("track").SelectMany(track => track.Elements("clipitem")).Count();
        var outputs = new[] { conversion.Summary.FinalXml, conversion.Summary.BackupXml, conversion.Summary.PureVideoXml }.Select(SequenceMedia).ToArray();
        Check(outputs.All(sequence => {
            var format = sequence.Element("video")!.Element("format")!.Element("samplecharacteristics")!;
            return (int)format.Element("width")! == 1080 && (int)format.Element("height")! == 1920;
        }), "三种 XML 均保留竖版画布 1080×1920");
        Check(outputs.All(sequence => Clips(sequence, "video") == 1) && outputs.Take(2).All(sequence => Clips(sequence, "audio") > 0)
            && Clips(outputs[2], "audio") == 0, "带音频两版保留配乐，纯视频无独立音轨");
        request.Timeline.Width = 1280;
        request.Timeline.Height = 720;
        WriteDraft(videoTrack, new { type = "audio", mute = true, segments = musicTrack.segments });
        var manual = SequenceMedia(new ResolveConversionService().Convert(request).Summary.FinalXml);
        Check((int)manual.Element("video")!.Element("format")!.Element("samplecharacteristics")!.Element("width")! == 1280
            && Clips(manual, "audio") == 0, "手动覆盖尺寸优先且静音配乐不写入");
        WriteDraft(musicTrack);
        request.OutputTypes = "video_df";
        Check(!new ResolveConversionService().Convert(request).Success, "仅配乐输入不能发布空的纯视频序列");
    }

    private static void CheckLegacy(string fixture)
    {
        string source = Path.Combine(fixture, "legacy.json"), destination = Path.Combine(fixture, "new-settings");
        string original = JsonSerializer.Serialize(new { SettingsVersion = 1, Startup = new { StartWithWindows = true },
            BossKeyRaw = JsonSerializer.Serialize(new { SettingsVersion = 5, Hotkey = new { Modifiers = 2, Key = 123 },
                BoundWindows = new[] { new { Title = "缺少身份" } } }) });
        File.WriteAllText(source, original);
        Check(LegacySettingsMigration.Import(source, destination) && !LegacySettingsMigration.Import(source, destination)
            && File.ReadAllText(source) == original, "旧配置仅首次导入且保留原件");
        var settings = new JsonSettingsStore(destination).Load();
        Check(settings.LegacyMigration is { HotkeyNeedsRebind: true, StartupHandoffPending: true, PendingBindings.Length: 1 }
            && !settings.Startup.StartWithWindows, "旧自启等待确认，缺少身份的目标等待重绑");
        var preferences = new BossKeyPreferences(destination);
        if (Isolated)
        {
            Check(!new BossKeyChord(2, 123).IsValid && BossKeyChord.Default.IsValid && !preferences.CanSave
                && preferences.LoadError != null && settings.LegacyMigration!.HotkeyNeedsRebind,
                "隔离模式保留旧 F12 待重绑标志，拒绝注册和写入真实偏好");
            return;
        }
        Check(preferences.RequiresHotkeyRebind && preferences.LoadError != null && preferences.CanSave, "旧 F12 不会自动注册");
        preferences.Save(BossKeyChord.Default);
        Check(!preferences.RequiresHotkeyRebind && new BossKeyPreferences(destination).LoadError is null, "重新录键后允许启动");
    }

    private static void CheckOrientationCacheAndVote(string fixture)
    {
        string cacheFile = Path.Combine(fixture, "orientation-cache-selftest.json");
        var cache = new MediaTools.Services.Sorter.OrientationResultCache(cacheFile);
        Check(!cache.TryGet("C:\\clip.mp4", 100, 200, "C:\\model.onnx", 300, 400, out _), "方向缓存缺失时返回未命中");

        File.WriteAllText(cacheFile, "{broken-json");
        var corruptCache = new MediaTools.Services.Sorter.OrientationResultCache(cacheFile);
        Check(!corruptCache.TryGet("C:\\clip.mp4", 100, 200, "C:\\model.onnx", 300, 400, out _), "方向缓存损坏时静默丢弃");

        File.WriteAllText(cacheFile, "{\"SchemaVersion\":999,\"SavedAt\":\"2026-12-24T00:00:00+08:00\",\"Payload\":{\"Entries\":[]}}");
        var wrongSchemaCache = new MediaTools.Services.Sorter.OrientationResultCache(cacheFile);
        Check(!wrongSchemaCache.TryGet("C:\\clip.mp4", 100, 200, "C:\\model.onnx", 300, 400, out _), "方向缓存 schema 不符时静默丢弃");

        var validEntry = new MediaTools.Services.Sorter.OrientationCacheEntry(
            "C:\\clip.mp4", 100, 200, "C:\\model.onnx", 300, 400,
            MediaTools.Services.Sorter.OrientationResultCache.PolicyVersion,
            1920, 1080, 0, 1920, 1080, 5.0, false, 0, 0.96, 1,
            "horizontal", "onnx_agrees_metadata_v1", string.Empty);
        var unavailableEntry = validEntry with { SourcePath = "C:\\unavail.mp4", Category = "review", OrientationSource = "accurate_unavailable_review" };
        wrongSchemaCache.Put(validEntry);
        wrongSchemaCache.Put(unavailableEntry);
        Check(wrongSchemaCache.Flush(), "方向缓存写入成功");

        var reloaded = new MediaTools.Services.Sorter.OrientationResultCache(cacheFile);
        Check(reloaded.TryGet("c:\\clip.mp4", 100, 200, "C:\\MODEL.ONNX", 300, 400, out var hit)
            && hit is { Category: "horizontal", FramesUsed: 1, OrientationSource: "onnx_agrees_metadata_v1" },
            "方向缓存重载命中且路径大小写不敏感");
        Check(reloaded.TryGet("C:\\sub\\..\\clip.mp4", 100, 200, "C:\\dir\\..\\model.onnx", 300, 400, out _),
            "方向缓存自动归一化相对路径段");
        Check(!reloaded.TryGet("C:\\unavail.mp4", 100, 200, "C:\\model.onnx", 300, 400, out _), "方向缓存不持久化 accurate_unavailable_review 瞬态失败");
        Check(!reloaded.TryGet("C:\\clip.mp4", 101, 200, "C:\\model.onnx", 300, 400, out _), "视频大小变化导致方向缓存失效");
        Check(!reloaded.TryGet("C:\\clip.mp4", 100, 201, "C:\\model.onnx", 300, 400, out _), "视频修改时间变化导致方向缓存失效");
        Check(!reloaded.TryGet("C:\\clip.mp4", 100, 200, "C:\\model.onnx", 301, 400, out _), "模型大小变化导致方向缓存失效");
        Check(!reloaded.TryGet("C:\\clip.mp4", 100, 200, "C:\\model.onnx", 300, 401, out _), "模型修改时间变化导致方向缓存失效");
        Check(!reloaded.TryGet("C:\\clip.mp4", 100, 200, "C:\\other.onnx", 300, 400, out _), "模型路径变化导致方向缓存失效");

        // 策略版本变更也必须失效
        string oldPolicyJson = File.ReadAllText(cacheFile).Replace(
            MediaTools.Services.Sorter.OrientationResultCache.PolicyVersion, "old_policy_v0", StringComparison.Ordinal);
        File.WriteAllText(cacheFile, oldPolicyJson);
        var oldPolicyCache = new MediaTools.Services.Sorter.OrientationResultCache(cacheFile);
        Check(!oldPolicyCache.TryGet("C:\\clip.mp4", 100, 200, "C:\\model.onnx", 300, 400, out _), "策略版本变化导致方向缓存失效");

        // 冲突加深核验：即使首帧置信度 >= 0.92，forceVote=true 仍须走三帧加权投票。
        var first = new OrientationPrediction(OrientationDecision.Horizontal, 0.94f, 0.06f, new[] { 0.94f, 0.06f, 0f, 0f }, true, 0.94);
        var second = new OrientationPrediction(OrientationDecision.Vertical, 0.02f, 0.98f, new[] { 0.02f, 0.98f, 0f, 0f }, true, 0.98);
        var third = new OrientationPrediction(OrientationDecision.Vertical, 0.02f, 0.98f, new[] { 0.02f, 0.98f, 0f, 0f }, true, 0.98);
        OrientationPrediction skipped = OnnxOrientationClassifier.Vote(first, second, third, forceVote: false);
        OrientationPrediction forced = OnnxOrientationClassifier.Vote(first, second, third, forceVote: true);
        Check(ReferenceEquals(skipped, first) && OnnxOrientationClassifier.Vote(first, second, null, forceVote: true).Decision == OrientationDecision.Review,
            "首帧直通保留原对象，强制投票缺帧时保留人工确认");
        float[] probabilities = OnnxOrientationClassifier.Softmax(new[] { 4f, 3f, 2f, 1f }, 4f);
        Check(probabilities.Length == 4 && Math.Abs(probabilities[0] - 0.6439143f) < 1e-6f
            && Math.Abs(probabilities.Sum() - 1f) < 1e-6f && OnnxOrientationClassifier.Softmax(Array.Empty<float>(), 0).Length == 0
            && float.IsNaN(OnnxOrientationClassifier.Softmax(new[] { float.NaN }, 0)[0]),
            "公开方向概率接口兼容空输入和非有限浮点数");
        Check(skipped.Decision == OrientationDecision.Horizontal && skipped.Confidence == 0.94, "无冲突且首帧高置信度保留单帧结论");
        Check(forced.Decision == OrientationDecision.Review && forced.Confidence < 0.70, "forceVote=true 强制三帧加权投票并检出冲突");

        // P1-3 回归：共享 ONNX 会话闲置超时配置与立即释放入口。
        Check(MediaTools.Modules.Sorter.OrientationContentAnalyzer.SharedSessionIdleTimeout >= TimeSpan.FromMinutes(2)
            && MediaTools.Modules.Sorter.OrientationContentAnalyzer.SharedSessionIdleTimeout <= TimeSpan.FromMinutes(5),
            "共享 ONNX 会话默认闲置释放时长位于 2–5 分钟区间");
        MediaTools.Modules.Sorter.OrientationSortService.ReleaseIdleSharedSession();
        Check(!MediaTools.Modules.Sorter.OrientationContentAnalyzer.HasActiveSharedSession,
            "ReleaseIdleSharedSession 后共享 ONNX 会话状态为未驻留");

        // v1.0.103 关键改动接线核验（P1-4 / P2 / 动效手感 / 登录主页按钮 / 死代码清理 / 红字补齐）。
        DirectoryInfo? repoDir = new DirectoryInfo(AppContext.BaseDirectory);
        while (repoDir is not null && !File.Exists(Path.Combine(repoDir.FullName, "winui", "MediaTools.WinUI.sln")))
            repoDir = repoDir.Parent;
        if (repoDir is not null)
        {
            string winui = Path.Combine(repoDir.FullName, "winui", "src", "MediaTools.WinUI");
            string photoSrc = File.ReadAllText(Path.Combine(winui, "Pages", "PhotoLayoutPage.xaml.cs"));
            Check(photoSrc.Contains("override void OnNavigatedFrom", StringComparison.Ordinal)
                && photoSrc.Contains("ReleaseDecodedBitmaps", StringComparison.Ordinal),
                "PhotoLayoutPage 离页释放解码图已接线");
            string settingsStudioSrc = File.ReadAllText(Path.Combine(winui, "Pages", "SettingsPage.Studio.cs"));
            Check(settingsStudioSrc.Contains("ValidateModelLightweight", StringComparison.Ordinal)
                && !settingsStudioSrc.Contains("new OnnxOrientationClassifier(", StringComparison.Ordinal),
                "设置页模型校验已轻量化，不再拉起 DirectML");
            string settingsXamlSrc = File.ReadAllText(Path.Combine(winui, "Pages", "SettingsPage.xaml"));
            Check(!settingsXamlSrc.Contains("x:Name=\"ManualTools\"", StringComparison.Ordinal),
                "永久隐藏死代码 ManualTools XAML 已清理");
            string mainWindowSrc = File.ReadAllText(Path.Combine(winui, "MainWindow.xaml.cs"));
            Check(mainWindowSrc.Contains("ScheduleTrayMemoryTrim", StringComparison.Ordinal)
                && mainWindowSrc.Contains("SetProcessWorkingSetSize", StringComparison.Ordinal),
                "最小化/托盘内存修剪已接线");
            string visualsSrc = File.ReadAllText(Path.Combine(winui, "MainWindow.Visuals.cs"));
            Check(visualsSrc.Contains("AttachHomeTileMotion", StringComparison.Ordinal)
                && visualsSrc.Contains("AttachFlowPillMotion", StringComparison.Ordinal)
                && visualsSrc.Contains("WireSlider", StringComparison.Ordinal)
                && visualsSrc.Contains("WireToggleSwitch", StringComparison.Ordinal),
                "主页卡片、按钮、滑块、开关统一动效手感已接线");
            string homeSrc = File.ReadAllText(Path.Combine(winui, "Pages", "HomePage.xaml.cs"));
            Check(homeSrc.Contains("WatermarkTile, ConvertTile, ParserTile, BossTile", StringComparison.Ordinal)
                && homeSrc.Contains("AttachHomeTileMotion(ConvertTile", StringComparison.Ordinal)
                && homeSrc.Contains("AttachHomeTileMotion(ParserTile", StringComparison.Ordinal),
                "主页 Reveal 与 9 卡悬浮/按压动效全覆盖");
            string parserDialogSrc = File.ReadAllText(Path.Combine(winui, "Pages", "ParserAccountDialog.cs"));
            Check(parserDialogSrc.Contains("打开网站主页", StringComparison.Ordinal)
                && parserDialogSrc.Contains("ParserAccountOpenHomePageButton", StringComparison.Ordinal)
                && parserDialogSrc.Contains("client.HomePageUri", StringComparison.Ordinal),
                "解析页登录弹框包含打开网站主页按钮");
            string lutPageSrc = File.ReadAllText(Path.Combine(winui, "Pages", "LutSplitPage.xaml.cs"));
            Check(lutPageSrc.Contains("SetPreviewBackendStatus", StringComparison.Ordinal)
                && lutPageSrc.Contains("StudioErrorBrush", StringComparison.Ordinal)
                && lutPageSrc.Contains("MediaToolPrompt.EnsureAsync(XamlRoot, _settings, \"ffmpeg\")", StringComparison.Ordinal),
                "分离 LUT 页 MPV 不可用标红与切 FFmpeg 即时 Ensure 检查已补齐");

            // v1.0.104 界面沉浸化大单接线核验（全应用无黑框媒体舞台 / LUT 沉浸画幅 / 扫描重构与并发飞入 / 首页层次与全局切页过渡）。
            string tokensXaml = File.ReadAllText(Path.Combine(winui, "Themes", "StudioTokens.xaml"));
            Check(tokensXaml.Contains("x:Key=\"StudioMediaStageBrush\"", StringComparison.Ordinal)
                && tokensXaml.Contains("x:Key=\"StudioMediaFrameRimBrush\"", StringComparison.Ordinal)
                && tokensXaml.Contains("x:Key=\"StudioMediaEmptyBorderBrush\"", StringComparison.Ordinal)
                && tokensXaml.Contains("x:Key=\"StudioHomeTileHoverSurfaceBrush\"", StringComparison.Ordinal)
                && !tokensXaml.Contains("Color=\"#FF0E0E12\"", StringComparison.Ordinal),
                "StudioTokens 定义沉浸媒体舞台与浅色明亮卡片悬停令牌，移除浅色黑框 #FF0E0E12");

            string lutXaml = File.ReadAllText(Path.Combine(winui, "Pages", "LutSplitPage.xaml"));
            string lutStudio = File.ReadAllText(Path.Combine(winui, "Pages", "LutSplitPage.Studio.cs"));
            string watermarkXaml = File.ReadAllText(Path.Combine(winui, "Pages", "WatermarkPage.xaml"));
            string photoXaml = File.ReadAllText(Path.Combine(winui, "Pages", "PhotoLayoutPage.xaml"));
            Check(!lutXaml.Contains("StudioDarkroomBrush", StringComparison.Ordinal)
                && !watermarkXaml.Contains("StudioDarkroomBrush", StringComparison.Ordinal)
                && !photoXaml.Contains("StudioDarkroomBrush", StringComparison.Ordinal)
                && lutXaml.Contains("StudioMediaStageBrush", StringComparison.Ordinal)
                && lutXaml.Contains("x:Name=\"MediaFrameHost\"", StringComparison.Ordinal)
                && lutXaml.Contains("x:Name=\"MediaFrameRim\"", StringComparison.Ordinal)
                && lutStudio.Contains("MediaFrameRim.Visibility = Visibility.Visible", StringComparison.Ordinal),
                "LUT / 水印 / 拼版三页预览框全部去除黑框，改用沉浸舞台与贴合画幅细边");

            string blocksCanvasSrc = File.ReadAllText(Path.Combine(winui, "Win2D", "CategoryBlocksCanvas.cs"));
            string sorterCodeSrc = File.ReadAllText(Path.Combine(winui, "Pages", "SorterPage.xaml.cs"));
            Check(blocksCanvasSrc.Contains("SorterFlightEngine", StringComparison.Ordinal)
                && blocksCanvasSrc.Contains("DrawTopScanFilament", StringComparison.Ordinal)
                && !blocksCanvasSrc.Contains("new Rect(0, scanY, width, 80)", StringComparison.Ordinal)
                && sorterCodeSrc.Contains("BeginLiveActivity(", StringComparison.Ordinal)
                && sorterCodeSrc.Contains("FlushFeedbackFlights(", StringComparison.Ordinal),
                "素材整理画布已移除旧全屏大光柱，接入温和扫描细丝与并发飞入分类区");

            string homeXaml = File.ReadAllText(Path.Combine(winui, "Pages", "HomePage.xaml"));
            string mainXaml = File.ReadAllText(Path.Combine(winui, "MainWindow.xaml"));
            Check(homeXaml.Contains("StudioHomeTileHoverSurfaceBrush", StringComparison.Ordinal)
                && homeXaml.Contains("解析并下载素材", StringComparison.Ordinal)
                && mainXaml.Contains("Frame.ContentTransitions", StringComparison.Ordinal)
                && visualsSrc.Contains("AnimatePageTransition(", StringComparison.Ordinal)
                && !mainWindowSrc.Contains("new EntranceNavigationTransitionInfo()", StringComparison.Ordinal),
                "首页卡片浅色明亮层次、解析卡标题与全局单源页面过渡已收口");

            // v1.0.105 所有整理模式一键撤销：结果区常驻入口 + 按后缀位置记录可撤销。
            string sorterXaml = File.ReadAllText(Path.Combine(winui, "Pages", "SorterPage.xaml"));
            Check(sorterXaml.Contains("x:Name=\"UndoBar\"", StringComparison.Ordinal)
                && sorterXaml.Contains("x:Name=\"UndoHintText\"", StringComparison.Ordinal)
                && sorterXaml.Contains("x:Name=\"UndoButton\" Content=\"一键撤销\"", StringComparison.Ordinal)
                && !sorterXaml.Contains("Visibility=\"Collapsed\" Click=\"OnUndo\"", StringComparison.Ordinal)
                && sorterCodeSrc.Contains("UndoButton.Visibility = Visibility.Visible", StringComparison.Ordinal)
                && !sorterCodeSrc.Contains("UndoButton.Visibility = UndoButton.IsEnabled", StringComparison.Ordinal)
                && sorterXaml.Contains("Content=\"按后缀\"", StringComparison.Ordinal)
                && sorterXaml.Contains("Content=\"按方向 · 快速\"", StringComparison.Ordinal)
                && sorterXaml.Contains("Content=\"按方向 · 准确（ONNX）\"", StringComparison.Ordinal),
                "素材整理结果区常驻一键撤销按钮，三种整理模式共用入口");

            string parserXaml = File.ReadAllText(Path.Combine(winui, "Pages", "AssetParserPage.xaml"));
            string parserCode = File.ReadAllText(Path.Combine(winui, "Pages", "AssetParserPage.xaml.cs"));
            Check(parserXaml.Contains("x:Name=\"ParseStopButton\"", StringComparison.Ordinal)
                && parserXaml.Contains("Click=\"OnStopParse\"", StringComparison.Ordinal)
                && parserCode.Contains("_apiClient.ParseAsync(queued.Link, cancellationToken)", StringComparison.Ordinal)
                && parserCode.Contains("_coordinator.CancelPending();", StringComparison.Ordinal)
                && parserCode.Contains("_parseGeneration++", StringComparison.Ordinal),
                "解析页带停止按钮，取消当前请求并清空待解析队列后可立即换链接");

            // v1.0.114 真机四修回归断言 + v1.0.115 全应用折叠入口统一 Expander
            string settingsCode = File.ReadAllText(Path.Combine(winui, "Pages", "SettingsPage.xaml.cs"));
            string ingestXamlSrc = File.ReadAllText(Path.Combine(winui, "Pages", "IngestPage.xaml"));
            Check(!settingsCode.Contains("MoveUpdateSectionToTop", StringComparison.Ordinal)
                && settingsXamlSrc.IndexOf("x:Name=\"UpdateSection\"", StringComparison.Ordinal) > 0
                && settingsXamlSrc.IndexOf("x:Name=\"UpdateSection\"", StringComparison.Ordinal)
                   < settingsXamlSrc.IndexOf("x:Name=\"AppearanceHeader\"", StringComparison.Ordinal),
                "设置页应用更新分区 XAML 静态置顶，构造期无元素搬移");
            Check(mainWindowSrc.Contains("ClearBackStackSafely", StringComparison.Ordinal)
                && mainWindowSrc.Contains("ScheduleRecoverNavigation", StringComparison.Ordinal),
                "MainWindow 导航恢复与清栈已避开导航中修改 BackStack");
            Check(visualsSrc.Contains("HomeTileWired", StringComparison.Ordinal)
                && visualsSrc.Contains("IsHomeTileMotionAttached", StringComparison.Ordinal)
                && homeSrc.Contains("InstallCardMotion();", StringComparison.Ordinal),
                "首页九卡悬浮动效独立挂载表与构造即挂载防被 Wire 拦截");
            string timelineXamlSrc = File.ReadAllText(Path.Combine(winui, "Pages", "TimelinePage.xaml"));
            Check(tokensXaml.Contains("x:Key=\"StudioExpanderStyle\"", StringComparison.Ordinal)
                && !tokensXaml.Contains("DefaultExpanderStyle", StringComparison.Ordinal)
                && !tokensXaml.Contains("<StaticResource x:Key=\"ExpanderHeaderBackground\"", StringComparison.Ordinal)
                && sorterXaml.Contains("<Expander x:Name=\"AdvancedExpander\" Grid.Row=\"4\" Header=\"高级设置\" Style=\"{StaticResource StudioExpanderStyle}\" AutomationProperties.AutomationId=\"SorterAdvancedExpander\">", StringComparison.Ordinal)
                && sorterXaml.Contains("x:Name=\"DetailsExpander\" Header=\"服务日志与最近清单\" Style=\"{StaticResource StudioExpanderStyle}\" AutomationProperties.AutomationId=\"SorterDetailsExpander\"", StringComparison.Ordinal)
                && watermarkXaml.Contains("<Expander x:Name=\"Advanced\" Header=\"输出设置\" Style=\"{StaticResource StudioExpanderStyle}\" AutomationProperties.AutomationId=\"WatermarkOutputSettings\">", StringComparison.Ordinal)
                && ingestXamlSrc.Contains("<Expander x:Name=\"MoreOptions\" Header=\"更多收卡选项\" Style=\"{StaticResource StudioExpanderStyle}\" AutomationProperties.AutomationId=\"IngestMoreOptions\">", StringComparison.Ordinal)
                && ingestXamlSrc.Contains("<Expander x:Name=\"CompletionDetailsExpander\" Header=\"收卡详情\" Style=\"{StaticResource StudioExpanderStyle}\" AutomationProperties.AutomationId=\"IngestDetailsToggleButton\">", StringComparison.Ordinal)
                && ingestXamlSrc.Contains("x:Name=\"CompletionDetailsPanel\"", StringComparison.Ordinal)
                && timelineXamlSrc.Contains("<Expander x:Name=\"TimelineDetailSection\"", StringComparison.Ordinal)
                && timelineXamlSrc.Contains("<Expander x:Name=\"AdvancedExpander\" Header=\"输出目录与日志设置\" Style=\"{StaticResource StudioExpanderStyle}\" AutomationProperties.AutomationId=\"TimelineAdvancedToggle\">", StringComparison.Ordinal)
                && timelineXamlSrc.Contains("<Expander x:Name=\"DetailsExpander\" Header=\"查看诊断日志\" Style=\"{StaticResource StudioExpanderStyle}\" AutomationProperties.AutomationId=\"TimelineDetailsToggle\">", StringComparison.Ordinal)
                && !ingestXamlSrc.Contains("x:Name=\"DetailsToggleButton\"", StringComparison.Ordinal)
                && !sorterCodeSrc.Contains("OnAdvancedToggle", StringComparison.Ordinal)
                && !ingestXamlSrc.Contains("OnMoreOptionsChanged", StringComparison.Ordinal)
                && !timelineXamlSrc.Contains("OnToggleAdvanced", StringComparison.Ordinal)
                && !timelineXamlSrc.Contains("OnToggleDetails", StringComparison.Ordinal)
                && !timelineXamlSrc.Contains("OnToggleDetailPanel", StringComparison.Ordinal),
                "全应用可折叠区块统一标准 Expander 与 StudioExpanderStyle，旧手写折叠事件已清理");
        }
    }
}
