using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using MediaTools.Core.Settings;
using MediaTools.Modules.Sorter;
using MediaTools.Services.Ingest;
using MediaTools.WinUI.Ingest;

internal static class Program
{
    private static readonly DateTimeOffset Clock = new(2026, 12, 16, 12, 0, 0, TimeSpan.FromHours(8));
    private static readonly List<object> Results = [];
    private static string Root => Path.GetFullPath(Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_ROOT")
        ?? throw new InvalidOperationException("MEDIATOOLS_TEST_ROOT is required"));
    private static string Samples => Path.Combine(Root, "Samples");
    private static string Data => Path.Combine(Root, "AppData");

    private static CardIngestService Service(string run) => new(Path.Combine(Root, "CardDestination", run),
        () => Clock, _ => "perf-fixture-card", dataDirectory: Path.Combine(Data, run));

    private static async Task<IngestSession> Copy(string source, string run, bool sort = false,
        CancellationToken cancellation = default, Action<IngestProgress>? progress = null)
    {
        var service = Service(run);
        string dest = Path.Combine(Root, "CardDestination", run, "out");
        if (Directory.Exists(dest)) throw new IOException(dest);
        return await service.StartAsync(source, dest, progress ?? (_ => { }), cancellation,
            dest, new IngestOptions(CopyXml: true, CopyAndSort: sort));
    }

    private static async Task MeasureCopy(string source, string name, int repeat, long bytesPerRun)
    {
        var ms = new List<double>();
        int files = 0;
        for (int index = 0; index < repeat; index++)
        {
            string destination = Path.Combine(Root, "CardDestination", $"{name}-{index:D2}");
            if (Directory.Exists(destination)) throw new IOException(destination);
            var timer = Stopwatch.StartNew();
            IngestSession session = await Copy(source, $"{name}-{index:D2}");
            timer.Stop();
            if (!session.AllCopied) throw new IOException(session.Error + session.ManifestError + session.Files.FirstOrDefault()?.Error);
            files = session.Files.Count;
            ms.Add(timer.Elapsed.TotalMilliseconds);
        }
        Results.Add(new { name, files, bytes_per_run = bytesPerRun, elapsed_ms = ms,
            median_ms = Median(ms), throughput_mib_s = ms.Select(value => bytesPerRun / value * 1000 / 1048576).ToArray(),
            source_hashes = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
                .Select(path => SHA256.HashData(File.ReadAllBytes(path))).Select(Convert.ToHexString).ToArray() });
    }

    private static async Task MeasureVerify(string source)
    {
        var timer = Stopwatch.StartNew();
        IngestSession session = await Copy(source, "sha-verify");
        if (!session.AllCopied) throw new IOException(session.Error);
        timer.Stop();
        var verifyTimer = Stopwatch.StartNew();
        await Service("sha-verify").VerifyAsync(session, _ => { }, CancellationToken.None);
        verifyTimer.Stop();
        if (!session.AllVerified) throw new IOException(session.VerificationError);
        Results.Add(new { name = "sha256-verify", files = session.Files.Count,
            total_bytes = session.Files.Sum(file => file.SourceSize), copy_elapsed_ms = timer.Elapsed.TotalMilliseconds,
            sha_verify_elapsed_ms = verifyTimer.Elapsed.TotalMilliseconds,
            sha_mib_s = session.Files.Sum(file => file.SourceSize) / verifyTimer.Elapsed.TotalSeconds / 1048576.0,
            state = session.VerificationState.ToString(), source_hashes = session.Files.Select(file => file.SourceSha256).ToArray() });
    }

