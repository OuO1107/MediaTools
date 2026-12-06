using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using MediaTools.Core.Settings;
using MediaTools.Modules.Sorter;

// 用法：dotnet FastSortBenchmark.dll <sorter|plain|manifest> <证据目录> <素材清单> <文件数>
// 素材只读；每次创建独立测试目录；夹具准备不计入耗时。plain 只是物理复制参照，不能称为改后速度。
internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length != 4) throw new ArgumentException("需要模式、证据目录、素材清单和文件数。");
        string mode = args[0];
        string evidence = Path.GetFullPath(args[1]);
        string[] seeds = File.ReadAllLines(args[2]).Where(value => !string.IsNullOrWhiteSpace(value)).ToArray();
        int count = int.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture);
        if (seeds.Length == 0 || count < 1) throw new ArgumentException("素材清单和文件数不能为空。");
        string run = Path.Combine(evidence, "runs", DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss-fff") + "-" + mode);
        string root = Path.Combine(run, "photos");
        Directory.CreateDirectory(root);
        var input = new List<string>();
        long bytes = 0;
        for (int index = 0; index < count; index++)
        {
            string source = seeds[index % seeds.Length];
            string target = Path.Combine(root, "photo-" + index.ToString("D5") + Path.GetExtension(source).ToLowerInvariant());
            File.Copy(source, target, false);
            bytes += new FileInfo(target).Length;
            input.Add(target);
        }
        File.WriteAllText(Path.Combine(run, "fixture.json"), JsonSerializer.Serialize(new
        {
            CreatedAt = DateTimeOffset.Now, SourcePhotos = seeds.Length, TestFiles = count, TotalBytes = bytes,
            RepeatedSeeds = count > seeds.Length, PreparationExcluded = true,
            Note = "本机真实 JPEG 的只读测试副本，不代表主人昨天那批 1600 张照片。"
        }, new JsonSerializerOptions { WriteIndented = true }));

        Console.WriteLine($"{DateTimeOffset.Now:O} 开始 {mode}；{count} 个文件，{bytes} 字节；夹具 {root}");
        var logs = new List<string>();
        int progressCalls = 0;
        long copyTicks = 0, archiveTicks = 0;
        string manifest = "";
        SortResult? result = null;
        string failure = "";
        int? nativeError = null;
        var before = ReadIo();
        var timer = Stopwatch.StartNew();
        try
        {
        if (mode == "sorter")
        {
            var service = new SorterService();
            result = service.Run(root, new SorterOptions { GroupMode = 1, Workers = 32 }, null, null,
                _ => progressCalls++, value => logs.Add(value), () => false);
            manifest = result.ManifestPath;
        }
        else if (mode == "plain" || mode == "manifest")
        {
            string destination = Path.Combine(root, "photosjpg");
            string archive = Path.Combine(root, "photos原素材");
            Directory.CreateDirectory(destination);
            Directory.CreateDirectory(archive);
            using var session = mode == "manifest" ? SortManifestSession.Create(root) : null;
            foreach (string path in input)
            {
                string name = Path.GetFileName(path);
                long start = Stopwatch.GetTimestamp();
                if (session is null) File.Copy(path, Path.Combine(destination, name), false);
                else session.CopyFile(path, Path.Combine(destination, name));
                copyTicks += Stopwatch.GetTimestamp() - start;
                start = Stopwatch.GetTimestamp();
                if (session is null) File.Move(path, Path.Combine(archive, name), false);
                else session.MoveOriginal(path, Path.Combine(archive, name));
                archiveTicks += Stopwatch.GetTimestamp() - start;
            }
            if (session is not null) { session.Finish(true); manifest = session.ManifestPath; }
        }
        else throw new ArgumentException("未知模式：" + mode);
        }
        catch (Exception error)
        {
            failure = error.ToString();
            Exception original = error;
            while (original.InnerException is not null) original = original.InnerException;
            nativeError = original.HResult & 0xffff;
            if (error is SortManifestException manifestError) manifest = manifestError.ManifestPath;
            Console.Error.WriteLine(failure);
        }
        timer.Stop();
        var after = ReadIo();
        int classifiedFiles = Directory.Exists(Path.Combine(root, "photosjpg"))
            ? Directory.EnumerateFiles(Path.Combine(root, "photosjpg")).Count() : 0;
        int archivedFiles = Directory.Exists(Path.Combine(root, "photos原素材"))
            ? Directory.EnumerateFiles(Path.Combine(root, "photos原素材")).Count() : 0;
        var report = new
        {
            MeasuredAt = DateTimeOffset.Now, Host = Environment.MachineName, Mode = mode,
            Assembly = typeof(SorterService).Assembly.Location,
            SourcePhotos = seeds.Length, TestFiles = count, TotalBytes = bytes,
            ElapsedMilliseconds = timer.Elapsed.TotalMilliseconds,
            CopyMilliseconds = copyTicks * 1000.0 / Stopwatch.Frequency,
            ArchiveMilliseconds = archiveTicks * 1000.0 / Stopwatch.Frequency,
            ReadOperations = after.ReadOperationCount - before.ReadOperationCount,
            WriteOperations = after.WriteOperationCount - before.WriteOperationCount,
            ReadBytes = after.ReadTransferCount - before.ReadTransferCount,
            WriteBytes = after.WriteTransferCount - before.WriteTransferCount,
            Copied = result?.Copied ?? classifiedFiles, Skipped = result?.Skipped ?? 0,
            Review = result?.Review ?? 0, Success = failure.Length == 0 && (result?.Success ?? true), Failure = failure,
            NativeError = nativeError,
            Message = result?.Message ?? (failure.Length == 0 ? "同样的复制及原件归置动作已返回" : "执行中断，耗时不是完整整理成绩"),
            ProgressCalls = progressCalls,
            Manifest = manifest, Logs = logs,
            ClassifiedFiles = classifiedFiles, ArchivedFiles = archivedFiles,
            Root = root
        };
        string json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(run, "timing.json"), json);
        File.WriteAllLines(Path.Combine(run, "service-output.txt"), logs);
        Console.WriteLine(JsonSerializer.Serialize(new {
            report.Mode, report.TestFiles, report.TotalBytes, report.ElapsedMilliseconds, report.Success,
            report.ClassifiedFiles, report.ArchivedFiles, report.NativeError,
            report.ReadBytes, report.WriteBytes, Evidence = Path.Combine(run, "timing.json")
        }));
        return report.Success && report.ClassifiedFiles == count && report.ArchivedFiles == count ? 0 : 1;
    }

    private static IoCounters ReadIo()
    {
        if (!GetProcessIoCounters(Process.GetCurrentProcess().Handle, out IoCounters value))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessIoCounters(IntPtr process, out IoCounters counters);
}
