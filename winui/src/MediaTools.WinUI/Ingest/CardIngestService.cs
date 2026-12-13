#nullable enable

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Modules.Sorter;
using MediaTools.Services.Ingest;

namespace MediaTools.WinUI.Ingest
{
    internal sealed record RemovableCard(string Root, string Label, long Capacity = 0, long Available = 0)
    {
        public string DisplayName => Root + "  " + Label;
        public string Title => string.IsNullOrWhiteSpace(Label) ? "存储卡" : Label;
        public string SpaceText => $"容量 {Capacity / 1073741824.0:0.##} GiB · 已用 {(Capacity - Available) / 1073741824.0:0.##} GiB";
    }

    internal enum IngestState { Pending, Copying, Copied, Verifying, Verified, Corrupt, Conflict, Failed, Cancelled, Unsupported }
    internal enum IngestVerificationState { NotStarted, Running, Passed, Failed, Incomplete, Skipped }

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
        public string SortError { get; set; } = string.Empty;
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
            IngestState.Copied => SortError.Length > 0 ? "已拷入，整理未完成" : "已拷入",
            IngestState.Verifying => "正在校验 SHA-256",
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
        public bool IsolationProjectionSkipped { get; set; }
        public bool CopyFinished { get; set; }
        public IngestVerificationState VerificationState { get; set; } = IngestVerificationState.NotStarted;
        public string VerificationError { get; set; } = string.Empty;
        public int CopiedCount => Files.Count(file => file.IsCopied);
        public bool AllCopied => CopyFinished && EnumerationComplete && Error.Length == 0
            && (IsolationProjectionSkipped || ManifestError.Length == 0)
            && Files.All(file => file.IsCopied);
        public bool CanContinueVerification => CopyFinished && VerificationState is IngestVerificationState.Incomplete or IngestVerificationState.Failed;
        public bool AllVerified => AllCopied && (IsolationProjectionSkipped || VerificationState == IngestVerificationState.Passed)
            && ManifestError.Length == 0 && SortProjectionError.Length == 0 && (IsolationProjectionSkipped || ManifestPaths.Count > 0)
            && Files.All(file => file.State == IngestState.Verified);
    }

    internal sealed record IngestProgress(int Index, int Total, string RelativePath, string Phase, string Directory,
        long BytesCopied = 0, long TotalBytes = 0, long BatchCopiedBytes = 0, long BatchTotalBytes = 0);

    internal sealed class IngestProgressBuffer
    {
        private readonly object _gate = new();
        private IngestProgress? _latest;
        public void Report(IngestProgress progress) { lock (_gate) _latest = progress; }
        public IngestProgress? Take() { lock (_gate) { var value = _latest; _latest = null; return value; } }
    }

    internal sealed partial class CardIngestService
    {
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

        private void EnsureSourceIdentity(IngestSession session)
        {
            try
            {
                string identity = _readSourceIdentity(session.SourceRoot);
                if (string.IsNullOrWhiteSpace(identity)) throw new IOException("卷身份为空。");
                if (session.SourceVolumeIdentity.Length == 0) session.SourceVolumeIdentity = identity;
                else if (session.SourceVolumeIdentity != identity) throw new IOException("当前盘符已属于另一张卡。");
                if (session.SourceChanged) session.Error = string.Empty;
                session.SourceChanged = false;
            }
            catch (Exception error)
            {
                session.SourceChanged = true;
                string message = "源卡身份无法确认或已经变化，已中止本批。请插回原卡再重拷，不能用另一张卡续本批。" + error.Message;
                session.Error = message;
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
                        cards.Add(new RemovableCard(drive.Name, drive.VolumeLabel, drive.TotalSize, drive.AvailableFreeSpace));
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
                    if (file.State == IngestState.Corrupt && File.Exists(file.Destination))
                    {
                        EnsureNoLinks(file.Destination);
                        if (!session.Directories.Any(directory => IngestFinalLocations.Within(directory, file.Destination))
                            || !file.RepairablePaths.Contains(file.Destination))
                            throw new IOException("此最终位置不是本批创建的副本，拒绝重拷覆盖。");
                        await using (var current = CreateReadStream(file.Destination))
                        {
                            string hash = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(current, cancellation).ConfigureAwait(false));
                            if (file.DestinationSha256.Length == 0 || hash != file.DestinationSha256)
                                throw new IOException("目标在校验后发生变化，请重新校验，拒绝覆盖。");
                        }
                        string backup = file.Destination + ".corrupt-" + _now().ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture)
                            + "-" + Guid.NewGuid().ToString("N");
                        File.Move(file.Destination, backup, overwrite: false);
                        file.CorruptBackup = backup;
                    }
                    file.State = IngestState.Pending;
                    await CopyOneAsync(session, file, session.Files.IndexOf(file) + 1, progress, cancellation).ConfigureAwait(false);
                    session.CopyFinished = session.EnumerationComplete && !session.Files.Any(item => item.State is IngestState.Pending or IngestState.Cancelled);
                }
                catch (OperationCanceledException) { session.Cancelled = true; }
                catch (Exception error)
                {
                    file.State = IngestState.Failed;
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

        public async Task VerifyAsync(IngestSession session, Action<IngestProgress> progress,
            CancellationToken cancellation)
        {
            await session.OperationGate.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                if (!session.AllCopied) throw new InvalidOperationException("全部文件拷贝完成后才能校验。");
                ValidateRoots(session.SourceRoot, session.ExplicitDestination);
                IngestFinalLocations.Refresh(session);
                if (session.SortProjectionError.Length > 0) throw new IOException(session.SortProjectionError);
                session.VerificationState = IngestVerificationState.Running;
                session.VerificationError = string.Empty;
                var pending = session.Files.Where(file => !file.IsDirectory).ToArray();
                int index = 0;
                foreach (IngestFile file in pending)
                {
                    cancellation.ThrowIfCancellationRequested();
                    index++;
                    EnsureSourceIdentity(session);
                    string[] targets = file.FinalPaths.Count > 0 ? file.FinalPaths.ToArray() : new[] { file.Destination };
                    string? failedPath = null;
                    foreach (string path in targets)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        file.State = IngestState.Verifying;
                        file.SourceSha256 = file.DestinationSha256 = string.Empty;
                        try
                        {
                            EnsureNoLinks(file.Source);
                            EnsureNoLinks(path);
                            if (!IngestFinalLocations.Within(session.SourceRoot, file.Source)
                                || !session.Directories.Any(directory => IngestFinalLocations.Within(directory, path)))
                                throw new IOException("校验路径越出本批源卡或目的地。");
                            progress(new IngestProgress(index, pending.Length, file.RelativePath, "SHA-256 校验", Path.GetDirectoryName(path) ?? string.Empty));
                            await using FileStream source = _openReadStream(file.Source);
                            Sha256VerificationResult result = await Sha256IngestVerifier.VerifyAsync(source, file.Source, path, cancellation,
                                (bytes, total) => progress(new IngestProgress(index, pending.Length, file.RelativePath, "SHA-256 校验", Path.GetDirectoryName(path) ?? string.Empty, bytes, total))).ConfigureAwait(false);
                            EnsureSourceIdentity(session);
                            file.SourceSha256 = result.SourceHash;
                            file.DestinationSha256 = result.DestinationHash;
                            file.SourceSize = result.SourceLength;
                            file.DestinationSize = result.DestinationLength;
                            if (result.Passed) continue;
                            failedPath = path;
                            file.Error = result.Message + "：" + path;
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                        {
                            failedPath = path;
                            file.Error = "校验失败：" + error.Message;
                        }
                        break;
                    }
                    if (failedPath is not null) { file.State = IngestState.Corrupt; file.Destination = failedPath; }
                    else { file.State = IngestState.Verified; file.Error = string.Empty; }
                }
                session.VerificationState = session.Files.All(file => file.IsDirectory || file.State == IngestState.Verified)
                    ? IngestVerificationState.Passed : IngestVerificationState.Failed;
                if (session.VerificationState == IngestVerificationState.Failed)
                    session.VerificationError = "存在 SHA-256 校验失败项目，可单项重拷后重新校验。";
            }
            catch (OperationCanceledException)
            {
                session.VerificationState = IngestVerificationState.Incomplete;
                session.VerificationError = "校验中断，可继续校验未完成项目。";
                throw;
            }
            catch (Exception error)
            {
                session.VerificationState = IngestVerificationState.Failed;
                session.VerificationError = "校验未通过：" + error.Message;
                throw;
            }
            finally
            {
                await SaveManifestsAsync(session).ConfigureAwait(false);
                session.OperationGate.Release();
            }
        }

        private void ValidateRoots(string source, string? explicitDestination)
        {
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_ROOT")))
            {
                string testRoot = global::MediaTools.Core.AppPaths.TestRoot;
                string isolatedDestination = explicitDestination ?? _destinationRoot;
                if (!global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(source)
                    || !global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(isolatedDestination)
                    || !global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(_dataDirectory))
                    throw new IOException("隔离模式的收卡来源、目的地和记录目录必须全部位于 TestRoot。");
                if (!IsWithin(testRoot, Path.GetFullPath(isolatedDestination)))
                    throw new IOException("隔离模式的收卡目的地必须位于 TestRoot 内。");
                if (IsWithin(source, isolatedDestination) || IsWithin(isolatedDestination, source))
                    throw new IOException("隔离模式的测试来源与收卡目的地不得相互包含。");
            }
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
                        else session.Files.Add(new IngestFile { Source = path, RelativePath = relative, SourceSize = new FileInfo(path).Length });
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
            file.DestinationSize = 0;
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
                long batchTotal = session.Files.Sum(item => item.SourceSize);
                long batchCopied = session.Files.Where(item => item.IsCopied).Sum(item => item.SourceSize);
                progress(new IngestProgress(index, session.Files.Count, file.RelativePath, "拷贝", directory,
                    0, file.SourceSize, batchCopied, batchTotal));
                // FileShare.Read 拒绝并发写源文件；只读打开，永不回写时间戳或删除源。
                await using var source = _openReadStream(file.Source);
                EnsureSourceIdentity(session);
                file.SourceSize = source.Length;
                await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    ownsTemporary = true;
                    // 保持纯顺序拷贝；不算哈希，不读回副本，不复核长度。
                    byte[] buffer = new byte[1024 * 1024];
                    long bytes = 0;
                    int count;
                    while ((count = await source.ReadAsync(buffer.AsMemory(), cancellation).ConfigureAwait(false)) > 0)
                    {
                        await output.WriteAsync(buffer.AsMemory(0, count), cancellation).ConfigureAwait(false);
                        bytes += count;
                        progress(new IngestProgress(index, session.Files.Count, file.RelativePath, "拷贝", directory,
                            bytes, file.SourceSize, batchCopied + bytes, batchTotal));
                    }
                    file.DestinationSize = bytes;
                    await output.FlushAsync(cancellation).ConfigureAwait(false);
                    output.Flush(flushToDisk: true);
                }
                // 仅记录本次已写字节数，不回读副本，也不把调用成功标为校验通过。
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
            if (version is not (1 or 2 or 3 or 4 or 5 or 6)) throw new IOException("不支持此收卡清单版本。");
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
            if (root.TryGetProperty("IsolationProjectionSkipped", out JsonElement isolationSkipped)
                && isolationSkipped.ValueKind is JsonValueKind.True or JsonValueKind.False)
                session.IsolationProjectionSkipped = isolationSkipped.GetBoolean();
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
                    Error = Text(value, "Error"), SortError = Text(value, "SortError"), CorruptBackup = Text(value, "CorruptBackup")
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
                if (version < 5 && file.IsCopied && (file.SourceSize < 0 || !(sourceDigestValid || awaitingSourceDigest)))
                    throw new IOException("清单缺少此阶段应有的完整源文件 SHA-256 指纹。");
                if (file.State == IngestState.Verified && (!sourceDigestValid || file.SourceSha256 != file.DestinationSha256
                    || file.SourceSize != file.DestinationSize))
                    throw new IOException("清单逐文件通过结论缺少一致的全量 SHA-256 或大小。");
                if (file.State is IngestState.Verifying) file.State = IngestState.Copied;
                session.Files.Add(file);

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
            MarkUnfinished(session);
            // 历史记录只读导入；后续保存只更新本应用拥有的收卡记录。
            session.ManifestPaths.Add(path);
            if (version >= 4 && string.Equals(Path.GetDirectoryName(path), _dataDirectory, PathComparison))
                session.OwnedManifestPaths[_dataDirectory] = path;
            RememberExtensionSortResults(session);
            IngestFinalLocations.Refresh(session);
            if (session.VerificationState is not (IngestVerificationState.Running or IngestVerificationState.Incomplete
                or IngestVerificationState.Passed or IngestVerificationState.Failed or IngestVerificationState.Skipped))
                session.VerificationState = IngestVerificationState.NotStarted;
            return session;
        });

        // 手动整理页沿用旧协调器；在保存/重开收卡记录时关联独立结果，确保视频也有真实落点。
        // 仅读取一次收尾的结果 JSON，不打开素材、不生成哈希，也不注册撤销入口。
        // 解析与两个候选目录（旧内部夹 + sorter-state\locations）都交给服务层 SortRecordReader，
        // 这里只做“这条记录归不归本轮”的判定和逐文件状态回填。
        private static void RememberExtensionSortResults(IngestSession session)
        {
            foreach (string directory in session.Directories)
            {
                foreach (string results in SortRecordReader.Directories(directory))
                {
                    if (!Directory.Exists(results)) continue;
                    EnsureNoLinks(results);
                    foreach (string path in SortRecordReader.Files(results))
                    {
                        if (session.SortManifestPaths.Contains(path, IngestFinalLocations.Comparer)) continue;
                        EnsureNoLinks(path);
                        SortRecord record = SortRecordReader.Read(path);
                        if (!SortRecordReader.BelongsTo(record, directory))
                            throw new IOException("后缀整理结果不属于当前目录：" + path);
                        bool belongs = false;
                        foreach (SortRecordFile outcome in record.Files)
                        {
                            IngestFile? file = session.Files.FirstOrDefault(item => item.IsCopied
                                && IngestFinalLocations.Comparer.Equals(item.CopyDestination, outcome.Source));
                            if (file is null) continue;
                            belongs = true;
                            file.SortHandled = outcome.Copied;
                            file.SortError = outcome.Error;
                        }
                        if (belongs)
                        {
                            session.SortManifestPaths.Add(path);
                            session.SortStatus = record.Message;
                        }
                    }
                }
            }
        }

        private async Task SaveManifestsAsync(IngestSession session)
        {
            session.ManifestError = string.Empty;
            try
            {
                if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_ROOT")))
                    session.IsolationProjectionSkipped = true;
                else
                {
                    RememberExtensionSortResults(session);
                    IngestFinalLocations.Refresh(session);
                }
            }
            catch (Exception error) { session.ManifestError = "整理结果关联失败：" + error.Message + "\n"; }
            if (session.IsolationProjectionSkipped && session.VerificationState == IngestVerificationState.NotStarted)
                session.VerificationState = IngestVerificationState.Skipped;
            if (session.VerificationState is not (IngestVerificationState.Running or IngestVerificationState.Incomplete
                or IngestVerificationState.Passed or IngestVerificationState.Failed or IngestVerificationState.Skipped))
                session.VerificationState = IngestVerificationState.NotStarted;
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
                        Version = 6, VerificationPolicy = session.VerificationState == IngestVerificationState.Skipped ? "None" : "Legacy", session.Options, session.SkippedXml, session.SkippedThumbnails, session.SkippedSystem,
                        session.SkippedSystemUncountedDirectories, session.SkippedSummary, session.SortStatus, session.SortManifestPaths,
                        SourceFingerprintStage = "按原始字节拷贝，可选按后缀整理；本轮不计算哈希、不校验内容", session.Id,
                        session.SourceRoot, session.SourceVolumeIdentity, session.SourceChanged, session.StartedAt, UpdatedAt = _now(),
                        session.ExplicitDestination, session.EnumerationComplete, session.Cancelled, session.Error,
                        session.IsolationProjectionSkipped,
                        session.CopyFinished, session.CopiedCount, session.AllCopied,
                        VerificationState = session.VerificationState.ToString(), session.VerificationError,
                        DateDirectories = session.Directories, PreviousManifests = previous,
                        Files = session.Files.Select(file => new { file.Source, file.RelativePath, file.Destination,
                            file.CopyDestination, file.SortHandled, file.SortError, file.FinalPaths, file.SortCandidates,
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