    private static async Task MeasureCancelRetry(string source)
    {
        using var cancellation = new CancellationTokenSource();
        long firstBytes = 0;
        long cancelledAt = 0;
        var timer = Stopwatch.StartNew();
        IngestSession session = await Copy(source, "cancel-resume", cancellation: cancellation.Token,
            progress: progress =>
            {
                if (progress.Phase == "拷贝" && progress.BytesCopied > 0 && firstBytes == 0)
                {
                    firstBytes = progress.BytesCopied;
                    cancelledAt = Stopwatch.GetTimestamp();
                    cancellation.Cancel();
                }
            });
        timer.Stop();
        if (!session.Cancelled || firstBytes <= 0) throw new IOException("Cancel fixture did not cancel after the first data report.");
        double cancelMs = Stopwatch.GetElapsedTime(cancelledAt).TotalMilliseconds;
        var file = session.Files.Single(item => item.CanRetry);
        using (var exclusive = File.Open(file.Source, FileMode.Open, FileAccess.Read, FileShare.None)) {}
        int remnants = Directory.GetFiles(Path.GetDirectoryName(file.Destination)!).Length;
        if (remnants != 0) throw new IOException("未清理取消项");
        var retryTimer = Stopwatch.StartNew();
        await Service("cancel-resume").RetryAsync(session, file, _ => { }, CancellationToken.None);
        retryTimer.Stop();
        if (!session.AllCopied) throw new IOException("Retry did not finish the canceled copy.");
        Results.Add(new { name = "copy-cancel-retry", file_bytes = file.SourceSize, first_report_bytes = firstBytes,
            cancel_to_return_ms = cancelMs, retry_elapsed_ms = retryTimer.Elapsed.TotalMilliseconds, remnants,
            final_state = file.State.ToString() });
    }

    private static async Task MeasureIngestProgress(string source)
    {
        var updates = new List<(long Ms, long BatchBytes, bool Completed)>();
        var timer = Stopwatch.StartNew();
        IngestSession session = await Copy(source, "progress", progress: progress =>
            updates.Add((timer.ElapsedMilliseconds, progress.BatchCopiedBytes, progress.FileCompleted)));
        timer.Stop();
        if (!session.AllCopied) throw new IOException(session.Error);
        var byteUpdates = updates.Where(update => update.BatchBytes > 0).ToArray();
        var gaps = byteUpdates.Zip(byteUpdates.Skip(1), (left, right) => right.Ms - left.Ms).ToArray();
        var persist = Stopwatch.StartNew();
        await Service("progress").PersistAsync(session);
        persist.Stop();
        if (session.ManifestError.Length != 0) throw new IOException(session.ManifestError);
        Results.Add(new { name = "copy-progress", files = session.Files.Count, updates = updates.Count,
            byte_updates = byteUpdates.Length, completed_events = updates.Count(update => update.Completed), persist_ms = persist.Elapsed.TotalMilliseconds,
            first_ms = updates[0].Ms, regressions = byteUpdates.Zip(byteUpdates.Skip(1)).Count(pair => pair.First.BatchBytes > pair.Second.BatchBytes),
            max_callback_gap_ms = gaps.DefaultIfEmpty(0).Max(), monotonic = byteUpdates.Select(update => update.BatchBytes)
                .Zip(byteUpdates.Select(update => update.BatchBytes).Skip(1), (left, right) => right >= left).All(value => value),
            elapsed_ms = timer.Elapsed.TotalMilliseconds, final_bytes = session.Files.Sum(file => file.DestinationSize) });
    }

    private static void MeasureFastApi()
    {
        var removable = Stopwatch.StartNew();
        var drives = CardIngestService.GetRemovableDrives();
        removable.Stop();
        var prepareTimer = Stopwatch.StartNew();
        string destination = Service("prepare-api").PrepareDestinationDirectory(
            Path.Combine(Root, "CardDestination", "prepare-api", "202612", "20261216"), true);
        prepareTimer.Stop();
        Results.Add(new { name = "removable-metadata-and-destination-prepare",
            removable_drive_count = drives.Count, removable_api_elapsed_ms = removable.Elapsed.TotalMilliseconds,
            created_destination = destination, destination_prepare_ms = prepareTimer.Elapsed.TotalMilliseconds });
    }

    private static async Task MeasureDualDestination(string source)
    {
        long total = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
            .Sum(path => new FileInfo(path).Length);
        var timer = Stopwatch.StartNew();
        IngestSession first = await Copy(source, "dual-destination-a");
        IngestSession second = await Copy(source, "dual-destination-b");
        timer.Stop();
        if (!first.AllCopied || !second.AllCopied) throw new IOException("Sequential destination copy fixture failed.");
        Results.Add(new { name = "sequential-two-destination-copy-near-match-not-feature",
            files_per_destination = first.Files.Count, bytes_per_destination = total,
            total_elapsed_ms = timer.Elapsed.TotalMilliseconds,
            per_destination = new[] { Path.GetDirectoryName(first.Files.First().Destination),
                Path.GetDirectoryName(second.Files.First().Destination) },
            all_verified_by_size = new[] { first, second }.All(session => session.Files.All(file =>
                new FileInfo(file.Destination).Length == file.SourceSize)) });
    }

