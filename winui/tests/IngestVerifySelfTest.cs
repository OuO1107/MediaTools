#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.WinUI.Ingest;

// 只调用真实生产服务。夹具、进程交接凭证和吞吐结果均由调用者限定在本任务证据目录。
internal static class IngestVerifySelfTest
{
    private const int BufferSize = 1024 * 1024;
    private static readonly DateTimeOffset InitialClock = new(2026, 11, 29, 23, 59, 59, TimeSpan.FromHours(8));
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static int _assertions;
    private static readonly List<object> Results = new();

    private static void Check(bool condition, string message)
    {
        _assertions++;
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Ignore(IngestProgress _) { }
    private static string Hash(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    private static void WriteData(string path, int mebibytes, int seed)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize);
        var random = new Random(seed);
        byte[] block = new byte[BufferSize];
        for (int index = 0; index < mebibytes; index++)
        {
            random.NextBytes(block);
            output.Write(block);
        }
        output.Flush(true);
    }

    private static void MutateSameSize(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        long length = file.Length;
        file.Position = length / 2;
        int original = file.ReadByte();
        Check(original >= 0, "篡改夹具必须有内容");
        file.Position--;
        file.WriteByte((byte)(original ^ 0x5A));
        file.Flush(true);
        Check(file.Length == length, "篡改必须保持大小完全相同");
    }

    private static Dictionary<string, string> Baselines(string source) => Directory.GetFiles(source, "*", SearchOption.AllDirectories)
        .ToDictionary(path => Path.GetRelativePath(source, path), Hash, StringComparer.Ordinal);

    private static void CheckCopies(IngestSession session, Dictionary<string, string> expected)
    {
        Check(session.Files.Count == expected.Count, "清单必须包含全部夹具文件");
        foreach (IngestFile file in session.Files)
        {
            Check(File.Exists(file.Destination), "Start 返回前副本必须已经存在：" + file.RelativePath);
            Check(file.SourceSha256.Length == 0 || file.SourceSha256 == expected[file.RelativePath],
                "校验前源指纹应为空；已记录的完整源指纹必须匹配独立基准：" + file.RelativePath);
            Check(file.SourceSize == new FileInfo(file.Destination).Length, "正式副本长度必须等于源长度");
        }
    }

    private static void CheckCopyOnly(IngestSession session, Dictionary<string, string> expected)
    {
        CheckCopies(session, expected);
        Check(session.CopyFinished && session.AllCopied && session.CopiedCount == expected.Count, "全部拷完必须有独立计数和完成状态");
        Check(!session.AllVerified && session.VerificationState == IngestVerificationState.NotStarted, "拷完不等于校验通过");
        Check(session.Files.All(file => file.State == IngestState.Copied && file.SourceSha256.Length == 0 && file.DestinationSha256.Length == 0),
            "替代方案拷完应全部为 Copied，源与副本哈希均不能预填");
        Check(session.ManifestError.Length == 0 && session.ManifestPaths.Count > 0, "拷完返回前必须保存清单");
    }

    private static void CheckPassed(IngestSession session)
    {
        Check(session.AllVerified && session.AllCopied && session.CopyFinished, "完整校验通过才能 AllVerified");
        Check(session.VerificationState == IngestVerificationState.Passed && session.VerificationError.Length == 0, "通过状态与错误字段必须一致");
        Check(session.Files.All(file => file.State == IngestState.Verified && file.SourceSha256.Length == 64
            && file.SourceSha256 == file.DestinationSha256 && file.SourceSize == file.DestinationSize), "逐文件必须有真实副本 SHA256 与大小");
    }

    private static async Task<bool> Case(string name, Func<Task> test)
    {
        int before = _assertions;
        var watch = Stopwatch.StartNew();
        try
        {
            await test();
            Results.Add(new { name, result = "PASS", assertions = _assertions - before, seconds = watch.Elapsed.TotalSeconds });
            Console.WriteLine("PASS " + name);
            return true;
        }
        catch (Exception error)
        {
            Results.Add(new { name, result = "FAIL", assertions = _assertions - before, seconds = watch.Elapsed.TotalSeconds, error = error.ToString() });
            Console.WriteLine("FAIL " + name + "：" + error.Message);
            return false;
        }
    }

