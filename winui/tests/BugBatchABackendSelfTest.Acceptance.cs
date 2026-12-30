#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core;
using MediaTools.Core.Settings;
using MediaTools.Modules.Sorter;
using MediaTools.Services.Native;
using MediaTools.Services.Orientation;
using MediaTools.WinUI.Ingest;

internal static partial class BugBatchABackendSelfTest
{
    private static int _acceptanceChecks;

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("自测失败：" + message);
        _acceptanceChecks++;
        Console.WriteLine("PASS " + message);
    }

    private static string Sha256(string path)
        => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static long AppLogLength()
    {
        try
        {
            string path = MediaTools.Core.Logging.AppLog.ActiveLogPath;
            return path.Length > 0 && File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch { return 0; }
    }

    private static string ReadAppLogSince(long offset)
    {
        MediaTools.Core.Logging.AppLog.Flush();
        string path = MediaTools.Core.Logging.AppLog.ActiveLogPath;
        if (path.Length == 0 || !File.Exists(path)) return string.Empty;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (offset > 0 && offset <= stream.Length) stream.Seek(offset, SeekOrigin.Begin);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static string FindOnPath(string fileName)
    {
        string? path = Environment.GetEnvironmentVariable("PATH");
        foreach (string candidate in (path ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = candidate.Trim().Trim('"');
            if (trimmed.Length == 0) continue;
            string full = Path.Combine(trimmed, fileName);
            if (File.Exists(full)) return Path.GetFullPath(full);
        }
        throw new FileNotFoundException("PATH 中找不到 " + fileName + "。");
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunProcessAsync(
        string fileName, IReadOnlyList<string> arguments, int timeoutMilliseconds)
    {
        var start = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using Process process = Process.Start(start) ?? throw new IOException("无法启动进程：" + fileName);
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(timeoutMilliseconds))
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            process.WaitForExit(3000);
            throw new TimeoutException("进程超时：" + fileName);
        }
        return (process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
    }

    private static async Task<string> CreateTinyVideoAsync(string ffmpeg, string directory, string name, int width, int height)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, name);
        if (File.Exists(path)) File.Delete(path);
        var result = await RunProcessAsync(ffmpeg, new[]
        {
            "-y", "-nostdin", "-v", "error", "-f", "lavfi", "-i", $"testsrc2=size={width}x{height}:rate=5",
            "-t", "1", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
            "-movflags", "+faststart", "-threads", "1", path
        }, 30000).ConfigureAwait(false);
        if (result.ExitCode != 0) throw new InvalidOperationException("生成测试视频失败：" + result.StdErr.Trim());
        return path;
    }

    private static void ResetDirectory(string path)
    {
        if (!AppPaths.IsPathWithinTestRoot(path)) throw new InvalidOperationException("测试夹具路径越出 TestRoot：" + path);
        if (Directory.Exists(path)) Directory.Delete(path, true);
        Directory.CreateDirectory(path);
    }

    private static void WritePatternFile(string path, int length, int seed)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] buffer = new byte[1024 * 1024];
        new Random(seed).NextBytes(buffer);
        using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.SequentialScan);
        long remaining = length;
        while (remaining > 0)
        {
            int count = (int)Math.Min(buffer.Length, remaining);
            output.Write(buffer, 0, count);
            remaining -= count;
        }
    }

    private static JsonElement ReadJson(string path)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.Clone();
    }

    private static void CheckNoCsv(string root)
    {
        string[] csv = Directory.GetFiles(root, "*.csv", SearchOption.AllDirectories);
        Check(csv.Length == 0, "报告/素材目录不生成 CSV：" + root);
    }

    private sealed class ObservedStagingStream : FileStream
    {
        private readonly Action _onOpen;
        private readonly Action _onClose;
        private readonly int _delayMilliseconds;
        private int _closed;

        public ObservedStagingStream(string path, Action onOpen, Action onClose, int delayMilliseconds)
            : base(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 0,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan
            })
        {
            _onOpen = onOpen;
            _onClose = onClose;
            _delayMilliseconds = delayMilliseconds;
            _onOpen();
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_delayMilliseconds > 0) await Task.Delay(_delayMilliseconds, cancellationToken).ConfigureAwait(false);
            await base.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        protected override void Dispose(bool disposing)
        {
            CloseOnce();
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            CloseOnce();
            await base.DisposeAsync().ConfigureAwait(false);
        }

        private void CloseOnce()
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0) _onClose();
        }
    }

    private sealed class ConcurrencyProbe
    {
        private readonly object _gate = new();
        private readonly List<int> _starts = new();
        private int _active;
        private int _maxActive;
        private int _completions;

        public int MaxActive { get { lock (_gate) return _maxActive; } }
        public int[] StartCompletionCounts { get { lock (_gate) return _starts.ToArray(); } }
        public int Opens { get { lock (_gate) return _starts.Count; } }

        public void OnOpen()
        {
            lock (_gate)
            {
                _starts.Add(_completions);
                _active++;
                if (_active > _maxActive) _maxActive = _active;
            }
        }

        public void OnClose()
        {
            lock (_gate)
            {
                _active--;
                _completions++;
            }
        }
    }

    private static async Task<int> SelfTestAsync(string[] args)
    {
        string testParent = Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_ROOT") ?? string.Empty;
        if (testParent.Length == 0) testParent = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string testRoot = Path.GetFullPath(Path.Combine(testParent, "bugbatch-a-selftest-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(testRoot);
        Environment.SetEnvironmentVariable("MEDIATOOLS_TEST_ROOT", testRoot);
        Environment.SetEnvironmentVariable("MEDIATOOLS_SORTER_STATE", Path.Combine(testRoot, "sorter-state"));
        Directory.CreateDirectory(Path.Combine(testRoot, "sorter-state"));
        Directory.CreateDirectory(Path.Combine(testRoot, "Tools"));
        File.WriteAllBytes(Path.Combine(testRoot, "Tools", "ffprobe.exe"), Array.Empty<byte>());
        File.WriteAllBytes(Path.Combine(testRoot, "Tools", "ffmpeg.exe"), Array.Empty<byte>());

        string? modelSource = null;
        for (int index = 1; index + 1 < args.Length; index++)
            if (args[index] == "--model") modelSource = Path.GetFullPath(args[index + 1]);
        if (modelSource is null)
        {
            string local = Path.Combine(AppContext.BaseDirectory, "Assets", "Models", "orientation.onnx");
            if (File.Exists(local)) modelSource = local;
        }
        string? modelPath = null;
        if (modelSource is not null && File.Exists(modelSource))
        {
            modelPath = Path.Combine(testRoot, "Tools", "orientation.onnx");
            File.Copy(modelSource, modelPath);
        }

        Console.WriteLine("SELFTEST_ROOT " + testRoot);
        try
        {
            string ffmpeg = FindOnPath("ffmpeg.exe");
            Console.WriteLine("SELFTEST_FFMPEG " + ffmpeg);
            Console.WriteLine("SELFTEST_MODEL " + (modelPath ?? "(未提供，准确模式子项跳过)"));
            await TestIngestParallelAsync(testRoot).ConfigureAwait(false);
            await TestIngestDiagnosticsAsync(testRoot).ConfigureAwait(false);
            await TestIngestFailureReportingAsync(testRoot).ConfigureAwait(false);
            TestIngestPathTemplate(testRoot);
            TestDateFolder(testRoot);
            await TestDateFolderServiceAsync(testRoot).ConfigureAwait(false);
            await TestScanReuseAsync(testRoot, ffmpeg).ConfigureAwait(false);
            await TestReportsAsync(testRoot, ffmpeg).ConfigureAwait(false);
            await TestDeleteOriginalsSwitchAsync(testRoot, ffmpeg).ConfigureAwait(false);
            await TestRustFrameOperationSeamAsync(testRoot, ffmpeg).ConfigureAwait(false);
            // 准确模式的两个用例共用真实工具。前面元数据用例保留空占位以证明没有拉起子进程。
            if (modelPath is not null)
            {
                TestOnnxSessionLifetime(modelPath);
                File.Copy(ffmpeg, Path.Combine(testRoot, "Tools", "ffmpeg.exe"), true);
                File.Copy(FindOnPath("ffprobe.exe"), Path.Combine(testRoot, "Tools", "ffprobe.exe"), true);
            }
            await TestAccurateReuseAsync(testRoot, ffmpeg, modelPath).ConfigureAwait(false);
            await TestSorterNativePipelineAsync(testRoot, ffmpeg, modelPath).ConfigureAwait(false);
            TestProductionReportPath();
            Console.WriteLine("PASS_SELFTEST checks=" + _acceptanceChecks);
            return 0;
        }
        finally
        {
            Environment.SetEnvironmentVariable("MEDIATOOLS_TEST_ROOT", null);
            Environment.SetEnvironmentVariable("MEDIATOOLS_SORTER_STATE", null);
            try { if (Directory.Exists(testRoot)) Directory.Delete(testRoot, true); }
            catch (Exception error)
            {
                // AppLog 在隔离自测中仍持有 Logs/<日期>.log；保留该日志，清掉其余夹具，避免整目录清理失败掩盖结果。
                try
                {
                    foreach (string file in Directory.EnumerateFiles(testRoot, "*", SearchOption.AllDirectories))
                        if (!file.EndsWith(".log", StringComparison.OrdinalIgnoreCase)) File.Delete(file);
                    foreach (string directory in Directory.EnumerateDirectories(testRoot, "*", SearchOption.AllDirectories)
                        .OrderByDescending(path => path.Length))
                        if (!string.Equals(Path.GetFileName(directory), "Logs", StringComparison.OrdinalIgnoreCase))
                            Directory.Delete(directory, true);
                    Console.WriteLine("NOTE 隔离自测日志仍由 AppLog 持有，已保留：" + Path.Combine(testRoot, "Logs"));
                }
                catch (Exception cleanupError)
                {
                    Console.WriteLine("WARN 清理自测目录失败：" + error.Message + "；二次清理：" + cleanupError.Message);
                }
            }
        }
    }

    private static async Task TestIngestParallelAsync(string testRoot)
    {
        Check(CardIngestService.SelectLargeFileParallelism(0, false) == 4, "SSD 自动选择 4 路");
        Check(CardIngestService.SelectLargeFileParallelism(0, true) == 1, "机械盘自动选择 1 路（实测 1 路吞吐最优）");
        Check(CardIngestService.SelectLargeFileParallelism(0, null) == 2, "未知磁盘自动保守 2 路");
        Check(CardIngestService.SelectLargeFileParallelism(4, true) == 4 && CardIngestService.SelectLargeFileParallelism(16, false) == 8,
            "显式路数生效且有上限");

        string fixtureRoot = Path.Combine(testRoot, "ingest-parallel");
        string source = Path.Combine(fixtureRoot, "source");
        string destinationRoot = Path.Combine(fixtureRoot, "dest");
        string dataRoot = Path.Combine(fixtureRoot, "data");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(destinationRoot);
        var clock = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.FromHours(8));
        for (int index = 1; index <= 4; index++)
            WritePatternFile(Path.Combine(source, $"big-{index}.mp4"), 3 * 1024 * 1024 + index * 17, index);

        foreach (int parallelism in new[] { 2, 4 })
        {
            ResetDirectory(destinationRoot);
            ResetDirectory(dataRoot);
            var probe = new ConcurrencyProbe();
            long logOffset = AppLogLength();
            var service = new CardIngestService(destinationRoot, () => clock, _ => "card-A", path =>
                new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan), dataDirectory: dataRoot,
                createStagingStream: path => new ObservedStagingStream(path, probe.OnOpen, probe.OnClose, 8))
            {
                LargeFileParallelism = parallelism,
                CopyChunkBytes = 1024 * 1024
            };
            IngestSession session = await service.StartAsync(source, service.GetDestination(clock), _ => { }, CancellationToken.None,
                options: new IngestOptions(CopyAndSort: false)).ConfigureAwait(false);
            Check(session.AllCopied && session.Files.Count == 4
                && session.Files.All(file => File.Exists(file.Destination) && Sha256(file.Source) == Sha256(file.Destination)),
                $"{parallelism} 路补位完整拷贝 4 个大文件且内容一致");
            Check(probe.Opens == 4 && probe.MaxActive == parallelism,
                $"{parallelism} 路大文件真实并发上限={probe.MaxActive}");
            int[] starts = probe.StartCompletionCounts;
            Check(starts.Length == 4 && starts.Skip(parallelism).All(completed => completed >= 1),
                $"{parallelism} 路一路完成后自动补下一项");
            Check(!Directory.EnumerateFiles(destinationRoot, "*.tmp", SearchOption.AllDirectories).Any(),
                $"{parallelism} 路完成后无临时文件残留");
            string parallelLog = ReadAppLogSince(logOffset);
            Check(parallelLog.Split('\n').Any(line => line.Contains("[收卡] 汇总") && line.Contains("目标=" + service.GetDestination(clock))
                && line.Contains($"大文件并发={parallelism}") && line.Contains($"实测最大并发={parallelism}")
                && line.Contains("平均MB/s=") && line.Contains("峰值1sMB/s=") && line.Contains("目标盘判定=") && line.Contains("写入策略=")),
                $"{parallelism} 路补位在汇总日志中如实记录并发路数/实测最大并发/均速/峰值/盘型/写入策略");
        }

        string conflictSource = Path.Combine(fixtureRoot, "conflict-source");
        ResetDirectory(conflictSource);
        WritePatternFile(Path.Combine(conflictSource, "a", "same.mp4"), 3 * 1024 * 1024, 11);
        WritePatternFile(Path.Combine(conflictSource, "b", "same.mp4"), 3 * 1024 * 1024, 12);
        ResetDirectory(destinationRoot);
        ResetDirectory(dataRoot);
        var conflictService = new CardIngestService(destinationRoot, () => clock, _ => "card-conflict", dataDirectory: dataRoot)
        {
            LargeFileParallelism = 4,
            CopyChunkBytes = 1024 * 1024
        };
        IngestSession conflictSession = await conflictService.StartAsync(conflictSource, conflictService.GetDestination(clock), _ => { },
            CancellationToken.None, options: new IngestOptions(CopyAndSort: false)).ConfigureAwait(false);
        Check(conflictSession.Files.Count == 2 && conflictSession.Files[0].State == IngestState.Copied
            && conflictSession.Files[1].State == IngestState.Conflict,
            "并行补位下同名冲突按扫描顺序一个成功、一个冲突");
        Check(Sha256(conflictSession.Files[0].Destination) == Sha256(conflictSession.Files[0].Source)
            && conflictSession.Files[0].Destination == conflictSession.Files[1].Destination,
            "同名冲突目标内容等于先到项、未覆盖也未产生半成品");
        Check(!Directory.EnumerateFiles(destinationRoot, "*.tmp", SearchOption.AllDirectories).Any(), "同名冲突无临时文件残留");

        ResetDirectory(destinationRoot);
        ResetDirectory(dataRoot);
        using var cancellation = new CancellationTokenSource();
        var cancelService = new CardIngestService(destinationRoot, () => clock, _ => "card-cancel", path =>
            new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan), dataDirectory: dataRoot,
            createStagingStream: path => new ObservedStagingStream(path, () => { }, () => { }, 20))
        {
            LargeFileParallelism = 2,
            CopyChunkBytes = 1024 * 1024
        };
        IngestSession cancelled = await cancelService.StartAsync(source, cancelService.GetDestination(clock), progress =>
        {
            if (progress.Phase == "拷贝" && progress.BytesCopied > 0) cancellation.Cancel();
        }, cancellation.Token, options: new IngestOptions(CopyAndSort: false)).ConfigureAwait(false);
        Check(cancelled.Cancelled && !cancelled.AllCopied && cancelled.Files.Any(file => file.State == IngestState.Cancelled),
            "并行补位中途取消返回取消状态");
        Check(!Directory.EnumerateFiles(destinationRoot, "*.tmp", SearchOption.AllDirectories).Any(), "并行取消清理临时文件");
        foreach (IngestFile file in cancelled.Files)
        {
            if (file.State is IngestState.Copied or IngestState.Verified or IngestState.Verifying)
                Check(File.Exists(file.Destination) && Sha256(file.Source) == Sha256(file.Destination), "取消前已发布文件完整");
            else
                Check(!File.Exists(file.Destination), "取消后未完成文件不得发布正式文件");
        }

        ResetDirectory(destinationRoot);
        ResetDirectory(dataRoot);
        string cardIdentity = "card-A";
        bool switched = false;
        var swapService = new CardIngestService(destinationRoot, () => clock, _ => cardIdentity, path =>
            new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan), dataDirectory: dataRoot,
            createStagingStream: path => new ObservedStagingStream(path, () => { }, () => { }, 15))
        {
            LargeFileParallelism = 2,
            CopyChunkBytes = 1024 * 1024
        };
        IngestSession swapped = await swapService.StartAsync(source, swapService.GetDestination(clock), progress =>
        {
            if (progress.Phase == "拷贝" && progress.FileCompleted && !switched)
            {
                switched = true;
                cardIdentity = "card-B";
            }
        }, CancellationToken.None, options: new IngestOptions(CopyAndSort: false)).ConfigureAwait(false);
        Check(switched && swapped.SourceChanged && !swapped.AllCopied && swapped.Error.Contains("源卡身份", StringComparison.Ordinal),
            "并行补位中换卡立即中止并标记源卡变化");
        Check(swapped.CopiedCount is >= 1 and <= 2 && swapped.Files.Any(file => file.State is IngestState.Failed or IngestState.Cancelled),
            "换卡后未开始项不再发布");
        foreach (IngestFile file in swapped.Files.Where(file => file.State is not (IngestState.Copied or IngestState.Verified)))
            Check(!File.Exists(file.Destination), "换卡中止后未完成项没有正式文件");
    }

    private static async Task TestIngestDiagnosticsAsync(string testRoot)
    {
        Check((CardIngestService.StagingStreamOptions & FileOptions.WriteThrough) == 0
            && CardIngestService.SelectLargeFileParallelism(0, true) == 1
            && CardIngestService.SelectLargeFileParallelism(0, false) == 4
            && CardIngestService.SelectLargeFileParallelism(0, null) == 2,
            "收卡恢复系统缓存冲刺（无 WriteThrough），HDD 1 / SSD 4 / 未知 2 路数不变");

        string fixtureRoot = Path.Combine(testRoot, "ingest-diagnostics");
        string source = Path.Combine(fixtureRoot, "source");
        string destinationRoot = Path.Combine(fixtureRoot, "dest");
        string dataRoot = Path.Combine(fixtureRoot, "data");
        Directory.CreateDirectory(Path.Combine(source, "DCIM"));
        Directory.CreateDirectory(destinationRoot);
        File.WriteAllBytes(Path.Combine(source, ".nomedia"), new byte[] { 1, 2, 3, 4 });
        File.WriteAllBytes(Path.Combine(source, "DCIM", "diag-large.bin"), new byte[3 * 1024 * 1024]);
        File.WriteAllBytes(Path.Combine(source, "diag-small.bin"), new byte[65536]);
        var clock = new DateTimeOffset(2026, 12, 25, 1, 45, 0, TimeSpan.FromHours(8));
        long logOffset = AppLogLength();
        var service = new CardIngestService(destinationRoot, () => clock, _ => "diag-card", dataDirectory: dataRoot);
        IngestSession session = await service.StartAsync(source, service.GetDestination(clock), _ => { }, CancellationToken.None,
            options: new IngestOptions(CopyAndSort: false)).ConfigureAwait(false);
        string destination = service.GetDestination(clock);
        if (!(session.AllCopied && session.Files.Count == 2 && session.SkippedSystem == 1
            && !session.Files.Any(file => file.RelativePath.Equals(".nomedia", StringComparison.OrdinalIgnoreCase))
            && !File.Exists(Path.Combine(destination, ".nomedia"))
            && File.Exists(Path.Combine(destination, "diag-large.bin")) && File.Exists(Path.Combine(destination, "diag-small.bin"))))
            Console.WriteLine("DIAG Diag " + JsonSerializer.Serialize(new
            {
                session.Error, session.ManifestError, session.SkippedSystem, session.Files.Count, session.AllCopied,
                destination,
                Files = session.Files.Select(file => new { file.RelativePath, file.State, file.Error, file.Destination, file.SourceSize, exists = File.Exists(file.Destination) })
            }));
        Check(session.AllCopied && session.Files.Count == 2 && session.SkippedSystem == 1
            && !session.Files.Any(file => file.RelativePath.Equals(".nomedia", StringComparison.OrdinalIgnoreCase))
            && !File.Exists(Path.Combine(destination, ".nomedia"))
            && File.Exists(Path.Combine(destination, "diag-large.bin")) && File.Exists(Path.Combine(destination, "diag-small.bin")),
            "卡根目录 .nomedia 不进入本批文件数、不拷贝，其他文件完整落盘");
        string chineseLog = ReadAppLogSince(logOffset);
        string[] lines = chineseLog.Split('\n');
        bool HasFileTiming(string relative) => lines.Any(line => line.Contains("[收卡] 逐文件") && line.Contains("文件=" + relative)
            && line.Contains("打开ms=") && line.Contains("首读ms=") && line.Contains("写完ms=") && line.Contains("发布ms=") && line.Contains("合计ms="));
        bool hasSummary = lines.Any(line => line.Contains("[收卡] 汇总") && line.Contains("文件数=2")
            && line.Contains("总字节=" + (3 * 1024 * 1024 + 65536))
            && line.Contains("平均MB/s=") && line.Contains("峰值1sMB/s=")
            && line.Contains("大文件并发=") && line.Contains("目标盘判定=") && line.Contains("写入策略=")
            && line.Contains("写入策略=缓存(全部文件)") && !line.Contains("写穿")
            && line.Contains("目标=" + destination));
        Check(HasFileTiming(Path.Combine("DCIM", "diag-large.bin")) && HasFileTiming("diag-small.bin") && hasSummary,
            "逐文件四段计时与整批汇总完整写入通用 AppLog（含峰值/并发/目标盘判定/写入策略）");
    }

    private static void TestDateFolder(string testRoot)
    {
        string automatic = Path.Combine(testRoot, "automatic", "2612", "261220");
        string picked = Path.Combine(testRoot, "picked");
        var plain = ProjectSuffixPath.Resolve(automatic, picked, string.Empty);
        Check(plain.FinalPath == Path.Combine(picked, "2612", "261220")
            && plain.ExplicitDestination == plain.FinalPath,
            "自选文件夹内新建当天 YYMM/YYMMDD 日期夹");
        var suffixed = ProjectSuffixPath.Resolve(automatic, picked, " 商业:TVC ");
        Check(suffixed.FinalPath == Path.Combine(picked, "2612", "261220_商业_TVC")
            && suffixed.ExplicitDestination == suffixed.FinalPath,
            "自选日期夹后追加合法项目后缀");
        Check(ProjectSuffixPath.Resolve(automatic, suffixed.FinalPath, "商业:TVC").FinalPath == suffixed.FinalPath,
            "已带日期与后缀的自选目的地重复解析不叠加");
        Check(ProjectSuffixPath.Resolve(automatic, Path.Combine(picked, "2612", "261220"), "商业:TVC").FinalPath == suffixed.FinalPath,
            "自选日期夹解析幂等");
        var auto = ProjectSuffixPath.Resolve(automatic, null, null);
        Check(auto.FinalPath == automatic && auto.ExplicitDestination is null, "自动目的地保持原日期口径");
        Check(ProjectSuffixPath.Resolve(automatic, null, "项目").FinalPath == automatic + "_项目", "自动目的地后缀行为保持兼容");

        string rootPicked = ProjectSuffixPath.ExtractPersistentRoot(picked, out string? oneOffPlain);
        Check(rootPicked == Path.TrimEndingDirectorySeparator(Path.GetFullPath(picked)) && oneOffPlain is null,
            "选常规收卡根目录时直接作为持久化默认根目录，不留一次性覆盖");
        string resolvedDayPath = Path.Combine(picked, "2612", "261225");
        string rootFromDay = ProjectSuffixPath.ExtractPersistentRoot(resolvedDayPath, out string? oneOffDay);
        Check(rootFromDay == Path.TrimEndingDirectorySeparator(Path.GetFullPath(picked))
            && oneOffDay == Path.TrimEndingDirectorySeparator(Path.GetFullPath(resolvedDayPath)),
            "选已展开的 YYMM\\YYMMDD 目录时保留本次一次性目的地并提取上两级作为持久化根目录");
        string resolvedSuffixed = Path.Combine(picked, "2612", "261225_圣诞");
        string rootFromSuffixed = ProjectSuffixPath.ExtractPersistentRoot(resolvedSuffixed, out string? oneOffSuffixed);
        Check(rootFromSuffixed == Path.TrimEndingDirectorySeparator(Path.GetFullPath(picked))
            && oneOffSuffixed == Path.TrimEndingDirectorySeparator(Path.GetFullPath(resolvedSuffixed)),
            "选带后缀的日期目录时同样提取上两级作为持久化根目录");
    }

    private static void TestIngestPathTemplate(string testRoot)
    {
        string root = Path.Combine(testRoot, "ingest-template-root");
        Directory.CreateDirectory(root);
        var now = new DateTimeOffset(2026, 12, 25, 9, 0, 0, TimeSpan.FromHours(8));
        Check(IngestPathTemplate.Resolve(root, null, now) == Path.Combine(root, "2612", "261225"),
            "默认收卡模板保持现有 YYMM\\YYMMDD 目的地结构");
        Check(IngestPathTemplate.Resolve(root, @"{年份}\{月份}\{日期}\{项目}", now, " 商业:TVC ")
            == Path.Combine(root, "26", "12", "25", "商业_TVC"),
            "自定义模板支持年份/月份/日期/项目变量并安全填入项目后缀");
        Check(IngestPathTemplate.Resolve(root, @"{年份}{月份}\{日期}_{项目}", now)
            == Path.Combine(root, "2612", "25"),
            "模板含项目变量但项目为空时不留下尾随连接符");
        Check(IngestPathTemplate.Resolve(root, @"素材\{日期}", now, "婚礼")
            == Path.Combine(root, "素材", "25_婚礼"),
            "模板不含项目变量时兼容旧版尾缀追加行为");
        foreach (string invalid in new[] { @"{未知}", @"..\越界", @"\绝对路径", @"C:\盘符" })
        {
            bool rejected = false;
            try { IngestPathTemplate.Resolve(root, invalid, now, "项目"); }
            catch (ArgumentException) { rejected = true; }
            Check(rejected, "收卡模板拒绝非法变量或越界路径：" + invalid);
        }
        var service = new CardIngestService(root, () => now, _ => "template-card",
            dataDirectory: Path.Combine(testRoot, "ingest-template-data"), destinationTemplate: @"{年份}\{项目}");
        Check(service.GetDestination(now, "项目") == Path.Combine(root, "26", "项目"),
            "CardIngestService 按注入模板生成目的地并按项目后缀落位");
        var sortOptions = new SorterOptions { HorizontalFolderName = "横屏", VerticalFolderName = "竖屏" };
        OrientationSortOptions direction = OrientationSortOptions.FromSettings(sortOptions);
        Check(direction.HorizontalFolderName == "横屏" && direction.VerticalFolderName == "竖屏"
            && SortBatchNaming.CategoryFolderName("261225", MediaOrientation.Horizontal, "横屏", "竖屏") == "261225横屏",
            "横版/竖版子文件夹名从统一设置接入方向整理");
        Check(!SortBatchNaming.TryNormalizeFolderName(@"..\越界", out _, out _)
            && !SortBatchNaming.TryNormalizeFolderName(" ", out _, out _),
            "横版/竖版子文件夹名拒绝空值与路径越界");
    }

    private static async Task TestDateFolderServiceAsync(string testRoot)
    {
        var clock = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.FromHours(8));
        string source = Path.Combine(testRoot, "date-source");
        string destinationRoot = Path.Combine(testRoot, "date-out");
        string dataRoot = Path.Combine(testRoot, "date-data");
        string picked = Path.Combine(testRoot, "date-picked");
        ResetDirectory(source);
        ResetDirectory(destinationRoot);
        ResetDirectory(dataRoot);
        File.WriteAllText(Path.Combine(source, "photo.jpg"), "date-folder-fixture");
        var service = new CardIngestService(destinationRoot, () => clock, _ => "date-card", dataDirectory: dataRoot);
        string automatic = service.GetDestination(clock);
        IngestDestination selected = ProjectSuffixPath.Resolve(automatic, picked, string.Empty);
        IngestSession session = await service.StartAsync(source, selected.FinalPath, _ => { }, CancellationToken.None,
            selected.ExplicitDestination, new IngestOptions(CopyAndSort: false)).ConfigureAwait(false);
        Check(session.AllCopied && File.Exists(Path.Combine(selected.FinalPath, "photo.jpg")),
            "真实收卡落入选定文件夹内的日期夹");
        Check(!File.Exists(Path.Combine(picked, "photo.jpg"))
            && Directory.GetFiles(picked, "*", SearchOption.TopDirectoryOnly).Length == 0,
            "所选文件夹根目录不直接落素材");
        Check(Directory.Exists(Path.Combine(picked, clock.ToString("yyMM", CultureInfo.InvariantCulture))),
            "所选文件夹内按月/日层级建日期夹");
    }

    private static void PrepareExtensionFixture(string root)
    {
        ResetDirectory(root);
        File.WriteAllBytes(Path.Combine(root, "alpha.jpg"), new byte[101]);
        File.WriteAllBytes(Path.Combine(root, "beta.mp4"), new byte[202]);
    }

    private static SorterOptions ExtensionOptions(int workers = 2)
        => new() { SortByOrientation = false, GroupMode = 1, Workers = workers, DeleteOriginalsAfterVerify = false };

    private static SorterOptions FastOrientationOptions(bool deleteOriginals = false, int workers = 2)
        => new()
        {
            SortByOrientation = true, OrientationMode = 0, GroupMode = 1, Workers = workers,
            DeleteOriginalsAfterVerify = deleteOriginals
        };

    private static async Task<string[]> PrepareOrientationFixtureAsync(string testRoot, string ffmpeg)
    {
        string generated = Path.Combine(testRoot, "generated-videos");
        string horizontal = await CreateTinyVideoAsync(ffmpeg, generated, "horizontal.mp4", 320, 180).ConfigureAwait(false);
        string vertical = await CreateTinyVideoAsync(ffmpeg, generated, "vertical.mp4", 180, 320).ConfigureAwait(false);
        string root = Path.Combine(testRoot, "SorterInput");
        ResetDirectory(root);
        string h = Path.Combine(root, "horizontal.mp4");
        string v = Path.Combine(root, "vertical.mp4");
        File.Copy(horizontal, h);
        File.Copy(vertical, v);
        return new[] { h, v };
    }

    private static async Task TestScanReuseAsync(string testRoot, string ffmpeg)
    {
        string root = Path.Combine(testRoot, "SorterInput");
        var service = new SorterService();

        PrepareExtensionFixture(root);
        var options = ExtensionOptions();
        var progress = new List<SortProgress>();
        var logs = new List<string>();
        ScanSummary scan = service.Scan(root, options, logs.Add, progress.Add);
        Check(scan.TotalFiles == 2 && scan.Message.Length == 0, "后缀整理事前扫描返回 2 个素材");
        progress.Clear();
        logs.Clear();
        SortResult moved = service.Run(root, options, progress.Add, logs.Add, () => false);
        Check(moved.Success && moved.Copied == 2 && service.LastRunReusedPreScan,
            "后缀整理点开始直接复用事前扫描计划");
        Check(progress.Any(item => item.Message.Contains("复用事前扫描计划", StringComparison.Ordinal))
            && !progress.Any(item => item.Message.Contains("后缀扫描完成", StringComparison.Ordinal)),
            "后缀整理执行阶段无重新枚举");
        Check(moved.Files.All(file => File.Exists(file.TargetPath)), "复用计划后文件实际移动到目标");

        PrepareExtensionFixture(root);
        service = new SorterService();
        service.Scan(root, options, logs.Add);
        File.WriteAllBytes(Path.Combine(root, "added.jpg"), new byte[303]);
        SortResult added = service.Run(root, options, null, logs.Add, () => false);
        Check(!added.Success && added.Message.Contains("重新扫描", StringComparison.Ordinal)
            && File.Exists(Path.Combine(root, "alpha.jpg")) && File.Exists(Path.Combine(root, "added.jpg")),
            "扫描后新增文件拒绝旧计划且不移动");

        PrepareExtensionFixture(root);
        service = new SorterService();
        service.Scan(root, options, logs.Add);
        File.Delete(Path.Combine(root, "alpha.jpg"));
        SortResult deleted = service.Run(root, options, null, logs.Add, () => false);
        Check(!deleted.Success && deleted.Message.Contains("重新扫描", StringComparison.Ordinal)
            && File.Exists(Path.Combine(root, "beta.mp4")),
            "扫描后删除文件拒绝旧计划且不移动");

        PrepareExtensionFixture(root);
        service = new SorterService();
        service.Scan(root, options, logs.Add);
        File.SetLastWriteTimeUtc(Path.Combine(root, "alpha.jpg"), DateTime.UtcNow.AddMinutes(2));
        SortResult modified = service.Run(root, options, null, logs.Add, () => false);
        Check(!modified.Success && modified.Message.Contains("重新扫描", StringComparison.Ordinal)
            && File.Exists(Path.Combine(root, "alpha.jpg")),
            "扫描后文件修改拒绝旧计划且不移动");

        PrepareExtensionFixture(root);
        service = new SorterService();
        service.Scan(root, options, logs.Add);
        File.Move(Path.Combine(root, "alpha.jpg"), Path.Combine(root, "renamed.jpg"));
        SortResult renamed = service.Run(root, options, null, logs.Add, () => false);
        Check(!renamed.Success && renamed.Message.Contains("重新扫描", StringComparison.Ordinal)
            && File.Exists(Path.Combine(root, "renamed.jpg")),
            "扫描后改名拒绝旧计划且不移动");

        PrepareExtensionFixture(root);
        service = new SorterService();
        service.Scan(root, options, logs.Add);
        SorterOptions changedOptions = ExtensionOptions(workers: 3);
        SortResult changed = service.Run(root, changedOptions, null, logs.Add, () => false);
        Check(changed.Success && !service.LastRunReusedPreScan && changed.Copied == 2,
            "扫描与执行选项不一致时放弃缓存并重新枚举");

        string[] videos = await PrepareOrientationFixtureAsync(testRoot, ffmpeg).ConfigureAwait(false);
        service = new SorterService();
        SorterOptions fast = FastOrientationOptions();
        var orientationProgress = new List<SortProgress>();
        ScanSummary directionScan = service.Scan(root, fast, logs.Add, orientationProgress.Add);
        Check(directionScan.TotalFiles == 2
            && directionScan.Files.Any(file => file.Category == MediaOrientation.Horizontal)
            && directionScan.Files.Any(file => file.Category == MediaOrientation.Vertical),
            "方向快速扫描识别横竖测试视频");
        orientationProgress.Clear();
        logs.Clear();
        SortResult direction = service.Run(root, fast, orientationProgress.Add, logs.Add, () => false);
        Check(direction.Success && direction.Copied == 2 && service.LastRunReusedPreScan,
            "方向整理点开始直接复用事前扫描计划");
        Check(direction.Files.All(file => File.Exists(file.TargetPath) && !File.Exists(file.Path))
            && direction.Files.All(file => file.OriginalArchivePath.Length == 0),
            "复用方向计划后完成快速移动");

        await PrepareOrientationFixtureAsync(testRoot, ffmpeg).ConfigureAwait(false);
        service = new SorterService();
        service.Scan(root, fast, logs.Add);
        File.SetLastWriteTimeUtc(videos[0], File.GetLastWriteTimeUtc(videos[0]).AddSeconds(4));
        SortResult directionChanged = service.Run(root, fast, null, logs.Add, () => false);
        Check(!directionChanged.Success && directionChanged.Message.Contains("重新扫描", StringComparison.Ordinal)
            && File.Exists(videos[0]) && File.Exists(videos[1]),
            "方向扫描后源文件变化拒绝旧计划且不移动");

        await PrepareOrientationFixtureAsync(testRoot, ffmpeg).ConfigureAwait(false);
        service = new SorterService();
        string[] selected = { videos[0] };
        service.Scan(root, fast, logs.Add, selectedFiles: selected);
        SortResult selectedRun = service.Run(root, fast, null, logs.Add, () => false, selected);
        Check(selectedRun.Success && selectedRun.Copied == 1 && service.LastRunReusedPreScan
            && File.Exists(videos[1]),
            "白名单事前扫描复用且不移动未选文件");
    }

    private static async Task TestReportsAsync(string testRoot, string ffmpeg)
    {
        string reportsRoot = SorterReportPaths.ReportsRoot;
        string expectedRoot = Path.Combine(testRoot, "Roaming", "MediaTools", "reports");
        Check(reportsRoot == expectedRoot, "隔离模式报告根目录映射到 TestRoot/Roaming/MediaTools/reports");
        string today = SorterReportPaths.Today;
        string expectedToday = Path.Combine(reportsRoot, DateTimeOffset.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
        Check(today == expectedToday, "报告按当天日期文件夹存放");

        string root = Path.Combine(testRoot, "SorterInput");
        PrepareExtensionFixture(root);
        var service = new SorterService();
        SortResult extension = service.Run(root, ExtensionOptions(), null, _ => { }, () => false);
        Check(extension.Success && extension.ReportPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            && extension.MarkdownReportPath.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
            && Path.GetDirectoryName(extension.ReportPath) == today
            && Path.GetDirectoryName(extension.MarkdownReportPath) == today,
            "后缀整理输出 JSON 清单 + Markdown 报告到当天报告目录");
        JsonElement extensionJson = ReadJson(extension.ReportPath);
        Check(extensionJson.GetProperty("schema").GetString() == "mediatools.sorter.report.v1"
            && extensionJson.GetProperty("kind").GetString() == "extension"
            && extensionJson.GetProperty("summary").GetProperty("total").GetInt32() == 2,
            "后缀整理 JSON 含 schema/kind/summary");
        string extensionMd = File.ReadAllText(extension.MarkdownReportPath);
        Check(extensionMd.StartsWith("# 素材整理报告", StringComparison.Ordinal)
            && extensionMd.Contains("机器清单（JSON）", StringComparison.Ordinal),
            "后缀整理 Markdown 为人类可读报告并关联 JSON");
        CheckNoCsv(reportsRoot);
        CheckNoCsv(root);
        Check(!Directory.EnumerateFiles(root, "*.json", SearchOption.AllDirectories).Any()
            && !Directory.EnumerateFiles(root, "*.md", SearchOption.AllDirectories).Any(),
            "整理报告不写入素材文件夹");

        await PrepareOrientationFixtureAsync(testRoot, ffmpeg).ConfigureAwait(false);
        service = new SorterService();
        SortResult direction = service.Run(root, FastOrientationOptions(), null, _ => { }, () => false);
        Check(direction.Success && Path.GetDirectoryName(direction.ReportPath) == today
            && Path.GetDirectoryName(direction.MarkdownReportPath) == today,
            "方向整理报告同样落在当天报告目录");
        JsonElement directionJson = ReadJson(direction.ReportPath);
        Check(directionJson.GetProperty("kind").GetString() == "orientation"
            && directionJson.GetProperty("undo_supported").GetBoolean()
            && directionJson.GetProperty("manifest_path").GetString() == direction.ManifestPath,
            "方向整理 JSON 声明撤销清单与撤销支持");
        string manifestPath = directionJson.GetProperty("manifest_path").GetString()!;
        JsonElement manifest = ReadJson(manifestPath);
        Check(manifestPath.EndsWith("manifest.json", StringComparison.OrdinalIgnoreCase)
            && manifest.GetProperty("State").GetString() == "Completed"
            && manifest.GetProperty("Entries").GetArrayLength() == 2,
            "撤销清单为 JSON 且记录完整动作");
        string directionMd = File.ReadAllText(direction.MarkdownReportPath);
        Check(directionMd.StartsWith("# 方向整理报告", StringComparison.Ordinal)
            && directionMd.Contains("撤销清单（JSON）", StringComparison.Ordinal),
            "方向整理 Markdown 为人类可读报告并关联 JSON 撤销清单");
        CheckNoCsv(reportsRoot);
        CheckNoCsv(root);

        SortUndoResult undo = new SortUndoService().Undo(manifestPath, _ => { }, () => false);
        Check(undo.Success && File.Exists(Path.Combine(root, "horizontal.mp4")) && File.Exists(Path.Combine(root, "vertical.mp4")),
            "JSON 撤销清单可实际撤销方向整理");
    }

    private static async Task TestDeleteOriginalsSwitchAsync(string testRoot, string ffmpeg)
    {
        Check(!new SorterOptions().DeleteOriginalsAfterVerify, "删原文件开关默认关闭");
        Check(OrientationSortOptions.FromSettings(new SorterOptions { DeleteOriginalsAfterVerify = true }).DeleteOriginalsAfterVerify
            && !OrientationSortOptions.FromSettings(new SorterOptions { DeleteOriginalsAfterVerify = false }).DeleteOriginalsAfterVerify,
            "设置中的删原文件开关原样透传到方向整理选项");

        string root = Path.Combine(testRoot, "SorterInput");
        string[] videos = await PrepareOrientationFixtureAsync(testRoot, ffmpeg).ConfigureAwait(false);
        string[] originalHashes = videos.Select(Sha256).ToArray();
        var service = new SorterService();
        SorterOptions on = FastOrientationOptions(deleteOriginals: true);
        ScanSummary scan = service.Scan(root, on, _ => { });
        Check(scan.TotalFiles == 2 && File.Exists(videos[0]) && File.Exists(videos[1]),
            "事前扫描开启删原文件也不删除源码文件");
        SortResult preview = service.Preview(root, on, null, _ => { }, () => false);
        Check(preview.DryRun && File.Exists(videos[0]) && File.Exists(videos[1]) && preview.ManifestPath.Length == 0,
            "预览模式开启删原文件也不删除、不建撤销清单");

        service = new SorterService();
        service.Scan(root, on, _ => { });
        SortResult applied = service.Run(root, on, null, _ => { }, () => false);
        Check(applied.Success && applied.Copied == 2 && service.LastRunReusedPreScan,
            "开关打开并校验通过时完成整理");
        Check(!File.Exists(videos[0]) && !File.Exists(videos[1]), "开关打开且校验通过后删除视频原件");
        for (int index = 0; index < videos.Length; index++)
        {
            MediaFile file = applied.Files.Single(item => item.Path == videos[index]);
            Check(File.Exists(file.TargetPath) && Sha256(file.TargetPath) == originalHashes[index],
                "删除原件后分类副本内容一致：" + Path.GetFileName(videos[index]));
        }
        JsonElement appliedReport = ReadJson(applied.ReportPath);
        JsonElement appliedSummary = appliedReport.GetProperty("summary");
        Check(appliedSummary.GetProperty("missing_or_bad").GetInt32() == 0
            && appliedSummary.GetProperty("deleted").GetInt32() == 2
            && appliedSummary.GetProperty("verified").GetInt32() == 2,
            "报告记录校验 2 项通过且删除 2 个原件");
        JsonElement appliedManifest = ReadJson(applied.ManifestPath);
        Check(appliedManifest.GetProperty("Entries").EnumerateArray()
            .Count(entry => entry.GetProperty("Kind").GetString() == "Delete" && entry.GetProperty("State").GetString() == "Applied") == 2,
            "撤销清单以 JSON 记录两笔已确认删除");

        await PrepareOrientationFixtureAsync(testRoot, ffmpeg).ConfigureAwait(false);
        service = new SorterService();
        SorterOptions off = FastOrientationOptions(deleteOriginals: false);
        service.Scan(root, off, _ => { });
        SortResult offResult = service.Run(root, off, null, _ => { }, () => false);
        Check(offResult.Success && offResult.Copied == 2, "开关关闭时整理成功");
        JsonElement offReport = ReadJson(offResult.ReportPath);
        JsonElement offSummary = offReport.GetProperty("summary");
        Check(offSummary.GetProperty("deleted").GetInt32() == 0
            && offSummary.GetProperty("missing_or_bad").GetInt32() == 0,
            "开关关闭时报告删除数为 0");
        JsonElement offManifest = ReadJson(offResult.ManifestPath);
        string[] offKinds = offManifest.GetProperty("Entries").EnumerateArray().Select(entry => entry.GetProperty("Kind").GetString() ?? string.Empty).ToArray();
        Check(!offKinds.Contains("Delete") && offResult.Files.All(file => File.Exists(file.TargetPath)),
            "开关关闭时不执行 Delete，原内容保留在目标位置");
        Check(offResult.Files.All(file => !File.Exists(file.Path) && file.OriginalArchivePath.Length == 0),
            "快速模式关闭开关沿用同卷移动，不误走删除路径");
        await PrepareOrientationFixtureAsync(testRoot, ffmpeg).ConfigureAwait(false);
        service = new SorterService();
        ScanSummary badScan = service.Scan(root, on, _ => { });
        MediaFile blocked = badScan.Files.Single(file => file.Path.EndsWith("vertical.mp4", StringComparison.OrdinalIgnoreCase));
        Directory.CreateDirectory(Path.GetDirectoryName(blocked.TargetPath)!);
        File.WriteAllBytes(blocked.TargetPath, new byte[7]);
        byte[] blockedTargetBefore = File.ReadAllBytes(blocked.TargetPath);
        SortResult blockedResult = service.Run(root, on, null, _ => { }, () => false);
        Check(!blockedResult.Success, "存在校验坏项时整理不报成功");
        JsonElement blockedReport = ReadJson(blockedResult.ReportPath ?? service.LastReportPath);
        JsonElement blockedSummary = blockedReport.GetProperty("summary");
        Check(blockedSummary.GetProperty("missing_or_bad").GetInt32() > 0
            && blockedSummary.GetProperty("deleted").GetInt32() == 0,
            "校验存在缺失/坏项时禁止删除任何原件");
        Check(File.Exists(Path.Combine(root, "horizontal.mp4")) && File.Exists(Path.Combine(root, "vertical.mp4")),
            "校验坏项场景两个视频原件均保留");
        Check(File.ReadAllBytes(blocked.TargetPath).SequenceEqual(blockedTargetBefore),
            "校验坏项场景不覆盖冲突目标");
        Check(Path.GetDirectoryName(blocked.TargetPath) == Path.Combine(root, SortBatchNaming.BaseName(root) + "竖版素材"),
            "方向整理按原名目录与分类夹生成目标");
    }

    private sealed record SessionIdResult(ulong SessionId);
    private sealed record SessionReleaseResult(bool Released);
    private sealed record FrameProvider(bool UsedDirectMl, string ExecutionProvider);

    private static void TestOnnxSessionLifetime(string modelPath)
    {
        string runtimePath = Path.Combine(AppContext.BaseDirectory, "onnxruntime.dll");
        NativeResponse<SessionIdResult> Open(bool enableDirectMl, int directMlDeviceId) =>
            NativeBackendHost.Execute<object, SessionIdResult>("sorter.onnx.open",
                new { modelPath, runtimePath, enableDirectMl, directMlDeviceId });
        Check(!Open(true, int.MaxValue).Success, "显式 DirectML 的无效设备必须失败，禁止静默回退 CPU");
        var opened = Open(false, 0);
        Check(opened.Success && opened.Payload is { SessionId: > 0 }, "原生显式 CPU 兼容会话创建成功");
        ulong sessionId = opened.Payload!.SessionId;
        const int lengthBytes = 3 * 384 * 384 * sizeof(float);
        var items = new[] { new { index = 0, offsetBytes = 0, lengthBytes },
            new { index = 1, offsetBytes = lengthBytes, lengthBytes } };
        byte[] bytes = new byte[2 * lengthBytes];
        BitConverter.TryWriteBytes(bytes.AsSpan(lengthBytes), float.NaN);
        NativeResponse<NativeBatch<FrameProvider>> Run(Func<int>? callback = null) =>
            NativeBackendHost.Execute<object, NativeBatch<FrameProvider>>("sorter.onnx.batch", new { sessionId, items }, bytes, callback);
        NativeResponse<SessionReleaseResult> Close() =>
            NativeBackendHost.Execute<object, SessionReleaseResult>("sorter.onnx.close", new { sessionId });
        NativeResponse<SessionReleaseResult>? closed = null;
        try
        {
            var mixed = Run();
            Check(!mixed.Success && mixed.Payload?.Items is [
                { Ok: true, Data: { UsedDirectMl: false, ExecutionProvider: "CPUExecutionProvider" } },
                { Ok: false, Error.Length: > 0 }], "原生推理逐项隔离非有限输入，保留好帧结果");

            // 信封、批入口、第一帧各检查一次取消。第二帧前重入 close，稳定复现帧间关闭。
            Array.Clear(bytes);
            int polls = 0;
            var interrupted = Run(() =>
            {
                if (++polls == 4) closed = Close();
                return 0;
            });
            Check(!interrupted.Success && interrupted.Payload?.Items is [
                { Ok: true }, { Ok: false, Error: string reason }] && reason.Contains("已释放"),
                "批内关闭 ONNX 会话保留首帧，后续帧拒绝推理");
        }
        finally
        {
            closed ??= Close();
            Check(closed.Success && closed.Payload is { Released: true }, "原生 ONNX 会话实际释放");
        }
        var stale = Run();
        Check(!stale.Success && stale.Payload is null && stale.Error?.Contains("已释放") == true,
            "释放后的会话拒绝推理且不重新加载模型");
    }

    private static async Task TestAccurateReuseAsync(string testRoot, string ffmpeg, string? modelPath)
    {
        if (modelPath is null)
        {
            Console.WriteLine("SKIP 准确模式复用子项：缺少模型");
            return;
        }
        string root = Path.Combine(testRoot, "SorterInput");
        await PrepareOrientationFixtureAsync(testRoot, ffmpeg).ConfigureAwait(false);
        var options = new SorterOptions
        {
            SortByOrientation = true,
            OrientationMode = 1,
            GroupMode = 1,
            Workers = 2,
            EnableDirectMl = false,
            OnnxModelPath = modelPath,
            FfprobePath = Path.Combine(testRoot, "Tools", "ffprobe.exe"),
            FfmpegPath = Path.Combine(testRoot, "Tools", "ffmpeg.exe")
        };
        var scanLogs = new List<string>();
        var service = new SorterService();
        ScanSummary scan = service.Scan(root, options, scanLogs.Add);
        Check(scan.TotalFiles == 2 && scanLogs.Any(line => line.Contains("mode=single-session-batch", StringComparison.Ordinal))
            && scanLogs.Any(line => line.Contains("batch_size=2", StringComparison.Ordinal)),
            "准确模式按并发设置启用单会话批推理：" + string.Join(" | ", scanLogs.Where(line => line.Contains("方向识别", StringComparison.Ordinal))));
        Check(scan.Files.All(file => file.FramesUsed > 0), "准确模式真实抽帧并推理");

        var runLogs = new List<string>();
        SortResult result = service.Run(root, options, null, runLogs.Add, () => false);
        Check(service.LastRunReusedPreScan && result.ReportPath.Length > 0,
            "准确模式点开始直接复用事前扫描计划");
        Check(runLogs.Any(line => line.Contains("batches=0", StringComparison.Ordinal))
            && !runLogs.Any(line => line.Contains("方向识别并发：", StringComparison.Ordinal)),
            "准确模式复用计划时未重新初始化或运行 ONNX 推理");
    }

    private static HashSet<int> LiveToolProcessIds(string testRoot, params string[] names)
    {
        var ids = new HashSet<int>();
        string root = Path.GetFullPath(testRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (string name in names)
        {
            foreach (Process process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    try
                    {
                        // 只统计本自测隔离根内的工具进程，避免把并行其它工作树的 ffmpeg 误判成孤儿。
                        string? image = process.MainModule?.FileName;
                        if (image is not null && Path.GetFullPath(image).StartsWith(root, StringComparison.OrdinalIgnoreCase))
                            ids.Add(process.Id);
                    }
                    catch (Exception) { }
                }
            }
        }
        return ids;
    }

    private static void CheckNoNewLiveToolProcesses(string testRoot, HashSet<int> before, string context)
    {
        var deadline = Stopwatch.StartNew();
        HashSet<int> after = new HashSet<int>();
        while (deadline.ElapsedMilliseconds < 2000)
        {
            after = LiveToolProcessIds(testRoot, "ffmpeg", "ffprobe");
            after.ExceptWith(before);
            if (after.Count == 0) return;
            Thread.Sleep(50);
        }
        Check(after.Count == 0, context + "：无残留 ffmpeg/ffprobe 进程 " + string.Join(",", after));
    }

    private static string[] StageDirectories(string testRoot)
    {
        var entries = new List<string>();
        foreach (string parent in new[]
        {
            Path.Combine(testRoot, "Temp", "sorter-stage"),
            Path.Combine(Path.GetTempPath(), "MediaTools", "sorter-stage")
        })
        {
            if (!Directory.Exists(parent)) continue;
            foreach (string directory in Directory.GetDirectories(parent))
                entries.Add(parent + "|" + Path.GetFileName(directory));
        }
        entries.Sort(StringComparer.OrdinalIgnoreCase);
        return entries.ToArray();
    }

    private sealed record SeamFramesData(int FramesRequested, bool[] FramesOk, string[]? OutputPaths);

    private static NativeResponse<NativeBatch<SeamFramesData>> ExecuteFrameSeam(
        string ffmpeg, object[] items, Func<int>? cancellationStatus = null)
        => NativeBackendHost.Execute<object, NativeBatch<SeamFramesData>>(
            "sorter.frames.batch",
            new { ffmpegPath = ffmpeg, hardwareDevice = -1, decodeWorkers = 2, items },
            null,
            cancellationStatus);

    private static async Task TestRustFrameOperationSeamAsync(string testRoot, string ffmpeg)
    {
        const int frameValues = 3 * 384 * 384;
        const int frameBytes = frameValues * sizeof(float);
        string seamRoot = Path.Combine(testRoot, "frame-seam");
        ResetDirectory(seamRoot);
        string outputRoot = Path.Combine(seamRoot, "out");
        Directory.CreateDirectory(outputRoot);

        string red = Path.Combine(seamRoot, "red.mp4");
        var redGeneration = await RunProcessAsync(ffmpeg, new[]
        {
            "-y", "-nostdin", "-v", "error", "-f", "lavfi", "-i", "color=c=red:size=320x180:rate=5",
            "-t", "1", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-threads", "1", red
        }, 30000).ConfigureAwait(false);
        Check(redGeneration.ExitCode == 0 && File.Exists(red), "sorter.frames.batch 接缝夹具：生成纯红 320x180 视频");
        // 0.2/0.8 双帧夹具显式全关键帧（-g 1）：Rust 软件快路带 -skip_frame nokey，长 GOP 时两个时间点可能落到同一关键帧。
        string motion = Path.Combine(seamRoot, "motion.mp4");
        var motionGeneration = await RunProcessAsync(ffmpeg, new[]
        {
            "-y", "-nostdin", "-v", "error", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=5",
            "-t", "1", "-c:v", "libx264", "-preset", "ultrafast", "-g", "1", "-keyint_min", "1", "-sc_threshold", "0",
            "-pix_fmt", "yuv420p", "-threads", "1", motion
        }, 30000).ConfigureAwait(false);
        Check(motionGeneration.ExitCode == 0 && File.Exists(motion), "sorter.frames.batch 接缝夹具：生成全关键帧运动视频");

        // 1) 单帧 0.5 请求 + 坏项混批：Rust 必须保留逐项顺序/错误，以及 384x384 RGB CHW 的 ImageNet 归一化输出。
        string redOut = Path.Combine(outputRoot, "red-050.f32");
        string missingOut = Path.Combine(outputRoot, "missing-050.f32");
        string missingVideo = Path.Combine(seamRoot, "missing.mp4");
        NativeResponse<NativeBatch<SeamFramesData>> mixed = ExecuteFrameSeam(ffmpeg, new[]
        {
            new { index = 0, path = red, durationSeconds = 1.0, fractions = new[] { 0.5 }, outputPaths = new[] { redOut }, useHardware = false, decoderThreads = 2 },
            new { index = 1, path = missingVideo, durationSeconds = 1.0, fractions = new[] { 0.5 }, outputPaths = new[] { missingOut }, useHardware = false, decoderThreads = 2 }
        });
        Check(mixed.ApiVersion == 2 && !mixed.Cancelled && !mixed.TimedOut && mixed.Payload is not null,
            "sorter.frames.batch 返回 API v2 信封并保留坏项混批的 payload");
        Check(!mixed.Success && !string.IsNullOrEmpty(mixed.Error), "sorter.frames.batch 坏项混批在信封层报告失败而不丢失逐项结果");
        Check(mixed.Payload!.Items.Length == 2 && mixed.Payload.Items[0].Index == 0 && mixed.Payload.Items[1].Index == 1,
            "sorter.frames.batch 逐项 index 与请求顺序一致");
        NativeItem<SeamFramesData> goodItem = mixed.Payload.Items[0];
        NativeItem<SeamFramesData> badItem = mixed.Payload.Items[1];
        Check(goodItem.Ok && !goodItem.Cancelled && !goodItem.TimedOut && goodItem.Data is not null
            && goodItem.Data.FramesRequested == 1 && goodItem.Data.FramesOk.SequenceEqual(new[] { true })
            && goodItem.Data.OutputPaths is not null && goodItem.Data.OutputPaths.SequenceEqual(new[] { redOut }),
            "sorter.frames.batch 单帧项返回 framesRequested=1、framesOk=[true] 与请求输出路径");
        Check(!badItem.Ok && !badItem.Cancelled && !badItem.TimedOut && badItem.Data is null && !string.IsNullOrEmpty(badItem.Error),
            "sorter.frames.batch 缺失视频仅使该项失败并带非空错误，不拖垮同批好项");
        Check(File.Exists(redOut) && !File.Exists(missingOut), "sorter.frames.batch 好项落盘成功、坏项不留下暂存输出");
        byte[] redBytes = File.Exists(redOut) ? File.ReadAllBytes(redOut) : Array.Empty<byte>();
        Check(redBytes.Length == frameBytes, $"sorter.frames.batch 输出 384x384 RGB f32 = {frameBytes} 字节");
        if (redBytes.Length == frameBytes)
        {
            var values = new float[frameValues];
            Buffer.BlockCopy(redBytes, 0, values, 0, redBytes.Length);
            Check(values.All(float.IsFinite), "sorter.frames.batch 归一化输出全部为有限 float");
            double Mean(int plane)
            {
                double sum = 0;
                int start = plane * 384 * 384;
                for (int index = 0; index < 384 * 384; index++) sum += values[start + index];
                return sum / (384 * 384);
            }
            double r = Mean(0), g = Mean(1), b = Mean(2);
            // 纯红 RGB≈(254,0,0)：R≈(0.996-0.485)/0.229≈2.232，G≈-0.456/0.224≈-2.036，B≈-0.406/0.225≈-1.804。
            Check(r > 2.05 && r < 2.40 && g < -1.85 && g > -2.20 && b < -1.60 && b > -2.00,
                $"sorter.frames.batch 输出为 RGB 平面 CHW + ImageNet 归一化（R={r:F3}, G={g:F3}, B={b:F3}）");
        }

        // 2) 三帧路径的 0.2/0.8 双帧请求：输出顺序与请求一致，且两个时间点确实不同。
        string deep0 = Path.Combine(outputRoot, "motion-d0.f32");
        string deep1 = Path.Combine(outputRoot, "motion-d1.f32");
        NativeResponse<NativeBatch<SeamFramesData>> deep = ExecuteFrameSeam(ffmpeg, new[]
        {
            new { index = 0, path = motion, durationSeconds = 1.0, fractions = new[] { 0.2, 0.8 }, outputPaths = new[] { deep0, deep1 }, useHardware = false, decoderThreads = 2 }
        });
        Check(deep.Success && deep.Payload is not null && deep.Payload.Items.Length == 1, "sorter.frames.batch 0.2/0.8 双帧请求成功");
        NativeItem<SeamFramesData> deepItem = deep.Payload!.Items[0];
        Check(deepItem.Ok && deepItem.Data is not null && deepItem.Data.FramesRequested == 2
            && deepItem.Data.FramesOk.SequenceEqual(new[] { true, true })
            && deepItem.Data.OutputPaths is not null && deepItem.Data.OutputPaths.SequenceEqual(new[] { deep0, deep1 }),
            "sorter.frames.batch 双帧项按 fractions 顺序返回两帧与对应输出路径");
        byte[] deepBytes0 = File.Exists(deep0) ? File.ReadAllBytes(deep0) : Array.Empty<byte>();
        byte[] deepBytes1 = File.Exists(deep1) ? File.ReadAllBytes(deep1) : Array.Empty<byte>();
        Check(deepBytes0.Length == frameBytes && deepBytes1.Length == frameBytes && !deepBytes0.SequenceEqual(deepBytes1),
            "sorter.frames.batch 在 0.2 与 0.8 位置写出两份不同的 384x384 f32 帧");

        // 3) 取消/超时/回调异常沿 Rust operation -> 宿主 API -> 分析器可识别状态透传。
        string cancelOut = Path.Combine(outputRoot, "cancel.f32");
        object[] cancelItems =
        {
            new { index = 0, path = motion, durationSeconds = 1.0, fractions = new[] { 0.5 }, outputPaths = new[] { cancelOut }, useHardware = false, decoderThreads = 2 }
        };
        NativeResponse<NativeBatch<SeamFramesData>> cancelled = ExecuteFrameSeam(ffmpeg, cancelItems, () => 1);
        Check(!cancelled.Success && cancelled.Cancelled && !cancelled.TimedOut && cancelled.Payload is null && !File.Exists(cancelOut),
            "sorter.frames.batch 回调状态 1 映射为 cancelled 信封且不留下帧文件");
        NativeResponse<NativeBatch<SeamFramesData>> timedOut = ExecuteFrameSeam(ffmpeg, cancelItems, () => 2);
        Check(!timedOut.Success && timedOut.TimedOut && !timedOut.Cancelled && timedOut.Payload is null && !File.Exists(cancelOut),
            "sorter.frames.batch 回调状态 2 映射为 timedOut 信封且不留下帧文件");
        bool callbackErrorPropagated = false;
        try
        {
            ExecuteFrameSeam(ffmpeg, cancelItems, () => throw new InvalidOperationException("seam-callback-marker"));
        }
        catch (InvalidOperationException error)
        {
            callbackErrorPropagated = error.GetBaseException().Message.Contains("seam-callback-marker", StringComparison.Ordinal);
        }
        Check(callbackErrorPropagated && !File.Exists(cancelOut),
            "sorter.frames.batch 取消回调异常由宿主原样抛出，不被吞成普通项失败");
        Console.WriteLine("PASS Rust sorter.frames.batch operation 接缝子项");
    }

    private static async Task TestSorterNativePipelineAsync(string testRoot, string ffmpeg, string? modelPath)
    {
        if (modelPath is null)
        {
            Console.WriteLine("SKIP sorter 原生输入编排子项：缺少 ONNX 模型");
            return;
        }
        string tools = Path.Combine(testRoot, "Tools");
        string isolatedFfmpeg = Path.Combine(tools, "ffmpeg.exe");
        string isolatedFfprobe = Path.Combine(tools, "ffprobe.exe");
        var options = new SorterOptions
        {
            SortByOrientation = true,
            OrientationMode = 1,
            GroupMode = 1,
            Workers = 4,
            EnableDirectMl = true,
            OnnxModelPath = modelPath,
            FfprobePath = isolatedFfprobe,
            FfmpegPath = isolatedFfmpeg
        };
        string root = Path.Combine(testRoot, "SorterInput");
        var service = new SorterService();
        string[] stagesBefore = StageDirectories(testRoot);
        HashSet<int> toolsBefore = LiveToolProcessIds(testRoot, "ffmpeg", "ffprobe");

        ResetDirectory(root);
        var emptyLogs = new List<string>();
        ScanSummary empty = service.Scan(root, options, emptyLogs.Add);
        Check(empty.TotalFiles == 0 && empty.Files.Count == 0 && empty.Message.Length == 0,
            "原生枚举空目录返回 0 素材且不报错");

        string generated = Path.Combine(testRoot, "generated-videos");
        string horizontalSource = await CreateTinyVideoAsync(ffmpeg, generated, "pipe-horizontal.mp4", 320, 180).ConfigureAwait(false);
        string verticalSource = await CreateTinyVideoAsync(ffmpeg, generated, "pipe-vertical.mp4", 180, 320).ConfigureAwait(false);
        ResetDirectory(root);
        File.Copy(horizontalSource, Path.Combine(root, "h.mp4"));
        File.Copy(verticalSource, Path.Combine(root, "v.mp4"));
        File.WriteAllBytes(Path.Combine(root, "bad.mp4"), Enumerable.Range(0, 2048).Select(index => (byte)(index * 37)).ToArray());
        string audioOnly = Path.Combine(root, "no-video.mp4");
        var audioResult = await RunProcessAsync(ffmpeg, new[]
        {
            "-y", "-nostdin", "-v", "error", "-f", "lavfi", "-i", "sine=frequency=1000:duration=1",
            "-c:a", "aac", "-shortest", audioOnly
        }, 30000).ConfigureAwait(false);
        Check(audioResult.ExitCode == 0 && File.Exists(audioOnly), "生成无视频轨音频夹具");
        var logs = new List<string>();
        ScanSummary scanned = service.Scan(root, options, logs.Add);
        Check(scanned.TotalFiles == 4 && scanned.Message.Length == 0, "原生批量探测/抽帧覆盖 2 正常 + 坏视频 + 无视频轨");
        MediaFile bad = scanned.Files.Single(file => Path.GetFileName(file.Path).Equals("bad.mp4", StringComparison.OrdinalIgnoreCase));
        MediaFile noVideo = scanned.Files.Single(file => Path.GetFileName(file.Path).Equals("no-video.mp4", StringComparison.OrdinalIgnoreCase));
        Check(bad.Review && bad.Category == MediaOrientation.Review && bad.Error.Length > 0 && bad.FramesUsed == 0,
            "坏视频不崩溃、标记人工确认且未消耗帧");
        Check(noVideo.Review && noVideo.Category == MediaOrientation.Review && noVideo.Error.Length > 0 && noVideo.FramesUsed == 0,
            "无视频轨视频不崩溃、标记人工确认且未消耗帧");
        MediaFile validH = scanned.Files.Single(file => Path.GetFileName(file.Path).Equals("h.mp4", StringComparison.OrdinalIgnoreCase));
        MediaFile validV = scanned.Files.Single(file => Path.GetFileName(file.Path).Equals("v.mp4", StringComparison.OrdinalIgnoreCase));
        Check(validH.Width == 320 && validH.Height == 180 && validV.Width == 180 && validV.Height == 320
            && validH.FfprobeProcesses == 0 && validV.FfprobeProcesses == 0,
            "MP4 容器头探测进进程内，无逐文件 ffprobe 子进程");
        Check(validH.FramesUsed is 1 or 3 && validV.FramesUsed is 1 or 3
            && validH.AiConfidence > 0 && validV.AiConfidence > 0,
            "无缓存视频真实过 ONNX 并记录置信度与帧数（1 或冲突/低置信三帧）");
        Check(logs.Any(line => line.Contains("方向识别并发", StringComparison.Ordinal))
            && !validH.Error.StartsWith("准确模式内容核查不可用", StringComparison.Ordinal)
            && !validV.Error.StartsWith("准确模式内容核查不可用", StringComparison.Ordinal),
            "有效视频真实完成 ONNX 推理，未走准确模式不可用回退");
        CheckNoNewLiveToolProcesses(testRoot, toolsBefore, "正常/坏视频/无视频轨扫描");
        Check(StageDirectories(testRoot).SequenceEqual(stagesBefore), "扫描结束清理全部暂存帧目录");

        // CPU 回退路径：关闭 DirectML 时抽帧走软件单帧/成对快路，ONNX 走小批合并。
        var cpuLogs = new List<string>();
        var cpuOptions = new SorterOptions
        {
            SortByOrientation = true, OrientationMode = 1, GroupMode = 1, Workers = 2, EnableDirectMl = false,
            OnnxModelPath = modelPath, FfprobePath = isolatedFfprobe, FfmpegPath = isolatedFfmpeg
        };
        ScanSummary cpuScan = service.Scan(root, cpuOptions, cpuLogs.Add);
        MediaFile cpuH = cpuScan.Files.Single(file => Path.GetFileName(file.Path).Equals("h.mp4", StringComparison.OrdinalIgnoreCase));
        MediaFile cpuV = cpuScan.Files.Single(file => Path.GetFileName(file.Path).Equals("v.mp4", StringComparison.OrdinalIgnoreCase));
        MediaFile cpuBad = cpuScan.Files.Single(file => Path.GetFileName(file.Path).Equals("bad.mp4", StringComparison.OrdinalIgnoreCase));
        MediaFile cpuNoVideo = cpuScan.Files.Single(file => Path.GetFileName(file.Path).Equals("no-video.mp4", StringComparison.OrdinalIgnoreCase));
        Check(cpuScan.TotalFiles == 4 && cpuH.FramesUsed == validH.FramesUsed && cpuV.FramesUsed == validV.FramesUsed
            && cpuH.Category == validH.Category && cpuV.Category == validV.Category
            && cpuBad.Review && cpuNoVideo.Review,
            "关闭 DirectML 的软件抽帧 + CPU 推理结果与 GPU 路径一致");
        Check(cpuLogs.Any(line => line.Contains("mode=single-session-batch", StringComparison.Ordinal))
            && cpuLogs.Any(line => line.Contains("batch_size=2", StringComparison.Ordinal)),
            "CPU 回退启用单会话小批合并");
        Check(StageDirectories(testRoot).SequenceEqual(stagesBefore), "CPU 回退扫描结束清理全部暂存帧目录");
        CheckNoNewLiveToolProcesses(testRoot, toolsBefore, "CPU 回退扫描");

        // 中途取消：真实 ffmpeg 子进程运行中触发取消，须回收进程并清理暂存。
        ResetDirectory(root);
        string bigSource = Path.Combine(generated, "pipe-cancel-1080p.mp4");
        var bigCreate = await RunProcessAsync(ffmpeg, new[]
        {
            "-y", "-nostdin", "-v", "error", "-f", "lavfi", "-i", "testsrc2=size=1920x1080:rate=30",
            "-t", "3", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-threads", "1", bigSource
        }, 60000).ConfigureAwait(false);
        Check(bigCreate.ExitCode == 0 && File.Exists(bigSource), "生成中途取消用 1080p 视频");
        for (int index = 0; index < 6; index++)
            File.Copy(bigSource, Path.Combine(root, $"cancel-{index}.mp4"));
        string[] rootFilesBefore = Directory.GetFiles(root).Select(path => Path.GetFileName(path) ?? string.Empty).OrderBy(name => name).ToArray();
        long[] rootSizesBefore = Directory.GetFiles(root).Select(file => new FileInfo(file).Length).ToArray();
        int cancelFlag = 0;
        int sawToolProcess = 0;
        bool armed = false;
        var watcherStop = new ManualResetEventSlim(false);
        var watcher = new Thread(() =>
        {
            while (!watcherStop.IsSet)
            {
                foreach (Process process in Process.GetProcessesByName("ffmpeg"))
                {
                    using (process)
                    {
                        try
                        {
                            string? image = process.MainModule?.FileName;
                            if (image is not null
                                && Path.GetFullPath(image).Equals(Path.GetFullPath(isolatedFfmpeg), StringComparison.OrdinalIgnoreCase))
                            {
                                sawToolProcess = 1;
                                Thread.Sleep(20);
                                Interlocked.Exchange(ref cancelFlag, 1);
                                return;
                            }
                        }
                        catch (Exception) { }
                    }
                }
                Thread.Sleep(1);
            }
        }) { IsBackground = true };
        bool cancelled = false;
        try
        {
            var cancelOptions = new SorterOptions
            {
                SortByOrientation = true, OrientationMode = 1, GroupMode = 1, Workers = 4, EnableDirectMl = false,
                OnnxModelPath = modelPath, FfprobePath = isolatedFfprobe, FfmpegPath = isolatedFfmpeg
            };
            watcher.Start();
            try
            {
                service.Scan(root, cancelOptions, logs.Add, progress =>
                {
                    if (!armed && progress.Message.Contains("扫描完成", StringComparison.Ordinal))
                    {
                        armed = true;
                    }
                }, () => Volatile.Read(ref cancelFlag) != 0);
            }
            catch (OperationCanceledException) { cancelled = true; }
            watcherStop.Set();
            watcher.Join(5000);
            if (Volatile.Read(ref sawToolProcess) == 0)
            {
                // 机器很快时首轮轮询可能错过进程；允许在取消回调里已命中，但需仍为取消结束。
                Console.WriteLine("NOTE 取消测试轮询未捕捉到 ffmpeg 进程窗口");
            }
            Check(cancelled, "扫描中途取消抛出 OperationCanceledException 且不吞成成功");
        }
        finally
        {
            watcherStop.Set();
            if (watcher.IsAlive) watcher.Join(2000);
        }
        CheckNoNewLiveToolProcesses(testRoot, toolsBefore, "中途取消");
        Check(StageDirectories(testRoot).SequenceEqual(stagesBefore), "中途取消清理暂存帧与暂存目录");
        Check(Directory.GetFiles(root).Select(path => Path.GetFileName(path) ?? string.Empty).OrderBy(name => name).SequenceEqual(rootFilesBefore)
            && Directory.GetFiles(root).Select(file => new FileInfo(file).Length).SequenceEqual(rootSizesBefore),
            "中途取消不改动源素材");

        // 预探测/推理前状态与使用结果时不一致：旧帧结果不得参与归类或写入新版本缓存。
        ResetDirectory(root);
        string mutateFile = Path.Combine(root, "mutate.mp4");
        File.Copy(bigSource, mutateFile);
        string[] mutateStagesBefore = StageDirectories(testRoot);
        bool mutateWatcherDone = false;
        Exception? mutateWatcherError = null;
        var mutateWatcher = new Thread(() =>
        {
            try
            {
                string? fresh = WaitForNewStageDirectory(testRoot, mutateStagesBefore, 8000);
                if (fresh is not null) File.SetLastWriteTimeUtc(mutateFile, File.GetLastWriteTimeUtc(mutateFile).AddMinutes(5));
                mutateWatcherDone = fresh is not null;
            }
            catch (Exception error) { mutateWatcherError = error; }
        }) { IsBackground = true };
        mutateWatcher.Start();
        var mutateOptions = new SorterOptions
        {
            SortByOrientation = true, OrientationMode = 1, GroupMode = 1, Workers = 4, EnableDirectMl = false,
            OnnxModelPath = modelPath, FfprobePath = isolatedFfprobe, FfmpegPath = isolatedFfmpeg
        };
        ScanSummary mutated = service.Scan(root, mutateOptions, logs.Add);
        mutateWatcher.Join(10000);
        Check(mutateWatcherError is null && mutateWatcherDone, "状态变化测试捕获到识别暂存窗口");
        MediaFile changed = mutated.Files.Single();
        Check(changed.Review && changed.Category == MediaOrientation.Review
            && changed.Error.Contains("source changed during identify", StringComparison.Ordinal),
            "识别期间源状态变化禁止用旧帧结果归类或缓存：" + changed.Error);
        Check(StageDirectories(testRoot).SequenceEqual(mutateStagesBefore), "源状态变化后清理暂存目录");
        CheckNoNewLiveToolProcesses(testRoot, toolsBefore, "识别期间源状态变化");

        // 取消回调抛错必须作为内部错误向上保留，不得被吞成普通解码失败/人工确认。
        ResetDirectory(root);
        string callbackFile = Path.Combine(root, "callback.mp4");
        File.Copy(bigSource, callbackFile);
        string[] callbackStagesBefore = StageDirectories(testRoot);
        int throwFlag = 0;
        var throwWatcher = new Thread(() =>
        {
            if (WaitForNewStageDirectory(testRoot, callbackStagesBefore, 8000) is not null)
                Interlocked.Exchange(ref throwFlag, 1);
        }) { IsBackground = true };
        throwWatcher.Start();
        bool callbackThrew = false;
        try
        {
            service.Scan(root, mutateOptions, logs.Add, null,
                () => Volatile.Read(ref throwFlag) != 0
                    ? throw new InvalidOperationException("回调故意抛错")
                    : false);
        }
        catch (Exception error)
        {
            callbackThrew = error.GetBaseException().Message.Contains("回调故意抛错", StringComparison.Ordinal);
        }
        throwWatcher.Join(10000);
        Check(callbackThrew, "取消回调异常向上保留为内部错误而不被吞掉");
        Check(StageDirectories(testRoot).SequenceEqual(callbackStagesBefore), "回调异常后清理暂存目录");
        CheckNoNewLiveToolProcesses(testRoot, toolsBefore, "取消回调异常");
        Console.WriteLine("PASS 原生 sorter 输入编排子项：" + _acceptanceChecks);
    }

    private static string? WaitForNewStageDirectory(string testRoot, string[] before, int timeoutMilliseconds)
    {
        string parent = Path.Combine(testRoot, "Temp", "sorter-stage");
        var known = new HashSet<string>(before, StringComparer.OrdinalIgnoreCase);
        var timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < timeoutMilliseconds)
        {
            if (Directory.Exists(parent))
            {
                foreach (string existing in StageDirectories(testRoot))
                    if (!known.Contains(existing)) return existing;
            }
            Thread.Sleep(1);
        }
        return null;
    }

    private static void TestProductionReportPath()
    {
        string exe = Environment.ProcessPath ?? throw new InvalidOperationException("无法定位当前测试进程。");
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("report-path-probe");
        start.Environment.Remove("MEDIATOOLS_TEST_ROOT");
        start.Environment.Remove("MEDIATOOLS_SORTER_STATE");
        using Process process = Process.Start(start) ?? throw new IOException("无法启动报告路径探针。");
        string output = process.StandardOutput.ReadToEnd().Trim();
        string error = process.StandardError.ReadToEnd().Trim();
        process.WaitForExit(10000);
        string expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "MediaTools", "reports", DateTimeOffset.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
        Check(process.ExitCode == 0 && string.Equals(output, expected, StringComparison.OrdinalIgnoreCase),
            "正式模式报告路径为 %AppData%/MediaTools/reports/<日期>" + (error.Length > 0 ? "：" + error : string.Empty));
    }
}
