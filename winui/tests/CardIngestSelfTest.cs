#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.WinUI.Ingest;

internal static class CardIngestSelfTest
{
    private static int _assertions;
    private static void Check(bool condition, string message)
    {
        _assertions++;
        if (!condition) throw new Exception(message);
    }
    private static void Ignore(IngestProgress progress) { }
    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static void CreateFixtureLink(string link, string target)
    {
        try { File.CreateSymbolicLink(link, target); }
        catch (IOException error) when (OperatingSystem.IsWindows() && (error.HResult & 0xffff) == 1314)
        {
            // 无文件符号链接特权时，使用指向同一个隔离根内目录的 NTFS 联接点验证拒绝路径。
            string directory = Path.GetDirectoryName(target)!;
            if (!MediaTools.Core.AppPaths.IsPathWithinTestRoot(directory) || !MediaTools.Core.AppPaths.IsPathWithinTestRoot(link)) throw;
            var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
            { UseShellExecute = false, CreateNoWindow = true };
            start.Environment["LINK_FIXTURE"] = link;
            start.Environment["TARGET_FIXTURE"] = directory;
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-WindowStyle", "Hidden", "-Command",
                "New-Item -ItemType Junction -Path $env:LINK_FIXTURE -Target $env:TARGET_FIXTURE -ErrorAction Stop | Out-Null" }) start.ArgumentList.Add(arg);
            using var process = System.Diagnostics.Process.Start(start)!;
            if (!process.WaitForExit(10000) || process.ExitCode != 0) throw;
            Console.WriteLine("本机没有文件符号链接权限，已创建隔离目录联接点。");
        }
        Check((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0, "试验对象必须是真实重解析点");
    }

    public static async Task<int> Main(string[] args)
    {
        string fixture = Path.GetFullPath(args.Single());
        Directory.CreateDirectory(fixture);
        DateTimeOffset clock = new(2026, 11, 27, 23, 59, 59, TimeSpan.FromHours(8));
        string source = Path.Combine(fixture, "source");
        string root = Path.Combine(fixture, "destination");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(root);
        string identity = "fixture-card-A";
        string data = Path.Combine(fixture, "app-data");
        var service = new CardIngestService(root, () => clock, _ => identity, dataDirectory: data);
        var includeXml = new IngestOptions(CopyXml: true, CopyAndSort: false);
        string day = service.GetDestination(clock);
        Check(day == Path.Combine(root, "2611", "261127"), "目的地必须月份平铺且无年份层");
        Check(service.GetDestination(clock.AddMonths(2)) == Path.Combine(root, "2701", "270127"), "跨年月份口径");
        Check(!Directory.EnumerateFileSystemEntries(root).Any(), "构造与预览不能扫描源或创建目录");
        Directory.CreateDirectory(Path.Combine(source, "DCIM", "子目录"));
        File.WriteAllText(Path.Combine(source, "DCIM", "子目录", "视频.MP4"), "真实隔离夹具：视频与边车一起收");
        File.WriteAllText(Path.Combine(source, "DCIM", "M01.XML"), "边车");
        File.WriteAllBytes(Path.Combine(source, ".hidden"), Array.Empty<byte>());
        var original = Directory.GetFiles(source, "*", SearchOption.AllDirectories).ToDictionary(p => p, Hash);
        Check(!new IngestOptions().CopyXml && new IngestOptions().CopyAndSort, "现行默认跳过XML、拷贝并整理开启");
        string defaultRoot = Path.Combine(fixture, "default-destination"); Directory.CreateDirectory(defaultRoot);
        var defaultService = new CardIngestService(defaultRoot, () => clock, _ => identity,
            dataDirectory: Path.Combine(fixture, "default-app-data"));
        IngestSession defaults = await defaultService.StartAsync(source, defaultService.GetDestination(clock), Ignore, CancellationToken.None);
        Check(defaults.AllCopied && defaults.Files.Count == 2 && defaults.SkippedXml == 1
            && defaults.Files.All(f => !Path.GetExtension(f.Source).Equals(".xml", StringComparison.OrdinalIgnoreCase)),
            "默认XML不进入拷贝清单和计数，非XML递归文件仍完整拷入");
        Check(Directory.GetFiles(defaultRoot, "*", SearchOption.AllDirectories)
            .All(p => !Path.GetExtension(p).Equals(".xml", StringComparison.OrdinalIgnoreCase))
            && original.All(pair => Hash(pair.Key) == pair.Value), "默认跳过XML不发布边车，也不修改任何源文件");
        var progress = new System.Collections.Generic.List<IngestProgress>();
        // 原有边车完整性场景显式打开XML；不再把旧默认值当隐含前提。
        IngestSession result = await service.StartAsync(source, day, progress.Add, CancellationToken.None, options: includeXml);
        Check(result.AllCopied && !result.AllVerified && result.Files.Count == 3, "递归、隐藏文件、边车和零字节文件先全部拷完待验");
        await service.VerifyAsync(result, Ignore, CancellationToken.None);
        Check(result.AllVerified, "显式校验后递归、隐藏文件、边车和零字节文件全部通过");
        Check(result.Files.All(f => f.SourceSize == f.DestinationSize && f.SourceSha256 == f.DestinationSha256
            && f.SourceSha256.Length == 64 && File.Exists(f.Destination)), "逐文件真实大小＋SHA256");
        Check(progress.Any(p => p.Index == 3 && p.Total == 3 && p.RelativePath.Length > 0), "真实 n/N 与文件名进度");
        foreach (var pair in original) Check(File.Exists(pair.Key) && Hash(pair.Key) == pair.Value, "源文件逐字节不变");
        Check(result.ManifestPaths.Count == 1 && Path.GetDirectoryName(result.ManifestPaths[0]) == Path.Combine(data, "Ingest"),
            "收卡记录只落注入应用域的Ingest目录");
        Check(!Directory.GetFiles(root, "收卡记录-*.json", SearchOption.AllDirectories).Any(), "素材日期夹不得混入收卡记账");
        using (JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(result.ManifestPaths[0])))
        {
            Check(manifest.RootElement.GetProperty("Files").GetArrayLength() == 3, "落盘清单列全文件");
            Check(manifest.RootElement.GetProperty("SourceRoot").GetString() == source, "落盘清单记录源根");
        }
        string manifestBefore = Hash(result.ManifestPaths[0]);
        string firstManifest = result.ManifestPaths[0];
        IngestSession conflict = await service.StartAsync(source, day, Ignore, CancellationToken.None, options: includeXml);
        Check(conflict.Files.All(f => f.State == IngestState.Conflict) && !conflict.AllVerified, "既有同路径全部冲突且不伪报成功");
        Check(Hash(firstManifest) == manifestBefore, "第二批不得覆盖旧清单");
        IngestFile retryFile = conflict.Files[0];
        string unaffected = Hash(conflict.Files[1].Destination);
        File.Delete(retryFile.Destination); // 仅删除隔离夹具目标，模拟人工处理冲突。
        await service.RetryAsync(conflict, retryFile, Ignore, CancellationToken.None);
        Check(retryFile.State == IngestState.Copied && conflict.Files[1].State == IngestState.Conflict, "只重拷选中一项且不自动校验");
        bool batchRejected = false;
        try { await service.VerifyAsync(conflict, Ignore, CancellationToken.None); }
        catch (InvalidOperationException) { batchRejected = true; }
        var verified = await MediaTools.Services.Ingest.Sha256IngestVerifier.VerifyAsync(retryFile.Source, retryFile.Destination);
        Check(batchRejected && verified.Passed && retryFile.State == IngestState.Copied && !conflict.AllVerified,
            "选中项单独校验通过，整批仍有冲突，拒绝显示整批通过");
        Check(Hash(conflict.Files[1].Destination) == unaffected && Hash(firstManifest) == manifestBefore, "不碰其他目标与旧清单");
        bool rejected = false;
        try { await service.RetryAsync(conflict, new IngestFile { State = IngestState.Failed }, Ignore, CancellationToken.None); }
        catch (InvalidOperationException) { rejected = true; }
        Check(rejected, "拒绝不属于本批的重拷项");

        string another = Path.Combine(fixture, "another");
        Directory.CreateDirectory(another);
        File.WriteAllBytes(Path.Combine(another, "big.bin"), new byte[2 * 1024 * 1024]);
        var cancel = new CancellationTokenSource();
        IngestSession cancelled = await service.StartAsync(another, day, p => { if (p.Phase == "拷贝") cancel.Cancel(); }, cancel.Token);
        Check(cancelled.Cancelled && !cancelled.AllVerified && cancelled.Files[0].State == IngestState.Cancelled, "复制中取消可见");
        Check(!File.Exists(Path.Combine(day, "big.bin")) && cancelled.ManifestPaths.Count == 1, "取消不发布正式文件，仍存清单");
        Check(!Directory.GetFiles(day, "*.tmp", SearchOption.AllDirectories).Any(), "取消清理自己临时文件");
        await service.RetryAsync(cancelled, cancelled.Files[0], Ignore, CancellationToken.None);
        Check(cancelled.AllCopied && !cancelled.AllVerified, "取消后的已枚举文件可单独重拷至待验");
        await service.VerifyAsync(cancelled, Ignore, CancellationToken.None);
        Check(cancelled.AllVerified, "补拷后仍须独立校验才通过");

        File.WriteAllText(Path.Combine(another, "corrupt.bin"), "拷完后的损坏必须被后台校验检出");
        string corruptTarget = Path.Combine(fixture, "corrupt-target");
        IngestSession corrupted = await service.StartAsync(another, corruptTarget, Ignore, CancellationToken.None, corruptTarget);
        Check(corrupted.AllCopied, "坏件试验独立于前一批同名 big.bin，全部副本已发布");
        string corruptPath = corrupted.Files.Single(f => f.RelativePath == "corrupt.bin").Destination;
        byte[] corruptBytes = File.ReadAllBytes(corruptPath);
        corruptBytes[0] ^= 0xFF;
        File.WriteAllBytes(corruptPath, corruptBytes);
        await service.VerifyAsync(corrupted, Ignore, CancellationToken.None);
        Check(corrupted.Files.Single(f => f.RelativePath == "corrupt.bin").State == IngestState.Corrupt
            && File.Exists(corruptPath) && !corrupted.AllVerified, "同尺寸坏副本检出并保留，不能伪报通过");
        Check(!Directory.GetFiles(day, "*.tmp", SearchOption.AllDirectories).Any(), "失败清理临时文件");

        File.WriteAllText(Path.Combine(another, "race.bin"), "不覆盖竞态");
        IngestSession raced = await service.StartAsync(another, day, p =>
        {
            if (p.Phase == "拷贝" && p.BytesCopied > 0 && p.RelativePath == "race.bin")
                File.WriteAllText(Path.Combine(day, "race.bin"), "外来既有目标");
        }, CancellationToken.None);
        Check(raced.Files.Single(f => f.RelativePath == "race.bin").State == IngestState.Conflict
            && File.ReadAllText(Path.Combine(day, "race.bin")) == "外来既有目标", "目标迟到竞态不覆盖");

        var missing = new CardIngestService(Path.Combine(fixture, "missing-root"), () => clock, _ => identity,
            dataDirectory: Path.Combine(fixture, "missing-app-data"));
        IngestSession missingResult = await missing.StartAsync(source, missing.GetDestination(clock), Ignore, CancellationToken.None);
        Check(missingResult.Files.Count == 0 && missingResult.Error.Contains("目的地根目录不可用")
            && !Directory.Exists(Path.Combine(fixture, "missing-root")), "目的地根不存在明确失败，不扫描不换盘");
        IngestSession overlap = await service.StartAsync(root, day, Ignore, CancellationToken.None);
        Check(overlap.Files.Count == 0 && overlap.Error.Contains("相互包含"), "阻止读写相互包含的路径");
        string parentWithSeparator = Path.TrimEndingDirectorySeparator(fixture) + Path.DirectorySeparatorChar;
        IngestSession rootOverlap = await service.StartAsync(parentWithSeparator, day, Ignore, CancellationToken.None);
        Check(rootOverlap.Files.Count == 0 && rootOverlap.Error.Contains("相互包含"), "带末尾分隔符的源目录不能绕过相互包含防护");
        var beforeScan = new CancellationTokenSource(); beforeScan.Cancel();
        IngestSession scanCancelled = await service.StartAsync(source, day, Ignore, beforeScan.Token);
        Check(!scanCancelled.EnumerationComplete && scanCancelled.Cancelled && !scanCancelled.AllVerified, "枚举前取消不伪造全量完成");

        string empty = Path.Combine(fixture, "empty-cancel"); Directory.CreateDirectory(empty);
        IngestSession emptyCancelled = await service.StartAsync(empty, day, Ignore, beforeScan.Token);
        Check(emptyCancelled.Cancelled && !emptyCancelled.AllVerified && emptyCancelled.Files.Count == 0, "空卡预先取消也不得伪报成功");
        string vanish = Path.Combine(fixture, "vanishing-source"); Directory.CreateDirectory(vanish);
        IngestSession incomplete = await service.StartAsync(vanish, day, p =>
        {
            if (p.Total == 0) Directory.Delete(vanish); // 只移除空夹具，模拟枚举时拔卡。
        }, CancellationToken.None);
        Check(!incomplete.EnumerationComplete && !incomplete.AllVerified && incomplete.Files.Single().IsDirectory,
            "目录枚举异常必须报告全量计数不完整");
        Check(incomplete.Files.All(f => f.Destination.Length > 0), "未拷入项也记计划目的地且明确失败状态");
        string swappedSource = Path.Combine(fixture, "swap-source"); Directory.CreateDirectory(swappedSource);
        byte[] swapPayload = new byte[3 * 1024 * 1024];
        new Random(1225).NextBytes(swapPayload);
        File.WriteAllBytes(Path.Combine(swappedSource, "swap-one.bin"), swapPayload);
        File.WriteAllBytes(Path.Combine(swappedSource, "swap-two.bin"), swapPayload);
        service.LargeFileParallelism = 1;
        bool switched = false;
        IngestSession swapped = await service.StartAsync(swappedSource, day, p =>
        {
            if (p.Phase == "拷贝" && p.FileCompleted && !switched)
            {
                switched = true;
                identity = "fixture-card-B";
            }
        }, CancellationToken.None);
        service.LargeFileParallelism = 0;
        Check(switched && swapped.SourceChanged && !swapped.AllVerified && swapped.Error.Contains("源卡身份"), "同盘符换卡立即中止批次");
        Check(swapped.Files.Count(f => f.State == IngestState.Copied) == 1
            && swapped.Files[1].State == IngestState.Failed && !File.Exists(swapped.Files[1].Destination), "第二张卡内容不得正式发布");
        await service.RetryAsync(swapped, swapped.Files[1], Ignore, CancellationToken.None);
        Check(swapped.SourceChanged && swapped.Files[1].State == IngestState.Failed, "错卡不能逐项重拷续原批次");
        identity = "fixture-card-A";
        await service.RetryAsync(swapped, swapped.Files[1], Ignore, CancellationToken.None);
        Check(swapped.AllCopied && !swapped.AllVerified && swapped.SourceVolumeIdentity == identity, "插回原卡后可重拷完成且清单保留卷身份");
        await service.VerifyAsync(swapped, Ignore, CancellationToken.None);
        Check(swapped.AllVerified, "插回原卡补拷后独立校验全部通过");

        clock = clock.AddDays(1);
        IngestSession stale = await service.StartAsync(source, day, Ignore, CancellationToken.None);
        Check(stale.Files.Count == 0 && stale.Error.Contains("日期已变化"), "跨零点旧预览不允许静默开拷");
        string nextDay = service.GetDestination(clock);
        string rolloverSource = Path.Combine(fixture, "rollover"); Directory.CreateDirectory(rolloverSource);
        // 小文件 4 路并发启动；跨零点需要第 5 个文件在首批完成、时钟推进后才开始，
        // 否则两文件同时起跑无法稳定覆盖“批内跨零点进入新当天夹”的场景。
        for (int index = 1; index <= 5; index++)
            File.WriteAllText(Path.Combine(rolloverSource, $"roll-{index}.bin"), "rollover-" + index);
        bool rolledOver = false;
        IngestSession rollover = await service.StartAsync(rolloverSource, nextDay, p =>
        {
            if (p.Phase == "拷贝" && p.FileCompleted && !rolledOver)
            {
                rolledOver = true;
                clock = clock.AddDays(1);
            }
        }, CancellationToken.None, options: includeXml);
        Check(rollover.AllCopied && !rollover.AllVerified && rollover.Directories.Count == 2 && rollover.ManifestPaths.Count == 1
            && Path.GetDirectoryName(rollover.ManifestPaths[0]) == Path.Combine(data, "Ingest"),
            "批内跨零点新文件进新当天夹，两夹共用应用域的一份待验记录");
        using (JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(rollover.ManifestPaths[0])))
            Check(manifest.RootElement.GetProperty("DateDirectories").EnumerateArray().Select(p => p.GetString()).Order()
                .SequenceEqual(rollover.Directories.Order()), "应用域记录完整关联跨日两夹，不丢任何实际落点");
        Check(!Directory.GetFiles(root, "收卡记录-*.json", SearchOption.AllDirectories).Any(), "跨日仍不得向任一素材夹落收卡记账");
        await service.VerifyAsync(rollover, Ignore, CancellationToken.None);
        Check(rollover.AllVerified, "跨零点两夹副本独立校验通过");
        string rolledDay = service.GetDestination(clock);
        Check(rollover.Files.Any(file => Path.GetDirectoryName(file.Destination) == nextDay)
            && rollover.Files.Any(file => Path.GetDirectoryName(file.Destination) == rolledDay)
            && rollover.Files.All(file =>
            {
                string? day = Path.GetDirectoryName(file.Destination);
                return day == nextDay || day == rolledDay;
            }),
            "逐文件实际日期落点");

        string links = Path.Combine(fixture, "links"); Directory.CreateDirectory(links);
        CreateFixtureLink(Path.Combine(links, "outside.txt"), original.Keys.First());
        IngestSession linked = await service.StartAsync(links, service.GetDestination(clock), Ignore, CancellationToken.None);
        Check(linked.Files.Single().State == IngestState.Unsupported && !linked.AllVerified, "不跟随源重解析点");
        string linkDestSource = Path.Combine(fixture, "link-destination-source"); Directory.CreateDirectory(linkDestSource);
        File.WriteAllText(Path.Combine(linkDestSource, "redirected.txt"), "不要写出目的地");
        string outside = Path.Combine(fixture, "outside"); Directory.CreateDirectory(outside);
        CreateFixtureLink(Path.Combine(service.GetDestination(clock), "redirected.txt"), Path.Combine(outside, "victim.txt"));
        IngestSession targetLink = await service.StartAsync(linkDestSource, service.GetDestination(clock), Ignore, CancellationToken.None);
        Check(!targetLink.AllCopied && !targetLink.AllVerified && !Directory.EnumerateFileSystemEntries(outside).Any(), "目标重解析点拒绝写出日期夹");
        Check(original.All(pair => Hash(pair.Key) == pair.Value), "所有源夹具经全部路径后哈希不变");

        string nomediaSource = Path.Combine(fixture, "nomedia-source");
        Directory.CreateDirectory(Path.Combine(nomediaSource, "DCIM"));
        Directory.CreateDirectory(Path.Combine(fixture, "nomedia-destination"));
        File.WriteAllBytes(Path.Combine(nomediaSource, ".nomedia"), new byte[] { 1, 2, 3, 4 });
        File.WriteAllBytes(Path.Combine(nomediaSource, "DCIM", "keep.bin"), new byte[] { 5, 6, 7 });
        var nomediaService = new CardIngestService(Path.Combine(fixture, "nomedia-destination"), () => clock, _ => identity,
            dataDirectory: Path.Combine(fixture, "nomedia-app-data"));
        IngestSession nomedia = await nomediaService.StartAsync(nomediaSource, nomediaService.GetDestination(clock), Ignore, CancellationToken.None);
        Check(nomedia.AllCopied && nomedia.Files.Count == 1 && nomedia.Files[0].RelativePath == Path.Combine("DCIM", "keep.bin")
            && nomedia.SkippedSystem == 1 && !File.Exists(Path.Combine(nomedia.Directories[0], ".nomedia"))
            && File.Exists(Path.Combine(nomedia.Directories[0], "keep.bin")),
            "卡根目录 .nomedia 与系统文件同列跳过：不枚举进批次、不拷贝、不计入本批文件数");
        Check((CardIngestService.StagingStreamOptions & FileOptions.WriteThrough) == 0
            && CardIngestService.SelectLargeFileParallelism(0, true) == 1
            && CardIngestService.SelectLargeFileParallelism(0, false) == 4
            && CardIngestService.SelectLargeFileParallelism(0, null) == 2,
            "收卡写回系统缓存冲刺（无 WriteThrough），并发路数保持 HDD 1 / SSD 4 / 未知 2");

        string timingSource = Path.Combine(fixture, "timing-source");
        Directory.CreateDirectory(timingSource);
        Directory.CreateDirectory(Path.Combine(fixture, "timing-destination"));
        File.WriteAllBytes(Path.Combine(timingSource, "timing-small.bin"), new byte[65536]);
        File.WriteAllBytes(Path.Combine(timingSource, "timing-large.bin"), new byte[3 * 1024 * 1024]);
        var timingService = new CardIngestService(Path.Combine(fixture, "timing-destination"), () => clock, _ => identity,
            dataDirectory: Path.Combine(fixture, "timing-app-data"));
        IngestSession timed = await timingService.StartAsync(timingSource, timingService.GetDestination(clock), Ignore, CancellationToken.None);
        MediaTools.Core.Logging.AppLog.Flush();
        string logPath = MediaTools.Core.Logging.AppLog.ActiveLogPath;
        string logText = string.Empty;
        if (logPath.Length > 0 && File.Exists(logPath))
        {
            using var logStream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var logReader = new StreamReader(logStream);
            logText = logReader.ReadToEnd();
        }
        string[] logLines = logText.Split('\n');
        bool HasTimingLine(string name) => logLines.Any(line => line.Contains("[收卡] 逐文件") && line.Contains("文件=" + name)
            && line.Contains("打开ms=") && line.Contains("首读ms=") && line.Contains("写完ms=") && line.Contains("发布ms=") && line.Contains("合计ms="));
        string timingTarget = timed.Directories.Count > 0 ? timed.Directories[0] : string.Empty;
        bool hasSummary = logLines.Any(line => line.Contains("[收卡] 汇总") && line.Contains("文件数=2")
            && line.Contains("总字节=" + (3 * 1024 * 1024 + 65536))
            && line.Contains("平均MB/s=") && line.Contains("峰值1sMB/s=")
            && line.Contains("大文件并发=") && line.Contains("目标盘判定=") && line.Contains("写入策略=")
            && line.Contains("写入策略=缓存(全部文件)") && !line.Contains("写穿")
            && line.Contains("目标=" + timingTarget));
        Check(timed.AllCopied && HasTimingLine("timing-large.bin") && HasTimingLine("timing-small.bin") && hasSummary,
            "逐文件四段计时（打开/首读/写完/发布）与整批汇总（文件数/总字节/均速/峰值/并发/盘型/写入策略）落 AppLog");

        Console.WriteLine($"PASS {_assertions} assertions：隔离临时文件服务自测；不是真卡或 Windows 验收。");
        return 0;
    }
}
