#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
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

    internal enum IngestState { Pending, Copying, Copied, Verifying, Verified, Corrupt, Conflict, Failed, Cancelled, Unsupported, Missing }
    internal enum IngestVerificationState { NotStarted, Running, Passed, Failed, Incomplete, Skipped }

    internal sealed class IngestFile
    {
        public string FileId { get; init; } = Guid.NewGuid().ToString("N");
        public string PublishedPath { get; set; } = string.Empty;
        public string PublishedIdentity { get; set; } = string.Empty;
        public string SourceIdentity { get; set; } = string.Empty;
        public long SourceLastWriteTimeUtcTicks { get; set; }
        public List<string> BoundManifests { get; } = new();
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
        public bool CanRetry => !IsDirectory && State is IngestState.Failed or IngestState.Cancelled or IngestState.Conflict or IngestState.Corrupt or IngestState.Missing;
        public string ResultText => State switch
        {
            IngestState.Verified => "已拷入并校验通过",
            IngestState.Conflict => "同路径冲突，未覆盖",
            IngestState.Failed => "失败",
            IngestState.Missing => "副本缺失，请核对后补拷",
            IngestState.Cancelled => "已取消／未拷入",
            IngestState.Unsupported => "重解析点不读取，未拷入",
            IngestState.Copying => "正在拷贝",
            IngestState.Copied when Error.StartsWith("校验未完成", StringComparison.Ordinal) => "校验未完成",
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
        public bool ReadOnly { get; init; }
        public string LocationError { get; set; } = string.Empty;
        public bool IsolationProjectionSkipped { get; set; }
        public bool CopyFinished { get; set; }
        public IngestVerificationState VerificationState { get; set; } = IngestVerificationState.NotStarted;
        public string VerificationError { get; set; } = string.Empty;
        public int CopiedCount => Files.Count(file => file.IsCopied);
        public bool AllCopied => CopyFinished && EnumerationComplete && (Error.Length == 0 || SourceChanged)
            && ManifestError.Length == 0 && Files.Count != 0
            && Files.All(file => file.IsCopied);
        public bool CanContinueVerification => CopyFinished && VerificationState is IngestVerificationState.Incomplete or IngestVerificationState.Failed;
        public bool AllVerified => AllCopied && !ReadOnly && !SourceChanged && VerificationState == IngestVerificationState.Passed
            && LocationError.Length == 0 && SortProjectionError.Length == 0 && ManifestPaths.Count > 0
            && Files.All(file => file.State == IngestState.Verified);
    }

    internal sealed record IngestProgress(int Index, int Total, string RelativePath, string Phase, string Directory,
        long BytesCopied = 0, long TotalBytes = 0, long BatchCopiedBytes = 0, long BatchTotalBytes = 0, double? TerminalPercent = null,
        bool FileCompleted = false, string FileState = "", long? FileSize = null, int VerifiedCount = 0);

    internal sealed class IngestProgressBuffer
    {
        private readonly object _gate = new();
        private IngestProgress? _latest;
        private readonly Queue<IngestProgress> _completed = new();
        private int _completedCount;
        public void Report(IngestProgress progress)
        {
            lock (_gate)
            {
                _latest = progress;
                if (progress.FileCompleted)
                {
                    _completed.Enqueue(progress with { Index = ++_completedCount });
                    while (_completed.Count > 240) _completed.Dequeue();
                }
            }
        }
        public IngestProgress? Take() { lock (_gate) { var value = _latest; _latest = null; return value; } }
        public IngestProgress[] DrainCompleted()
        {
            lock (_gate)
            {
                if (_completed.Count == 0) return Array.Empty<IngestProgress>();
                var items = _completed.ToArray();
                _completed.Clear();
                return items;
            }
        }
        public void Clear() { lock (_gate) { _latest = null; _completed.Clear(); _completedCount = 0; } }
    }

    internal sealed partial class CardIngestService
    {
        internal static string DefaultDestinationRoot
        {
            get
            {
                string? configured = Environment.GetEnvironmentVariable("MEDIATOOLS_INGEST_DESTINATION_ROOT");
                if (!string.IsNullOrWhiteSpace(configured)) return Path.GetFullPath(configured);
                string pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
                if (string.IsNullOrWhiteSpace(pictures)) pictures = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (string.IsNullOrWhiteSpace(pictures)) pictures = AppContext.BaseDirectory;
                return Path.Combine(pictures, "素材工作台", "收卡");
            }
        }
        private const int DefaultCopyChunkBytes = 4 * 1024 * 1024;
        // 小文件（< 2 MiB，如 Sony XML 边车/缩略图/照片）走 4 路并发；大文件走可配置的 2/4 路动态补位队列。
        private const long SmallFileThresholdBytes = 2 * 1024 * 1024;
        private const int SmallFileMaxConcurrency = 4;
        internal int CopyChunkBytes { get; set; } = DefaultCopyChunkBytes;
        internal const FileOptions StagingStreamOptions = FileOptions.Asynchronous | FileOptions.SequentialScan;
        // 0=按目标盘自动选择：机械盘 1 路、固态盘 4 路、未知盘保守 2 路；非 0 为显式路数（1..8，自测与基准使用）。
        internal int LargeFileParallelism { get; set; }

        internal static int SelectLargeFileParallelism(int configured, bool? incursSeekPenalty)
        {
            if (configured > 0) return Math.Clamp(configured, 1, 8);
            if (incursSeekPenalty == true) return 1;
            return incursSeekPenalty == false ? 4 : 2;
        }

        private readonly record struct DestinationDriveVerdict(string Root, string Kind, bool? IncursSeekPenalty, string Detail);

        private static DestinationDriveVerdict ProbeDestinationDrive(string directory)
        {
            string root = string.Empty;
            try
            {
                root = Path.GetPathRoot(Path.GetFullPath(directory)) ?? string.Empty;
                if (root.Length < 3 || root[1] != ':') return new DestinationDriveVerdict(root, "未知", null, "无本地盘符");
                IntPtr handle = CreateFileW(@"\\.\" + root.TrimEnd('\\'), 0, 7, IntPtr.Zero, 3, 0, IntPtr.Zero);
                if (handle == new IntPtr(-1))
                    return new DestinationDriveVerdict(root, "未知", null, "CreateFile失败 Win32=" + Marshal.GetLastWin32Error());
                try
                {
                    byte[] input = new byte[12];
                    BitConverter.GetBytes((uint)7).CopyTo(input, 0);
                    BitConverter.GetBytes((uint)0).CopyTo(input, 4);
                    byte[] output = new byte[16];
                    if (!DeviceIoControl(handle, 0x002D1400, input, input.Length, output, output.Length, out int returned, IntPtr.Zero)
                        || returned < 9)
                        return new DestinationDriveVerdict(root, "未知", null, "性能查询失败 Win32=" + Marshal.GetLastWin32Error());
                    bool seekPenalty = output[8] != 0;
                    return new DestinationDriveVerdict(root, seekPenalty ? "HDD" : "SSD", seekPenalty,
                        seekPenalty ? "seekPenalty=true" : "seekPenalty=false");
                }
                finally { CloseHandle(handle); }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                or DllNotFoundException or EntryPointNotFoundException or ArgumentException or NotSupportedException)
            {
                return new DestinationDriveVerdict(root, "未知", null, "探测异常=" + error.GetType().Name);
            }
        }

        private sealed class CopyBatchContext
        {
            private static readonly long RateSampleIntervalTicks = Stopwatch.Frequency / 10;
            private static readonly double MillisecondsPerTick = 1000.0 / Stopwatch.Frequency;
            private static readonly double TicksPerSecond = Stopwatch.Frequency;
            private long _copiedBytes;
            private int _completedFiles;
            private long _copyStartedTick;
            private long _copyFinishedTick;
            private int _activeCopies;
            private int _maxActiveCopies;
            private long _lastSampleTick;
            private readonly object _rateGate = new();
            private readonly List<(long Tick, long Bytes)> _rateSamples = new();
            private double _peakWindow250BytesPerSecond;
            private double _peakWindow1000BytesPerSecond;
            public long TotalBytes { get; }
            public int TotalFiles { get; }
            public string PreparedDirectory { get; }
            public object SessionGate { get; } = new();
            public CopyBatchContext(long totalBytes, int totalFiles, string preparedDirectory)
            {
                TotalBytes = totalBytes;
                TotalFiles = totalFiles;
                PreparedDirectory = preparedDirectory;
            }
            public void MarkCopyStarted() => _copyStartedTick = Stopwatch.GetTimestamp();
            public void MarkCopyFinished()
            {
                _copyFinishedTick = Stopwatch.GetTimestamp();
                double elapsedSeconds = (_copyFinishedTick - _copyStartedTick) * MillisecondsPerTick / 1000.0;
                long bytes = Volatile.Read(ref _copiedBytes);
                if (TotalBytes > 0 && bytes > TotalBytes) bytes = TotalBytes;
                if (elapsedSeconds <= 0.005 || bytes <= 0) return;
                double fallbackRate = bytes / elapsedSeconds;
                lock (_rateGate)
                {
                    if (fallbackRate > _peakWindow1000BytesPerSecond) _peakWindow1000BytesPerSecond = fallbackRate;
                    if (fallbackRate > _peakWindow250BytesPerSecond) _peakWindow250BytesPerSecond = fallbackRate;
                }
            }
            public long CopyStartTick => _copyStartedTick != 0 ? _copyStartedTick : Stopwatch.GetTimestamp();
            public long CopyEndTick => _copyFinishedTick != 0 ? _copyFinishedTick : Stopwatch.GetTimestamp();
            public double CopyElapsedMs => (CopyEndTick - CopyStartTick) * MillisecondsPerTick;
            public double PeakMiB250ms => _peakWindow250BytesPerSecond / 1048576.0;
            public double PeakMiB1000ms => _peakWindow1000BytesPerSecond / 1048576.0;
            public int MaxActiveCopies => Volatile.Read(ref _maxActiveCopies);
            public void BeginFileCopy()
            {
                int active = Interlocked.Increment(ref _activeCopies);
                int current = Volatile.Read(ref _maxActiveCopies);
                while (active > current)
                {
                    int observed = Interlocked.CompareExchange(ref _maxActiveCopies, active, current);
                    if (observed == current) break;
                    current = observed;
                }
            }
            public void EndFileCopy() => Interlocked.Decrement(ref _activeCopies);
            public long AddCopiedBytes(long delta)
            {
                long next = Interlocked.Add(ref _copiedBytes, delta);
                if (Stopwatch.GetTimestamp() - Volatile.Read(ref _lastSampleTick) >= RateSampleIntervalTicks)
                    SampleRate();
                return TotalBytes > 0 ? Math.Min(next, TotalBytes) : next;
            }
            private void SampleRate()
            {
                long now = Stopwatch.GetTimestamp();
                lock (_rateGate)
                {
                    if (now - _lastSampleTick < RateSampleIntervalTicks) return;
                    _lastSampleTick = now;
                    long bytes = Volatile.Read(ref _copiedBytes);
                    if (TotalBytes > 0 && bytes > TotalBytes) bytes = TotalBytes;
                    _rateSamples.Add((now, bytes));
                    while (_rateSamples.Count > 2 && now - _rateSamples[1].Tick > 2 * RateSampleIntervalTicks * 10)
                        _rateSamples.RemoveAt(0);
                    UpdatePeakWindow(now, bytes, 0.25, ref _peakWindow250BytesPerSecond);
                    UpdatePeakWindow(now, bytes, 1.0, ref _peakWindow1000BytesPerSecond);
                }
            }
            private void UpdatePeakWindow(long now, long bytes, double minimumSeconds, ref double peak)
            {
                for (int index = 0; index < _rateSamples.Count - 1; index++)
                {
                    double span = (now - _rateSamples[index].Tick) / TicksPerSecond;
                    if (span < minimumSeconds) continue;
                    double rate = (bytes - _rateSamples[index].Bytes) / span;
                    if (rate > peak) peak = rate;
                    break;
                }
            }
            public long CurrentCopiedBytes
            {
                get
                {
                    long value = Volatile.Read(ref _copiedBytes);
                    return TotalBytes > 0 ? Math.Min(value, TotalBytes) : value;
                }
            }
            public int IncrementCompleted() => Interlocked.Increment(ref _completedFiles);
            public int CurrentCompleted => Volatile.Read(ref _completedFiles);
        }

        private readonly string _destinationRoot;
        private readonly string _destinationTemplate;
        private readonly Func<DateTimeOffset> _now;
        private readonly Func<string, string> _readSourceIdentity;
        private readonly Func<string, FileStream> _openReadStream;
        private readonly Func<string, FileStream>? _customStagingStream;
        private readonly bool _nativeProductionIo;
        private sealed class SourceCardChangedException : IOException
        {
            public SourceCardChangedException(string message) : base(message) { }
            public SourceCardChangedException(string message, Exception inner) : base(message, inner) { }
        }
        private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        public CardIngestService(string? destinationRoot = null, Func<DateTimeOffset>? now = null,
            Func<string, string>? readSourceIdentity = null, Func<string, FileStream>? openReadStream = null,
            string? dataDirectory = null, Func<string, FileStream>? createStagingStream = null,
            string? destinationTemplate = null)
        {
            _dataDirectory = Path.Combine(Path.GetFullPath(dataDirectory ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MediaTools", "MediaTools.WinUI")), "Ingest");
            _destinationRoot = Path.GetFullPath(destinationRoot ?? DefaultDestinationRoot);
            _destinationTemplate = IngestPathTemplate.NormalizeTemplate(destinationTemplate);
            _now = now ?? (() => DateTimeOffset.Now);
            _readSourceIdentity = readSourceIdentity ?? ReadWindowsVolumeIdentity;
            _openReadStream = openReadStream ?? CreateReadStream;
            _customStagingStream = createStagingStream;
            // 仅显式注入测试流/身份的夹具保留 C# 回调接缝；默认生产入口使用 Rust ingest.copy.file。
            _nativeProductionIo = readSourceIdentity is null && openReadStream is null && createStagingStream is null;
        }

        private static FileStream CreateReadStream(string path) => new(path, FileMode.Open, FileAccess.Read,
            FileShare.Read, 0, FileOptions.Asynchronous | FileOptions.SequentialScan);

        private FileStream OpenStagingStream(string path, long expectedSize)
        {
            if (_customStagingStream is not null) return _customStagingStream(path);
            return new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 0,
                Options = StagingStreamOptions,
                PreallocationSize = expectedSize > 0 ? expectedSize : 0
            });
        }

        [DllImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetVolumeInformation(string root, IntPtr volumeName, uint volumeNameSize,
            out uint serial, out uint maximumComponentLength, out uint flags, IntPtr fileSystemName, uint fileSystemNameSize);

        [DllImport("kernel32.dll", EntryPoint = "GetVolumeNameForVolumeMountPointW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetVolumeNameForVolumeMountPoint(string root, StringBuilder volumeName, uint capacity);

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeviceIoControl(IntPtr handle, uint code, byte[] input, int inputSize,
            byte[] output, int outputSize, out int returned, IntPtr overlapped);

        [DllImport("kernel32.dll", EntryPoint = "CloseHandle", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);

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

        private void EnsureSourceIdentity(IngestSession session, object? sessionGate = null)
        {
            try
            {
                string identity = _readSourceIdentity(session.SourceRoot);
                if (string.IsNullOrWhiteSpace(identity)) throw new IOException("卷身份为空。");
                if (sessionGate is not null)
                {
                    lock (sessionGate) ApplyIdentity(session, identity);
                }
                else ApplyIdentity(session, identity);
            }
            catch (Exception error)
            {
                string message = "源卡不在或源卡身份已经变化，请插回原卡继续，不能用另一张卡续本批。" + error.Message;
                MediaTools.Core.Logging.AppLog.Error("收卡", "源卡身份校验失败 源=" + session.SourceRoot + " 类型=" + error.GetType().FullName, error);
                if (sessionGate is not null)
                {
                    lock (sessionGate) { session.SourceChanged = true; session.Error = message; }
                }
                else { session.SourceChanged = true; session.Error = message; }
                throw new SourceCardChangedException(message, error);
            }
        }

        private static void ApplyIdentity(IngestSession session, string identity)
        {
            if (session.SourceVolumeIdentity.Length == 0) session.SourceVolumeIdentity = identity;
            else if (session.SourceVolumeIdentity != identity) throw new IOException("当前盘符已属于另一张卡。");
            if (session.SourceChanged) session.Error = string.Empty;
            session.SourceChanged = false;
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

        public string GetDestination(DateTimeOffset now, string? project = null)
            => IngestPathTemplate.Resolve(_destinationRoot, _destinationTemplate, now, project);

        public Task<IngestSession> StartAsync(string sourceRoot, string expectedDestination,
            Action<IngestProgress> progress, CancellationToken cancellation,
            string? explicitDestination = null, IngestOptions? options = null) => Task.Run(async () =>
        {
            long startTick = Stopwatch.GetTimestamp();
            long enumeratedTick = 0, planSavedTick = 0, finishTick = 0;
            CopyBatchContext? batch = null;
            DestinationDriveVerdict verdict = default;
            int largeConcurrency = 0;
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
                enumeratedTick = Stopwatch.GetTimestamp();
                foreach (var item in session.Files)
                    item.Destination = item.CopyDestination = Path.Combine(initial, Path.GetFileName(item.Source));
                // 首件发布前持久化枚举和计划。中途退出时，未发布项按可重试处理，不认领同名文件。
                await SaveManifestsAsync(session).ConfigureAwait(false);
                if (session.ManifestError.Length > 0) throw new IOException(session.ManifestError);
                planSavedTick = Stopwatch.GetTimestamp();
                long totalBytes = session.Files.Sum(item => item.SourceSize);
                verdict = ProbeDestinationDrive(initial);
                largeConcurrency = SelectLargeFileParallelism(LargeFileParallelism, verdict.IncursSeekPenalty);
                batch = new CopyBatchContext(totalBytes, session.Files.Count, initial);
                object progressGate = new();
                Action<IngestProgress> safeProgress = update =>
                {
                    lock (progressGate) progress(update with { BatchCopiedBytes = batch.CurrentCopiedBytes });
                };

                // 无同名冲突的小文件继续 4 路并发；大文件按目标盘自动选路（HDD 1 / SSD 4 / 未知 2）动态补位；
                // 同名项保留顺序执行，保证首个占用目标、后续冲突的判定稳定。
                var destCounts = new Dictionary<string, int>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                foreach (var item in session.Files)
                {
                    if (item.IsDirectory || item.State != IngestState.Pending) continue;
                    destCounts[item.Destination] = destCounts.TryGetValue(item.Destination, out int c) ? c + 1 : 1;
                }
                var smallParallel = new List<(IngestFile File, int Slot)>();
                var largeParallel = new List<(IngestFile File, int Slot)>();
                var sequential = new List<(IngestFile File, int Slot)>();
                for (int index = 0; index < session.Files.Count; index++)
                {
                    IngestFile item = session.Files[index];
                    if (item.State != IngestState.Pending) continue;
                    bool uniqueDest = destCounts.TryGetValue(item.Destination, out int count) && count == 1;
                    if (!item.IsDirectory && uniqueDest && item.SourceSize < SmallFileThresholdBytes)
                        smallParallel.Add((item, index + 1));
                    else if (!item.IsDirectory && uniqueDest)
                        largeParallel.Add((item, index + 1));
                    else
                        sequential.Add((item, index + 1));
                }
                if (smallParallel.Count == 1)
                {
                    sequential.Insert(0, smallParallel[0]);
                    smallParallel.Clear();
                }

                batch.MarkCopyStarted();
                if (smallParallel.Count > 1)
                    await CopyEntriesAsync(session, smallParallel, SmallFileMaxConcurrency, safeProgress, cancellation, batch).ConfigureAwait(false);

                if (largeParallel.Count > 0)
                    await CopyEntriesAsync(session, largeParallel, largeConcurrency, safeProgress, cancellation, batch).ConfigureAwait(false);

                foreach (var entry in sequential)
                {
                    cancellation.ThrowIfCancellationRequested();
                    await CopyOneAsync(session, entry.File, entry.Slot, safeProgress, cancellation, batch: batch,
                        userCancellation: cancellation).ConfigureAwait(false);
                }
                cancellation.ThrowIfCancellationRequested();
                session.CopyFinished = true;
                batch.MarkCopyFinished();
            }
            catch (OperationCanceledException error) when (cancellation.IsCancellationRequested)
            {
                session.Cancelled = true;
                session.CopyFinished = session.EnumerationComplete && session.Error.Length == 0
                    && session.Files.All(file => file.IsCopied);
                if (session.CopyFinished) session.VerificationState = IngestVerificationState.Incomplete;
                MediaTools.Core.Logging.AppLog.Warn("收卡", "批次被调用者主动取消（非内部故障） 源=" + session.SourceRoot, error);
            }
            catch (Exception error)
            {
                session.Cancelled = false;
                session.Error = DescribeError(error);
                if (error is SourceCardChangedException)
                    MediaTools.Core.Logging.AppLog.Warn("收卡", "批次因源卡变化中止（非调用者取消） 源=" + session.SourceRoot + " 类型=" + error.GetType().FullName, error);
                else
                    MediaTools.Core.Logging.AppLog.Error("收卡", "批次内部故障（非调用者取消） 源=" + session.SourceRoot + " 类型=" + error.GetType().FullName, error);
            }
            finally
            {
                MarkUnfinished(session);
                await SaveManifestsAsync(session).ConfigureAwait(false);
                finishTick = Stopwatch.GetTimestamp();
                LogBatchSummary(session, batch, verdict, largeConcurrency, startTick, enumeratedTick, planSavedTick, finishTick);
            }
            return session;
        });

        private void LogBatchSummary(IngestSession session, CopyBatchContext? batch, DestinationDriveVerdict verdict,
            int largeConcurrency, long startTick, long enumeratedTick, long planSavedTick, long finishTick)
        {
            try
            {
                static double Milliseconds(long from, long to)
                    => to > from ? (to - from) * 1000.0 / Stopwatch.Frequency : 0;
                long plannedBytes = batch?.TotalBytes ?? session.Files.Sum(file => file.SourceSize);
                long copiedBytes = batch?.CurrentCopiedBytes ?? session.Files.Where(file => file.IsCopied).Sum(file => file.SourceSize);
                double copyMs = batch?.CopyElapsedMs ?? 0;
                double totalMs = Milliseconds(startTick, finishTick);
                double enumerationMs = enumeratedTick != 0 ? Milliseconds(startTick, enumeratedTick) : 0;
                double planMs = enumeratedTick != 0 && planSavedTick != 0 ? Milliseconds(enumeratedTick, planSavedTick) : 0;
                double copyMiBps = copyMs > 0 ? copiedBytes / 1048576.0 / (copyMs / 1000.0) : 0;
                double totalMiBps = totalMs > 0 ? copiedBytes / 1048576.0 / (totalMs / 1000.0) : 0;
                string mode = LargeFileParallelism > 0 ? "显式" : "自动";
                string drive = batch is null
                    ? "未探测"
                    : $"{verdict.Root}({verdict.Kind},{verdict.Detail},大文件{mode}{largeConcurrency}路)";
                string writeMode = batch is null ? "未探测" : "缓存(全部文件)";
                string result = session.Error.Length > 0 ? "错误=" + OneLine(session.Error)
                    : session.Cancelled ? "已取消"
                    : session.ManifestError.Length > 0 ? "清单错误=" + OneLine(session.ManifestError)
                    : session.CopyFinished ? "拷贝完成" : "未完成";
                string target = session.Directories.Count > 0 ? session.Directories[0] : batch?.PreparedDirectory ?? string.Empty;
                MediaTools.Core.Logging.AppLog.Info("收卡", "汇总 "
                    + $"文件数={session.Files.Count} 已发布={session.Files.Count(file => file.IsCopied)} 总字节={plannedBytes} 已拷字节={copiedBytes} "
                    + $"拷贝耗时ms={copyMs:0.0} 全流程ms={totalMs:0.0} 枚举ms={enumerationMs:0.0} 首存清单ms={planMs:0.0} "
                    + $"平均MB/s={copyMiBps:0.0} 全流程平均MB/s={totalMiBps:0.0} "
                    + $"峰值1sMB/s={batch?.PeakMiB1000ms ?? 0:0.0} 峰值0.25sMB/s={batch?.PeakMiB250ms ?? 0:0.0} "
                    + $"大文件并发={largeConcurrency}({mode}) 小文件并发={SmallFileMaxConcurrency} 实测最大并发={batch?.MaxActiveCopies ?? 0} "
                    + $"目标盘判定={drive} 写入策略={writeMode} 源={session.SourceRoot} 目标={target} 结果={result}");
            }
            catch { /* 计时日志失败不得影响收卡主流程。 */ }
        }

        private static string OneLine(string text)
            => text.Replace('\r', ' ').Replace('\n', ' ').Trim();

        private static string DescribeError(Exception error)
        {
            string text = error.Message;
            if (error.InnerException is Exception inner && inner.Message.Length > 0
                && text.IndexOf(inner.Message, StringComparison.Ordinal) < 0)
                text += " ← " + inner.GetType().Name + ": " + inner.Message;
            return text;
        }

        private static bool IsUserCancellation(CancellationToken cancellation, CancellationToken userCancellation)
            => userCancellation.CanBeCanceled
                ? userCancellation.IsCancellationRequested
                : cancellation.IsCancellationRequested;

        private static string UnfinishedFaultReason(IngestSession session)
        {
            if (session.Error.Length > 0) return session.Error;
            if (session.ManifestError.Trim().Length > 0) return session.ManifestError.Trim();
            if (session.SourceChanged) return "源卡不在或源卡身份已经变化，未拷入。";
            return "本次未拷入：批次因内部故障未完成。";
        }

        private async Task CopyEntriesAsync(IngestSession session, IReadOnlyList<(IngestFile File, int Slot)> entries,
            int concurrency, Action<IngestProgress> safeProgress, CancellationToken cancellation, CopyBatchContext batch)
        {
            if (entries.Count == 0) return;
            if (concurrency <= 1 || entries.Count == 1)
            {
                foreach (var entry in entries)
                {
                    cancellation.ThrowIfCancellationRequested();
                    await CopyOneAsync(session, entry.File, entry.Slot, safeProgress, cancellation, batch: batch,
                        userCancellation: cancellation).ConfigureAwait(false);
                }
                return;
            }
            using var parallelCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            SourceCardChangedException? cardAbort = null;
            Exception? workerFailure = null;
            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = concurrency,
                CancellationToken = parallelCts.Token
            };
            try
            {
                await Parallel.ForEachAsync(entries, parallelOptions, async (entry, ct) =>
                {
                    try
                    {
                        await CopyOneAsync(session, entry.File, entry.Slot, safeProgress, ct, batch: batch,
                            userCancellation: cancellation).ConfigureAwait(false);
                    }
                    catch (SourceCardChangedException error)
                    {
                        Interlocked.CompareExchange(ref cardAbort, error, null);
                        parallelCts.Cancel();
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception error)
                    {
                        if (Interlocked.CompareExchange(ref workerFailure, error, null) is null)
                        {
                            MediaTools.Core.Logging.AppLog.Error("收卡", "并行 worker 内部故障（非调用者取消） 文件=" + entry.File.RelativePath, error);
                            parallelCts.Cancel();
                        }
                    }
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (workerFailure is not null)
            {
                ExceptionDispatchInfo.Capture(workerFailure).Throw();
            }
            catch (OperationCanceledException) when (cardAbort is not null)
            {
                throw cardAbort;
            }
            if (workerFailure is not null) ExceptionDispatchInfo.Capture(workerFailure).Throw();
            if (cardAbort is not null) throw cardAbort;
        }

        public Task RetryAsync(IngestSession session, IngestFile file,
            Action<IngestProgress> progress, CancellationToken cancellation) => Task.Run(async () =>
        {
            await session.OperationGate.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                if (session.ReadOnly || session.LocationError.Length > 0 || session.SortProjectionError.Length > 0)
                    throw new IOException("历史记录缺少可靠的归属或落点，不能自动补拷。");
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
                        IngestFinalLocations.Refresh(session);
                        if (session.SortProjectionError.Length > 0 || !file.RepairablePaths.Contains(file.Destination)
                            || !session.Directories.Any(directory => IngestFinalLocations.Within(directory, file.Destination)))
                            throw new IOException("此最终位置不是本批创建的副本，拒绝重拷覆盖。");
                    }
                    await CopyOneAsync(session, file, session.Files.IndexOf(file) + 1, progress, cancellation,
                        userCancellation: cancellation).ConfigureAwait(false);
                    session.CopyFinished = session.EnumerationComplete && !session.Files.Any(item => item.State is IngestState.Pending or IngestState.Cancelled);
                }
                catch (OperationCanceledException error) when (cancellation.IsCancellationRequested)
                {
                    session.Cancelled = true;
                    MediaTools.Core.Logging.AppLog.Warn("收卡", "补拷被调用者主动取消 文件=" + file.RelativePath, error);
                }
                catch (Exception error)
                {
                    session.Cancelled = false;
                    if (file.State != IngestState.Corrupt) file.State = IngestState.Failed;
                    file.Error = DescribeError(error);
                    MediaTools.Core.Logging.AppLog.Error("收卡", "补拷内部故障 文件=" + file.RelativePath + " 类型=" + error.GetType().FullName, error);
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
            CancellationToken cancellation, CancellationToken userCancellation = default)
        {
            // 排队时取消也要等前一写者归还账本，避免并发写回错乱的快照。
            await session.OperationGate.WaitAsync().ConfigureAwait(false);
            try
            {
                cancellation.ThrowIfCancellationRequested();
                if (session.ReadOnly || session.LocationError.Length > 0) throw new IOException("请先核对本批的文件位置和归属。");
                EnsureSourceIdentity(session);
                ValidateRoots(session.SourceRoot, session.ExplicitDestination);
                if (!session.AllCopied) throw new InvalidOperationException("全部文件拷贝完成后才能校验。");
                IngestFinalLocations.Refresh(session);
                if (session.SortProjectionError.Length > 0) throw new IOException(session.SortProjectionError);
                session.VerificationState = IngestVerificationState.Running;
                session.VerificationError = string.Empty;
                var pending = session.Files.Where(file => !file.IsDirectory).ToArray();
                long batchTotal = pending.Sum(file => file.SourceSize);
                long batchProcessed = 0;
                int index = 0;
                int passed = 0;
                bool incomplete = false;
                foreach (IngestFile file in pending)
                {
                    cancellation.ThrowIfCancellationRequested();
                    index++;
                    EnsureSourceIdentity(session);
                    string[] targets = file.FinalPaths.Count > 0 ? file.FinalPaths.ToArray() : new[] { file.Destination };
                    string? failedPath = null;
                    long read = 0, expected = 0, effective = 0;
                    int targetIndex = 0;
                    var nextState = IngestState.Verified;
                    Sha256VerificationResult? completed = null;
                    var creation = file.DestinationCreationTimeUtcTicks;
                    var written = file.DestinationLastWriteTimeUtcTicks;
                    var attributes = file.DestinationAttributes;
                    foreach (string path in targets)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        string directory = Path.GetDirectoryName(path) ?? string.Empty;
                        read = expected = 0;
                        try
                        {
                            EnsureNoLinks(file.Source);
                            EnsureNoLinks(path);
                            if (!IngestFinalLocations.Within(session.SourceRoot, file.Source)
                                || !session.Directories.Any(directory => IngestFinalLocations.Within(directory, path)))
                                throw new IOException("校验路径越出本批源卡或目的地。");
                            if (_nativeProductionIo)
                            {
                                progress(new IngestProgress(index, pending.Length, file.RelativePath,
                                    "原卡 SHA-256 校验", directory, 0, file.SourceSize, batchProcessed, batchTotal, FileSize: file.SourceSize));
                                var native = IngestNativeBridge.Execute<IngestNativeBridge.VerifyFileRequest, IngestNativeBridge.VerifyFileResponse>(
                                    "ingest.verify.file", new IngestNativeBridge.VerifyFileRequest
                                    {
                                        SourcePath = file.Source,
                                        DestinationPath = path,
                                        SourceIdentity = file.SourceIdentity,
                                        CheckDestinationIdentity = file.RepairablePaths.Contains(path) ? file.PublishedIdentity : null,
                                        ExpectedSourceLastWrite = file.SourceLastWriteTimeUtcTicks
                                    }, () => cancellation.IsCancellationRequested ? 1 : 0);
                                cancellation.ThrowIfCancellationRequested();
                                read = expected = native.SourceLength + native.DestinationLength;
                                expected = native.SourceLength + native.DestinationLength;
                                effective = (long)(file.SourceSize * (targetIndex + (native.Passed ? 1d : 0d)) / targets.Length);
                                if (native.Missing)
                                {
                                    var missing = new FileNotFoundException("找不到已发布的副本：" + path, path);
                                    throw missing;
                                }
                                if (!native.Passed && !native.Error.StartsWith("SHA-256 或文件长度不一致", StringComparison.Ordinal))
                                    throw new IOException(native.Error);
                                creation = native.DestinationCreationTicks;
                                written = native.DestinationLastWriteTicks;
                                attributes = (FileAttributes)native.DestinationAttributes;
                                completed = new Sha256VerificationResult(file.Source, path, native.SourceHash, native.DestinationHash,
                                    native.SourceLength, native.DestinationLength, native.Passed, native.Error);
                                if (native.Passed) { targetIndex++; continue; }
                                failedPath = path;
                                nextState = IngestState.Corrupt;
                                file.Error = completed.Message + "：" + path;
                            }
                            else
                            {
                            await using FileStream source = _openReadStream(file.Source);
                            RequireSource(file, source, verifying: true);
                            Sha256VerificationResult result = await Sha256IngestVerifier.VerifyAsync(source, file.Source, path, cancellation,
                                (bytes, total) =>
                                {
                                    read = bytes;
                                    expected = total;
                                    // 单项保留双读字节。批次按源文件计一次，多个落点均分这一份体量。
                                    double fraction = total > 0 ? (double)bytes / total : 0;
                                    effective = (long)(file.SourceSize * (targetIndex + fraction) / targets.Length);
                                    // 末块等待哈希和身份确认，随结果一次上报，避免重复计速。
                                    if (bytes == total && targetIndex == targets.Length - 1) return;
                                    progress(new IngestProgress(index, pending.Length, file.RelativePath,
                                        bytes <= file.SourceSize ? "原卡 SHA-256 校验" : "副本 SHA-256 校验",
                                        directory, bytes, total, batchProcessed + effective, batchTotal, FileSize: file.SourceSize));
                                },
                                _openReadStream, target =>
                                {
                                    if (file.RepairablePaths.Contains(path) && IngestFileIdentity.Read(target.SafeFileHandle) != file.PublishedIdentity)
                                        throw new IOException("当前副本身份已改变，拒绝将外来文件记作本批副本。");
                                    creation = File.GetCreationTimeUtc(target.SafeFileHandle).Ticks;
                                    written = File.GetLastWriteTimeUtc(target.SafeFileHandle).Ticks;
                                    attributes = File.GetAttributes(target.SafeFileHandle);
                                }).ConfigureAwait(false);
                            cancellation.ThrowIfCancellationRequested();
                            EnsureSourceIdentity(session);
                            completed = result;
                            if (result.Passed) { targetIndex++; continue; }
                            if (File.GetLastWriteTimeUtc(source.SafeFileHandle).Ticks != file.SourceLastWriteTimeUtcTicks)
                                throw new IOException("原卡文件已变更，不能判定副本损坏。");
                            failedPath = path;
                            nextState = IngestState.Corrupt;
                            file.Error = result.Message + "：" + path;
                            }
                        }
                        catch (SourceCardChangedException) { throw; }
                        catch (FileNotFoundException error) when (error.FileName is string missing && IngestFinalLocations.Comparer.Equals(path, missing))
                        {
                            failedPath = path;
                            nextState = IngestState.Missing;
                            file.Error = "找不到已发布的副本：" + path;
                            MediaTools.Core.Logging.AppLog.Error("收卡", "校验发现副本缺失 文件=" + file.RelativePath + " 路径=" + path, error);
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                        {
                            failedPath = path;
                            incomplete = true;
                            nextState = IngestState.Copied;
                            if (file.State != IngestState.Corrupt) file.Error = "校验未完成：" + DescribeError(error);
                            MediaTools.Core.Logging.AppLog.Error("收卡", "校验未完成 文件=" + file.RelativePath + " 路径=" + path
                                + " 类型=" + error.GetType().FullName, error);
                        }
                        break;
                    }
                    if (nextState != IngestState.Copied || file.State != IngestState.Corrupt)
                    {
                        if (failedPath is not null) file.Destination = failedPath;
                        else file.Error = string.Empty;
                        if (nextState is IngestState.Verified or IngestState.Corrupt && completed is { } digest)
                        {
                            file.SourceSha256 = digest.SourceHash;
                            file.DestinationSha256 = digest.DestinationHash;
                            file.DestinationSize = digest.DestinationLength;
                            file.DestinationCreationTimeUtcTicks = creation;
                            file.DestinationLastWriteTimeUtcTicks = written;
                            file.DestinationAttributes = attributes;
                        }
                        else file.SourceSha256 = file.DestinationSha256 = string.Empty;
                        file.State = nextState;
                    }
                    batchProcessed += effective;
                    if (file.State == IngestState.Verified) passed++;
                    string state = file.State switch
                    {
                        IngestState.Verified => "校验通过",
                        IngestState.Corrupt => "校验失败",
                        IngestState.Missing => "副本缺失",
                        _ => "校验未完成"
                    };
                    progress(new IngestProgress(index, pending.Length, file.RelativePath,
                        read > file.SourceSize ? "副本 SHA-256 校验" : state,
                        Path.GetDirectoryName(failedPath ?? targets[^1]) ?? string.Empty,
                        read, expected, batchProcessed, batchTotal, FileCompleted: true, FileState: state, FileSize: file.SourceSize, VerifiedCount: passed));
                }
                session.VerificationState = incomplete ? IngestVerificationState.Incomplete : session.Files.All(file => file.IsDirectory || file.State == IngestState.Verified)
                    ? IngestVerificationState.Passed : IngestVerificationState.Failed;
                if (session.AllVerified && !IngestResultPresentation.CanContinueSorting(session)) session.Cancelled = false;
                if (incomplete) session.VerificationError = "部分文件无法完整读取，请解除占用或插回原卡后重新校验全批。";
                if (session.VerificationState == IngestVerificationState.Failed)
                    session.VerificationError = "存在 SHA-256 校验失败项目，可单项重拷后重新校验。";
            }
            catch (SourceCardChangedException error)
            {
                session.VerificationState = IngestVerificationState.Incomplete;
                session.VerificationError = "校验未完成：" + error.Message;
                MediaTools.Core.Logging.AppLog.Warn("收卡", "校验因源卡变化中断", error);
            }
            catch (IOException error)
            {
                session.VerificationState = IngestVerificationState.Incomplete;
                session.VerificationError = "校验未完成：" + error.Message;
                MediaTools.Core.Logging.AppLog.Error("收卡", "校验因 IO 故障中断 类型=" + error.GetType().FullName, error);
                throw;
            }
            catch (OperationCanceledException error)
            {
                session.VerificationState = IngestVerificationState.Incomplete;
                if (IsUserCancellation(cancellation, userCancellation))
                {
                    session.VerificationError = "校验中断，下次会重新校验全批文件。";
                    MediaTools.Core.Logging.AppLog.Warn("收卡", "校验被调用者主动取消", error);
                }
                else
                {
                    session.VerificationError = "校验被其他收卡写任务打断，下次会重新校验全批文件。";
                    MediaTools.Core.Logging.AppLog.Warn("收卡", "校验被内部中断（非调用者取消）", error);
                }
            }
            catch (Exception error)
            {
                session.VerificationState = IngestVerificationState.Failed;
                session.VerificationError = "校验未通过：" + error.Message;
                MediaTools.Core.Logging.AppLog.Error("收卡", "校验内部故障 类型=" + error.GetType().FullName, error);
                throw;
            }
            finally
            {
                try { await SaveManifestsAsync(session).ConfigureAwait(false); }
                finally { session.OperationGate.Release(); }
            }
        }

        internal static void RequireIsolatedPath(string path)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled && !global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(path))
                throw new IOException("收卡路径超出隔离目录。");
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

        internal static void EnsureNoLinks(string path)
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
                        else
                        {
                            var info = new FileInfo(path);
                            session.Files.Add(new IngestFile { Source = path, RelativePath = relative, SourceSize = info.Length,
                                SourceLastWriteTimeUtcTicks = info.LastWriteTimeUtc.Ticks });
                        }
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        complete = false;
                        MediaTools.Core.Logging.AppLog.Error("收卡", "枚举文件失败 路径=" + path
                            + " 类型=" + error.GetType().FullName, error);
                        session.Files.Add(new IngestFile { Source = path, RelativePath = relative,
                            State = IngestState.Failed, Error = "无法读取文件属性：" + DescribeError(error) });
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                complete = false;
                MediaTools.Core.Logging.AppLog.Error("收卡", "目录枚举不完整 路径=" + directory
                    + " 类型=" + error.GetType().FullName, error);
                session.Files.Add(new IngestFile { Source = directory,
                    RelativePath = Path.GetRelativePath(session.SourceRoot, directory), IsDirectory = true,
                    State = IngestState.Failed, Error = "目录枚举不完整：" + DescribeError(error) });
            }
            return complete;
        }

        private static void RequireSource(IngestFile file, FileStream source, bool verifying = false)
        {
            string identity = IngestFileIdentity.Read(source.SafeFileHandle);
            if (file.SourceSize != source.Length || (file.SourceIdentity.Length != 0 && file.SourceIdentity != identity)
                || (!verifying && File.GetLastWriteTimeUtc(source.SafeFileHandle).Ticks != file.SourceLastWriteTimeUtcTicks))
                throw new IOException("源文件自枚举后发生变化，请保留原卡并重新枚举。");
            file.SourceIdentity = identity;
        }

        private async Task CopyOneAsync(IngestSession session, IngestFile file, int index,
            Action<IngestProgress> progress, CancellationToken cancellation, long? previousBytes = null, long? totalBytes = null,
            CopyBatchContext? batch = null, CancellationToken userCancellation = default)
        {
            long timingStart = Stopwatch.GetTimestamp();
            long timingOpen = 0, timingFirstRead = 0, timingWrite = 0, timingPublish = 0;
            batch?.BeginFileCopy();
            bool replacing = file.State == IngestState.Corrupt;
            bool differentTarget = false;
            string originalDigest = file.DestinationSha256;
            long originalSize = file.DestinationSize;
            string temporary = string.Empty;
            string stagedIdentity = string.Empty;
            object? sessionGate = batch?.SessionGate;
            file.Error = string.Empty;
            file.SourceSha256 = file.DestinationSha256 = string.Empty;
            file.DestinationSize = 0;
            file.DestinationCreationTimeUtcTicks = file.DestinationLastWriteTimeUtcTicks = 0;
            file.DestinationAttributes = 0;
            try
            {
                cancellation.ThrowIfCancellationRequested();
                EnsureSourceIdentity(session, sessionGate);
                bool repairingSorted = replacing || file.FinalPaths.Count > 0 && (file.SortHandled
                    || !IngestFinalLocations.Comparer.Equals(file.Destination, file.CopyDestination));
                string directory;
                if (repairingSorted) directory = Path.GetDirectoryName(file.Destination)!;
                else if (batch is not null && session.ExplicitDestination is not null) directory = batch.PreparedDirectory;
                else if (sessionGate is not null) { lock (sessionGate) directory = PrepareDirectory(session); }
                else directory = PrepareDirectory(session);
                string destination = repairingSorted ? file.Destination
                    : Path.GetFullPath(Path.Combine(directory, Path.GetFileName(file.Source)));
                if (!repairingSorted) file.CopyDestination = destination;
                if (!IsWithin(directory, destination) || string.Equals(directory, destination, PathComparison))
                    throw new IOException("非法相对路径，未拷贝。");
                file.Destination = destination;
                EnsureNoLinks(file.Source);
                EnsureNoLinks(destination);
                if (!replacing && (File.Exists(destination) || Directory.Exists(destination)))
                {
                    file.State = IngestState.Conflict;
                    file.Error = "目标已有同路径项目，未读取内容、未覆盖；请人工处理冲突后逐项重拷。";
                    return;
                }
                string parent = Path.GetDirectoryName(destination) ?? throw new IOException("缺少目标父目录。");
                if (!Directory.Exists(parent))
                {
                    Directory.CreateDirectory(parent);
                    EnsureNoLinks(parent);
                }
                temporary = Path.Combine(parent, ".收卡-" + Guid.NewGuid().ToString("N") + ".tmp");
                file.State = IngestState.Copying;
                long batchTotal = batch?.TotalBytes ?? totalBytes ?? session.Files.Sum(item => item.SourceSize);
                long batchCopiedBase = batch?.CurrentCopiedBytes ?? previousBytes ?? session.Files.Where(item => item.IsCopied).Sum(item => item.SourceSize);
                int startIndex = batch is not null ? Math.Min(batch.TotalFiles, batch.CurrentCompleted + 1) : index;
                progress(new IngestProgress(startIndex, session.Files.Count, file.RelativePath, "拷贝", directory,
                    0, file.SourceSize, batchCopiedBase, batchTotal));
                if (_nativeProductionIo)
                {
                    await CopyOneNativeAsync(session, file, index, progress, cancellation, replacing, originalDigest,
                        directory, destination, temporary, batch, batchTotal, batchCopiedBase, startIndex, sessionGate,
                        () => { timingOpen = timingWrite = timingPublish = Stopwatch.GetTimestamp(); }).ConfigureAwait(false);
                    return;
                }
                // FileShare.Read 拒绝并发写源文件；只读打开，永不回写时间戳或删除源。
                await using var source = _openReadStream(file.Source);
                EnsureSourceIdentity(session, sessionGate);
                RequireSource(file, source);
                await using (var output = OpenStagingStream(temporary, file.SourceSize))
                {
                    stagedIdentity = IngestFileIdentity.Read(output.SafeFileHandle);
                    timingOpen = Stopwatch.GetTimestamp();
                    // 双缓冲异步流水线：读源卡与写目标盘并行重叠（4MB 对齐缓冲 + 预分配簇，去掉逐文件 FlushFileBuffers 磁盘停顿）。
                    int configuredChunk = Math.Clamp(CopyChunkBytes, 65536, 64 * 1024 * 1024);
                    int chunkSize = file.SourceSize > 0
                        ? (int)Math.Min(configuredChunk, Math.Max(65536L, file.SourceSize))
                        : 65536;
                    byte[] readBuffer = ArrayPool<byte>.Shared.Rent(chunkSize);
                    byte[] writeBuffer = ArrayPool<byte>.Shared.Rent(chunkSize);
                    try
                    {
                        long bytes = 0;
                        long lastReportTick = Stopwatch.GetTimestamp();
                        bool reportedFirstChunk = false;
                        int count = await source.ReadAsync(readBuffer.AsMemory(0, chunkSize), cancellation).ConfigureAwait(false);
                        timingFirstRead = Stopwatch.GetTimestamp();
                        while (count > 0)
                        {
                            (readBuffer, writeBuffer) = (writeBuffer, readBuffer);
                            int writeCount = count;
                            Task writeTask = output.WriteAsync(writeBuffer.AsMemory(0, writeCount), cancellation).AsTask();
                            Task<int>? nextReadTask = bytes + writeCount < file.SourceSize
                                ? source.ReadAsync(readBuffer.AsMemory(0, chunkSize), cancellation).AsTask()
                                : null;
                            Exception? writeFailure = null;
                            try { await writeTask.ConfigureAwait(false); }
                            catch (Exception ex) { writeFailure = ex; }
                            int nextCount = 0;
                            if (nextReadTask is not null)
                            {
                                try { nextCount = await nextReadTask.ConfigureAwait(false); }
                                catch (Exception) when (writeFailure is not null) { /* 优先保留写入异常，并确保读缓冲不再在途后再归还对象池 */ }
                            }
                            if (writeFailure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(writeFailure);
                            bytes += writeCount;
                            long currentBatchCopied = batch is not null ? batch.AddCopiedBytes(writeCount) : batchCopiedBase + bytes;
                            bool isEnd = nextCount == 0;
                            long nowTick = Stopwatch.GetTimestamp();
                            if (!reportedFirstChunk || isEnd || Stopwatch.GetElapsedTime(lastReportTick, nowTick).TotalMilliseconds >= 45)
                            {
                                reportedFirstChunk = true;
                                lastReportTick = nowTick;
                                int displayIndex = batch is not null ? Math.Min(batch.TotalFiles, batch.CurrentCompleted + 1) : index;
                                progress(new IngestProgress(displayIndex, session.Files.Count, file.RelativePath, "拷贝", directory,
                                    bytes, file.SourceSize, currentBatchCopied, batchTotal));
                            }
                            count = nextCount;
                        }
                        await output.FlushAsync(cancellation).ConfigureAwait(false);
                        if (bytes != file.SourceSize || source.Length != bytes || output.Length != bytes)
                            throw new EndOfStreamException($"源文件或暂存文件不完整，应有 {file.SourceSize} 字节，实际 {bytes} 字节。");
                        file.DestinationSize = bytes;
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(readBuffer);
                        ArrayPool<byte>.Shared.Return(writeBuffer);
                    }
                }
                cancellation.ThrowIfCancellationRequested();
                EnsureSourceIdentity(session, sessionGate);
                RequireSource(file, source);
                timingWrite = Stopwatch.GetTimestamp();
                EnsureNoLinks(destination);
                using (var staged = IngestFileIdentity.LockForMove(temporary, stagedIdentity))
                {
                    if (staged.Length != file.SourceSize) throw new IOException("发布前暂存长度改变。");
                    if (replacing)
                    {
                        using var current = IngestFileIdentity.LockForMove(destination, file.PublishedIdentity);
                        string hash = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(current, cancellation).ConfigureAwait(false));
                        if (hash != originalDigest)
                        {
                            differentTarget = true;
                            throw new IOException("目标在校验后发生变化，请重新校验，拒绝覆盖。");
                        }
                        cancellation.ThrowIfCancellationRequested();
                        string backup = destination + ".corrupt-" + _now().ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture)
                            + "-" + Guid.NewGuid().ToString("N");
                        IngestFileIdentity.Move(current, backup);
                        file.CorruptBackup = backup;
                        try { IngestFileIdentity.Move(staged, destination); }
                        catch
                        {
                            IngestFileIdentity.Move(current, destination);
                            file.CorruptBackup = string.Empty;
                            throw;
                        }
                    }
                    else IngestFileIdentity.Move(staged, destination);
                    stagedIdentity = string.Empty;
                    // NTFS 同名重建可继承旧创建时间，记录重命名完成后的同一句柄身份。
                    file.PublishedIdentity = IngestFileIdentity.Read(staged.SafeFileHandle);
                }
                file.PublishedPath = destination;
                file.FinalPaths.Clear();
                file.FinalPaths.Add(destination);
                file.State = IngestState.Copied;
                timingPublish = Stopwatch.GetTimestamp();
                int doneIndex = batch is not null ? batch.IncrementCompleted() : index;
                long doneBatchCopied = batch is not null ? batch.CurrentCopiedBytes : batchCopiedBase + file.SourceSize;
                progress(new IngestProgress(doneIndex, session.Files.Count, file.RelativePath, "拷贝", directory,
                    file.SourceSize, file.SourceSize, doneBatchCopied, batchTotal,
                    FileCompleted: true, FileState: "已拷入"));
            }
            catch (OperationCanceledException error)
            {
                // 并行路径会把 linked token 传给 cancellation；用户是否取消只看调用者令牌。
                // CancellationToken.None 不能取消，不得回退到 linked token，否则换卡中止会被洗成「用户取消」。
                if (userCancellation.IsCancellationRequested)
                {
                    file.State = IngestState.Cancelled;
                    file.Error = "用户取消，未发布正式文件。";
                    MediaTools.Core.Logging.AppLog.Warn("收卡", "逐文件取消 文件=" + file.RelativePath + " 序号=" + index, error);
                }
                else
                {
                    file.State = IngestState.Failed;
                    file.Error = session.SourceChanged && session.Error.Length > 0
                        ? session.Error
                        : "拷贝被内部中止（非用户取消）：" + DescribeError(error);
                    MediaTools.Core.Logging.AppLog.Error("收卡", "逐文件内部中止（非用户取消） 文件=" + file.RelativePath
                        + " 序号=" + index + " 类型=" + error.GetType().FullName, error);
                }
                throw;
            }
            catch (SourceCardChangedException error)
            {
                file.State = IngestState.Failed;
                file.Error = DescribeError(error);
                throw;
            }
            catch (Exception error)
            {
                bool exists = File.Exists(file.Destination) || Directory.Exists(file.Destination);
                if (replacing && exists && !differentTarget)
                {
                    // 暂存写失败时原坏件本就在目标位置。只有证实换件，才改为禁止覆盖的冲突状态。
                    try { differentTarget = IngestFileIdentity.Read(file.Destination) != file.PublishedIdentity; }
                    catch (Exception probe) when (probe is IOException or UnauthorizedAccessException)
                    {
                        file.Error = "暂时无法复核目标身份，重试前将重新检查。";
                        MediaTools.Core.Logging.AppLog.Error("收卡", "复核目标身份失败 文件=" + file.RelativePath
                            + " 目标=" + file.Destination, probe);
                    }
                }
                file.State = exists && (!replacing || differentTarget) ? IngestState.Conflict : IngestState.Failed;
                file.Error = DescribeError(error) + file.Error;
                MediaTools.Core.Logging.AppLog.Error("收卡", $"逐文件内部故障 文件={file.RelativePath} 序号={index} 状态={file.State} 目标={file.Destination} 类型={error.GetType().FullName}", error);
            }
            finally
            {
                if (replacing && file.State != IngestState.Copied)
                {
                    if (file.State != IngestState.Conflict) file.State = IngestState.Corrupt;
                    file.DestinationSha256 = originalDigest;
                    file.DestinationSize = originalSize;
                    if (file.CorruptBackup.Length > 0) file.Error += " 保留的副本：" + file.CorruptBackup;
                }
                if (stagedIdentity.Length > 0)
                {
                    try { IngestFileIdentity.DeleteTemporary(temporary, stagedIdentity); }
                    catch (Exception error) { file.Error += " 临时文件清理失败：" + temporary + "；" + error.Message; }
                }
                long timingEnd = Stopwatch.GetTimestamp();
                batch?.EndFileCopy();
                LogFileTiming(file, index, session.Files.Count, timingStart, timingOpen, timingFirstRead,
                    timingWrite, timingPublish, timingEnd, batch);
            }
        }

        private async Task CopyOneNativeAsync(IngestSession session, IngestFile file, int index,
            Action<IngestProgress> progress, CancellationToken cancellation, bool replacing, string originalDigest,
            string directory, string destination, string temporary, CopyBatchContext? batch, long batchTotal,
            long batchCopiedBase, int startIndex, object? sessionGate, Action markPublish)
        {
            long reportedBytes = 0;
            long lastReportTick = Stopwatch.GetTimestamp();
            string backup = string.Empty;
            if (replacing)
                backup = destination + ".corrupt-" + _now().ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture)
                    + "-" + Guid.NewGuid().ToString("N");
            Func<int> cancellationStatus = () =>
            {
                if (cancellation.IsCancellationRequested) return 1;
                try
                {
                    long staged = File.Exists(temporary) ? new FileInfo(temporary).Length : 0;
                    if (staged > reportedBytes)
                    {
                        long delta = staged - reportedBytes;
                        reportedBytes = staged;
                        long currentBatchCopied = batch is not null ? batch.AddCopiedBytes(delta) : batchCopiedBase + staged;
                        long nowTick = Stopwatch.GetTimestamp();
                        if (Stopwatch.GetElapsedTime(lastReportTick, nowTick).TotalMilliseconds >= 45)
                        {
                            lastReportTick = nowTick;
                            int displayIndex = batch is not null ? Math.Min(batch.TotalFiles, batch.CurrentCompleted + 1) : startIndex;
                            progress(new IngestProgress(displayIndex, session.Files.Count, file.RelativePath, "拷贝", directory,
                                Math.Min(staged, file.SourceSize), file.SourceSize, currentBatchCopied, batchTotal));
                        }
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                return 0;
            };
            IngestNativeBridge.CopyFileResponse response;
            try
            {
                response = IngestNativeBridge.Execute<IngestNativeBridge.CopyFileRequest, IngestNativeBridge.CopyFileResponse>(
                    "ingest.copy.file", new IngestNativeBridge.CopyFileRequest
                    {
                        Source = file.Source,
                        Destination = destination,
                        Temporary = temporary,
                        Backup = replacing ? backup : null,
                        Replacing = replacing,
                        ExpectedSize = file.SourceSize,
                        ExpectedLastWriteTicks = file.SourceLastWriteTimeUtcTicks,
                        SourceIdentity = file.SourceIdentity,
                        PublishedIdentity = replacing ? file.PublishedIdentity : null,
                        OriginalDigest = replacing ? originalDigest : null,
                        ChunkBytes = Math.Clamp(CopyChunkBytes, 65536, 64 * 1024 * 1024)
                    }, cancellationStatus);
            }
            catch (IngestNativeBridge.NativeIngestException error) when (error.Cancelled)
            {
                throw new OperationCanceledException(error.Message, cancellation);
            }
            if (response.Outcome == "Cancelled") throw new OperationCanceledException(cancellation);
            if (response.Outcome == "TimedOut") throw new TimeoutException("收卡拷贝超时。");
            if (response.Outcome != "Copied")
            {
                if (response.Outcome == "Conflict")
                {
                    file.State = IngestState.Conflict;
                    file.Error = response.Error;
                    return;
                }
                throw new IOException(response.Error);
            }
            file.SourceIdentity = response.SourceIdentity;
            file.PublishedIdentity = response.PublishedIdentity;
            file.PublishedPath = destination;
            file.Destination = destination;
            file.CopyDestination = file.CopyDestination.Length > 0 ? file.CopyDestination : destination;
            file.DestinationSize = response.DestinationSize;
            file.DestinationCreationTimeUtcTicks = response.DestinationCreationTicks;
            file.DestinationLastWriteTimeUtcTicks = response.DestinationLastWriteTicks;
            file.DestinationAttributes = (FileAttributes)response.DestinationAttributes;
            file.CorruptBackup = response.BackupPath;
            file.FinalPaths.Clear();
            file.FinalPaths.Add(destination);
            file.State = IngestState.Copied;
            reportedBytes = file.SourceSize;
            markPublish();
            int doneIndex = batch is not null ? batch.IncrementCompleted() : index;
            long doneBatchCopied = batch is not null ? batch.CurrentCopiedBytes : batchCopiedBase + file.SourceSize;
            progress(new IngestProgress(doneIndex, session.Files.Count, file.RelativePath, "拷贝", directory,
                file.SourceSize, file.SourceSize, doneBatchCopied, batchTotal,
                FileCompleted: true, FileState: "已拷入"));
        }

        private static void LogFileTiming(IngestFile file, int index, int totalFiles, long start, long openDone,
            long firstReadDone, long writeDone, long publishDone, long end, CopyBatchContext? batch)
        {
            try
            {
                static double Milliseconds(long from, long to)
                    => to > from ? (to - from) * 1000.0 / Stopwatch.Frequency : 0;
                long origin = batch?.CopyStartTick ?? start;
                double startOffsetMs = Milliseconds(origin, start);
                double openMs = openDone > 0 ? Milliseconds(start, openDone) : 0;
                double firstReadMs = openDone > 0 && firstReadDone > 0 ? Milliseconds(openDone, firstReadDone) : 0;
                double writeMs = firstReadDone > 0 && writeDone > 0 ? Milliseconds(firstReadDone, writeDone) : 0;
                double publishMs = writeDone > 0 && publishDone > 0 ? Milliseconds(writeDone, publishDone) : 0;
                string error = file.Error.Length > 0 ? " 错误=" + OneLine(file.Error) : string.Empty;
                MediaTools.Core.Logging.AppLog.Info("收卡", "逐文件 "
                    + $"文件={OneLine(file.RelativePath)} 序号={index}/{totalFiles} 大小={file.SourceSize} 状态={file.State} "
                    + $"起跑ms={startOffsetMs:0.0} 打开ms={openMs:0.0} 首读ms={firstReadMs:0.0} 写完ms={writeMs:0.0} 发布ms={publishMs:0.0} 合计ms={Milliseconds(start, end):0.0}{error}");
            }
            catch { /* 逐文件计时日志失败不得影响收卡主流程。 */ }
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
                    if (session.Cancelled)
                    {
                        file.State = IngestState.Cancelled;
                        file.Error = "本次未拷入；可逐项重拷，或重新开始完整枚举。";
                    }
                    else
                    {
                        file.State = IngestState.Failed;
                        file.Error = UnfinishedFaultReason(session);
                    }
                }
            }
        }

        public Task<IngestSession> LoadManifestAsync(string path) => Task.Run(async () =>
        {
            path = Path.GetFullPath(path);
            RequireIsolatedPath(path);
            EnsureNoLinks(path);
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using JsonDocument document = await JsonDocument.ParseAsync(input).ConfigureAwait(false);
            JsonElement root = document.RootElement;
            int version = root.GetProperty("Version").GetInt32();
            if (version is not (1 or 2 or 3 or 4 or 5 or 6 or 7)) throw new IOException("不支持此收卡清单版本。");
            static string Text(JsonElement element, string name) => element.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;
            string id = Text(root, "Id");
            if (!Guid.TryParseExact(id, "N", out _)) throw new IOException("收卡清单批次标识无效。");
            string source = Text(root, "SourceRoot");
            if (!Path.IsPathFullyQualified(source)) throw new IOException("清单源卡路径无效。");
            RequireIsolatedPath(source);
            string explicitPath = Text(root, "ExplicitDestination");
            if (explicitPath.Length > 0) RequireIsolatedPath(explicitPath);
            var session = new IngestSession
            {
                ReadOnly = version < 7, LocationError = Text(root, "LocationError"),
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
                RequireIsolatedPath(directory);
                ValidateDestination(directory, session.SourceRoot);
                if (!session.Directories.Contains(directory)) session.Directories.Add(directory);
            }
            if (version < 4 && !session.Directories.Any(directory => string.Equals(Path.GetDirectoryName(path), directory, PathComparison)))
                throw new IOException("请从原实际目的地读取清单，清单路径与所记目的地不符。");
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var published = new HashSet<string>(StringComparer.Ordinal);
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
                    FileId = Text(value, "FileId"), PublishedIdentity = Text(value, "PublishedIdentity"),
                    PublishedPath = Text(value, "PublishedPath"), SourceIdentity = Text(value, "SourceIdentity"),
                    SourceLastWriteTimeUtcTicks = value.TryGetProperty("SourceLastWriteTimeUtcTicks", out var sourceTicks) ? sourceTicks.GetInt64() : 0,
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
                if (version >= 7)
                {
                    if (!Guid.TryParseExact(file.FileId, "N", out _) || !ids.Add(file.FileId)
                        || (file.IsCopied && (file.SourceIdentity.Length == 0 || file.PublishedIdentity.Length == 0
                            || !published.Add(file.PublishedIdentity) || file.SourceSize < 0
                            || !session.Directories.Any(directory => IngestFinalLocations.Within(directory, file.PublishedPath)))))
                        throw new IOException("收卡文件缺少身份、身份重复或发布位置越界。");
                    foreach (var bound in value.GetProperty("BoundManifests").EnumerateArray())
                    {
                        string manifest = NormalizeDestination(bound.GetString() ?? string.Empty);
                        if (!session.SortManifestPaths.Contains(manifest, IngestFinalLocations.Comparer)) throw new IOException("文件关联的整理记录不属于本批。");
                        file.BoundManifests.Add(manifest);
                    }
                }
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
                session.VerificationError = "上次软件关闭时校验尚在进行，请重新校验全批文件。";
            }
            if (session.VerificationState == IngestVerificationState.Passed
                && (!session.AllCopied || session.Files.Any(file => file.State != IngestState.Verified)))
                throw new IOException("清单通过结论与逐文件结果矛盾，拒绝显示通过。");
            MarkUnfinished(session);
            // 历史记录只读导入；后续保存只更新本应用拥有的收卡记录。
            session.ManifestPaths.Add(path);
            if (session.ReadOnly)
            {
                session.LocationError = "旧版清单没有逐文件身份，仅供查阅，请保留原卡并人工核对。";
                return session;
            }
            if (string.Equals(Path.GetDirectoryName(path), _dataDirectory, PathComparison))
                session.OwnedManifestPaths[_dataDirectory] = path;
            RememberExtensionSortResults(session);
            IngestFinalLocations.Refresh(session);
            // 未做 SHA 校验的批次重载也要确认落点和长度，不能沿用已失效的成功状态。
            foreach (var file in session.Files.Where(item => item.State is IngestState.Verified or IngestState.Copied))
            {
                try
                {
                    foreach (var target in file.FinalPaths)
                    {
                        EnsureNoLinks(target);
                        var info = new FileInfo(target);
                        if (!info.Exists && !Directory.Exists(target) && file.FinalPaths.Count == 1
                            && file.RepairablePaths.Contains(target) && session.SortProjectionError.Length == 0)
                        {
                            // FileInfo.Exists 也可能因无权限返回 false。只有系统确认缺失才允许非覆盖式补拷。
                            try { _ = File.GetAttributes(target); }
                            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
                            {
                                file.State = IngestState.Missing;
                                file.Destination = target;
                                file.Error = "副本缺失，请核对后补拷。";
                                throw new IOException(file.Error, error);
                            }
                        }
                        if (!info.Exists || (file.FinalPaths.Count == 1 && info.Length != file.DestinationSize)
                            || (file.State == IngestState.Verified && file.FinalPaths.Count == 1 && info.LastWriteTimeUtc.Ticks != file.DestinationLastWriteTimeUtcTicks))
                            throw new IOException("副本发生变化，请重新校验。");
                        if (file.RepairablePaths.Contains(target)) IngestFileIdentity.Require(target, file.PublishedIdentity);
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    if (file.State != IngestState.Missing) file.State = IngestState.Copied;
                    session.VerificationState = IngestVerificationState.Incomplete;
                    session.VerificationError = error.Message;
                }
            }
            if (session.VerificationState is not (IngestVerificationState.Running or IngestVerificationState.Incomplete
                or IngestVerificationState.Passed or IngestVerificationState.Failed or IngestVerificationState.Skipped))
                session.VerificationState = IngestVerificationState.NotStarted;
            return session;
        });

        // 只在原落点消失后查找同卷移动记录。路径相同不足以证明归属，必须是发布时的文件。
        private static void RememberExtensionSortResults(IngestSession session)
        {
            foreach (var directory in session.Directories)
            {
                var missing = session.Files.Where(file => file.IsCopied && !file.SortHandled
                    && file.PublishedIdentity.Length > 0 && IngestFinalLocations.Within(directory, file.PublishedPath)
                    && !File.Exists(file.PublishedPath)).ToArray();
                if (missing.Length == 0) continue;
                foreach (string results in SortRecordReader.Directories(directory))
                {
                    RequireIsolatedPath(results);
                    if (!Directory.Exists(results)) continue;
                    EnsureNoLinks(results);
                    foreach (string path in SortRecordReader.Files(results))
                    {
                        EnsureNoLinks(path);
                        SortRecord record = SortRecordReader.Read(path);
                        if (!SortRecordReader.BelongsTo(record, directory)) throw new IOException("后缀整理结果不属于当前目录：" + path);
                        foreach (var outcome in record.Files.Where(item => item.Copied))
                        {
                            if (!IngestFinalLocations.Within(directory, outcome.Target)) continue;
                            foreach (var file in missing.Where(item => !item.SortHandled && IngestFinalLocations.Comparer.Equals(item.PublishedPath, outcome.Source)))
                            {
                                EnsureNoLinks(outcome.Target);
                                if (!File.Exists(outcome.Target) || IngestFileIdentity.Read(outcome.Target) != file.PublishedIdentity) continue;
                                BindMove(session, file, path, outcome.Target);
                                session.SortStatus = record.Message;
                            }
                        }
                    }
                }
            }
        }

        internal static void BindMove(IngestSession session, IngestFile file, string record, string target)
        {
            if (!session.Files.Contains(file) || !session.Directories.Any(directory => IngestFinalLocations.Within(directory, target)))
                throw new IOException("整理落点与收卡批次不符。");
            EnsureNoLinks(target);
            IngestFileIdentity.Require(target, file.PublishedIdentity);
            if (record.Length != 0) IngestFinalLocations.Bind(session, file, record);
            file.SortHandled = true;
            file.SortError = string.Empty;
            file.PublishedPath = file.Destination = target;
            file.FinalPaths.Clear();
            file.FinalPaths.Add(target);
        }

        private async Task SaveManifestsAsync(IngestSession session)
        {
            if (session.ReadOnly) return;
            session.ManifestError = string.Empty;
            try
            {
                RequireIsolatedPath(_dataDirectory);
                RememberExtensionSortResults(session);
                IngestFinalLocations.Refresh(session);
            }
            catch (Exception error)
            {
                session.ManifestError = "整理结果关联失败：" + error.Message + "\n";
                MediaTools.Core.Logging.AppLog.Error("收卡", "清单整理结果关联失败", error);
            }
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
                string stagedIdentity = string.Empty;
                try
                {
                    RequireIsolatedPath(directory);
                    CreateDestinationDirectory(directory);
                    bool update = session.OwnedManifestPaths.TryGetValue(directory, out string? existing);
                    string path = existing ?? Path.Combine(directory, "收卡记录-" + session.Id + ".json");
                    EnsureNoLinks(path);
                    var manifest = new
                    {
                        Version = 7, session.LocationError, VerificationPolicy = session.VerificationState is IngestVerificationState.Skipped or IngestVerificationState.NotStarted ? "None" : "SHA256", session.Options, session.SkippedXml, session.SkippedThumbnails, session.SkippedSystem,
                        session.SkippedSystemUncountedDirectories, session.SkippedSummary, session.SortStatus, session.SortManifestPaths,
                        SourceFingerprintStage = session.VerificationState.ToString(), session.Id,
                        session.SourceRoot, session.SourceVolumeIdentity, session.SourceChanged, session.StartedAt, UpdatedAt = _now(),
                        session.ExplicitDestination, session.EnumerationComplete, session.Cancelled, session.Error,
                        session.IsolationProjectionSkipped,
                        session.CopyFinished, session.CopiedCount, session.AllCopied,
                        VerificationState = session.VerificationState.ToString(), session.VerificationError,
                        DateDirectories = session.Directories, PreviousManifests = previous,
                        Files = session.Files.Select(file => new { file.FileId, file.PublishedIdentity, file.PublishedPath,
                            file.SourceIdentity, file.SourceLastWriteTimeUtcTicks, file.BoundManifests, file.Source, file.RelativePath, file.Destination,
                            file.CopyDestination, file.SortHandled, file.SortError, file.FinalPaths, file.SortCandidates,
                            Result = file.ResultText, State = file.State.ToString(), file.IsDirectory,
                            file.SourceSize, file.DestinationSize, file.DestinationCreationTimeUtcTicks,
                            file.DestinationLastWriteTimeUtcTicks, file.DestinationAttributes,
                            file.SourceSha256, file.DestinationSha256, file.CorruptBackup, file.Error })
                    };
                    await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                        FileShare.None, 65536, FileOptions.Asynchronous))
                    {
                        stagedIdentity = IngestFileIdentity.Read(output.SafeFileHandle);
                        await JsonSerializer.SerializeAsync(output, manifest, new JsonSerializerOptions { WriteIndented = true }).ConfigureAwait(false);
                        await output.FlushAsync().ConfigureAwait(false);
                        output.Flush(flushToDisk: true);
                    }
                    using (var staged = IngestFileIdentity.LockForMove(temporary, stagedIdentity))
                        IngestFileIdentity.Move(staged, path, replaceLedger: update);
                    stagedIdentity = string.Empty;
                    session.OwnedManifestPaths[directory] = path;
                    session.ManifestPaths.Add(path);
                }
                catch (Exception error)
                {
                    session.ManifestError += directory + "：清单保存失败：" + error.Message + "\n";
                    MediaTools.Core.Logging.AppLog.Error("收卡", "清单保存失败 目录=" + directory + " 类型=" + error.GetType().FullName, error);
                }
                finally
                {
                    if (stagedIdentity.Length > 0)
                    {
                        try { IngestFileIdentity.DeleteTemporary(temporary, stagedIdentity); }
                        catch (Exception error) { session.ManifestError += "清单临时文件未清理：" + temporary + "；" + error.Message + "\n"; }
                    }
                }
            }
        }
    }
}