    // CopyOne 在发布并标记 Copied 后才异步释放源流；此观察点只在测试注入，不改生产时序。
    private sealed class ObservedReadStream : FileStream
    {
        private readonly Action _onDisposed;
        public ObservedReadStream(string path, Action onDisposed)
            : base(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan)
        {
            _onDisposed = onDisposed;
        }
        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            _onDisposed();
        }
    }

    private sealed class OutOfSpaceStream(string path) : FileStream(path, FileMode.CreateNew, FileAccess.Write,
        FileShare.None, 65536, FileOptions.Asynchronous)
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            await base.WriteAsync(buffer[..Math.Min(buffer.Length, 4096)], token);
            throw new IOException("写入期间磁盘空间不足", unchecked((int)0x80070070));
        }
    }

    private sealed class Fixture
    {
        public string Source { get; }
        public string Root { get; }
        public string Data { get; }
        public string Identity { get; set; } = "fixture-card-A";
        public DateTimeOffset Clock { get; set; } = InitialClock;
        public int IdentityReads { get; private set; }
        public Action<string>? ReadDisposedObserver { get; set; }
        private readonly Dictionary<string, int> _readOpenCounts = new(StringComparer.Ordinal);
        public CardIngestService Service { get; }
        public string Day => Service.GetDestination(Clock);
        public int ReadOpenCount(string path) => _readOpenCounts.GetValueOrDefault(Path.GetFullPath(path));
        public Fixture(string directory, Func<string, FileStream>? staging = null)
        {
            Source = Path.Combine(directory, "source");
            Root = Path.Combine(directory, "destination");
            Data = Path.Combine(directory, "app-data");
            Directory.CreateDirectory(Source);
            Directory.CreateDirectory(Root);
            Service = new CardIngestService(Root, () => Clock, _ =>
            {
                IdentityReads++;
                if (!Directory.Exists(Source)) throw new IOException("测试源卡已经移除");
                return Identity;
            }, path =>
            {
                string full = Path.GetFullPath(path);
                _readOpenCounts[full] = _readOpenCounts.GetValueOrDefault(full) + 1;
                return new ObservedReadStream(path, () => ReadDisposedObserver?.Invoke(full));
            }, dataDirectory: Data, createStagingStream: staging);
        }
        // 此套逐文件完整性场景明确测试XML开启、不整理；默认XML关闭另在首组严格核验。
        public Task<IngestSession> Start(Action<IngestProgress>? progress = null, CancellationToken cancellation = default,
            string? explicitDestination = null, IngestOptions? options = null) =>
            Service.StartAsync(Source, Day, progress ?? Ignore, cancellation, explicitDestination, options ?? new(true, false));
    }

    private static async Task<int> ServiceTests(string directory, string? caseName = null)
    {
        Task<bool> RunCase(string name, Func<Task> test) => caseName is null || name.Contains(caseName, StringComparison.Ordinal)
            ? Case(name, test) : Task.FromResult(true);
        bool ok = true;
        ok &= await RunCase("先完整拷贝且无目标读回，显式核验才通过", async () =>
        {
            var defaults = new Fixture(Path.Combine(directory, "xml-default"));
            File.WriteAllText(Path.Combine(defaults.Source, "video.bin"), "默认保留素材");
            File.WriteAllText(Path.Combine(defaults.Source, "side.XML"), "默认跳过边车");
            var defaultBaseline = Baselines(defaults.Source);
            IngestSession defaultCopy = await defaults.Start(options: new IngestOptions());
            Check(!defaultCopy.Options.CopyXml && defaultCopy.Options.CopyAndSort && defaultCopy.SkippedXml == 1,
                "当前默认XML关闭、拷贝并整理开启，XML跳过数必须准确");
            CheckCopyOnly(defaultCopy, defaultBaseline.Where(pair => !Path.GetExtension(pair.Key).Equals(".xml", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(pair => pair.Key, pair => pair.Value));
            Check(!Directory.GetFiles(defaults.Root, "*", SearchOption.AllDirectories)
                .Any(path => Path.GetExtension(path).Equals(".xml", StringComparison.OrdinalIgnoreCase))
                && Baselines(defaults.Source).OrderBy(pair => pair.Key).SequenceEqual(defaultBaseline.OrderBy(pair => pair.Key)),
                "默认跳过XML不发布副本、不删除或改写源卡");
            var f = new Fixture(Path.Combine(directory, "copy-first"));
            WriteData(Path.Combine(f.Source, "视频.MP4"), 3, 11);
            File.WriteAllText(Path.Combine(f.Source, "边车.XML"), "边车与视频一起收");
            File.WriteAllText(Path.Combine(f.Source, ".hidden"), "隐藏文件也收");
            File.WriteAllBytes(Path.Combine(f.Source, "zero.bin"), Array.Empty<byte>());
            var baseline = Baselines(f.Source);
            var progress = new List<IngestProgress>();
            // strace 以标记文件的 openat 为边界，排除夹具哈希与显式校验，不依赖可合并的 inotify 事件。
            File.WriteAllText(Path.Combine(directory, "copy-reads.begin"), string.Empty);
            IngestSession session = await f.Start(progress.Add);
            File.WriteAllText(Path.Combine(directory, "copy-reads.end"), string.Empty);
            Check(session.Files.All(file => f.ReadOpenCount(file.Source) == 1 && f.ReadOpenCount(file.Destination) == 0),
                "拷贝段每个源文件经注入计数只打开一次，且不打开副本读回");
            var copyOpenCounts = session.Files.ToDictionary(file => file.RelativePath,
                file => new { source = f.ReadOpenCount(file.Source), destination = f.ReadOpenCount(file.Destination) });
            CheckCopyOnly(session, baseline);
            Check(progress.All(p => !p.Phase.Contains("校验", StringComparison.Ordinal)), "Start 不能报告副本核验阶段");
            Check(progress.Any(p => p.BytesCopied > 0 && p.TotalBytes >= p.BytesCopied), "生产拷贝必须有真实字节进度");
            Check(progress.All(p => p.BytesCopied >= 0 && p.TotalBytes >= p.BytesCopied), "字节进度范围必须有效");
            var legacy = new IngestProgress(1, 2, "a", "拷贝", f.Day);
            Check(legacy.BytesCopied == 0 && legacy.TotalBytes == 0, "五属性旧调用必须保留可选字节参数");
            await f.Service.VerifyAsync(session, Ignore, CancellationToken.None);
            Check(session.Files.All(file => f.ReadOpenCount(file.Source) == 2 && f.ReadOpenCount(file.Destination) == 1),
                "显式校验准确重开每个源与副本各一次");
            var verifyOpenCounts = session.Files.ToDictionary(file => file.RelativePath,
                file => new { source = f.ReadOpenCount(file.Source), destination = f.ReadOpenCount(file.Destination) });
            CheckPassed(session);
            Check(Baselines(f.Source).OrderBy(p => p.Key).SequenceEqual(baseline.OrderBy(p => p.Key)), "所有源文件哈希保持不变");
            File.WriteAllText(Path.Combine(directory, "copy-open-counts.json"),
                JsonSerializer.Serialize(new { copyOpenCounts, verifyOpenCounts }, JsonOptions));
        });
        ok &= await RunCase("复制中取消，清理临时文件，逐项补拷后仍需显式核验", async () =>
        {
            var f = new Fixture(Path.Combine(directory, "copy-cancel"));
            WriteData(Path.Combine(f.Source, "one.bin"), 6, 21);
            WriteData(Path.Combine(f.Source, "two.bin"), 2, 22);
            var baseline = Baselines(f.Source);
            using var cancellation = new CancellationTokenSource();
            bool actualBytes = false;
            IngestSession session = await f.Start(p =>
            {
                if (p.Phase == "拷贝" && p.BytesCopied > 0) { actualBytes = true; cancellation.Cancel(); }
            }, cancellation.Token);
            Check(actualBytes, "必须在实际传输字节后触发取消，而不是开拷之前取消");
            Check(session.Cancelled && !session.AllCopied && !session.AllVerified, "复制取消不能报全量完成");
            Check(session.Files.Any(file => file.State == IngestState.Cancelled), "取消项必须明确标记");
            Check(session.Files.Where(file => file.State == IngestState.Cancelled).All(file => !File.Exists(file.Destination)), "取消项不能发布部分正式副本");
            Check(!Directory.GetFiles(f.Root, "*.tmp", SearchOption.AllDirectories).Any(), "取消应清理本批暂存文件");
            Check(session.ManifestPaths.Count > 0 && session.ManifestError.Length == 0, "取消也必须保存清单");
            foreach (IngestFile file in session.Files.Where(file => file.CanRetry).ToArray())
                await f.Service.RetryAsync(session, file, Ignore, CancellationToken.None);
            CheckCopyOnly(session, baseline);
            await f.Service.VerifyAsync(session, Ignore, CancellationToken.None);
            CheckPassed(session);
        });
        ok &= await RunCase("最后文件发布后的取消仍可续验并通过", async () =>
        {
            var f = new Fixture(Path.Combine(directory, "last-publish-cancel"));
            WriteData(Path.Combine(f.Source, "last.bin"), 1, 24);
            using var cancellation = new CancellationTokenSource();
            bool publishedAtCancellation = false;
            int identityReadsAtCancellation = 0;
            // 源流离开 CopyOne 的 await using 作用域时，File.Move 和 State=Copied 均已执行。
            f.ReadDisposedObserver = path =>
            {
                if (path != Path.Combine(f.Source, "last.bin")) return;
                publishedAtCancellation = File.Exists(Path.Combine(f.Day, "last.bin"));
                identityReadsAtCancellation = f.IdentityReads;
                cancellation.Cancel();
            };
            IngestSession session = await f.Start(cancellation: cancellation.Token);
            f.ReadDisposedObserver = null;
            Check(publishedAtCancellation && cancellation.IsCancellationRequested && session.Cancelled,
                "必须在源读流释放时、正式副本已发布后触发取消，由 Start 尾部观察取消");
            Check(session.Files.Single().State == IngestState.Copied && File.Exists(session.Files.Single().Destination),
                "末文件必须真实发布并保留 Copied，不能用取消未发布的场景冒充");
            Check(session.CopyFinished && session.AllCopied && session.CanContinueVerification,
                "最后正式文件发布后取消必须仍记录 CopyFinished/AllCopied，并保留继续入口");
            string copiedManifest = session.ManifestPaths.Single();
            IngestSession copiedReload = await f.Service.LoadManifestAsync(copiedManifest);
            Check(copiedReload.Cancelled && copiedReload.AllCopied && copiedReload.CanContinueVerification,
                "取消后尚未校验的清单重开必须保留已拷完事实和继续入口");
            await f.Service.VerifyAsync(copiedReload, Ignore, CancellationToken.None);
            CheckPassed(copiedReload);

            await f.Service.VerifyAsync(session, Ignore, CancellationToken.None);
            CheckPassed(session);
            Check(session.Cancelled, "历史取消标志保留，但不能阻断最终通过");
            string manifest = session.ManifestPaths.Single();
            var manifestNode = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifest))!.AsObject();
            manifestNode["CopyFinished"] = false;
            manifestNode["VerificationState"] = "Incomplete";
            manifestNode["VerificationError"] = "模拟逐项已验但批次终态未落盘";
            File.WriteAllText(manifest, manifestNode.ToJsonString(JsonOptions));
            IngestSession resumed = await f.Service.LoadManifestAsync(manifest);
            bool continueAvailable = resumed.CanContinueVerification;
            await f.Service.VerifyAsync(resumed, Ignore, CancellationToken.None);
            Check(continueAvailable, "全项已验但终态未落盘时页面继续入口必须保留");
            CheckPassed(resumed);
            File.WriteAllText(Path.Combine(directory, "last-publish-cancel.json"), JsonSerializer.Serialize(new {
                cancellationRequested = cancellation.IsCancellationRequested, publishedAtCancellation, identityReadsAtCancellation,
                session.Cancelled, session.CopyFinished, session.AllCopied, session.AllVerified,
                copiedReloadPassed = copiedReload.AllVerified, continueAvailable, legacyReloadPassed = resumed.AllVerified
            }, JsonOptions));
        });
        ok &= await RunCase("核验中取消保留完整副本，继续核验不再拷贝", async () =>
        {
            var f = new Fixture(Path.Combine(directory, "verify-cancel"));
            WriteData(Path.Combine(f.Source, "one.bin"), 6, 31);
            WriteData(Path.Combine(f.Source, "two.bin"), 2, 32);
            IngestSession session = await f.Start();
            var destinations = session.Files.ToDictionary(file => file.Destination, file => (Hash(file.Destination), File.GetLastWriteTimeUtc(file.Destination)));
            using var cancellation = new CancellationTokenSource();
            bool running = false;
            await f.Service.VerifyAsync(session, p =>
            {
                if (p.BytesCopied > 0)
                {
                    running = session.VerificationState == IngestVerificationState.Running;
                    cancellation.Cancel();
                }
            }, cancellation.Token);
            Check(running, "必须在 Running 状态实际读到副本字节后取消");
            Check(session.VerificationState == IngestVerificationState.Incomplete && !session.AllVerified && session.VerificationError.Length > 0,
                "核验取消应为未完成，不能冒充通过或仅留空结论");
            Check(session.AllCopied && session.Files.All(file => file.State is IngestState.Copied or IngestState.Verified), "取消核验不撤销拷贝，不遗留运行中状态");
            Check(destinations.All(pair => Hash(pair.Key) == pair.Value.Item1 && File.GetLastWriteTimeUtc(pair.Key) == pair.Value.Item2), "取消核验不得改写任何副本");
            Directory.Move(f.Source, f.Source + "-removed");
            int reads = f.IdentityReads;
            await f.Service.VerifyAsync(session, Ignore, CancellationToken.None);
            Check(session.AllCopied && !session.AllVerified && session.VerificationState == IngestVerificationState.Incomplete,
                "替代方案拔卡后只能报校验未完成，已完整拷贝状态不得撤销");
            Check(f.IdentityReads > reads && session.Files.All(file => file.State is IngestState.Copied or IngestState.Verified),
                "替代方案必须检查原卡；缺卡不能误标副本为坏文件");
            Directory.Move(f.Source + "-removed", f.Source);
            await f.Service.VerifyAsync(session, Ignore, CancellationToken.None);
            CheckPassed(session);
            Check(destinations.All(pair => Hash(pair.Key) == pair.Value.Item1 && File.GetLastWriteTimeUtc(pair.Key) == pair.Value.Item2),
                "拔卡、插回再核验全程不应重拷或改写副本");
        });
        ok &= await RunCase("同尺寸篡改持续检测其他文件，逐项隔离重拷再验", async () =>
        {
            var f = new Fixture(Path.Combine(directory, "corrupt-retry"));
            for (int index = 0; index < 3; index++) WriteData(Path.Combine(f.Source, index + ".bin"), 2, 40 + index);
            IngestSession session = await f.Start();
            IngestFile first = session.Files[0], second = session.Files[1], untouched = session.Files[2];
            MutateSameSize(first.Destination); MutateSameSize(second.Destination);
            string badFirst = Hash(first.Destination), badSecond = Hash(second.Destination), good = Hash(untouched.Destination);
            await f.Service.VerifyAsync(session, Ignore, CancellationToken.None);
            Check(session.VerificationState == IngestVerificationState.Failed && !session.AllVerified, "有坏文件必须全局失败");
            Check(first.State == IngestState.Corrupt && second.State == IngestState.Corrupt && untouched.State == IngestState.Verified,
                "遇到首个同尺寸坏副本后仍应继续检查其他文件");
            Check(first.SourceSize == first.DestinationSize && first.SourceSha256 != first.DestinationSha256, "同尺寸损坏必须由真实 SHA256 检出");
            int sourceOpensBeforeRetry = f.ReadOpenCount(first.Source);
            int badCopyOpensBeforeRetry = f.ReadOpenCount(first.Destination);
            File.WriteAllText(Path.Combine(directory, "retry-reads.begin"), string.Empty);
            await f.Service.RetryAsync(session, first, p => Check(!p.Phase.Contains("校验", StringComparison.Ordinal), "Retry 不得自动核验"), CancellationToken.None);
            File.WriteAllText(Path.Combine(directory, "retry-reads.end"), string.Empty);
            File.WriteAllText(Path.Combine(directory, "retry-open-counts.json"), JsonSerializer.Serialize(new {
                first.Source, first.Destination, first.CorruptBackup,
                sourceOpens = f.ReadOpenCount(first.Source) - sourceOpensBeforeRetry,
                destinationOpens = f.ReadOpenCount(first.Destination) - badCopyOpensBeforeRetry,
                backupOpens = f.ReadOpenCount(first.CorruptBackup)
            }, JsonOptions));
            Check(first.State == IngestState.Copied && first.DestinationSha256.Length == 0 && !session.AllVerified, "单项重拷结束只能是待验副本");
            Check(f.ReadOpenCount(first.Source) == sourceOpensBeforeRetry + 1
                && f.ReadOpenCount(first.Destination) == badCopyOpensBeforeRetry
                && f.ReadOpenCount(first.CorruptBackup) == 0,
                "坏项补拷仅开源文件一次，不经普通读流重复打开副本或备份，另用独占移动句柄复核旧摘要");
            Check(first.CorruptBackup.Length > 0 && File.Exists(first.CorruptBackup) && Hash(first.CorruptBackup) == badFirst, "原坏副本应真实隔离保留");
            Check(Hash(second.Destination) == badSecond && second.State == IngestState.Corrupt && Hash(untouched.Destination) == good, "单项重拷不能动其他文件");
            await f.Service.VerifyAsync(session, Ignore, CancellationToken.None);
            Check(first.State == IngestState.Verified && second.State == IngestState.Corrupt && !session.AllVerified, "只修一项不能把另一坏项伪报通过");
            await f.Service.RetryAsync(session, second, Ignore, CancellationToken.None);
            Check(second.State == IngestState.Copied && second.DestinationSha256.Length == 0, "第二项重拷也不能自动核验");
            Check(second.CorruptBackup.Length > 0 && Hash(second.CorruptBackup) == badSecond, "第二项旧坏副本应保留");
            await f.Service.VerifyAsync(session, Ignore, CancellationToken.None);
            CheckPassed(session);
        });
        ok &= await RunCase("替代方案拔卡或换卡只报未完成，原卡插回可全量核验", async () =>
        {
            var f = new Fixture(Path.Combine(directory, "removed-card"));
            WriteData(Path.Combine(f.Source, "video.bin"), 2, 51);
            Directory.CreateDirectory(Path.Combine(f.Source, "DCIM"));
            File.WriteAllText(Path.Combine(f.Source, "DCIM", "边车.XML"), "保留嵌套相对路径");
            var baseline = Baselines(f.Source);
            IngestSession session = await f.Start();
            CheckCopyOnly(session, baseline);
            Directory.Move(f.Source, f.Source + "-removed");
            int reads = f.IdentityReads;
            await f.Service.VerifyAsync(session, Ignore, CancellationToken.None);
            Check(session.AllCopied && !session.AllVerified && session.VerificationState == IngestVerificationState.Incomplete,
                "缺少原卡不能核验通过，也不能撤销已拷贝状态");
            Check(f.IdentityReads > reads && !Directory.Exists(f.Source) && !session.Files.Any(file => file.State == IngestState.Corrupt),
                "缺卡只能记未完成，不能冤枉副本损坏");
            Directory.Move(f.Source + "-removed", f.Source);
            f.Identity = "fixture-card-B";
            await f.Service.VerifyAsync(session, Ignore, CancellationToken.None);
            Check(session.VerificationState == IngestVerificationState.Incomplete && session.AllCopied
                && !session.AllVerified && !session.Files.Any(file => file.State == IngestState.Corrupt), "同盘符换卡也不能继续核验原批");
            f.Identity = "fixture-card-A";
            await f.Service.VerifyAsync(session, Ignore, CancellationToken.None);
            CheckPassed(session);
            Check(session.Files.All(file => file.SourceSha256 == baseline[file.RelativePath]), "最终源指纹必须匹配独立基准而非伪造占位");
            Check(session.Files.Any(file => file.RelativePath == Path.Combine("DCIM", "边车.XML")), "递归边车文件必须保留相对目录");
        });
        ok &= await RunCase("普通冲突绝不覆盖，重拷只处理选中项", async () =>
        {
            var f = new Fixture(Path.Combine(directory, "conflict"));
            WriteData(Path.Combine(f.Source, "one.bin"), 1, 61);
            WriteData(Path.Combine(f.Source, "two.bin"), 1, 62);
            IngestSession original = await f.Start();
            string oldManifest = Hash(original.ManifestPaths.Single());
            var destinationHashes = original.Files.ToDictionary(file => file.Destination, file => Hash(file.Destination));
            IngestSession conflict = await f.Start();
            Check(conflict.Files.All(file => file.State == IngestState.Conflict) && !conflict.AllCopied && !conflict.AllVerified, "既有同路径应全部报冲突");
            Check(Hash(original.ManifestPaths.Single()) == oldManifest, "第二批不得覆盖第一批清单");
            Check(!original.ManifestPaths.Intersect(conflict.ManifestPaths).Any(), "不同会话必须使用不同清单路径");
            IngestFile selected = conflict.Files[0], other = conflict.Files[1];
            await f.Service.RetryAsync(conflict, selected, Ignore, CancellationToken.None);
            Check(selected.State == IngestState.Conflict && destinationHashes.All(pair => Hash(pair.Key) == pair.Value), "普通冲突 Retry 也不能覆盖");
            File.Delete(selected.Destination);
            await f.Service.RetryAsync(conflict, selected, Ignore, CancellationToken.None);
            Check(selected.State == IngestState.Copied && selected.DestinationSha256.Length == 0 && other.State == IngestState.Conflict, "人工清理后只重拷选定项且不自动核验");
            bool rejected = false;
            try { await f.Service.RetryAsync(conflict, new IngestFile { State = IngestState.Failed }, Ignore, CancellationToken.None); }
            catch (InvalidOperationException) { rejected = true; }
            Check(rejected, "必须拒绝不属于本批的重拷对象");
        });
        ok &= await RunCase("坏副本位置被外来文件占用时拒绝隔离覆盖", async () =>
        {
            var f = new Fixture(Path.Combine(directory, "foreign-after-corrupt"));
            WriteData(Path.Combine(f.Source, "one.bin"), 1, 71);
            IngestSession session = await f.Start();
            IngestFile file = session.Files.Single();
            MutateSameSize(file.Destination);
            await f.Service.VerifyAsync(session, Ignore, CancellationToken.None);
            Check(file.State == IngestState.Corrupt, "先建立真实损坏结论");
            File.Move(file.Destination, file.Destination + ".old-corrupt");
            WriteData(file.Destination, 1, 72);
            string foreign = Hash(file.Destination);
            await f.Service.RetryAsync(session, file, Ignore, CancellationToken.None);
            Check(file.State == IngestState.Conflict, "元数据身份不匹配的外来目标必须拒绝隔离并保留为冲突");
            Check(File.Exists(file.Destination) && Hash(file.Destination) == foreign, "不得把外来文件隔离或覆盖");
        });
        ok &= await RunCase("旧版清单拒绝覆盖，有身份的原批次复验并安全补拷", async () =>
        {
            var f = new Fixture(Path.Combine(directory, "legacy-corrupt-metadata"));
            WriteData(Path.Combine(f.Source, "old.bin"), 2, 730);
            IngestSession session = await f.Start();
            IngestFile file = session.Files.Single();
            MutateSameSize(file.Destination);
            await f.Service.VerifyAsync(session, Ignore, CancellationToken.None);
            Check(file.State == IngestState.Corrupt, "迁移夹具必须来自真实坏副本清单");
            string badHash = Hash(file.Destination);
            string currentManifest = session.ManifestPaths.Single();
            var legacy = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(currentManifest))!.AsObject();
            // 旧版3清单位于实际素材目录；不能只删新版4字段却冒充旧版迁移夹具。
            legacy["Version"] = 3;
            string manifest = Path.Combine(f.Day, "旧坏项-v3.json");
            foreach (var entry in legacy["Files"]!.AsArray())
            {
                var item = entry!.AsObject();
                item.Remove("DestinationCreationTimeUtcTicks");
                item.Remove("DestinationLastWriteTimeUtcTicks");
                item.Remove("DestinationAttributes");
            }
            File.WriteAllText(manifest, legacy.ToJsonString(JsonOptions));
            int beforeLoad = f.ReadOpenCount(file.Source) + f.ReadOpenCount(file.Destination);
            IngestSession loaded = await f.Service.LoadManifestAsync(manifest);
            IngestFile oldFile = loaded.Files.Single();
            Check(loaded.ReadOnly && loaded.LocationError.Contains("仅供查阅") && !loaded.AllVerified,
                "没有稳定身份的旧账本只读打开，不授权补拷");
            Check(f.ReadOpenCount(file.Source) + f.ReadOpenCount(file.Destination) == beforeLoad, "导入迁移不得偷偷打开原卡或坏副本");
            bool blocked = false;
            try { await f.Service.RetryAsync(loaded, oldFile, Ignore, CancellationToken.None); }
            catch (IOException) { blocked = true; }
            Check(blocked && Hash(oldFile.Destination) == badHash && !File.Exists(oldFile.CorruptBackup), "禁止动用旧账本覆盖副本");
            var owned = await f.Service.LoadManifestAsync(currentManifest);
            var current = owned.Files.Single();
            await f.Service.VerifyAsync(owned, Ignore, CancellationToken.None);
            Check(current.State == IngestState.Corrupt && current.DestinationCreationTimeUtcTicks > 0
                && current.DestinationLastWriteTimeUtcTicks > 0 && current.DestinationAttributes != 0, "新版明确核验真实坏项并保存元数据");
            int sourceBeforeRetry = f.ReadOpenCount(current.Source), copyBeforeRetry = f.ReadOpenCount(current.Destination);
            await f.Service.RetryAsync(owned, current, Ignore, CancellationToken.None);
            Check(current.State == IngestState.Copied && f.ReadOpenCount(current.Source) == sourceBeforeRetry + 1
                && f.ReadOpenCount(current.Destination) == copyBeforeRetry && f.ReadOpenCount(current.CorruptBackup) == 0,
                "补拷仅读一次源件，不读回新副本或备份，原有坏件由移动句柄复核摘要");
            Check(Hash(current.CorruptBackup) == badHash, "原有坏件必须原样隔离保留");
            await f.Service.VerifyAsync(owned, Ignore, CancellationToken.None);
            CheckPassed(owned);
            // 迁移不得抢在已有的 Passed 一致性拒绝前，替伪造通过清单洗白。
            legacy["VerificationState"] = "Passed";
            File.WriteAllText(manifest, legacy.ToJsonString(JsonOptions));
            bool rejected = false;
            try { await f.Service.LoadManifestAsync(manifest); }
            catch (IOException) { rejected = true; }
            Check(rejected, "伪造 Passed 与逐项 Corrupt 矛盾时仍须先拒绝，不能被迁移放过");
        });
        ok &= await RunCase("源卷身份不一致拒绝补拷，插回原卡才可继续", async () =>
        {
            var f = new Fixture(Path.Combine(directory, "wrong-card"));
            WriteData(Path.Combine(f.Source, "one.bin"), 2, 81);
            using var cancel = new CancellationTokenSource();
            IngestSession session = await f.Start(p => { if (p.BytesCopied > 0) cancel.Cancel(); }, cancel.Token);
            IngestFile file = session.Files.Single();
            Check(file.State == IngestState.Cancelled, "先建立可补拷的真实取消项");
            f.Identity = "fixture-card-B";
            await f.Service.RetryAsync(session, file, Ignore, CancellationToken.None);
            Check(session.SourceChanged && file.State == IngestState.Failed && !File.Exists(file.Destination) && !session.AllVerified, "错卡不能续原批次或发布副本");
            Check(session.SourceVolumeIdentity == "fixture-card-A", "拒绝错卡不能替换原卷身份");
            f.Identity = "fixture-card-A";
            await f.Service.RetryAsync(session, file, Ignore, CancellationToken.None);
            Check(file.State == IngestState.Copied && !session.SourceChanged, "原卡回来后只完成重拷");
            await f.Service.VerifyAsync(session, Ignore, CancellationToken.None);
            CheckPassed(session);
        });
        ok &= await RunCase("跨日自动目的地与显式目的地回归", async () =>
        {
            var f = new Fixture(Path.Combine(directory, "destinations"));
            Directory.CreateDirectory(Path.Combine(f.Source, "DCIM"));
            File.WriteAllText(Path.Combine(f.Source, "DCIM", "one.bin"), "first");
            File.WriteAllText(Path.Combine(f.Source, "two.bin"), "second");
            string previousDay = f.Day;
            Check(previousDay == Path.Combine(f.Root, "2611", "261129"), "自动日期夹为 yyMM/yyMMdd");
            IngestSession rollover = await f.Start(p => { if (p.Phase == "拷贝" && p.Index == 1) f.Clock = InitialClock.AddDays(1); });
            Check(rollover.AllCopied && rollover.Directories.Count == 2 && rollover.ManifestPaths.Count == 1
                && Path.GetDirectoryName(rollover.ManifestPaths.Single()) == Path.Combine(f.Data, "Ingest"),
                "批内跨日保留两个素材落点，收卡记录只在应用域保存一份");
            using (JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(rollover.ManifestPaths.Single())))
                Check(manifest.RootElement.GetProperty("DateDirectories").EnumerateArray().Select(path => path.GetString()).Order()
                    .SequenceEqual(rollover.Directories.Order()), "应用域记录完整保留跨日两个实际目的地");
            Check(!Directory.GetFiles(f.Root, "收卡记录-*.json", SearchOption.AllDirectories).Any(), "任一跨日素材目录都不得落收卡记录");
            Check(rollover.Files[0].Destination.StartsWith(previousDay + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && rollover.Files[1].Destination.StartsWith(f.Day + Path.DirectorySeparatorChar, StringComparison.Ordinal), "逐项采用实际开拷日期落点");
            string[] paths = rollover.ManifestPaths.ToArray();
            await f.Service.VerifyAsync(rollover, Ignore, CancellationToken.None);
            CheckPassed(rollover);
            Check(paths.Order().SequenceEqual(rollover.ManifestPaths.Order()), "同会话更新应沿用自己的清单路径");
            IngestSession stale = await f.Service.StartAsync(f.Source, previousDay, Ignore, CancellationToken.None);
            Check(stale.Files.Count == 0 && stale.Error.Contains("日期已变化", StringComparison.Ordinal), "跨日旧预览必须拒绝开拷");
            string custom = Path.Combine(directory, "explicit-target");
            IngestSession explicitSession = await f.Start(p => { if (p.Phase == "拷贝") f.Clock = f.Clock.AddDays(1); }, explicitDestination: custom);
            Check(explicitSession.AllCopied && explicitSession.Directories.SequenceEqual(new[] { custom }), "显式目的地跨日不改位置");
            Check(explicitSession.Files.All(file => file.Destination.StartsWith(custom + Path.DirectorySeparatorChar, StringComparison.Ordinal)), "显式目的地必须保留相对目录");
            await f.Service.VerifyAsync(explicitSession, Ignore, CancellationToken.None);
            CheckPassed(explicitSession);
            IngestSession loaded = await f.Service.LoadManifestAsync(explicitSession.ManifestPaths.Single());
            Check(loaded.ExplicitDestination == custom && loaded.AllVerified, "显式目的地必须可从清单恢复");
        });
        ok &= await RunCase("流水线覆盖零字节、块边界与尾块，源文件只打开一遍", async () =>
        {
            var f = new Fixture(Path.Combine(directory, "pipeline-boundaries"));
            int[] lengths = { 0, 1, BufferSize - 1, BufferSize, BufferSize + 1, 3 * BufferSize + 17, 8 * BufferSize + 39 };
            for (int index = 0; index < lengths.Length; index++)
            {
                byte[] data = new byte[lengths[index]];
                new Random(1129 + index).NextBytes(data);
                File.WriteAllBytes(Path.Combine(f.Source, index + ".bin"), data);
            }
            var baseline = Baselines(f.Source);
            IngestSession session = await f.Start();
            CheckCopyOnly(session, baseline);
            Check(session.Files.Count == lengths.Length
                && session.Files.All(file => f.ReadOpenCount(file.Source) == 1 && f.ReadOpenCount(file.Destination) == 0),
                "注入式打开计数证明拷贝段每个源只打开一次且不读副本");
            var copyOpenCounts = session.Files.ToDictionary(file => file.RelativePath,
                file => new { source = f.ReadOpenCount(file.Source), destination = f.ReadOpenCount(file.Destination) });
            foreach (IngestFile file in session.Files)
                Check(Hash(file.Destination) == baseline[file.RelativePath], "每个块边界与尾块的实际输出必须完整一致");
            _ = Baselines(f.Source);
            await f.Service.VerifyAsync(session, Ignore, CancellationToken.None);
            CheckPassed(session);
            Check(session.Files.All(file => f.ReadOpenCount(file.Source) == 2 && f.ReadOpenCount(file.Destination) == 1),
                "注入式打开计数证明校验段重新打开原卡与副本各一次");
            var verifyOpenCounts = session.Files.ToDictionary(file => file.RelativePath,
                file => new { source = f.ReadOpenCount(file.Source), destination = f.ReadOpenCount(file.Destination) });
            Check(session.Files.All(file => file.SourceSha256 == baseline[file.RelativePath]), "尾块与边界源 SHA 必须匹配独立基准");
            File.WriteAllText(Path.Combine(directory, "source-open-counts.json"),
                JsonSerializer.Serialize(new { copyOpenCounts, verifyOpenCounts }, JsonOptions));
        });
        ok &= await RunCase("多块后取消及进度回调异常均排空 IO，清理暂存后可补拷", async () =>
        {
            foreach (bool callbackFailure in new[] { false, true })
            {
                var f = new Fixture(Path.Combine(directory, callbackFailure ? "pipeline-callback-failure" : "pipeline-late-cancel"));
                WriteData(Path.Combine(f.Source, "payload.bin"), 9, 1129);
                var baseline = Baselines(f.Source);
                using var cancellation = new CancellationTokenSource();
                bool triggered = false;
                IngestSession session = await f.Start(p =>
                {
                    if (p.BytesCopied < 3 * BufferSize) return;
                    triggered = true;
                    if (callbackFailure) throw new IOException("夹具进度回调故障");
                    cancellation.Cancel();
                }, cancellation.Token);
                IngestFile file = session.Files.Single();
                Check(triggered && !session.AllCopied && !session.AllVerified, "必须在多块已过手后失败，不能假报完成");
                Check(file.State == (callbackFailure ? IngestState.Failed : IngestState.Cancelled), "两类中断必须保留正确逐项状态");
                Check(!File.Exists(file.Destination) && !Directory.GetFiles(f.Root, "*.tmp", SearchOption.AllDirectories).Any(),
                    "在途读写必须排空，不能留下正式半文件或暂存文件");
                Check(Hash(file.Source) == baseline[file.RelativePath], "失败和取消不能改变源数据");
                await f.Service.RetryAsync(session, file, Ignore, CancellationToken.None);
                CheckCopyOnly(session, baseline);
                await f.Service.VerifyAsync(session, Ignore, CancellationToken.None);
                CheckPassed(session);
            }
        });
        ok &= await RunCase("排队期间取消校验保留副本，再次校验可以完成", async () =>
        {
            var f = new Fixture(Path.Combine(directory, "queued-verify-cancel"));
            WriteData(Path.Combine(f.Source, "one.bin"), 1, 1230);
            IngestSession session = await f.Start();
            using var cancellation = new CancellationTokenSource();
            await session.OperationGate.WaitAsync();
            Task verification;
            try
            {
                verification = f.Service.VerifyAsync(session, Ignore, cancellation.Token);
                cancellation.Cancel();
            }
            finally { session.OperationGate.Release(); }
            await verification;
            Check(session.AllCopied && !session.AllVerified && session.VerificationState == IngestVerificationState.Incomplete,
                "排队时取消不能丢失副本或报通过");
            await f.Service.VerifyAsync(session, Ignore, CancellationToken.None);
            CheckPassed(session);
        });
        ok &= await RunCase("原卡文件缺失或大小变化只报未完成，不把完整副本标坏", async () =>
        {
            var f = new Fixture(Path.Combine(directory, "source-file-unavailable"));
            WriteData(Path.Combine(f.Source, "one.bin"), 1, 1231);
            IngestSession session = await f.Start();
            IngestFile file = session.Files.Single();
            string copiedHash = Hash(file.Destination);
            File.Move(file.Source, file.Source + ".held");
            await f.Service.VerifyAsync(session, Ignore, CancellationToken.None);
            Check(session.AllCopied && session.VerificationState == IngestVerificationState.Incomplete && file.State == IngestState.Copied,
                "同一张卡缺文件不能误判为副本损坏或撤销拷贝");
            File.Move(file.Source + ".held", file.Source);
            using (var append = new FileStream(file.Source, FileMode.Append, FileAccess.Write)) append.WriteByte(1);
            await f.Service.VerifyAsync(session, Ignore, CancellationToken.None);
            Check(session.AllCopied && !session.AllVerified && file.State == IngestState.Copied
                && session.VerificationState == IngestVerificationState.Incomplete, "源文件大小变化必须拒绝宣称核验通过");
            using (var restore = new FileStream(file.Source, FileMode.Open, FileAccess.Write)) restore.SetLength(file.SourceSize);
            await f.Service.VerifyAsync(session, Ignore, CancellationToken.None);
            CheckPassed(session);
            Check(Hash(file.Destination) == copiedHash, "源卡故障与恢复全程不能改写副本");
        });
        ok &= await RunCase("在副本哈希阶段取消同样保留副本并可续验", async () =>
        {
            var f = new Fixture(Path.Combine(directory, "destination-verify-cancel"));
            WriteData(Path.Combine(f.Source, "one.bin"), 3, 1232);
            IngestSession session = await f.Start();
            string copiedHash = Hash(session.Files.Single().Destination);
            using var cancellation = new CancellationTokenSource();
            bool reachedDestination = false;
            await f.Service.VerifyAsync(session, p =>
            {
                if (p.Phase.Contains("副本", StringComparison.Ordinal) && p.BytesCopied > session.Files.Single().SourceSize)
                {
                    reachedDestination = true;
                    cancellation.Cancel();
                }
            }, cancellation.Token);
            Check(reachedDestination && session.AllCopied && !session.AllVerified
                && session.VerificationState == IngestVerificationState.Incomplete, "副本读到真实字节后取消必须为未完成");
            Check(session.Files.Single().State == IngestState.Copied && Hash(session.Files.Single().Destination) == copiedHash,
                "取消不能标坏或更改完整副本");
            await f.Service.VerifyAsync(session, Ignore, CancellationToken.None);
            CheckPassed(session);
        });
        ok &= await RunCase("双读进度单调，校验可被写者抢占", async () =>
        {
            var f = new Fixture(Path.Combine(directory, "verification-progress-throttle"));
            WriteData(Path.Combine(f.Source, "one.bin"), 4, 1233);
            IngestSession session = await f.Start();
            var progress = new List<IngestProgress>();
            var marks = new List<(IngestProgress Progress, long Timestamp)>();
            var watch = Stopwatch.StartNew();
            await f.Service.VerifyAsync(session, p =>
            {
                progress.Add(p);
                marks.Add((p, Stopwatch.GetTimestamp()));
            }, CancellationToken.None);
            watch.Stop();
            CheckPassed(session);
            Check(progress.Any(p => p.Phase.Contains("原卡", StringComparison.Ordinal))
                && progress.Any(p => p.Phase.Contains("副本", StringComparison.Ordinal)), "必须分别读取原卡和副本");
            Check(progress.All(p => p.TotalBytes == 8L * BufferSize && p.BytesCopied >= 0 && p.BytesCopied <= p.TotalBytes),
                "单文件校验进度分母必须包含原卡与副本两遍完整读取");
            Check(progress.Zip(progress.Skip(1), (a, b) => b.BytesCopied >= a.BytesCopied).All(value => value),
                "由原卡转副本时校验进度不能倒退一半");
            Check(progress.Last().BytesCopied == progress.Last().TotalBytes, "双读全部完成后进度必须到终点");
            var paced = marks.Where(mark => mark.Progress.BytesCopied > 0
                && (!mark.Progress.Phase.Contains("副本", StringComparison.Ordinal)
                    || mark.Progress.BytesCopied > session.Files.Single().SourceSize)).ToArray();
            Check(paced.Length == 8 && paced.Select(mark => mark.Progress.BytesCopied)
                .SequenceEqual(Enumerable.Range(1, 8).Select(index => (long)index * BufferSize)), "两次全读的每个 1 MiB 真实进度不可合并");
            var gate = new IngestTaskCoordinator();
            Task<int>? writer = null;
            await gate.VerifyAsync(f.Service, session, tick =>
            {
                if (tick.BytesCopied > 0 && writer == null) writer = gate.MutateAsync(() => Task.FromResult(1), CancellationToken.None);
            }, CancellationToken.None);
            Check(writer != null && await writer.WaitAsync(TimeSpan.FromSeconds(3)) == 1 && !session.AllVerified
                && session.VerificationState == IngestVerificationState.Incomplete, "有写请求时立即让出校验并保留可重试状态");
            await gate.VerifyAsync(f.Service, session, Ignore, CancellationToken.None);
            CheckPassed(session);
            File.WriteAllText(Path.Combine(directory, "throttle-progress.json"), JsonSerializer.Serialize(new {
                elapsedMs = watch.Elapsed.TotalMilliseconds, writerPreempted = writer != null, progress }, JsonOptions));
        });
        ok &= await RunCase("副本读取期间拔卡也不能报通过，接回原卡可续验", async () =>
        {
            var f = new Fixture(Path.Combine(directory, "remove-during-destination"));
            WriteData(Path.Combine(f.Source, "one.bin"), 2, 1234);
            IngestSession session = await f.Start();
            bool removed = false;
            await f.Service.VerifyAsync(session, p =>
            {
                if (!removed && p.Phase.Contains("副本", StringComparison.Ordinal) && p.BytesCopied > session.Files.Single().SourceSize)
                {
                    // Windows 不允许重命名有打开文件的目录，使用同一卷身份探针模拟拔卡。
                    f.Identity = string.Empty;
                    removed = true;
                }
            }, CancellationToken.None);
            Check(removed && session.AllCopied && !session.AllVerified
                && session.VerificationState == IngestVerificationState.Incomplete, "副本读取中拔卡必须保留待续验");
            Check(session.VerificationError.Contains("源卡不在", StringComparison.Ordinal)
                && session.Files.Single().State == IngestState.Copied, "缺卡应明确提示，不能当副本损坏");
            string owned = session.ManifestPaths.Single();
            string ownedPersisted = Hash(owned);
            IngestSession ownReload = await f.Service.LoadManifestAsync(owned);
            string historyDirectory = Path.Combine(directory, "external-history"); Directory.CreateDirectory(historyDirectory);
            string historical = Path.Combine(historyDirectory, "未完成记录.json");
            File.Copy(owned, historical);
            string persisted = Hash(historical);
            IngestSession loaded = await f.Service.LoadManifestAsync(historical);
            Check(loaded.AllCopied && loaded.VerificationState == IngestVerificationState.Incomplete
                && loaded.VerificationError.Contains("源卡不在", StringComparison.Ordinal), "缺卡结论必须落盘并可重开读取");
            f.Identity = session.SourceVolumeIdentity;
            await f.Service.VerifyAsync(loaded, Ignore, CancellationToken.None);
            CheckPassed(loaded);
            Check(Hash(historical) == persisted, "恢复后不得覆盖历史未完成结论");
            Check(loaded.ManifestPaths.Count == 1 && loaded.ManifestPaths.Single() != historical
                && loaded.ManifestPaths.Single() != owned
                && Path.GetDirectoryName(loaded.ManifestPaths.Single()) == Path.Combine(f.Data, "Ingest")
                && Hash(owned) == ownedPersisted, "外部历史续验创建独立应用域记录，不覆盖导入件或已有记录");
            await f.Service.VerifyAsync(ownReload, Ignore, CancellationToken.None);
            CheckPassed(ownReload);
            Check(ownReload.ManifestPaths.SequenceEqual(new[] { owned }) && Hash(owned) != ownedPersisted
                && Hash(historical) == persisted, "同应用域自有记录续验原位更新，仍不得改写外部历史");
        });
        ok &= await RunCase("写盘中途空间耗尽，旧件和源件不变，补拷后可重载", async () =>
        {
            bool full = true;
            var f = new Fixture(Path.Combine(directory, "disk-full"), path => full ? new OutOfSpaceStream(path)
                : new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None));
            string source = Path.Combine(f.Source, "camera.mp4");
            WriteData(source, 1, 1234);
            string hash = Hash(source);
            IngestSession failed = await f.Start();
            IngestFile file = failed.Files.Single();
            Check(file.State == IngestState.Failed && file.Error.Contains("磁盘空间不足") && !failed.AllCopied
                && !File.Exists(file.Destination) && !Directory.EnumerateFiles(f.Root, "*.tmp", SearchOption.AllDirectories).Any()
                && Hash(source) == hash, "写入 4096 字节后失败，不发布且清理本次暂存");
            full = false;
            var loaded = await f.Service.LoadManifestAsync(failed.ManifestPaths.Single());
            await f.Service.RetryAsync(loaded, loaded.Files.Single(), Ignore, CancellationToken.None);
            Check(loaded.AllCopied && !loaded.AllVerified && Hash(file.Destination) == hash, "恢复空间后只补拷，仍未校验");
            File.Delete(file.Destination);
            var missing = await f.Service.LoadManifestAsync(loaded.ManifestPaths.Single());
            Check(!missing.AllCopied && missing.Files.Single().State == IngestState.Missing, "纯拷重载不得用旧状态掩盖缺件");
            await f.Service.RetryAsync(missing, missing.Files.Single(), Ignore, CancellationToken.None);
            await f.Service.VerifyAsync(missing, Ignore, CancellationToken.None);
            CheckPassed(missing);
            using (var stream = File.OpenWrite(file.Destination)) stream.SetLength(23);
            string prior = Hash(file.Destination);
            await f.Service.VerifyAsync(missing, Ignore, CancellationToken.None);
            full = true;
            await f.Service.RetryAsync(missing, missing.Files.Single(), Ignore, CancellationToken.None);
            Check(missing.Files.Single().State == IngestState.Corrupt && Hash(file.Destination) == prior
                && Hash(source) == hash && !Directory.EnumerateFiles(f.Root, "*.tmp", SearchOption.AllDirectories).Any(), "修复过程中磁盘报满保留旧件");
            full = false;
            var retry = await f.Service.LoadManifestAsync(missing.ManifestPaths.Single());
            await f.Service.RetryAsync(retry, retry.Files.Single(), Ignore, CancellationToken.None);
            await f.Service.VerifyAsync(retry, Ignore, CancellationToken.None);
            CheckPassed(retry);
            Check(Hash(retry.Files.Single().CorruptBackup) == prior, "恢复空间后原坏件仍可追溯");
        });
        ok &= await RunCase("副本缺失与校验损坏分别标记，逐个补拷可恢复", async () =>
        {
            var f = new Fixture(Path.Combine(directory, "destination-missing-truncated"));
            WriteData(Path.Combine(f.Source, "missing.bin"), 1, 1235);
            WriteData(Path.Combine(f.Source, "truncated.bin"), 1, 1236);
            IngestSession session = await f.Start();
            IngestFile missing = session.Files.Single(file => file.RelativePath == "missing.bin");
            IngestFile truncated = session.Files.Single(file => file.RelativePath == "truncated.bin");
            File.Delete(missing.Destination);
            using (var output = new FileStream(truncated.Destination, FileMode.Open, FileAccess.Write)) output.SetLength(123);
            await f.Service.VerifyAsync(session, Ignore, CancellationToken.None);
            Check(session.VerificationState == IngestVerificationState.Failed
                && missing.State == IngestState.Missing && truncated.State == IngestState.Corrupt, "大小不一致和副本缺失都须逐项检出");
            Check(truncated.SourceSize != truncated.DestinationSize && truncated.DestinationSha256.Length == 64,
                "截断文件仍须全量读取并记录真实哈希，不能只验大小");
            IngestSession loaded = await f.Service.LoadManifestAsync(session.ManifestPaths.Single());
            Check(loaded.Files.Count(file => file.State == IngestState.Corrupt) == 1 && loaded.Files.Count(file => file.State == IngestState.Missing) == 1, "缺失与截断结论重开不能丢失");
            foreach (IngestFile file in loaded.Files) await f.Service.RetryAsync(loaded, file, Ignore, CancellationToken.None);
            await f.Service.VerifyAsync(loaded, Ignore, CancellationToken.None);
            CheckPassed(loaded);
        });
        ok &= await RunCase("校验前取消仍落未完成，既有坏项不被掩盖", async () =>
        {
            var f = new Fixture(Path.Combine(directory, "pre-cancel-preserves-corrupt"));
            WriteData(Path.Combine(f.Source, "bad.bin"), 1, 1237);
            WriteData(Path.Combine(f.Source, "pending.bin"), 1, 1238);
            IngestSession session = await f.Start();
            MutateSameSize(session.Files[0].Destination);
            using var cancel = new CancellationTokenSource();
            await f.Service.VerifyAsync(session, p =>
            {
                if (session.Files.Any(file => file.State == IngestState.Corrupt)) cancel.Cancel();
            }, cancel.Token);
            Check(session.AllCopied && !session.AllVerified && session.VerificationState == IngestVerificationState.Incomplete
                && session.Files.Any(file => file.State == IngestState.Corrupt), "中途取消不能抹去已发现坏文件");
            IngestSession loaded = await f.Service.LoadManifestAsync(session.ManifestPaths.Single());
            Check(loaded.Files.Any(file => file.State == IngestState.Corrupt), "未完成清单重开仍须列出已知坏项");
            await f.Service.VerifyAsync(loaded, Ignore, cancel.Token);
            Check(loaded.AllCopied && loaded.VerificationState == IngestVerificationState.Incomplete && !loaded.AllVerified,
                "预取消也必须保存为未完成，不能抛到无结论状态");
            await f.Service.VerifyAsync(loaded, Ignore, CancellationToken.None);
            Check(loaded.VerificationState == IngestVerificationState.Failed, "继续核验仍须保留原坏项");
        });
        ok &= await RunCase("坏项补拷时缺卡保留坏标，原卡回来可以隔离并续拷", async () =>
        {
            var f = new Fixture(Path.Combine(directory, "corrupt-retry-card-removed"));
            WriteData(Path.Combine(f.Source, "one.bin"), 1, 1239);
            IngestSession session = await f.Start();
            IngestFile file = session.Files.Single();
            MutateSameSize(file.Destination);
            await f.Service.VerifyAsync(session, Ignore, CancellationToken.None);
            Check(file.State == IngestState.Corrupt && file.CanRetry, "先建立可补拷的坏项");
            Directory.Move(f.Source, f.Source + "-removed");
            await f.Service.RetryAsync(session, file, Ignore, CancellationToken.None);
            Check(file.State == IngestState.Corrupt && file.CanRetry && file.Error.Contains("源卡不可用", StringComparison.Ordinal),
                "补拷时缺卡不能丢失坏标或关闭补拷入口");
            Directory.Move(f.Source + "-removed", f.Source);
            await f.Service.RetryAsync(session, file, Ignore, CancellationToken.None);
            Check(file.State == IngestState.Copied && file.CorruptBackup.Length > 0 && File.Exists(file.CorruptBackup),
                "原卡回来后必须先隔离旧坏副本再完成纯拷");
            await f.Service.VerifyAsync(session, Ignore, CancellationToken.None);
            CheckPassed(session);
        });
        ok &= await RunCase("全文件已核验但终态未落盘时，重开仍可继续并通过", async () =>
        {
            var f = new Fixture(Path.Combine(directory, "all-verified-running-checkpoint"));
            WriteData(Path.Combine(f.Source, "one.bin"), 1, 1240);
            IngestSession session = await f.Start();
            await f.Service.VerifyAsync(session, Ignore, CancellationToken.None);
            string manifest = session.ManifestPaths.Single();
            string text = File.ReadAllText(manifest);
            Check(text.Contains("\"VerificationState\": \"Passed\"", StringComparison.Ordinal), "夹具必须先得到真实通过清单");
            File.WriteAllText(manifest, text.Replace("\"VerificationState\": \"Passed\"", "\"VerificationState\": \"Running\"", StringComparison.Ordinal));
            IngestSession loaded = await f.Service.LoadManifestAsync(manifest);
            Check(loaded.AllCopied && loaded.VerificationState == IngestVerificationState.Incomplete
                && loaded.Files.All(file => file.State == IngestState.Verified), "全项通过但终态未落盘必须重开为未完成");
            await f.Service.VerifyAsync(loaded, Ignore, CancellationToken.None);
            CheckPassed(loaded);
        });
        if (Results.Count == 0) throw new ArgumentException("没有匹配的回归用例，不能把空跑视为通过：" + caseName);
        File.WriteAllText(Path.Combine(directory, "service-results.json"), JsonSerializer.Serialize(new { result = ok ? "PASS" : "FAIL", assertions = _assertions, cases = Results }, JsonOptions));
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {_assertions} assertions；仅隔离生产服务测试，不代表 Windows／真卡验收。");
        return ok ? 0 : 1;
    }

    private sealed class Handoff
    {
        public int WriterProcessId { get; set; }
        public string Scenario { get; set; } = "";
        public string Manifest { get; set; } = "";
        public string SessionId { get; set; } = "";
        public string Root { get; set; } = "";
        public string Source { get; set; } = "";
        public string Identity { get; set; } = "";
        public Dictionary<string, string> Baselines { get; set; } = new();
    }

    private static async Task<int> WriteManifest(string directory, string scenario)
    {
        var f = new Fixture(directory);
        WriteData(Path.Combine(f.Source, "one.bin"), 4, 91);
        WriteData(Path.Combine(f.Source, "two.bin"), 2, 92);
        var baseline = Baselines(f.Source);
        using var cancellation = new CancellationTokenSource();
        IngestSession session = await f.Start(p =>
        {
            if (scenario == "copy-cancelled" && p.BytesCopied > 0) cancellation.Cancel();
        }, cancellation.Token);
        if (scenario != "copy-cancelled") CheckCopyOnly(session, baseline);
        void SaveHandoff()
        {
            string manifest = session.ManifestPaths.Single();
            Check(File.Exists(manifest), "重开凭证必须引用真实落盘清单");
            var handoff = new Handoff { WriterProcessId = Environment.ProcessId, Scenario = scenario, Manifest = manifest,
                SessionId = session.Id, Root = f.Root, Source = f.Source, Identity = f.Identity, Baselines = baseline };
            File.WriteAllText(Path.Combine(directory, "handoff.json"), JsonSerializer.Serialize(handoff, JsonOptions));
        }
        switch (scenario)
        {
            case "not-started": break;
            case "passed": await f.Service.VerifyAsync(session, Ignore, CancellationToken.None); CheckPassed(session); break;
            case "failed":
                MutateSameSize(session.Files[0].Destination);
                await f.Service.VerifyAsync(session, Ignore, CancellationToken.None);
                Check(session.VerificationState == IngestVerificationState.Failed, "失败清单须由真实校验产生");
                break;
            case "cancelled":
                await f.Service.VerifyAsync(session, p => { if (p.BytesCopied > 0) cancellation.Cancel(); }, cancellation.Token);
                Check(session.VerificationState == IngestVerificationState.Incomplete, "取消清单须由真实取消产生");
                break;
            case "running":
                await f.Service.VerifyAsync(session, p =>
                {
                    if (p.BytesCopied <= 0) return;
                    using JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(session.ManifestPaths.Single()));
                    Check(manifest.RootElement.GetProperty("VerificationState").GetString() == "Running", "崩溃前 Running 必须已真实落盘");
                    Check(manifest.RootElement.GetProperty("Files").EnumerateArray().Any(file => file.GetProperty("State").GetString() == "Verifying"), "崩溃前逐项 Verifying 必须已落盘");
                    SaveHandoff();
                    Directory.Move(f.Source, f.Source + "-removed");
                    Console.WriteLine("PASS 运行中清单已落盘；立即结束进程，不执行任务 finally");
                    Environment.Exit(0);
                }, CancellationToken.None);
                throw new InvalidOperationException("未在真实运行中中断进程");
            case "copy-cancelled": Check(session.Cancelled && !session.AllCopied, "复制取消清单须记录未完成"); break;
            default: throw new ArgumentException("未知重开场景：" + scenario);
        }
        SaveHandoff();
        if (scenario != "copy-cancelled") Directory.Move(f.Source, f.Source + "-removed");
        Console.WriteLine("PASS 清单写进程 " + scenario + "，PID=" + Environment.ProcessId);
        return 0;
    }

    private static async Task<int> ReadManifest(string directory)
    {
        Handoff handoff = JsonSerializer.Deserialize<Handoff>(File.ReadAllText(Path.Combine(directory, "handoff.json")))!;
        Check(handoff.WriterProcessId != Environment.ProcessId, "必须由不同系统进程加载清单");
        int identityReads = 0;
        var service = new CardIngestService(handoff.Root, () => InitialClock, _ =>
        {
            identityReads++;
            if (!Directory.Exists(handoff.Source)) throw new IOException("源卡已移除");
            return handoff.Identity;
        }, dataDirectory: Path.Combine(directory, "reader-app-data"));
        string persisted = Hash(handoff.Manifest);
        IngestSession session = await service.LoadManifestAsync(handoff.Manifest);
        Check(identityReads == 0, "加载清单不能查询源卡或触发重拷");
        Check(Hash(handoff.Manifest) == persisted, "读取清单不能自动改写原清单");
        Check(session.Id == handoff.SessionId && session.SourceRoot == handoff.Source && session.SourceVolumeIdentity == handoff.Identity, "重开必须保持批次、来源与卷身份");
        Check(session.ManifestPaths.Contains(handoff.Manifest), "恢复会话必须关联原清单路径");
        switch (handoff.Scenario)
        {
            case "not-started": CheckCopyOnly(session, handoff.Baselines); break;
            case "passed": CheckPassed(session); break;
            case "failed":
                Check(session.VerificationState == IngestVerificationState.Failed && !session.AllVerified
                    && session.Files.Any(file => file.State == IngestState.Corrupt), "最终失败重开不能丢失坏文件或伪报通过");
                break;
            case "running":
            case "cancelled":
                Check(session.VerificationState == IngestVerificationState.Incomplete && !session.AllVerified && session.AllCopied, "运行中／取消重开必须降为未完成但保留拷贝");
                Check(session.VerificationError.Length > 0 && session.Files.All(file => file.State is IngestState.Copied or IngestState.Verified), "重开不得保留 Verifying 或模糊结论");
                break;
            case "copy-cancelled":
                Check(session.Cancelled && !session.AllCopied && !session.AllVerified && session.Files.Any(file => file.CanRetry), "复制取消重开必须可继续逐项补拷");
                foreach (IngestFile file in session.Files.Where(file => file.CanRetry).ToArray())
                    await service.RetryAsync(session, file, Ignore, CancellationToken.None);
                CheckCopyOnly(session, handoff.Baselines);
                break;
            default: throw new ArgumentException("未知清单恢复场景");
        }
        if (handoff.Scenario is "not-started" or "running" or "cancelled" or "copy-cancelled")
        {
            int before = identityReads;
            if (!Directory.Exists(handoff.Source))
            {
                await service.VerifyAsync(session, Ignore, CancellationToken.None);
                Check(session.AllCopied && !session.AllVerified && session.VerificationState == IngestVerificationState.Incomplete,
                    "替代方案重开后缺卡应显示未完成，保留拷贝结果");
                Directory.Move(handoff.Source + "-removed", handoff.Source);
            }
            await service.VerifyAsync(session, Ignore, CancellationToken.None);
            CheckPassed(session);
            Check(identityReads > before, "替代方案重开续验必须核对原卡身份，不能只读副本伪报通过");
            Check(File.Exists(handoff.Manifest) && Hash(handoff.Manifest) == persisted,
                "续验必须保留导入历史清单原字节，不得原位覆盖");
            Check(session.ManifestPaths.Count > 0 && !session.ManifestPaths.Contains(handoff.Manifest),
                "续验必须创建本次会话的新清单，而不是沿用导入历史路径");
        }
        File.WriteAllText(Path.Combine(directory, "read-results.json"), JsonSerializer.Serialize(new { result = "PASS", scenario = handoff.Scenario,
            writerProcessId = handoff.WriterProcessId, readerProcessId = Environment.ProcessId, assertions = _assertions,
            finalVerificationState = session.VerificationState.ToString(), sourceExists = Directory.Exists(handoff.Source) }, JsonOptions));
        Console.WriteLine("PASS 清单读进程 " + handoff.Scenario + "，PID=" + Environment.ProcessId + $"，{_assertions} assertions");
        return 0;
    }

    private sealed record Measurement(int Round, string Kind, double Seconds, double MiBPerSecond,
        string OutputSha256, int ProcessId, bool Warmup);

    private static async Task RawCopy(string sourcePath, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        string temporary = destination + ".tmp";
        await using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            byte[] buffer = new byte[BufferSize];
            int count;
            while ((count = await source.ReadAsync(buffer.AsMemory())) > 0)
                await output.WriteAsync(buffer.AsMemory(0, count));
            await output.FlushAsync();
            output.Flush(true);
        }
        File.Move(temporary, destination, false);
    }

    private static double Median(IEnumerable<double> source)
    {
        double[] values = source.Order().ToArray();
        return values.Length % 2 == 1 ? values[values.Length / 2] : (values[values.Length / 2 - 1] + values[values.Length / 2]) / 2;
    }

    private static async Task<int> Benchmark(string directory, int mebibytes, int rounds)
    {
        Check(rounds >= 5 && mebibytes > 0, "吞吐对照至少各五轮，数据量必须为正");
        string source = Path.Combine(directory, "source");
        Directory.CreateDirectory(source);
        string input = Path.Combine(source, "payload.bin");
        WriteData(input, mebibytes, 1129);
        string baseline = Hash(input);
        string root = Path.Combine(directory, "default-root");
        Directory.CreateDirectory(root);
        var service = new CardIngestService(root, () => InitialClock, _ => "benchmark-card",
            dataDirectory: Path.Combine(directory, "app-data"));
        var measurements = new List<Measurement>();
        async Task Measure(int round, string kind)
        {
            string destination = Path.Combine(directory, "outputs", round + "-" + kind);
            var watch = Stopwatch.StartNew();
            if (kind == "production-start")
            {
                IngestSession session = await service.StartAsync(source, service.GetDestination(InitialClock), Ignore, CancellationToken.None, destination);
                watch.Stop();
                CheckCopyOnly(session, new Dictionary<string, string> { ["payload.bin"] = baseline });
            }
            else
            {
                await RawCopy(input, Path.Combine(destination, "payload.bin"));
                watch.Stop();
            }
            string outputHash = Hash(Path.Combine(destination, "payload.bin"));
            Check(outputHash == baseline, "计时后独立核对两种拷贝的数据完整性");
            var value = new Measurement(round, kind, watch.Elapsed.TotalSeconds, mebibytes / watch.Elapsed.TotalSeconds,
                outputHash, Environment.ProcessId, round == 0);
            measurements.Add(value);
            Console.WriteLine($"{(round == 0 ? "WARMUP" : "MEASURE")} round={round} {kind} {value.Seconds:F6}s {value.MiBPerSecond:F2}MiB/s");
            Directory.Delete(destination, true);
        }
        await Measure(0, "raw-copy");
        await Measure(0, "production-start");
        // 相邻操作始终纯拷／生产交替；预热不纳入正式轮次。未清空页缓存，不冒充冷盘测试。
        for (int round = 1; round <= rounds; round++)
        {
            await Measure(round, "raw-copy");
            await Measure(round, "production-start");
        }
        double rawMedian = Median(measurements.Where(value => !value.Warmup && value.Kind == "raw-copy").Select(value => value.Seconds));
        double serviceMedian = Median(measurements.Where(value => !value.Warmup && value.Kind == "production-start").Select(value => value.Seconds));
        double overhead = (serviceMedian / rawMedian - 1) * 100;
        var result = new { result = "MEASURED_NO_PASS_THRESHOLD", mebibytes, inputBytes = new FileInfo(input).Length,
            inputSha256 = baseline, generation = "单次预生成，Random(seed=1129)，每1MiB写一次；夹具生成不计时。",
            roundsPerKind = rounds, bufferBytes = BufferSize,
            streamOptions = "生产与纯拷均用 Asynchronous | SequentialScan；读 FileShare.Read、写 FileShare.None。",
            flushToDisk = true, warmupsPerKind = 1,
            sourceFingerprintStage = "替代方案：校验段重新读取原卡和副本全量 SHA256，快速拷贝段不算哈希。",
            timing = "纯拷包括同名临时文件发布；生产包括递归扫描、纯拷贝、进度通知、清单持久化。不计夹具生成及计时后独立哈希；不调用 VerifyAsync。各样本均计时后全文件 SHA256 并要求与源一致。",
            cachePolicy = "不清空系统页缓存；先测一次纯拷预热、一次生产预热，然后按每轮纯拷/生产交替；本机文件系统实测，不代表真卡或冷盘吞吐。",
            runtime = Environment.Version.ToString(), os = RuntimeInformation.OSDescription,
            osArchitecture = RuntimeInformation.OSArchitecture.ToString(), processArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
            processorCount = Environment.ProcessorCount, processId = Environment.ProcessId,
            rawMedianSeconds = rawMedian, productionMedianSeconds = serviceMedian,
            rawMedianMiBPerSecond = mebibytes / rawMedian, productionMedianMiBPerSecond = mebibytes / serviceMedian,
            medianOverheadPercent = overhead, samples = measurements };
        File.WriteAllText(Path.Combine(directory, "benchmark-results.json"), JsonSerializer.Serialize(result, JsonOptions));
        Console.WriteLine($"MEASURED median raw={rawMedian:F6}s production={serviceMedian:F6}s 开销={overhead:F2}%；未预设通过阈值。");
        return 0;
    }

    public static async Task<int> Main(string[] args)
    {
        try
        {
            string mode = args[0];
            string directory = Path.GetFullPath(args[1]);
            Directory.CreateDirectory(directory);
            return mode switch
            {
                "service" => await ServiceTests(directory),
                "service-case" => await ServiceTests(directory, args[2]),
                "write" => await WriteManifest(directory, args[2]),
                "read" => await ReadManifest(directory),
                "benchmark" => await Benchmark(directory, int.Parse(args[2], CultureInfo.InvariantCulture), int.Parse(args[3], CultureInfo.InvariantCulture)),
                _ => throw new ArgumentException("未知运行模式：" + mode)
            };
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("FAIL " + error);
            return 1;
        }
    }
}