    private static (int Files, double ElapsedMs, int ProgressCount) MeasureSortScan(string root, SorterOptions options)
    {
        int progressCount = 0;
        var timer = Stopwatch.StartNew();
        var files = new SorterService().Identify(root, options, _ => { }, _ => progressCount++);
        timer.Stop();
        return (files.Count, timer.Elapsed.TotalMilliseconds, progressCount);
    }

    private static async Task MeasureSort(string source, int fileCount)
    {
        string root = Path.Combine(Root, "SorterInput");
        Directory.CreateDirectory(root);
        var suffix = new SorterOptions { GroupMode = 1, SortByOrientation = false };
        var suffixTimer = Stopwatch.StartNew();
        var suffixResult = (ExtensionSortResult)new SorterService().Run(root, suffix, null, null, () => false);
        suffixTimer.Stop();
        if (suffixResult.Copied != fileCount || suffixResult.Outcomes.Any(item => item.MoveMethod != "Rename")) throw new IOException(suffixResult.Message);
        Results.Add(new {name = "suffix", elapsed_ms = suffixTimer.Elapsed.TotalMilliseconds, count = suffixResult.Copied});
        fileCount = 16;
        foreach (string file in Directory.EnumerateFiles(source).Take(fileCount))
            File.Copy(file, Path.Combine(root, "undo-" + Path.GetFileName(file)));
        var options = new SorterOptions { GroupMode = 1, SortByOrientation = true, DryRun = false };
        var sorter = new SorterService();
        var timer = Stopwatch.StartNew();
        SortResult result = sorter.Run(root, options, _ => { }, _ => { }, () => false);
        timer.Stop();
        if (!result.Success || result.Copied != fileCount) throw new IOException("Sorter move did not complete: " + result.Message);
        string manifest = result.ManifestPath;
        var undoTimer = Stopwatch.StartNew();
        var undo = new SortUndoService().Undo(manifest, _ => { }, () => false);
        undoTimer.Stop();
        if (!undo.Success || undo.RestoredCount != fileCount) throw new IOException("Sorter undo did not complete: " + undo.Message);
        Results.Add(new { name = "sorter-same-volume-move-and-undo", files = fileCount,
            move_elapsed_ms = timer.Elapsed.TotalMilliseconds, undo_elapsed_ms = undoTimer.Elapsed.TotalMilliseconds,
            undo_restored = undo.RestoredCount, manifest, file_hashes = Directory.EnumerateFiles(root)
                .Select(path => SHA256.HashData(File.ReadAllBytes(path))).Select(Convert.ToHexString).ToArray() });
        await Task.CompletedTask;
    }

    private static void MeasureSuffixConflict(string source)
    {
        string root = Path.Combine(Root, "SorterInput");
        Directory.CreateDirectory(root);
        string input = Path.Combine(root, "conflict.jpg");
        File.Copy(Directory.EnumerateFiles(source).First(), input);
        var options = new SorterOptions { GroupMode = 1, SortByOrientation = false };
        MediaFile file = new SorterService().Scan(root, options, _ => { }, selectedFiles:[input]).Files.Single();
        Directory.CreateDirectory(Path.GetDirectoryName(file.TargetPath)!);
        byte[] existing = [0x41, 0x42, 0x43, 0x44];
        File.WriteAllBytes(file.TargetPath, existing);
        var timer = Stopwatch.StartNew();
        SortResult result = new SorterService().Run(root, options, _ => { }, _ => { }, () => false, [input]);
        timer.Stop();
        if (File.ReadAllBytes(file.TargetPath).SequenceEqual(existing) is false)
            throw new IOException("Same-name conflict overwrote protected destination.");
        Results.Add(new { name = "suffix-same-name-conflict-one-file", elapsed_ms = timer.Elapsed.TotalMilliseconds,
            files = result.Files.Count, copied = result.Copied, skipped = result.Skipped, review = result.Review,
            existing_sha256 = Convert.ToHexString(SHA256.HashData(existing)), message = result.Message });
    }

    private static double Median(List<double> values) => values.Order().ElementAt(values.Count / 2);

