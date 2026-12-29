#nullable enable

using System.Text;
using MediaTools.WinUI.Ingest;

internal static partial class BugBatchABackendSelfTest
{
    private static int _reportChecks;

    private static void Report(string injected, string expected, string actual, bool ok)
    {
        _reportChecks++;
        Console.WriteLine("CASE injected=" + injected);
        Console.WriteLine("  expected=" + expected);
        Console.WriteLine("  actual=" + actual);
        if (!ok) throw new InvalidOperationException("收卡异常上报自测失败：" + injected + " 实际=" + actual);
        Console.WriteLine("PASS " + injected);
    }

    private static string SessionDump(IngestSession session)
    {
        var text = new StringBuilder();
        text.Append("Cancelled=").Append(session.Cancelled)
            .Append(" Error=").Append(session.Error.Replace('\n', ' '))
            .Append(" ManifestError=").Append(session.ManifestError.Replace('\n', ' '))
            .Append(" SourceChanged=").Append(session.SourceChanged)
            .Append(" CopyFinished=").Append(session.CopyFinished)
            .Append(" VerificationError=").Append(session.VerificationError.Replace('\n', ' '));
        foreach (IngestFile file in session.Files)
            text.Append(" | ").Append(file.RelativePath).Append(':').Append(file.State).Append(':').Append(file.Error.Replace('\n', ' '));
        return text.ToString();
    }

    private static bool FilesAreFaultNotCancel(IngestSession session)
        => session.Files.Count > 0
            && session.Files.All(file => file.State != IngestState.Cancelled)
            && session.Files.Any(file => file.State is IngestState.Failed or IngestState.Conflict or IngestState.Missing)
            && !session.Cancelled;

    internal static async Task<int> IngestReportSelfTestAsync()
    {
        string root = MediaTools.Core.AppPaths.TestRoot;
        if (string.IsNullOrEmpty(root))
        {
            Console.Error.WriteLine("ingest-report-selftest 需要 MEDIATOOLS_TEST_ROOT。");
            return 2;
        }
        Directory.CreateDirectory(root);
        await TestIngestFailureReportingAsync(root).ConfigureAwait(false);
        Console.WriteLine("PASS_INGEST_REPORT checks=" + _reportChecks);
        return 0;
    }

    private static async Task TestIngestFailureReportingAsync(string testRoot)
    {
        var clock = new DateTimeOffset(2026, 12, 28, 3, 0, 0, TimeSpan.FromHours(8));
        string fixture = Path.Combine(testRoot, "ingest-report");
        Directory.CreateDirectory(fixture);

        await CaseMissingSourceAsync(fixture, clock).ConfigureAwait(false);
        await CaseMissingDestinationAsync(fixture, clock).ConfigureAwait(false);
        await CaseDeepPathAsync(fixture, clock).ConfigureAwait(false);
        await CaseLockedSourceAsync(fixture, clock).ConfigureAwait(false);
        await CaseSourceDisappearedAsync(fixture, clock).ConfigureAwait(false);
        await CaseStagingWriteFailureAsync(fixture, clock).ConfigureAwait(false);
        await CaseUserCancelAsync(fixture, clock).ConfigureAwait(false);
        await CaseCardSwapAsync(fixture, clock).ConfigureAwait(false);
        await CaseVerifyInternalInterruptAsync(fixture, clock).ConfigureAwait(false);
        await CaseVerifyUserCancelAsync(fixture, clock).ConfigureAwait(false);
    }

