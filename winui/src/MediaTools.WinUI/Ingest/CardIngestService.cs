#nullable enable

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MediaTools.WinUI.Ingest
{
    internal sealed record RemovableCard(string Root, string Label)
    {
        public string DisplayName => Root + "  " + Label;
    }

    internal enum IngestState { Pending, Copying, Copied, Verifying, Verified, Corrupt, Conflict, Failed, Cancelled, Unsupported }
    internal enum IngestVerificationState { NotStarted, Running, Passed, Failed, Incomplete }

    internal sealed class IngestFile
    {
        public string RelativePath { get; init; } = string.Empty;
        public string Source { get; init; } = string.Empty;
        public string Destination { get; set; } = string.Empty;
        public string CopyDestination { get; set; } = string.Empty;
        public bool SortHandled { get; set; }
        public List<string> FinalPaths { get; } = new();
        public List<IngestSortCandidate> SortCandidates { get; } = new();
        public HashSet<string> RepairablePaths { get; } = new(IngestFinalLocations.Comparer);
        public bool IsDirectory { get; init; }
        public IngestState State { get; set; }
        public long SourceSize { get; set; }
        public long DestinationSize { get; set; }
        public long DestinationCreationTimeUtcTicks { get; set; }
        public long DestinationLastWriteTimeUtcTicks { get; set; }
        public FileAttributes DestinationAttributes { get; set; }
        public string SourceSha256 { get; set; } = string.Empty;
        public string DestinationSha256 { get; set; } = string.Empty;
        public string Error { get; set; } = string.Empty;
        public string CorruptBackup { get; set; } = string.Empty;
        public bool IsCopied => !IsDirectory && State is IngestState.Copied or IngestState.Verifying or IngestState.Verified or IngestState.Corrupt;
        public bool CanRetry => !IsDirectory && State is IngestState.Failed or IngestState.Cancelled or IngestState.Conflict or IngestState.Corrupt;
        public string ResultText => State switch
        {
            IngestState.Verified => "已拷入并校验通过",
            IngestState.Conflict => "同路径冲突，未覆盖",
            IngestState.Failed => "失败",
            IngestState.Cancelled => "已取消／未拷入",
            IngestState.Unsupported => "重解析点不读取，未拷入",
            IngestState.Copying => "正在拷贝",
            IngestState.Copied => "已拷贝，校验未完成",
            IngestState.Verifying => "已拷贝，正在校验",
            IngestState.Corrupt => "校验有坏文件，请补拷",
            _ => "等待拷贝"
        };
    }

    internal sealed class IngestSession
    {
        public string Id { get; init; } = Guid.NewGuid().ToString("N");
        internal SemaphoreSlim OperationGate { get; } = new(1, 1);
        internal Dictionary<string, string> OwnedManifestPaths { get; } = new();
        public IngestOptions Options { get; init; } = new();
        public int SkippedXml { get; set; }
        public int SkippedThumbnails { get; set; }
        public int SkippedSystem { get; set; }
        public string SkippedSummary => $"已跳过：XML {SkippedXml} 个／缩略图 {SkippedThumbnails} 个／系统文件 {SkippedSystem} 个"
            + (SkippedSystemUncountedDirectories > 0 ? $"；另有 {SkippedSystemUncountedDirectories} 个受保护系统目录，内部文件数未计" : string.Empty);
        public string SortStatus { get; set; } = "整理未开始";
        public string SortProjectionError { get; set; } = string.Empty;
        public int SkippedSystemUncountedDirectories { get; set; }
        public List<string> SortManifestPaths { get; } = new();
        public string SourceRoot { get; init; } = string.Empty;
        // 仅本批内存持有；清单仍使用实际 Directories 与逐文件 Destination。
        public string? ExplicitDestination { get; init; }
        public string SourceVolumeIdentity { get; set; } = string.Empty;
        public bool SourceChanged { get; set; }
        public DateTimeOffset StartedAt { get; init; }
        public List<IngestFile> Files { get; } = new();
        public List<string> Directories { get; } = new();
        public List<string> ManifestPaths { get; } = new();
        public bool EnumerationComplete { get; set; }
        public bool Cancelled { get; set; }
        public string Error { get; set; } = string.Empty;
        public string ManifestError { get; set; } = string.Empty;
        public bool CopyFinished { get; set; }
        public IngestVerificationState VerificationState { get; set; }
        public string VerificationError { get; set; } = string.Empty;
        public int CopiedCount => Files.Count(file => file.IsCopied);
        public bool AllCopied => CopyFinished && EnumerationComplete && Error.Length == 0
            && Files.All(file => file.IsCopied);
        public bool CanContinueVerification => Files.Any(file => file.State == IngestState.Copied)
            || (AllCopied && VerificationState == IngestVerificationState.Incomplete);
        public bool AllVerified => AllCopied && VerificationState == IngestVerificationState.Passed
            && ManifestError.Length == 0 && ManifestPaths.Count > 0
            && Files.All(file => file.State == IngestState.Verified);
    }

    internal sealed record IngestProgress(int Index, int Total, string RelativePath, string Phase, string Directory,
        long BytesCopied = 0, long TotalBytes = 0);

    internal sealed class IngestProgressBuffer
    {
        private readonly object _gate = new();
        private IngestProgress? _latest;
        public void Report(IngestProgress progress) { lock (_gate) _latest = progress; }
        public IngestProgress? Take() { lock (_gate) { var value = _latest; _latest = null; return value; } }
    }

    internal sealed partial class CardIngestService
    {
        private readonly record struct FileMetadata(long Length, long CreationTimeUtcTicks,
            long LastWriteTimeUtcTicks, FileAttributes Attributes);

        internal const string DefaultDestinationRoot = @"[PRIVATE_MEDIA_PATH]";
        private readonly string _destinationRoot;
        private readonly Func<DateTimeOffset> _now;
        private readonly Func<string, string> _readSourceIdentity;
        private readonly Func<string, FileStream> _openReadStream;
        private sealed class SourceCardChangedException : IOException
        {
            public SourceCardChangedException(string message) : base(message) { }
        }
        private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        public CardIngestService(string? destinationRoot = null, Func<DateTimeOffset>? now = null,
            Func<string, string>? readSourceIdentity = null, Func<string, FileStream>? openReadStream = null,
            string? dataDirectory = null)
        {
            _dataDirectory = Path.Combine(Path.GetFullPath(dataDirectory ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MediaTools", "MediaTools.WinUI")), "Ingest");
            _destinationRoot = Path.GetFullPath(destinationRoot ?? DefaultDestinationRoot);
            _now = now ?? (() => DateTimeOffset.Now);
            _readSourceIdentity = readSourceIdentity ?? ReadWindowsVolumeIdentity;
            _openReadStream = openReadStream ?? CreateReadStream;
        }

        private static FileStream CreateReadStream(string path) => new(path, FileMode.Open, FileAccess.Read,
            FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);

        [DllImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetVolumeInformation(string root, IntPtr volumeName, uint volumeNameSize,
            out uint serial, out uint maximumComponentLength, out uint flags, IntPtr fileSystemName, uint fileSystemNameSize);

        [DllImport("kernel32.dll", EntryPoint = "GetVolumeNameForVolumeMountPointW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetVolumeNameForVolumeMountPoint(string root, StringBuilder volumeName, uint capacity);

        private static string ReadWindowsVolumeIdentity(string source)
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("真实源卡卷身份只能在 Windows 查询；夹具必须显式注入测试身份。");
            string root = Path.GetPathRoot(source) ?? throw new IOException("源卡没有盘根。");
            if (!GetVolumeInformation(root, IntPtr.Zero, 0, out uint serial, out _, out _, IntPtr.Zero, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法确认源卡卷序列号。");
            var name = new StringBuilder(1024);
            if (!GetVolumeNameForVolumeMountPoint(root, name, (uint)name.Capacity))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法确认源卡卷 GUID。");
            return name.ToString() + "|" + serial.ToString("X8", CultureInfo.InvariantCulture);
        }

        private void EnsureSourceIdentity(IngestSession session, bool verificationOnly = false)
        {
            try
            {
                string identity = _readSourceIdentity(session.SourceRoot);
                if (string.IsNullOrWhiteSpace(identity)) throw new IOException("卷身份为空。");
                if (session.SourceVolumeIdentity.Length == 0) session.SourceVolumeIdentity = identity;
                else if (session.SourceVolumeIdentity != identity) throw new IOException("当前盘符已属于另一张卡。");
                if (session.SourceChanged && !verificationOnly) session.Error = string.Empty;
                session.SourceChanged = false;
            }
            catch (Exception error)
            {
                session.SourceChanged = true;
                string message = verificationOnly
                    ? "校验未完成·源卡不在或已更换：无法确认原卡身份，请插回原卡继续校验。" + error.Message
                    : "源卡身份无法确认或已经变化，已中止本批。请插回原卡再重拷，不能用另一张卡续本批。" + error.Message;
                // 校验时拔卡不能撤销已经完成的拷贝，也不能把可用副本误标为坏文件。
                if (!verificationOnly) session.Error = message;
                throw new SourceCardChangedException(message);
            }
        }

        // 仅盘元数据；不得在此方法、构造函数或页面加载中枚举根目录。
        public static IReadOnlyList<RemovableCard> GetRemovableDrives()
        {
            var cards = new List<RemovableCard>();
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.DriveType == DriveType.Removable && drive.IsReady)
                        cards.Add(new RemovableCard(drive.Name, drive.VolumeLabel));
                }
                catch (IOException) { /* 检测过程中拔卡：该盘不列为可用，不读其目录。 */ }
                catch (UnauthorizedAccessException) { /* 无权读卷元数据：不列为可用。 */ }
            }
            return cards;
        }

        public string GetDestination(DateTimeOffset now) => Path.Combine(_destinationRoot,
            now.ToString("yyMM", CultureInfo.InvariantCulture), now.ToString("yyMMdd", CultureInfo.InvariantCulture));

        public Task<IngestSession> StartAsync(string sourceRoot, string expectedDestination,
            Action<IngestProgress> progress, CancellationToken cancellation,
            string? explicitDestination = null, IngestOptions? options = null) => Task.Run(async () =>
        {
            var session = new IngestSession
            {
                Options = options ?? new IngestOptions(),
                SourceRoot = Path.GetFullPath(sourceRoot), StartedAt = _now(),
                ExplicitDestination = explicitDestination is null ? null : NormalizeDestination(explicitDestination)
            };
            try
            {
                cancellation.ThrowIfCancellationRequested();
                ValidateRoots(session.SourceRoot, session.ExplicitDestination);
                if (session.ExplicitDestination is null
                    && !string.Equals(GetDestination(_now()), expectedDestination, PathComparison))
                    throw new IOException("日期已变化；请核对页面更新后的目的地，再点开始收卡。尚未枚举卡内文件。");
                EnsureSourceIdentity(session);
                string initial = PrepareDirectory(session);
                progress(new IngestProgress(0, 0, string.Empty, "正在枚举全部文件", initial));
                session.EnumerationComplete = Scan(session, session.SourceRoot, cancellation);
                EnsureSourceIdentity(session);
                for (int index = 0; index < session.Files.Count; index++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    IngestFile file = session.Files[index];
                    if (file.State == IngestState.Pending)
                        await CopyOneAsync(session, file, index + 1, progress, cancellation).ConfigureAwait(false);
                }
                cancellation.ThrowIfCancellationRequested();
                session.CopyFinished = true;
            }
            catch (OperationCanceledException)
            {
                session.Cancelled = true;
                session.CopyFinished = session.EnumerationComplete && session.Error.Length == 0
                    && session.Files.All(file => file.IsCopied);
            }
            catch (Exception error) { session.Error = error.Message; }
            finally
            {
                MarkUnfinished(session);
                await SaveManifestsAsync(session).ConfigureAwait(false);
            }
            return session;
        });

        public Task RetryAsync(IngestSession session, IngestFile file,
            Action<IngestProgress> progress, CancellationToken cancellation) => Task.Run(async () =>
        {
            await session.OperationGate.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                if (!session.Files.Contains(file) || !file.CanRetry)
                    throw new InvalidOperationException("此项不属于本批可重拷文件。");
                session.Cancelled = false;
                session.VerificationState = IngestVerificationState.NotStarted;
                session.VerificationError = string.Empty;
                try
                {
                    ValidateRoots(session.SourceRoot, session.ExplicitDestination);
                    EnsureSourceIdentity(session);
                    if (file.State == IngestState.Corrupt)
                    {
                        if (!IngestFinalLocations.Comparer.Equals(file.CopyDestination, file.Destination)
                            && !file.RepairablePaths.Contains(file.Destination))
                            throw new IOException("此位置是复用的既有分类素材，不属于本轮创建文件；不隔离、不覆盖，请人工处理。");
                        QuarantineCorrupt(file, cancellation);
                    }
                    file.State = IngestState.Pending;
                    await CopyOneAsync(session, file, session.Files.IndexOf(file) + 1, progress, cancellation).ConfigureAwait(false);
                    session.CopyFinished = session.EnumerationComplete && !session.Files.Any(item => item.State is IngestState.Pending or IngestState.Cancelled);
                }
                catch (OperationCanceledException) { session.Cancelled = true; }
                catch (Exception error)
                {
                    // 坏副本仍需保留补拷入口：源卡暂时不在、身份不符或隔离失败时，
                    // 不能把它降成 Failed，否则原坏目标仍在，原卡回来会被当作普通冲突。
                    if (file.State == IngestState.Corrupt && (error.Message.StartsWith("目标已被外来文件替换", StringComparison.Ordinal)
                        || error.Message.StartsWith("目标已在校验后变化", StringComparison.Ordinal)))
                        file.State = IngestState.Conflict;
                    else if (file.State != IngestState.Corrupt) file.State = IngestState.Failed;
                    file.Error = error.Message;
                }
                finally
                {
                    MarkUnfinished(session);
                    await SaveManifestsAsync(session).ConfigureAwait(false);
                }
            }
            finally { session.OperationGate.Release(); }
        });

        // 服务任务与页面计时器解耦：切页、最小化只影响显示，不取消磁盘任务。
        public Task VerifyAsync(IngestSession session, Action<IngestProgress> progress,
            CancellationToken cancellation) => Task.Run(async () =>
        {
            await session.OperationGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                session.VerificationState = IngestVerificationState.Running;
                session.VerificationError = string.Empty;
                await SaveManifestsAsync(session).ConfigureAwait(false);
                try
                {
                    foreach (IngestFile file in session.Files.Where(item => item.State is IngestState.Copied or IngestState.Verifying))
                    {
                        cancellation.ThrowIfCancellationRequested();
                        file.State = IngestState.Verifying;
                        file.Error = string.Empty;
                        file.DestinationSha256 = string.Empty;
                        int done = session.Files.Count(item => item.State is IngestState.Verified or IngestState.Corrupt);
                        string directory = Path.GetDirectoryName(file.Destination) ?? string.Empty;
                        string[] finalPaths = file.FinalPaths.Count > 0 ? file.FinalPaths.ToArray() : new[] { file.Destination };
                        long verificationBytes = checked(file.SourceSize * (finalPaths.Length + 1L));
                        try
                        {
                            // 持久化运行中检查点；进程异常退出时重开应恢复为「校验未完成」。
                            await SaveManifestsAsync(session).ConfigureAwait(false);
                            // 吞吐硬指标未通过，采用获准替代：拷贝段纯拷，校验段对照原卡全文件哈希。
                            // 此处不依赖拷贝时的指纹；源卡不可用与副本损坏必须分别处理。
                            try
                            {
                                EnsureSourceIdentity(session, verificationOnly: true);
                                file.SourceSha256 = string.Empty;
                                var original = await HashForVerificationAsync(file.Source, (bytes, length) =>
                                    progress(new IngestProgress(done + 1, session.CopiedCount, file.RelativePath,
                                        "后台 SHA-256 校验：原卡", directory, bytes, verificationBytes)), cancellation).ConfigureAwait(false);
                                EnsureSourceIdentity(session, verificationOnly: true);
                                if (original.Length != file.SourceSize || original.BytesRead != file.SourceSize)
                                    throw new IOException("源文件大小已在拷贝后变化，请核对原卡。");
                                file.SourceSha256 = original.Hash;
                            }
                            catch (OperationCanceledException) { throw; }
                            catch (SourceCardChangedException) { throw; }
                            catch (Exception error)
                            {
                                throw new SourceCardChangedException("校验未完成·源卡不在或原文件不可读：请保留并接回原卡后继续校验。" + error.Message);
                            }
                            int finalIndex = 0;
                            foreach (string finalPath in finalPaths)
                            {
                                file.Destination = finalPath;
                                directory = Path.GetDirectoryName(finalPath) ?? string.Empty;
                                FileMetadata destinationBefore = ReadFileMetadata(file.Destination);
                                var copy = await HashForVerificationAsync(file.Destination, (bytes, length) =>
                                    progress(new IngestProgress(done + 1, session.CopiedCount, file.RelativePath,
                                        "后台 SHA-256 校验：副本", directory, checked(file.SourceSize * (finalIndex + 1L) + Math.Min(bytes, file.SourceSize)),
                                        verificationBytes)), cancellation).ConfigureAwait(false);
                                // 原卡在副本读取期间被拔走或换卡，也不能留下本项「通过」结论。
                                EnsureSourceIdentity(session, verificationOnly: true);
                                FileMetadata destinationAfter = ReadFileMetadata(file.Destination);
                                if (destinationBefore != destinationAfter || destinationAfter.Length != copy.Length)
                                    throw new IOException("副本在校验期间路径或文件元数据发生变化。");
                                file.DestinationCreationTimeUtcTicks = destinationAfter.CreationTimeUtcTicks;
                                file.DestinationLastWriteTimeUtcTicks = destinationAfter.LastWriteTimeUtcTicks;
                                file.DestinationAttributes = destinationAfter.Attributes;
                                file.DestinationSize = copy.Length;
                                file.DestinationSha256 = copy.Hash;
                                if (file.SourceSize != file.DestinationSize || copy.BytesRead != file.SourceSize
                                    || file.SourceSha256 != file.DestinationSha256)
                                    throw new IOException("副本大小或完整 SHA-256 与原卡文件不一致；请保留源卡并逐项补拷。");
                                finalIndex++;
                            }
                            file.State = IngestState.Verified;
                        }
                        catch (OperationCanceledException) { file.State = IngestState.Copied; throw; }
                        catch (SourceCardChangedException error) { file.State = IngestState.Copied; file.Error = error.Message; throw; }
                        catch (Exception error)
                        {
                            // 副本读取/比对失败时先复核原卡；若原卡同时消失，不能把本项误标为坏文件。
                            try { EnsureSourceIdentity(session, verificationOnly: true); }
                            catch (SourceCardChangedException sourceError)
                            {
                                file.State = IngestState.Copied;
                                file.Error = sourceError.Message;
                                throw;
                            }
                            catch (Exception sourceError)
                            {
                                var unavailable = new SourceCardChangedException(
                                    "校验未完成·源卡不在或原文件不可读：请保留并接回原卡后继续校验。" + sourceError.Message);
                                file.State = IngestState.Copied;
                                file.Error = unavailable.Message;
                                throw unavailable;
                            }
                            file.State = IngestState.Corrupt;
                            file.Error = error.Message;
                        }
                        // 一个坏文件不阻断后续核验；每项结论原子落盘。
                        await SaveManifestsAsync(session).ConfigureAwait(false);
                    }
                    cancellation.ThrowIfCancellationRequested();
                    session.VerificationState = session.Files.Any(item => item.State == IngestState.Corrupt)
                        ? IngestVerificationState.Failed
                        : session.AllCopied && session.Files.All(item => item.State == IngestState.Verified)
                            ? IngestVerificationState.Passed : IngestVerificationState.Incomplete;
                }
                catch (OperationCanceledException)
                {
                    session.VerificationState = IngestVerificationState.Incomplete;
                    session.VerificationError = "校验未完成：用户已取消；已拷贝文件保留，可以继续校验。";
                }
                catch (Exception error)
                {
                    session.VerificationState = IngestVerificationState.Incomplete;
                    session.VerificationError = error.Message.StartsWith("校验未完成", StringComparison.Ordinal)
                        ? error.Message : "校验未完成：" + error.Message;
                }
                finally { await SaveManifestsAsync(session).ConfigureAwait(false); }
            }
            finally { session.OperationGate.Release(); }
        });

        private static FileMetadata ReadFileMetadata(string path)
        {
            var info = new FileInfo(path);
            info.Refresh();
            if (!info.Exists) throw new FileNotFoundException("目标文件不存在。", path);
            return new FileMetadata(info.Length, info.CreationTimeUtc.Ticks, info.LastWriteTimeUtc.Ticks, info.Attributes);
        }

        private static bool HasQuarantineMetadata(IngestFile file) => file.DestinationCreationTimeUtcTicks > 0
            && file.DestinationLastWriteTimeUtcTicks > 0 && file.DestinationAttributes != 0;

        private static bool MatchesQuarantineMetadata(IngestFile file, FileMetadata metadata) =>
            metadata.Length == file.DestinationSize
            && metadata.CreationTimeUtcTicks == file.DestinationCreationTimeUtcTicks
            && metadata.LastWriteTimeUtcTicks == file.DestinationLastWriteTimeUtcTicks
            && metadata.Attributes == file.DestinationAttributes;

        private async Task<(string Hash, long Length, long BytesRead)> HashForVerificationAsync(string path,
            Action<long, long> progress, CancellationToken cancellation)
        {
            EnsureNoLinks(path);
            await using var input = _openReadStream(path);
            long length = input.Length;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[1024 * 1024];
            long bytes = 0;
            progress(0, length);
            while (true)
            {
                // 原卡和副本共用单读者节流：1 MiB 一块，至少让盘 16ms，且让出不少于工作耗时。
                // 约 62.5 MiB/s 是总读取上限，不是每个流各占一份；不改全局进程优先级。
                await Task.Delay(16, cancellation).ConfigureAwait(false);
                long start = Stopwatch.GetTimestamp();
                int count = await input.ReadAsync(buffer.AsMemory(), cancellation).ConfigureAwait(false);
                if (count == 0) break;
                hash.AppendData(buffer, 0, count);
                bytes += count;
                double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (elapsed > 16) await Task.Delay(TimeSpan.FromMilliseconds(elapsed - 16), cancellation).ConfigureAwait(false);
                progress(bytes, length);
            }
            if (input.Length != length || bytes != length) throw new IOException("文件在校验读取期间发生变化。");
            return (Convert.ToHexString(hash.GetHashAndReset()), length, bytes);
        }

        private static void QuarantineCorrupt(IngestFile file, CancellationToken cancellation)
        {
            // 只比对路径与文件元数据后同目录改名隔离；此路径不打开也不读取坏副本内容。
            cancellation.ThrowIfCancellationRequested();
            EnsureNoLinks(file.Destination);
            if (!File.Exists(file.Destination)) return;
            if (!HasQuarantineMetadata(file))
                throw new IOException("目标已被外来文件替换或缺少隔离元数据，拒绝隔离或覆盖；请人工核对。");

            var expected = new FileMetadata(file.DestinationSize, file.DestinationCreationTimeUtcTicks,
                file.DestinationLastWriteTimeUtcTicks, file.DestinationAttributes);
            if (!MatchesQuarantineMetadata(file, ReadFileMetadata(file.Destination)))
                throw new IOException("目标已被外来文件替换，拒绝隔离或覆盖；请人工核对。");

            string backup = file.Destination + ".收卡坏副本-" + Guid.NewGuid().ToString("N");
            File.Move(file.Destination, backup, overwrite: false);
            file.CorruptBackup = backup;
            try
            {
                EnsureNoLinks(backup);
                if (!File.Exists(backup) || ReadFileMetadata(backup) != expected)
                    throw new IOException("目标已在校验后变化，隔离文件身份不符，拒绝替换；请人工核对。");
            }
            catch
            {
                // 还原也不覆盖迟到目标；任何副本均不删除。
                if (File.Exists(backup) && !File.Exists(file.Destination))
                {
                    File.Move(backup, file.Destination, overwrite: false);
                    file.CorruptBackup = string.Empty;
                }
                throw;
            }
        }

        private void ValidateRoots(string source, string? explicitDestination)
        {
            if (explicitDestination is null && !Directory.Exists(_destinationRoot))
                throw new DirectoryNotFoundException("目的地根目录不可用：" + _destinationRoot + "。请检查 F 盘与目录；不会改存其他位置。");
            if (!Directory.Exists(source)) throw new DirectoryNotFoundException("源卡不可用：" + source);
            EnsureNoLinks(source);
            string destination = explicitDestination ?? _destinationRoot;
            ValidateDestination(destination, source);
        }

        private static string NormalizeDestination(string destination)
        {
            if (string.IsNullOrWhiteSpace(destination) || !Path.IsPathFullyQualified(destination))
                throw new ArgumentException("目的地必须是完整的绝对文件夹路径。", nameof(destination));
            return Path.GetFullPath(destination);
        }

        private static void ValidateDestination(string destination, string? source)
        {
            EnsureNoLinks(destination);
            if (source is not null && (IsWithin(source, destination) || IsWithin(destination, source)))
                throw new IOException("源卡与目的地不得相同或相互包含。");
        }

        // “打开”只准备显示中的目标，不枚举源卡；自动模式仍不补建缺失的 F 盘根目录。
        public string PrepareDestinationDirectory(string destination, bool isCustom, string? sourceRoot = null)
        {
            if (!isCustom && !Directory.Exists(_destinationRoot))
                throw new DirectoryNotFoundException("目的地根目录已不可用：" + _destinationRoot);
            string directory = NormalizeDestination(destination);
            ValidateDestination(directory, sourceRoot is null ? null : Path.GetFullPath(sourceRoot));
            CreateDestinationDirectory(directory);
            return directory;
        }

        private static void CreateDestinationDirectory(string directory)
        {
            EnsureNoLinks(directory);
            Directory.CreateDirectory(directory);
            EnsureNoLinks(directory);
        }

        private static bool IsWithin(string root, string path)
        {
            string normalized = Path.TrimEndingDirectorySeparator(root);
            string prefix = Path.EndsInDirectorySeparator(normalized) ? normalized : normalized + Path.DirectorySeparatorChar;
            return string.Equals(normalized, Path.TrimEndingDirectorySeparator(path), PathComparison)
                || path.StartsWith(prefix, PathComparison);
        }

        private string PrepareDirectory(IngestSession session)
        {
            if (session.ExplicitDestination is null && !Directory.Exists(_destinationRoot))
                throw new DirectoryNotFoundException("目的地根目录已不可用：" + _destinationRoot);
            string directory = session.ExplicitDestination ?? GetDestination(_now());
            CreateDestinationDirectory(directory);
            if (!session.Directories.Contains(directory)) session.Directories.Add(directory);
            return directory;
        }

        private static void EnsureNoLinks(string path)
        {
            string full = Path.GetFullPath(path);
            string root = Path.GetPathRoot(full) ?? throw new IOException("路径没有根目录。");
            string current = root;
            foreach (string component in Path.GetRelativePath(root, full).Split(Path.DirectorySeparatorChar))
            {
                if (component == ".") continue;
                current = Path.Combine(current, component);
                try
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("拒绝经过符号链接／重解析点：" + current);
                }
                catch (FileNotFoundException) { return; }
                catch (DirectoryNotFoundException) { return; }
            }
        }

        private static bool Scan(IngestSession session, string directory, CancellationToken cancellation)
        {
            bool complete = true;
            try
            {
                foreach (string path in Directory.EnumerateFileSystemEntries(directory))
                {
                    cancellation.ThrowIfCancellationRequested();
                    string relative = Path.GetRelativePath(session.SourceRoot, path);
                    try
                    {
                        FileAttributes attributes = File.GetAttributes(path);
                        bool isDirectory = (attributes & FileAttributes.Directory) != 0;
                        if (IsSystemPath(relative))
                        {
                            if (isDirectory && (attributes & FileAttributes.ReparsePoint) == 0)
                                CountSkippedSystemFiles(session, path, cancellation);
                            else session.SkippedSystem++;
                            continue;
                        }
                        if (!isDirectory && SkipAttachment(session, relative)) continue;
                        if ((attributes & FileAttributes.ReparsePoint) != 0)
                            session.Files.Add(new IngestFile { Source = path, RelativePath = relative,
                                IsDirectory = isDirectory, State = IngestState.Unsupported,
                                Error = "不跟随重解析点；请人工核对卡内此项。" });
                        else if (isDirectory) complete &= Scan(session, path, cancellation);
                        else session.Files.Add(new IngestFile { Source = path, RelativePath = relative });
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        complete = false;
                        session.Files.Add(new IngestFile { Source = path, RelativePath = relative,
                            State = IngestState.Failed, Error = "无法读取文件属性：" + error.Message });
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                complete = false;
                session.Files.Add(new IngestFile { Source = directory,
                    RelativePath = Path.GetRelativePath(session.SourceRoot, directory), IsDirectory = true,
                    State = IngestState.Failed, Error = "目录枚举不完整：" + error.Message });
            }
            return complete;
        }

        private async Task CopyOneAsync(IngestSession session, IngestFile file, int index,
            Action<IngestProgress> progress, CancellationToken cancellation)
        {
            string temporary = string.Empty;
            bool ownsTemporary = false;
            file.Error = string.Empty;
            file.SourceSha256 = file.DestinationSha256 = string.Empty;
            file.SourceSize = file.DestinationSize = 0;
            file.DestinationCreationTimeUtcTicks = file.DestinationLastWriteTimeUtcTicks = 0;
            file.DestinationAttributes = 0;
            try
            {
                cancellation.ThrowIfCancellationRequested();
                EnsureSourceIdentity(session);
                bool repairingSorted = file.FinalPaths.Count > 0 && (file.SortHandled
                    || !IngestFinalLocations.Comparer.Equals(file.Destination, file.CopyDestination));
                string directory = repairingSorted
                    ? Path.GetDirectoryName(file.Destination)! : PrepareDirectory(session);
                string destination = repairingSorted ? file.Destination
                    : Path.GetFullPath(Path.Combine(directory, Path.GetFileName(file.Source)));
                if (!repairingSorted) file.CopyDestination = destination;
                if (!IsWithin(directory, destination) || string.Equals(directory, destination, PathComparison))
                    throw new IOException("非法相对路径，未拷贝。");
                file.Destination = destination;
                EnsureNoLinks(file.Source);
                EnsureNoLinks(destination);
                if (File.Exists(destination) || Directory.Exists(destination))
                {
                    file.State = IngestState.Conflict;
                    file.Error = "目标已有同路径项目，未读取内容、未覆盖；请人工处理冲突后逐项重拷。";
                    return;
                }
                string parent = Path.GetDirectoryName(destination) ?? throw new IOException("缺少目标父目录。");
                Directory.CreateDirectory(parent);
                EnsureNoLinks(parent);
                temporary = Path.Combine(parent, ".收卡-" + Guid.NewGuid().ToString("N") + ".tmp");
                file.State = IngestState.Copying;
                progress(new IngestProgress(index, session.Files.Count, file.RelativePath, "拷贝", directory));
                // FileShare.Read 拒绝并发写源文件；只读打开，永不回写时间戳或删除源。
                await using var source = _openReadStream(file.Source);
                EnsureSourceIdentity(session);
                file.SourceSize = source.Length;
                await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    ownsTemporary = true;
                    // 纯顺序拷贝，不在快速段算哈希，也不读回副本。原卡与副本全量 SHA 在校验段比对。
                    byte[] buffer = new byte[1024 * 1024];
                    long bytes = 0;
                    int count;
                    while ((count = await source.ReadAsync(buffer.AsMemory(), cancellation).ConfigureAwait(false)) > 0)
                    {
                        await output.WriteAsync(buffer.AsMemory(0, count), cancellation).ConfigureAwait(false);
                        bytes += count;
                        progress(new IngestProgress(index, session.Files.Count, file.RelativePath, "拷贝", directory,
                            bytes, file.SourceSize));
                    }
                    if (bytes != file.SourceSize || source.Length != file.SourceSize)
                        throw new IOException("源文件长度在拷贝过程中变化，未发布副本。");
                    await output.FlushAsync(cancellation).ConfigureAwait(false);
                    output.Flush(flushToDisk: true);
                }
                // 此处只记录拷贝大小；源 SHA 留空，清单不得暗示已经核验。后台将重新读原卡与副本。
                file.DestinationSize = new FileInfo(temporary).Length;
                cancellation.ThrowIfCancellationRequested();
                EnsureSourceIdentity(session);
                EnsureNoLinks(destination);
                File.Move(temporary, destination, overwrite: false);
                ownsTemporary = false;
                file.State = IngestState.Copied;
            }
            catch (OperationCanceledException)
            {
                file.State = IngestState.Cancelled;
                file.Error = "用户取消，未发布正式文件。";
                throw;
            }
            catch (SourceCardChangedException error)
            {
                file.State = IngestState.Failed;
                file.Error = error.Message;
                throw;
            }
            catch (Exception error)
            {
                file.State = File.Exists(file.Destination) || Directory.Exists(file.Destination)
                    ? IngestState.Conflict : IngestState.Failed;
                file.Error = error.Message;
            }
            finally
            {
                if (ownsTemporary)
                {
                    try { File.Delete(temporary); }
                    catch (Exception error) { file.Error += " 临时文件清理失败：" + temporary + "；" + error.Message; }
                }
            }
        }

        private static void MarkUnfinished(IngestSession session)
        {
            foreach (IngestFile file in session.Files)
            {
                // 未开始项也给出计划落点；状态明确标注未拷入，不冒充实际成功路径。
                if (file.Destination.Length == 0 && session.Directories.Count > 0)
                    file.Destination = Path.Combine(session.Directories[0], Path.GetFileName(file.Source));
                if (file.CopyDestination.Length == 0) file.CopyDestination = file.Destination;
                if (file.State is IngestState.Pending or IngestState.Copying)
                {
                    file.State = IngestState.Cancelled;
                    file.Error = "本次未拷入；可逐项重拷，或重新开始完整枚举。";
                }
            }
        }

        public Task<IngestSession> LoadManifestAsync(string path) => Task.Run(async () =>
        {
            path = Path.GetFullPath(path);
            EnsureNoLinks(path);
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using JsonDocument document = await JsonDocument.ParseAsync(input).ConfigureAwait(false);
            JsonElement root = document.RootElement;
            int version = root.GetProperty("Version").GetInt32();
            if (version is not (1 or 2 or 3 or 4)) throw new IOException("不支持此收卡清单版本。");
            static string Text(JsonElement element, string name) => element.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;
            string id = Text(root, "Id");
            if (!Guid.TryParseExact(id, "N", out _)) throw new IOException("收卡清单批次标识无效。");
            string source = Text(root, "SourceRoot");
            if (!Path.IsPathFullyQualified(source)) throw new IOException("清单源卡路径无效。");
            string explicitPath = Text(root, "ExplicitDestination");
            var session = new IngestSession
            {
                Id = id, SourceRoot = Path.GetFullPath(source), StartedAt = root.GetProperty("StartedAt").GetDateTimeOffset(),
                ExplicitDestination = explicitPath.Length == 0 ? null : NormalizeDestination(explicitPath),
                SourceVolumeIdentity = Text(root, "SourceVolumeIdentity"),
                SourceChanged = root.GetProperty("SourceChanged").GetBoolean(),
                EnumerationComplete = root.GetProperty("EnumerationComplete").GetBoolean(),
                Cancelled = root.GetProperty("Cancelled").GetBoolean(), Error = Text(root, "Error"),
                CopyFinished = version == 1 || root.GetProperty("CopyFinished").GetBoolean(),
                VerificationError = Text(root, "VerificationError"),
                Options = version >= 4 ? root.GetProperty("Options").Deserialize<IngestOptions>() ?? new() : new(false, false),
                SkippedXml = version >= 4 ? root.GetProperty("SkippedXml").GetInt32() : 0,
                SkippedThumbnails = version >= 4 ? root.GetProperty("SkippedThumbnails").GetInt32() : 0,
                SkippedSystem = version >= 4 ? root.GetProperty("SkippedSystem").GetInt32() : 0,
                SkippedSystemUncountedDirectories = version >= 4 ? root.GetProperty("SkippedSystemUncountedDirectories").GetInt32() : 0,
                SortStatus = Text(root, "SortStatus")
            };
            if (version >= 4)
                foreach (var value in root.GetProperty("SortManifestPaths").EnumerateArray())
                    session.SortManifestPaths.Add(NormalizeDestination(value.GetString() ?? string.Empty));
            foreach (var value in root.GetProperty("DateDirectories").EnumerateArray())
            {
                string directory = NormalizeDestination(value.GetString() ?? string.Empty);
                ValidateDestination(directory, session.SourceRoot);
                if (!session.Directories.Contains(directory)) session.Directories.Add(directory);
            }
            if (version < 4 && !session.Directories.Any(directory => string.Equals(Path.GetDirectoryName(path), directory, PathComparison)))
                throw new IOException("请从原实际目的地读取清单，清单路径与所记目的地不符。");
            var legacyCorruptFiles = new List<IngestFile>();
            foreach (var value in root.GetProperty("Files").EnumerateArray())
            {
                if (!Enum.TryParse(Text(value, "State"), out IngestState state) || !Enum.IsDefined(state))
                    throw new IOException("清单文件状态无效。");
                string relative = Text(value, "RelativePath");
                string destination = Text(value, "Destination");
                if (Path.IsPathRooted(relative) || !Path.IsPathFullyQualified(destination)
                    || !session.Directories.Any(directory => IsWithin(directory, destination)
                        && (version >= 4 || string.Equals(Path.GetFullPath(Path.Combine(directory, relative)), destination, PathComparison))))
                    throw new IOException("清单文件路径越出实际目的地或与相对路径不符。");
                string fileSource = Text(value, "Source");
                if (!Path.IsPathFullyQualified(fileSource) || !IsWithin(session.SourceRoot, fileSource)
                    || !string.Equals(Path.GetFullPath(Path.Combine(session.SourceRoot, relative)), fileSource, PathComparison))
                    throw new IOException("清单源文件路径无效。");
                bool hasCreationTicks = value.TryGetProperty("DestinationCreationTimeUtcTicks", out var creationTicks);
                bool hasWriteTicks = value.TryGetProperty("DestinationLastWriteTimeUtcTicks", out var writeTicks);
                bool hasAttributes = value.TryGetProperty("DestinationAttributes", out var attributes);
                var file = new IngestFile
                {
                    Source = fileSource, RelativePath = relative, Destination = destination,
                    CopyDestination = version >= 4 ? Text(value, "CopyDestination") : destination,
                    SortHandled = version >= 4 && value.GetProperty("SortHandled").GetBoolean(),
                    IsDirectory = value.GetProperty("IsDirectory").GetBoolean(), State = state,
                    SourceSize = value.GetProperty("SourceSize").GetInt64(), DestinationSize = value.GetProperty("DestinationSize").GetInt64(),
                    DestinationCreationTimeUtcTicks = hasCreationTicks ? creationTicks.GetInt64() : 0,
                    DestinationLastWriteTimeUtcTicks = hasWriteTicks ? writeTicks.GetInt64() : 0,
                    DestinationAttributes = hasAttributes ? (FileAttributes)attributes.GetInt32() : 0,
                    SourceSha256 = Text(value, "SourceSha256"), DestinationSha256 = Text(value, "DestinationSha256"),
                    Error = Text(value, "Error"), CorruptBackup = Text(value, "CorruptBackup")
                };
                if (!Path.IsPathFullyQualified(file.CopyDestination)
                    || !session.Directories.Any(directory => IsWithin(directory, file.CopyDestination)))
                    throw new IOException("收卡原落点无效。");
                if (version >= 4)
                    file.SortCandidates.AddRange(value.GetProperty("SortCandidates").Deserialize<IngestSortCandidate[]>() ?? Array.Empty<IngestSortCandidate>());
                if (version >= 4)
                    foreach (var final in value.GetProperty("FinalPaths").EnumerateArray())
                    {
                        string finalPath = NormalizeDestination(final.GetString() ?? string.Empty);
                        if (!session.Directories.Any(directory => IsWithin(directory, finalPath)))
                            throw new IOException("最终校验路径越出实际目的地。");
                        file.FinalPaths.Add(finalPath);
                    }
                bool sourceDigestValid = file.SourceSha256.Length == 64 && file.SourceSha256.All(Uri.IsHexDigit);
                bool awaitingSourceDigest = version >= 3 && (file.State is IngestState.Copied or IngestState.Verifying)
                    && file.SourceSha256.Length == 0;
                if (file.IsCopied && (file.SourceSize < 0 || !(sourceDigestValid || awaitingSourceDigest)))
                    throw new IOException("清单缺少此阶段应有的完整源文件 SHA-256 指纹。");
                if (file.State == IngestState.Verified && (!sourceDigestValid || file.SourceSha256 != file.DestinationSha256
                    || file.SourceSize != file.DestinationSize))
                    throw new IOException("清单逐文件通过结论缺少一致的全量 SHA-256 或大小。");
                if (file.State is IngestState.Verifying) file.State = IngestState.Copied;
                session.Files.Add(file);
                if (version == 3 && state == IngestState.Corrupt
                    && !(hasCreationTicks && hasWriteTicks && hasAttributes))
                    legacyCorruptFiles.Add(file);
            }
            // 兼容旧版最后一项已发布却在完成标志前取消的清单；逐项状态是已发布事实。
            if (!session.CopyFinished && session.Cancelled && session.EnumerationComplete
                && session.Error.Length == 0 && session.Files.All(file => file.IsCopied))
                session.CopyFinished = true;
            if (version == 1)
                session.VerificationState = session.Files.All(file => file.State == IngestState.Verified) && session.AllCopied
                    ? IngestVerificationState.Passed : IngestVerificationState.Incomplete;
            else if (Enum.TryParse(Text(root, "VerificationState"), out IngestVerificationState verification) && Enum.IsDefined(verification))
                session.VerificationState = verification;
            else throw new IOException("清单校验状态无效。");
            if (session.VerificationState == IngestVerificationState.Running)
            {
                session.VerificationState = IngestVerificationState.Incomplete;
                session.VerificationError = "校验未完成：上次软件关闭时校验尚在进行，可以继续校验。";
            }
            if (session.VerificationState == IngestVerificationState.Passed
                && (!session.AllCopied || session.Files.Any(file => file.State != IngestState.Verified)))
                throw new IOException("清单通过结论与逐文件结果矛盾，拒绝显示通过。");
            // 旧清单缺少隔离身份字段时，先显式续验重新确认；导入和补拷均不偷读坏副本。
            foreach (IngestFile file in legacyCorruptFiles.Where(file => File.Exists(file.Destination)))
            {
                file.State = IngestState.Copied;
                session.VerificationState = IngestVerificationState.Incomplete;
                session.VerificationError = "校验未完成：旧坏项缺少隔离元数据，请保持原卡连接并继续校验后再补拷。";
            }
            MarkUnfinished(session);
            // 只显示导入文件；后续继续校验创建自己的新清单，不覆盖选入的历史记录。
            session.ManifestPaths.Add(path);
            if (version >= 4 && string.Equals(Path.GetDirectoryName(path), _dataDirectory, PathComparison))
                session.OwnedManifestPaths[_dataDirectory] = path;
            IngestFinalLocations.Refresh(session);
            return session;
        });

        private async Task SaveManifestsAsync(IngestSession session)
        {
            session.ManifestError = string.Empty;
            string[] previous = session.ManifestPaths
                .Where(path => !session.OwnedManifestPaths.Values.Any(owned => string.Equals(owned, path, PathComparison))).ToArray();
            session.ManifestPaths.Clear();
            // 收卡记账仅存应用数据域；素材目录中不产生清单或临时记账文件。
            foreach (string directory in new[] { _dataDirectory })
            {
                string temporary = Path.Combine(directory, ".收卡记录-" + Guid.NewGuid().ToString("N") + ".tmp");
                bool ownsTemporary = false;
                try
                {
                    CreateDestinationDirectory(directory);
                    bool update = session.OwnedManifestPaths.TryGetValue(directory, out string? existing);
                    string path = existing ?? Path.Combine(directory, "收卡记录-" + session.Id + "-" + Guid.NewGuid().ToString("N") + ".json");
                    EnsureNoLinks(path);
                    var manifest = new
                    {
                        Version = 4, session.Options, session.SkippedXml, session.SkippedThumbnails, session.SkippedSystem,
                        session.SkippedSystemUncountedDirectories, session.SkippedSummary, session.SortStatus, session.SortManifestPaths,
                        SourceFingerprintStage = "校验段重新读取原卡；拷贝段纯拷", session.Id,
                        session.SourceRoot, session.SourceVolumeIdentity, session.SourceChanged, session.StartedAt, UpdatedAt = _now(),
                        session.ExplicitDestination, session.EnumerationComplete, session.Cancelled, session.Error,
                        session.CopyFinished, session.CopiedCount, session.AllCopied,
                        VerificationState = session.VerificationState.ToString(), session.VerificationError,
                        DateDirectories = session.Directories, PreviousManifests = previous,
                        Files = session.Files.Select(file => new { file.Source, file.RelativePath, file.Destination,
                            file.CopyDestination, file.SortHandled, file.FinalPaths, file.SortCandidates,
                            Result = file.ResultText, State = file.State.ToString(), file.IsDirectory,
                            file.SourceSize, file.DestinationSize, file.DestinationCreationTimeUtcTicks,
                            file.DestinationLastWriteTimeUtcTicks, file.DestinationAttributes,
                            file.SourceSha256, file.DestinationSha256, file.CorruptBackup, file.Error })
                    };
                    await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                        FileShare.None, 65536, FileOptions.Asynchronous))
                    {
                        ownsTemporary = true;
                        await JsonSerializer.SerializeAsync(output, manifest, new JsonSerializerOptions { WriteIndented = true }).ConfigureAwait(false);
                        await output.FlushAsync().ConfigureAwait(false);
                        output.Flush(flushToDisk: true);
                    }
                    File.Move(temporary, path, overwrite: update);
                    ownsTemporary = false;
                    session.OwnedManifestPaths[directory] = path;
                    session.ManifestPaths.Add(path);
                }
                catch (Exception error) { session.ManifestError += directory + "：清单保存失败：" + error.Message + "\n"; }
                finally
                {
                    if (ownsTemporary)
                    {
                        try { File.Delete(temporary); }
                        catch (Exception error) { session.ManifestError += "清单临时文件未清理：" + temporary + "；" + error.Message + "\n"; }
                    }
                }
            }
        }
    }
}