    public static async Task Main(string[] args)
    {
        string evidenceRoot = Path.GetFullPath("evidence/mediatools-perf-1216");
        if (!MediaTools.Core.AppPaths.IsTestIsolationEnabled
            || !Root.StartsWith(evidenceRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || !new[] { "ingest", "ingest-ae9bd48" }.Any(name => Root.StartsWith(Path.Combine(evidenceRoot, name) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            || Directory.Exists(Samples)) throw new IOException("须使用新夹具根");
        Directory.CreateDirectory(Samples);
        string small = Path.Combine(Samples, "small-files");
        Directory.CreateDirectory(small);
        byte[] smallPayload = new byte[8 * 1024];
        new Random(1216).NextBytes(smallPayload);
        for (int index = 0; index < 100; index++)
            File.WriteAllBytes(Path.Combine(small, $"clip-{index:D4}.jpg"), smallPayload);
        string sorterSamples = Path.Combine(Samples, "sorter-1k");
        Directory.CreateDirectory(sorterSamples);
        byte[] imagePayload = new byte[4096];
        new Random(1216).NextBytes(imagePayload);
        string input = Directory.CreateDirectory(Path.Combine(Root, "SorterInput")).FullName;
        for (int index = 0; index < 1000; index++)
        {
            File.WriteAllBytes(Path.Combine(sorterSamples, $"photo-{index:D4}.jpg"), imagePayload);
            File.WriteAllBytes(Path.Combine(input, $"photo-{index:D4}.jpg"), imagePayload);
        }
        string large = Path.Combine(Samples, "large-file");
        Directory.CreateDirectory(large);
        string largeFile = Path.Combine(large, "photo.jpg");
        if (!File.Exists(largeFile))
        {
            byte[] buffer = new byte[1024 * 1024];
            new Random(1216).NextBytes(buffer);
            await using var output = new FileStream(largeFile, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            for (int index = 0; index < 64; index++) await output.WriteAsync(buffer);
        }

        var scanOptions = new SorterOptions { GroupMode = 1, SortByOrientation = false, DryRun = true };
        var cold = MeasureSortScan(Path.Combine(Root, "SorterInput"), scanOptions);
        var warm = MeasureSortScan(Path.Combine(Root, "SorterInput"), scanOptions);
        Results.Add(new { name = "sorter-identify-1000", files = cold.Files, cold_ms = cold.ElapsedMs,
            warm_ms = warm.ElapsedMs, cold_callbacks = cold.ProgressCount, warm_callbacks = warm.ProgressCount });

        if (cold.Files != 1000 || warm.Files != 1000) throw new Exception("扫描数量不一致");
        await MeasureCopy(small, "small", 3, 100L * smallPayload.Length);
        await MeasureCopy(large, "large", 3, 64L * 1024 * 1024);
        string font = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "msyh.ttc");
        string target = Path.Combine(Samples, "font.tmp");
        var copy = typeof(SorterService).Assembly.GetType("MediaTools.Modules.Sorter.OrientationFileSafety", true)!.GetMethod("CopyTemporary", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.CreateDelegate<Func<string,string,string>>();
        var cross = Stopwatch.StartNew();
        copy(font, target);
        cross.Stop();
        if (!SHA256.HashData(File.ReadAllBytes(font)).SequenceEqual(SHA256.HashData(File.ReadAllBytes(target)))) throw new IOException("跨卷副本错误");
        Results.Add(new {name="cross", elapsed_ms=cross.Elapsed.TotalMilliseconds, bytes=new FileInfo(font).Length});
        await MeasureVerify(large);
        await MeasureIngestProgress(small);
        await MeasureCancelRetry(large);
        await MeasureDualDestination(small);
        foreach (bool enabled in new[]{false,true})
        {
            string run = enabled ? "on" : "off";
            var watch = Stopwatch.StartNew();
            var batch = await Copy(small, run, enabled);
            await new IngestBatchProcessor(Service(run)).CompleteAsync(batch, new SorterOptions(), _=>{}, default);
            watch.Stop();
            if (!IngestResultPresentation.IsSuccessful(batch) || batch.Files.Any(file=>!File.Exists(file.Destination))) throw new IOException(batch.SortStatus);
            Results.Add(new {name=run, elapsed_ms=watch.Elapsed.TotalMilliseconds});
        }
        await MeasureSort(sorterSamples, 1000);
        MeasureSuffixConflict(sorterSamples);
        MeasureFastApi();
        string resultPath = Path.Combine(Root, "perf-results.json");
        await File.WriteAllTextAsync(resultPath, JsonSerializer.Serialize(new
        {
            at = DateTimeOffset.Now,
            source_root = Root,
            source_revision = Environment.GetEnvironmentVariable("PERF_CODE_REV") ?? "unspecified",
            results = Results
        }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine(resultPath);
    }
}
