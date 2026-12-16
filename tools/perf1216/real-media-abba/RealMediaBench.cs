using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using MediaTools.Core.Settings;
using MediaTools.Modules.Sorter;
using MediaTools.Services.Ingest;
using MediaTools.WinUI.Ingest;

internal static class Program
{
    private readonly record struct FileTimeValue(ulong Idle, ulong Kernel, ulong User);
    private readonly record struct IoCounters(ulong ReadOperations, ulong WriteOperations, ulong OtherOperations,
        ulong ReadBytes, ulong WriteBytes, ulong OtherBytes);

    [StructLayout(LayoutKind.Sequential)] private struct FileTime { public uint Low; public uint High; }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessIoCounters(nint process, out IoCounters counters);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformation(string root, nint name, uint nameLength, out uint serial, out uint maxComponent,
        out uint flags, nint filesystem, uint filesystemLength);

    private static string Root => Path.GetFullPath(Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_ROOT")
        ?? throw new InvalidOperationException("MEDIATOOLS_TEST_ROOT is required."));
    private static string UnderRoot(string relative)
    {
        string path = Path.GetFullPath(Path.Combine(Root, relative));
        if (!MediaTools.Core.AppPaths.IsPathWithinTestRoot(path)) throw new IOException("Test path escaped TestRoot.");
        return path;
    }
    private static string Sha(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
    private static uint VolumeSerial(string path)
    {
        string root = Path.GetPathRoot(path) ?? throw new IOException("Volume root missing.");
        if (!GetVolumeInformation(root, 0, 0, out uint serial, out _, out _, 0, 0))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return serial;
    }
    private static FileTimeValue SystemTimes()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        static ulong Value(FileTime value) => ((ulong)value.High << 32) | value.Low;
        return new(Value(idle), Value(kernel), Value(user));
    }
    private static double BusyPercent(FileTimeValue before, FileTimeValue after)
    {
        ulong total = after.Kernel - before.Kernel + after.User - before.User;
        ulong idle = after.Idle - before.Idle;
        return total == 0 ? 0 : Math.Clamp(100d * (total - idle) / total, 0, 100);
    }