    private static string LongPath(string path)
    {
        string full = Path.GetFullPath(path);
        return full.StartsWith(@"\\?\", StringComparison.Ordinal) ? full : @"\\?\" + full;
    }

    private static CardIngestService MakeService(string destinationRoot, string dataRoot, DateTimeOffset clock,
        Func<string, FileStream>? openRead = null, Func<string, FileStream>? staging = null, Func<string, string>? identity = null)
        => new(destinationRoot, () => clock, identity ?? (_ => "report-card"), openRead, dataDirectory: dataRoot,
            createStagingStream: staging)
        {
            LargeFileParallelism = 2,
            CopyChunkBytes = 64 * 1024
        };

    private static void SeedSource(string source, int files = 3, int size = 96 * 1024)
    {
        Directory.CreateDirectory(source);
        for (int index = 1; index <= files; index++)
            WritePatternFile(Path.Combine(source, "clip-" + index + ".bin"), size, index);
    }

    private static async Task CaseMissingSourceAsync(string fixture, DateTimeOffset clock)
    {
        string dest = Path.Combine(fixture, "missing-source-dest");
        string data = Path.Combine(fixture, "missing-source-data");
        Directory.CreateDirectory(dest);
        Directory.CreateDirectory(data);
        var service = MakeService(dest, data, clock);
        string missing = Path.Combine(fixture, "source-does-not-exist");
        long logOffset = AppLogLength();
        IngestSession session = await service.StartAsync(missing, service.GetDestination(clock), _ => { },
            CancellationToken.None, options: new IngestOptions(CopyAndSort: false)).ConfigureAwait(false);
        string log = ReadAppLogSince(logOffset);
        bool ok = !session.Cancelled && session.Error.Contains("源卡不可用", StringComparison.Ordinal)
            && log.Contains("批次内部故障", StringComparison.Ordinal)
            && log.Contains("DirectoryNotFoundException", StringComparison.Ordinal);
        Report("源目录不存在",
            "session.Cancelled=false，Error 含「源卡不可用」，日志含批次内部故障与 DirectoryNotFoundException",
            SessionDump(session) + " logHasFault=" + log.Contains("批次内部故障", StringComparison.Ordinal),
            ok);
    }

    private static async Task CaseMissingDestinationAsync(string fixture, DateTimeOffset clock)
    {
        string source = Path.Combine(fixture, "missing-dest-source");
        string dest = Path.Combine(fixture, "missing-dest-root");
        string data = Path.Combine(fixture, "missing-dest-data");
        SeedSource(source, 2);
        Directory.CreateDirectory(data);
        var service = MakeService(dest, data, clock);
        long logOffset = AppLogLength();
        IngestSession session = await service.StartAsync(source, service.GetDestination(clock), _ => { },
            CancellationToken.None, options: new IngestOptions(CopyAndSort: false)).ConfigureAwait(false);
        string log = ReadAppLogSince(logOffset);
        bool ok = !session.Cancelled
            && session.Error.Contains("目的地根目录不可用", StringComparison.Ordinal)
            && session.Files.All(file => file.State != IngestState.Cancelled)
            && log.Contains("批次内部故障", StringComparison.Ordinal);
        Report("目的地根目录不存在",
            "Cancelled=false，未完成项 Failed 且 Error 含「目的地根目录不可用」，不得写成已取消",
            SessionDump(session),
            ok);
    }

    private static async Task CaseDeepPathAsync(string fixture, DateTimeOffset clock)
    {
        string source = Path.Combine(fixture, "deep-source");
        string dest = Path.Combine(fixture, "deep-dest");
        string data = Path.Combine(fixture, "deep-data");
        Directory.CreateDirectory(dest);
        Directory.CreateDirectory(data);
        string nested = source;
        while (nested.Length < 280)
            nested = Path.Combine(nested, "deep-" + new string('n', 24));
        Directory.CreateDirectory(LongPath(nested));
        File.WriteAllBytes(LongPath(Path.Combine(nested, "deep.bin")), new byte[4096]);
        var service = MakeService(dest, data, clock);
        long logOffset = AppLogLength();
        IngestSession session = await service.StartAsync(source, service.GetDestination(clock), _ => { },
            CancellationToken.None, options: new IngestOptions(CopyAndSort: false)).ConfigureAwait(false);
        string log = ReadAppLogSince(logOffset);
        bool copied = session.AllCopied && !session.Cancelled && session.Error.Length == 0
            && session.Files.All(file => file.IsCopied && File.Exists(file.Destination));
        bool faultReported = FilesAreFaultNotCancel(session) && session.Error.Length + session.ManifestError.Length > 0
            && session.Files.All(file => file.State != IngestState.Cancelled)
            && (log.Contains("批次内部故障", StringComparison.Ordinal) || log.Contains("清单保存失败", StringComparison.Ordinal)
                || session.Files.Any(file => file.Error.Length > 0));
        Report("超深路径（源路径长度 " + nested.Length + "）",
            "要么完整拷入且不取消，要么以真实故障上报；禁止 CancellationToken.None 下整批 Cancelled",
            SessionDump(session) + " pathLen=" + nested.Length,
            copied || faultReported);
    }

    private static async Task CaseLockedSourceAsync(string fixture, DateTimeOffset clock)
    {
        string source = Path.Combine(fixture, "locked-source");
        string dest = Path.Combine(fixture, "locked-dest");
        string data = Path.Combine(fixture, "locked-data");
        SeedSource(source, 2, 32 * 1024);
        Directory.CreateDirectory(dest);
        Directory.CreateDirectory(data);
        string lockedPath = Path.Combine(source, "clip-1.bin");
        using var locker = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var service = MakeService(dest, data, clock);
        long logOffset = AppLogLength();
        IngestSession session = await service.StartAsync(source, service.GetDestination(clock), _ => { },
            CancellationToken.None, options: new IngestOptions(CopyAndSort: false)).ConfigureAwait(false);
        string log = ReadAppLogSince(logOffset);
        IngestFile locked = session.Files.Single(file => file.RelativePath == "clip-1.bin");
        bool ok = !session.Cancelled
            && locked.State == IngestState.Failed
            && locked.Error.Length > 0
            && !locked.Error.Contains("用户取消", StringComparison.Ordinal)
            && log.Contains("逐文件内部故障", StringComparison.Ordinal);
        Report("源文件被独占占用",
            "该文件 Failed 且带真实 IO 原因，Cancelled=false，日志含逐文件内部故障",
            SessionDump(session),
            ok);
    }

    private static async Task CaseSourceDisappearedAsync(string fixture, DateTimeOffset clock)
    {
        string source = Path.Combine(fixture, "gone-source");
        string dest = Path.Combine(fixture, "gone-dest");
        string data = Path.Combine(fixture, "gone-data");
        SeedSource(source, 2, 16 * 1024);
        Directory.CreateDirectory(dest);
        Directory.CreateDirectory(data);
        string vanished = Path.Combine(source, "clip-1.bin");
        var service = MakeService(dest, data, clock, openRead: path =>
        {
            if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(vanished), StringComparison.OrdinalIgnoreCase))
            {
                if (File.Exists(path)) File.Delete(path);
                throw new FileNotFoundException("注入：源文件在打开前消失", path);
            }
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 0,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        });
        long logOffset = AppLogLength();
        IngestSession session = await service.StartAsync(source, service.GetDestination(clock), _ => { },
            CancellationToken.None, options: new IngestOptions(CopyAndSort: false)).ConfigureAwait(false);
        string log = ReadAppLogSince(logOffset);
        IngestFile gone = session.Files.Single(file => file.RelativePath == "clip-1.bin");
        bool otherCopied = session.Files.Where(file => file.RelativePath != "clip-1.bin").All(file => file.IsCopied);
        bool ok = !session.Cancelled
            && gone.State == IngestState.Failed
            && gone.Error.Contains("消失", StringComparison.Ordinal)
            && otherCopied
            && log.Contains("逐文件内部故障", StringComparison.Ordinal)
            && log.Contains("FileNotFoundException", StringComparison.Ordinal);
        Report("源文件在拷贝前消失",
            "消失项 Failed 且保留「消失」原因，其余文件仍拷入，Cancelled=false",
            SessionDump(session),
            ok);
    }

    private static async Task CaseStagingWriteFailureAsync(string fixture, DateTimeOffset clock)
    {
        string source = Path.Combine(fixture, "writefail-source");
        string dest = Path.Combine(fixture, "writefail-dest");
        string data = Path.Combine(fixture, "writefail-data");
        SeedSource(source, 2, 16 * 1024);
        Directory.CreateDirectory(dest);
        Directory.CreateDirectory(data);
        var service = MakeService(dest, data, clock, staging: _ => throw new IOException("注入：目标盘写入失败，磁盘拒绝访问"));
        long logOffset = AppLogLength();
        IngestSession session = await service.StartAsync(source, service.GetDestination(clock), _ => { },
            CancellationToken.None, options: new IngestOptions(CopyAndSort: false)).ConfigureAwait(false);
        string log = ReadAppLogSince(logOffset);
        bool ok = !session.Cancelled
            && session.Files.All(file => file.State == IngestState.Failed
                && file.Error.Contains("目标盘写入失败", StringComparison.Ordinal)
                && !file.Error.Contains("用户取消", StringComparison.Ordinal))
            && log.Contains("逐文件内部故障", StringComparison.Ordinal);
        Report("暂存写入注入 IOException",
            "全部 Failed，Error 含注入原文，Cancelled=false，不得洗成取消",
            SessionDump(session),
            ok);
    }

    private static async Task CaseUserCancelAsync(string fixture, DateTimeOffset clock)
    {
        string source = Path.Combine(fixture, "cancel-source");
        string dest = Path.Combine(fixture, "cancel-dest");
        string data = Path.Combine(fixture, "cancel-data");
        SeedSource(source, 3, 256 * 1024);
        Directory.CreateDirectory(dest);
        Directory.CreateDirectory(data);
        using var cancellation = new CancellationTokenSource();
        var service = MakeService(dest, data, clock);
        long logOffset = AppLogLength();
        IngestSession session = await service.StartAsync(source, service.GetDestination(clock), progress =>
        {
            if (progress.Phase == "拷贝" && progress.BytesCopied > 0) cancellation.Cancel();
        }, cancellation.Token, options: new IngestOptions(CopyAndSort: false)).ConfigureAwait(false);
        string log = ReadAppLogSince(logOffset);
        bool ok = session.Cancelled
            && session.Error.Length == 0
            && session.Files.Any(file => file.State == IngestState.Cancelled)
            && session.Files.Where(file => file.State == IngestState.Cancelled)
                .All(file => file.Error.Contains("取消", StringComparison.Ordinal) || file.Error.Contains("未拷入", StringComparison.Ordinal))
            && log.Contains("调用者主动取消", StringComparison.Ordinal)
            && !log.Contains("批次内部故障", StringComparison.Ordinal);
        Report("复制中用户取消",
            "Cancelled=true，Error 为空，未完成项 Cancelled，日志写调用者主动取消而非内部故障",
            SessionDump(session),
            ok);
    }

    private static async Task CaseCardSwapAsync(string fixture, DateTimeOffset clock)
    {
        string source = Path.Combine(fixture, "swap-source");
        string dest = Path.Combine(fixture, "swap-dest");
        string data = Path.Combine(fixture, "swap-data");
        SeedSource(source, 4, 3 * 1024 * 1024);
        Directory.CreateDirectory(dest);
        Directory.CreateDirectory(data);
        string identity = "card-A";
        bool switched = false;
        var service = MakeService(dest, data, clock, identity: _ => identity);
        long logOffset = AppLogLength();
        IngestSession session = await service.StartAsync(source, service.GetDestination(clock), progress =>
        {
            if (progress.Phase == "拷贝" && progress.BytesCopied > 0 && !switched)
            {
                switched = true;
                identity = "card-B";
            }
        }, CancellationToken.None, options: new IngestOptions(CopyAndSort: false)).ConfigureAwait(false);
        string log = ReadAppLogSince(logOffset);
        bool unfinishedAreFault = session.Files.Where(file => !file.IsCopied)
            .All(file => file.State == IngestState.Failed
                && !file.Error.Contains("用户取消", StringComparison.Ordinal));
        bool ok = switched && session.SourceChanged && !session.Cancelled
            && session.Error.Contains("源卡", StringComparison.Ordinal)
            && unfinishedAreFault
            && log.Contains("源卡", StringComparison.Ordinal)
            && !log.Contains("批次被调用者主动取消", StringComparison.Ordinal);
        Report("拷贝中源卡身份变化",
            "SourceChanged=true，Cancelled=false，未完成项 Failed 且不得写「用户取消」",
            SessionDump(session),
            ok);
    }

    private static async Task CaseVerifyInternalInterruptAsync(string fixture, DateTimeOffset clock)
    {
        string source = Path.Combine(fixture, "verify-int-source");
        string dest = Path.Combine(fixture, "verify-int-dest");
        string data = Path.Combine(fixture, "verify-int-data");
        SeedSource(source, 1, 32 * 1024);
        Directory.CreateDirectory(dest);
        Directory.CreateDirectory(data);
        var service = MakeService(dest, data, clock);
        IngestSession session = await service.StartAsync(source, service.GetDestination(clock), _ => { },
            CancellationToken.None, options: new IngestOptions(CopyAndSort: false)).ConfigureAwait(false);
        using var linked = new CancellationTokenSource();
        using var user = new CancellationTokenSource();
        linked.Cancel();
        long logOffset = AppLogLength();
        await service.VerifyAsync(session, _ => { }, linked.Token, user.Token).ConfigureAwait(false);
        string log = ReadAppLogSince(logOffset);
        bool ok = session.VerificationState == IngestVerificationState.Incomplete
            && session.VerificationError.Contains("写任务打断", StringComparison.Ordinal)
            && !session.Cancelled
            && log.Contains("校验被内部中断", StringComparison.Ordinal)
            && !log.Contains("校验被调用者主动取消", StringComparison.Ordinal);
        Report("校验被内部 linked token 取消（用户未取消）",
            "VerificationError 写被写任务打断，日志写内部中断，不得记成用户取消",
            SessionDump(session) + " logInternal=" + log.Contains("校验被内部中断", StringComparison.Ordinal),
            ok);
    }

    private static async Task CaseVerifyUserCancelAsync(string fixture, DateTimeOffset clock)
    {
        string source = Path.Combine(fixture, "verify-cancel-source");
        string dest = Path.Combine(fixture, "verify-cancel-dest");
        string data = Path.Combine(fixture, "verify-cancel-data");
        SeedSource(source, 1, 32 * 1024);
        Directory.CreateDirectory(dest);
        Directory.CreateDirectory(data);
        var service = MakeService(dest, data, clock);
        IngestSession session = await service.StartAsync(source, service.GetDestination(clock), _ => { },
            CancellationToken.None, options: new IngestOptions(CopyAndSort: false)).ConfigureAwait(false);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        long logOffset = AppLogLength();
        await service.VerifyAsync(session, _ => { }, cancellation.Token, cancellation.Token).ConfigureAwait(false);
        string log = ReadAppLogSince(logOffset);
        bool ok = session.VerificationState == IngestVerificationState.Incomplete
            && session.VerificationError.Contains("校验中断", StringComparison.Ordinal)
            && log.Contains("校验被调用者主动取消", StringComparison.Ordinal)
            && !log.Contains("校验被内部中断", StringComparison.Ordinal);
        Report("校验中用户取消",
            "VerificationError 写校验中断，日志写调用者主动取消",
            SessionDump(session),
            ok);
    }
}