    private static async Task<object> IngestCopy(string set)
    {
        string source = UnderRoot(Path.Combine("CardSource", set));
        string destination = UnderRoot(Path.Combine("CardDestination", set, "out"));
        string appData = UnderRoot(Path.Combine("AppData", set));
        var inputs = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).ToArray();
        if (inputs.Length == 0 || Directory.Exists(destination)) throw new IOException("Invalid ingest fixture.");
        var hashes = inputs.ToDictionary(path => Path.GetFileName(path), Sha, StringComparer.OrdinalIgnoreCase);
        long bytes = inputs.Sum(path => new FileInfo(path).Length);
        var progress = new List<double>();
        long lastBytes = -1;
        int regressions = 0;
        double? firstProgressMs = null;
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        double cpuBefore = process.TotalProcessorTime.TotalMilliseconds;
        long workingBefore = process.WorkingSet64;
        if (!GetProcessIoCounters(process.Handle, out var ioBefore)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        FileTimeValue systemBefore = SystemTimes();
        DateTimeOffset operationStart = DateTimeOffset.Now;
        var timer = Stopwatch.StartNew();
        var service = new CardIngestService(Path.Combine(Root, "CardDestination"),
            now: () => DateTimeOffset.Now, readSourceIdentity: _ => "REAL-SAMPLE-CARD-ABBA",
            dataDirectory: appData);
        IngestSession session = await service.StartAsync(source, destination, item =>
        {
            progress.Add(timer.Elapsed.TotalMilliseconds);
            if (item.BatchCopiedBytes < lastBytes) regressions++;
            lastBytes = item.BatchCopiedBytes;
            if (firstProgressMs is null && item.BatchCopiedBytes > 0) firstProgressMs = timer.Elapsed.TotalMilliseconds;
        }, CancellationToken.None, destination, new IngestOptions(CopyXml: false, CopyAndSort: false));
        timer.Stop();
        DateTimeOffset operationEnd = DateTimeOffset.Now;
        FileTimeValue systemAfter = SystemTimes();
        if (!GetProcessIoCounters(process.Handle, out var ioAfter)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        process.Refresh();
        if (!session.AllCopied) throw new IOException(session.Error + " " + session.ManifestError);
        var copied = Directory.EnumerateFiles(destination, "*", SearchOption.AllDirectories).ToArray();
        var copiedHashes = copied.ToDictionary(path => Path.GetFileName(path), Sha, StringComparer.OrdinalIgnoreCase);
        bool match = hashes.Count == copiedHashes.Count && hashes.All(pair => copiedHashes.TryGetValue(pair.Key, out string? value) && value == pair.Value);
        if (!match) throw new IOException("Ingest output SHA does not match copied real inputs.");
        return new { operation = "ingest-copy", sample_set = set, files = inputs.Length, bytes,
            elapsed_ms = timer.Elapsed.TotalMilliseconds, mib_s = bytes / timer.Elapsed.TotalSeconds / 1048576d,
            first_progress_ms = firstProgressMs, progress_callbacks = progress.Count, monotonic_regressions = regressions,
            max_callback_gap_ms = progress.Zip(progress.Skip(1), (a, b) => b - a).DefaultIfEmpty(0).Max(),
            input_sha256 = hashes, output_sha256 = copiedHashes, sha_match = match,
            process_cpu_delta_ms = process.TotalProcessorTime.TotalMilliseconds - cpuBefore,
            process_working_set_before = workingBefore, process_working_set_after = process.WorkingSet64,
            process_read_bytes = ioAfter.ReadBytes - ioBefore.ReadBytes,
            process_write_bytes = ioAfter.WriteBytes - ioBefore.WriteBytes,
            system_cpu_busy_percent = BusyPercent(systemBefore, systemAfter),
            operation_start_utc = operationStart.ToUniversalTime(), operation_end_utc = operationEnd.ToUniversalTime() };
    }

    private static object Sort(string operation, string set)
    {
        string inputRoot = UnderRoot("SorterInput");
        var inputs = Directory.EnumerateFiles(inputRoot, "*", SearchOption.AllDirectories).ToArray();
        if (inputs.Length == 0) throw new IOException("Empty sorter fixture.");
        var hashes = inputs.ToDictionary(path => Path.GetFileName(path), Sha, StringComparer.OrdinalIgnoreCase);
        long bytes = inputs.Sum(path => new FileInfo(path).Length);
        uint inputVolume = VolumeSerial(inputRoot), outputVolume = VolumeSerial(Path.Combine(Root, "SorterOutput"));
        if (inputVolume != outputVolume) throw new IOException("Same-volume move assertion failed.");
        int workers = int.TryParse(Environment.GetEnvironmentVariable("PERF_SORT_WORKERS"), out int configuredWorkers)
            ? Math.Clamp(configuredWorkers, 1, 32) : 4;
        var options = new SorterOptions { GroupMode = 1, SortByOrientation = operation == "same-volume-direction-move",
            OrientationMode = 0, Workers = workers, DryRun = false, EnableDirectMl = false, LastRoot = inputRoot };
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        double cpuBefore = process.TotalProcessorTime.TotalMilliseconds;
        long workingBefore = process.WorkingSet64;
        if (!GetProcessIoCounters(process.Handle, out var ioBefore)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        FileTimeValue systemBefore = SystemTimes();
        DateTimeOffset operationStart = DateTimeOffset.Now;
        var timer = Stopwatch.StartNew();
        SortResult result = new SorterService().Run(inputRoot, options, _ => { }, _ => { }, () => false);
        timer.Stop();
        DateTimeOffset operationEnd = DateTimeOffset.Now;
        FileTimeValue systemAfter = SystemTimes();
        if (!GetProcessIoCounters(process.Handle, out var ioAfter)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        process.Refresh();
        int count, review;
        bool success;
        Dictionary<string, string> outputHashes;
        Dictionary<string, int> methodCounts;
        if (operation == "suffix-sort" && result is ExtensionSortResult suffix)
        {
            count = suffix.Copied; review = suffix.Review; success = suffix.Success;
            outputHashes = suffix.Outcomes.Where(item => item.Error.Length == 0 && File.Exists(item.Target))
                .ToDictionary(item => Path.GetFileName(item.Target), item => Sha(item.Target), StringComparer.OrdinalIgnoreCase);
            methodCounts = suffix.Outcomes.Where(item => item.Error.Length == 0)
                .GroupBy(item => item.MoveMethod).ToDictionary(group => group.Key, group => group.Count());
        }
        else if (operation == "same-volume-direction-move")
        {
            count = result.Copied; review = result.Review; success = result.Success;
            outputHashes = result.Files.Where(item => !string.IsNullOrWhiteSpace(item.TargetPath) && File.Exists(item.TargetPath))
                .ToDictionary(item => Path.GetFileName(item.TargetPath), item => Sha(item.TargetPath), StringComparer.OrdinalIgnoreCase);
            methodCounts = new Dictionary<string, int>
            {
                ["same-volume-same-path-or-rename"] = result.Files.Count(item => File.Exists(item.TargetPath) &&
                    !File.Exists(item.Path))
            };
        }
        else throw new IOException("Unknown SortResult subtype.");
        bool match = hashes.Count == outputHashes.Count && hashes.All(pair => outputHashes.TryGetValue(pair.Key, out string? value) && value == pair.Value);
        if (!success || count != inputs.Length || review != 0 || !match)
            throw new IOException($"Incomplete sort {operation}, count={count}/{inputs.Length}, review={review}, match={match}, {result.Message}");
        return new { operation, sample_set = set, files = inputs.Length, bytes,
            elapsed_ms = timer.Elapsed.TotalMilliseconds, files_per_second = inputs.Length / timer.Elapsed.TotalSeconds,
            mib_s = bytes / timer.Elapsed.TotalSeconds / 1048576d,
            same_volume = true, volume_serial = inputVolume, configured_workers = workers, completed = count, review, status = methodCounts,
            input_sha256 = hashes, output_sha256 = outputHashes, sha_match = match,
            process_cpu_delta_ms = process.TotalProcessorTime.TotalMilliseconds - cpuBefore,
            process_working_set_before = workingBefore, process_working_set_after = process.WorkingSet64,
            process_read_bytes = ioAfter.ReadBytes - ioBefore.ReadBytes,
            process_write_bytes = ioAfter.WriteBytes - ioBefore.WriteBytes,
            system_cpu_busy_percent = BusyPercent(systemBefore, systemAfter),
            operation_start_utc = operationStart.ToUniversalTime(), operation_end_utc = operationEnd.ToUniversalTime() };
    }

    private static async Task Main(string[] args)
    {
        if (args.Length != 5) throw new ArgumentException("operation, sample set, source revision, runner SHA, result JSON required");
        if (!MediaTools.Core.AppPaths.IsTestIsolationEnabled) throw new InvalidOperationException("MEDIATOOLS_TEST_ROOT required");
        if (!args[2].Equals(Environment.GetEnvironmentVariable("PERF_CODE_REV"), StringComparison.Ordinal))
            throw new InvalidOperationException("Source revision mismatch.");
        string operation = args[0], set = args[1];
        if (!Directory.Exists(UnderRoot("AppData")) || !Directory.Exists(UnderRoot("CardDestination")))
            throw new IOException("Missing isolated folders.");
        string benchInput = operation == "ingest-copy" ? Path.Combine(Root, "CardSource", set) : Path.Combine(Root, "SorterInput");
        if (VolumeSerial(benchInput) != VolumeSerial(Root)) throw new IOException("Inputs are not on the same D volume as TestRoot.");
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        if (!GetProcessIoCounters(process.Handle, out var ioBefore)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        double cpuBefore = process.TotalProcessorTime.TotalMilliseconds;
        long memoryBefore = process.WorkingSet64;
        FileTimeValue systemBefore = SystemTimes();
        object result = operation switch
        {
            "ingest-copy" => await IngestCopy(set),
            "suffix-sort" or "same-volume-direction-move" => Sort(operation, set),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
        FileTimeValue systemAfter = SystemTimes();
        if (!GetProcessIoCounters(process.Handle, out var ioAfter)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        process.Refresh();
        object report = new { source_revision = args[2], runner_sha256 = args[3], operation, sample_set = set,
            process_cpu_delta_ms = process.TotalProcessorTime.TotalMilliseconds - cpuBefore,
            process_working_set_before = memoryBefore, process_working_set_after = process.WorkingSet64,
            harness_process_read_bytes_including_hash_verification = ioAfter.ReadBytes - ioBefore.ReadBytes,
            harness_process_write_bytes = ioAfter.WriteBytes - ioBefore.WriteBytes,
            system_cpu_busy_percent = BusyPercent(systemBefore, systemAfter), system_snapshot_scope = "whole machine within operation; compare with external sampled disk telemetry",
            operation_result = result };
        await File.WriteAllTextAsync(Path.GetFullPath(args[4]), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
    }
}
