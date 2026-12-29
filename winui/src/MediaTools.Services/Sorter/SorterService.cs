using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using MediaTools.Core;
using MediaTools.Core.Platform;
using MediaTools.Core.Settings;
using MediaTools.Services.Ingest;

namespace MediaTools.Modules.Sorter
{
    public partial class SorterService
    {
        /// <summary>由委托方在每次后缀移动前核对本批文件归属，抛错则保留该项。</summary>
        public Action<string> BeforeExtensionMove { get; set; }
        public string LastManifestPath { get; private set; } = string.Empty;
        /// <summary>按后缀整理最近一批可撤销记录的路径（locations/results-*.json）。</summary>
        public string LastUndoRecordPath { get; private set; } = string.Empty;
        public string LastReportPath { get; private set; } = string.Empty;
        public string LastMarkdownReportPath { get; private set; } = string.Empty;
        /// <summary>最近一次执行是否直接复用事前扫描计划（没有重新枚举或识别）。</summary>
        public bool LastRunReusedPreScan { get; private set; }
        private readonly object _countsGate = new();
        private readonly object _scanCacheGate = new();
        private ScanPlanCache _scanCache;
        private int[] _lastLiveCounts = new int[5];
        public int[] LastLiveCounts { get { lock (_countsGate) return (int[])_lastLiveCounts.Clone(); } }

        private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        private static readonly HashSet<string> VideoExtensions = new HashSet<string>(new[]
        {
            ".mp4", ".mov", ".mkv", ".avi", ".webm", ".mts", ".m2ts", ".wmv",
            ".mpg", ".mpeg", ".flv", ".ts", ".vob", ".rm", ".rmvb", ".3gp", ".m4v"
        }, StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> ImageExtensions = new HashSet<string>(new[]
        {
            ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif", ".tif", ".tiff", ".heic", ".heif",
            ".dng", ".arw", ".cr2", ".cr3", ".nef", ".orf", ".rw2", ".raf", ".srw", ".pef"
        }, StringComparer.OrdinalIgnoreCase);
        internal static readonly string[] SkipFolderNames =
            { "横版素材", "竖版素材", "方版素材", "无法识别", "需人工确认", "原素材", "其他" };

        public static bool SupportsExtension(string path)
            => ImageExtensions.Contains(Path.GetExtension(path)) || VideoExtensions.Contains(Path.GetExtension(path));

        public static bool IsIsolatedInputRoot(string root) => AppPaths.IsTestIsolationEnabled
            && AppPaths.IsPathWithinTestRoot(root) && Path.IsPathFullyQualified(root)
            && PathComparer.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), Path.Combine(AppPaths.TestRoot, "SorterInput"));

        internal static void RequireIsolatedInputRoot(string root)
        {
            if (AppPaths.IsTestIsolationEnabled && !IsIsolatedInputRoot(root))
                throw new IOException("隔离模式只允许扫描和整理固定 TestRoot/SorterInput 样本目录。");
        }

        public List<MediaFile> Identify(string root, SorterOptions options, Action<string> log,
            Action<SortProgress> progress = null, Func<bool> isCancelled = null)
        {
            return Scan(root, options, log, progress, isCancelled).Files;
        }

        public ScanSummary Scan(string root, SorterOptions options, Action<string> log,
            Action<SortProgress> progress = null, Func<bool> isCancelled = null,
            IEnumerable<string> selectedFiles = null)
        {
            RequireIsolatedInputRoot(root);
            ClearScanCache();
            var summary = new ScanSummary();
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                summary.Message = "目录不存在：" + root;
                return summary;
            }
            var errors = new List<string>();
            string[] selectedArray = selectedFiles?.ToArray();
            var allowed = selectedArray == null ? null : new HashSet<string>(selectedArray.Select(Path.GetFullPath), PathComparer);
            List<OrientationSortPlan> directionPlans = null;
            List<MediaFile> files = options.SortByOrientation
                ? (directionPlans = new OrientationSortService().Identify(root, DirectionOptions(options, log), allowed,
                    value => ReportDirection(value, progress), isCancelled).ToList()).Select(ProjectPlan).ToList()
                : Enumerate(root, options, allowed, log, progress, isCancelled, errors);
            summary.Files.AddRange(files);
            summary.TotalFiles = files.Count;
            summary.ReviewCount = files.Count(file => file.Review || file.Error.Length > 0) + errors.Count;
            foreach (var group in files.GroupBy(file => file.Group))
                summary.Groups.Add(new GroupSummary
                {
                    Name = group.Key, Folder = group.First().GroupFolder,
                    VideoCount = group.Count(file => file.IsVideo), ImageCount = group.Count(file => !file.IsVideo),
                    Horizontal = group.Count(file => file.Category == MediaOrientation.Horizontal),
                    Vertical = group.Count(file => file.Category == MediaOrientation.Vertical),
                    Square = group.Count(file => file.Category == MediaOrientation.Square),
                    Review = group.Count(file => file.Review || file.Error.Length > 0), Status = options.SortByOrientation ? "按方向整理" : "按后缀整理"
                });
            // 既有整理页把非空 Message 当作扫描失败；正常说明只写日志。
            summary.Message = errors.Count > 0 ? "枚举失败：" + string.Join("；", errors) : string.Empty;
            if (errors.Count == 0)
            {
                var stamps = new Dictionary<string, ScanStamp>(PathComparer);
                bool complete = true;
                IEnumerable<string> planned = directionPlans != null
                    ? directionPlans.Select(plan => plan.Source)
                    : files.Select(file => file.Path);
                foreach (string path in planned)
                {
                    ScanStamp? stamp = CaptureStamp(path);
                    if (stamp is null) { complete = false; break; }
                    stamps[path] = stamp.Value;
                }
                if (complete)
                {
                    lock (_scanCacheGate)
                    {
                        _scanCache = new ScanPlanCache
                        {
                            Root = NormalizeCacheRoot(root),
                            Options = BuildScanOptionsKey(options),
                            Selected = NormalizeSelection(selectedArray),
                            Orientation = options.SortByOrientation,
                            DirectionPlans = directionPlans?.ToList() ?? new List<OrientationSortPlan>(),
                            ExtensionFiles = directionPlans == null ? files.Select(CloneMediaFile).ToList() : new List<MediaFile>(),
                            Stamps = stamps
                        };
                    }
                }
            }
            log?.Invoke((options.SortByOrientation ? "按方向扫描" : "按后缀扫描") + $"：{files.Count} 个素材。" + summary.Message);
            return summary;
        }

        public SortResult Preview(string root, SorterOptions options, Action<SortProgress> progress,
            Action<string> log, Func<bool> isCancelled)
        {
            RequireIsolatedInputRoot(root);
            if (options.SortByOrientation) return RunDirection(root, options, progress, log, isCancelled, null, true);
            var result = new ExtensionSortResult { DryRun = true };
            var files = Enumerate(root, options, null, log, progress, isCancelled, result.EnumerationErrors);
            result.Files.AddRange(files);
            foreach (MediaFile file in files)
            {
                if (isCancelled?.Invoke() == true) { result.Cancelled = true; result.Message = "预览已取消。"; return result; }
                var outcome = new ExtensionSortOutcome(file.Path, BuildDestination(file));
                if (file.Error.Length > 0) outcome.Error = file.Error;
                else if (File.Exists(outcome.Target) || Directory.Exists(outcome.Target))
                    outcome.Error = file.Error = "分类目标已存在，执行时将报冲突，不覆盖。";
                result.Outcomes.Add(outcome);
            }
            result.Review = result.Outcomes.Count(item => item.Error.Length > 0) + result.EnumerationErrors.Count;
            result.Success = result.Review == 0;
            result.FillCounts(files);
            result.ReportPath = WriteReport(root, result);
            result.MarkdownReportPath = WriteMarkdownReport(root, result);
            result.Message = $"预览：按后缀将移动 {result.Outcomes.Count(item => item.Error.Length == 0)} 个，失败/冲突 {result.Review} 项；未移动文件。";
            return result;
        }

        public SortResult Run(string root, SorterOptions options, Action<SortProgress> progress,
            Action<string> log, Func<bool> isCancelled, IReadOnlyCollection<string> onlyFiles = null)
        {
            if (AppPaths.IsTestIsolationEnabled)
            {
                // 收卡只可委托本批明确的后缀清单，不扩大扫描、预览或手动整理的范围。
                string card = Path.Combine(AppPaths.TestRoot, "CardDestination");
                bool cardBatch = onlyFiles != null && !options.SortByOrientation && !options.DryRun
                    && Path.IsPathFullyQualified(root) && AppPaths.IsPathWithinTestRoot(root)
                    && (PathComparer.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), card)
                        || Path.GetFullPath(root).StartsWith(card + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
                if (!cardBatch) RequireIsolatedInputRoot(root);
                // 写入前同时核对分批目录和报告目录，不能在文件已移动后才发现状态路径越界。
                _ = SorterReportPaths.Today;
                _ = options.SortByOrientation ? SorterStatePaths.Batches(root) : SorterStatePaths.Locations(root);
                if (onlyFiles != null)
                    foreach (string path in onlyFiles) SortManifestStore.CheckPath(root, path);
            }
            LastManifestPath = LastUndoRecordPath = LastReportPath = LastMarkdownReportPath = options.LastManifestPath = string.Empty;
            LastRunReusedPreScan = false;
            lock (_countsGate) _lastLiveCounts = new int[5];
            // 预览只读，不消费事前扫描计划，避免“扫描→预览→开始”被迫重扫。
            ScanPlanCache cache = options.DryRun ? null : TakeMatchingScanCache(root, options, onlyFiles);
            if (options.SortByOrientation)
            {
                if (!options.DryRun && cache != null)
                {
                    string problem = ValidateScanCache(cache, options);
                    if (problem.Length > 0)
                        return new SortResult { Success = false, Message = problem };
                    LastRunReusedPreScan = true;
                }
                return RunDirection(root, options, progress, log, isCancelled, onlyFiles, options.DryRun,
                    options.DryRun ? null : cache?.DirectionPlans);
            }
            if (options.DryRun) return Preview(root, options, progress, log, isCancelled);
            root = SortManifestStore.CanonicalRoot(root);
            var result = new ExtensionSortResult();
            if (cache != null)
            {
                string problem = ValidateScanCache(cache, options);
                if (problem.Length > 0)
                {
                    result.Success = false;
                    result.Message = problem;
                    return result;
                }
                LastRunReusedPreScan = true;
            }
            // null 表示全量；空集合表示本轮没有文件，绝不能退化为全量整理。
            HashSet<string> allowed = onlyFiles == null ? null
                : new HashSet<string>(onlyFiles.Select(Path.GetFullPath), PathComparer);
            List<MediaFile> files;
            try
            {
                if (cache != null)
                {
                    files = cache.ExtensionFiles.Select(CloneMediaFile).ToList();
                    progress?.Invoke(new SortProgress { Message = $"复用事前扫描计划：{files.Count} 个素材" });
                }
                else files = Enumerate(root, options, allowed, log, progress, isCancelled, result.EnumerationErrors);
            }
            catch (OperationCanceledException)
            {
                result.Cancelled = true;
                result.Message = "整理已取消，未开始移动。";
                if (allowed != null)
                    foreach (string source in allowed)
                        result.Outcomes.Add(new ExtensionSortOutcome(source, string.Empty) { Cancelled = true, Error = "用户取消，未移动。" });
                result.Skipped = result.Outcomes.Count;
                return result;
            }
            result.Files.AddRange(files);
            int[] counts = new int[5];
            foreach (MediaFile file in files)
            {
                counts[file.CategorySlot]++;
                result.Outcomes.Add(new ExtensionSortOutcome(file.Path, file.TargetPath) { Error = file.Error });
            }
            int[] pendingMoved = new int[5];
            void ReportProgress(int done)
            {
                int[] snapshot = (int[])counts.Clone();
                int[] deltas = null;
                bool hasDelta = false;
                for (int i = 0; i < 5; i++)
                {
                    if (pendingMoved[i] > 0) { hasDelta = true; break; }
                }
                if (hasDelta)
                {
                    deltas = (int[])pendingMoved.Clone();
                    Array.Clear(pendingMoved, 0, 5);
                }
                lock (_countsGate) _lastLiveCounts = snapshot;
                try { progress?.Invoke(new SortProgress { Percent = done * 100 / Math.Max(files.Count, 1),
                    Message = $"按后缀整理 {done} / {files.Count}", IsBatchProgress = true,
                    Counts = (int[])snapshot.Clone(), Copied = result.Copied,
                    Stage = "copy", CompletedDeltas = deltas, TotalPlanned = files.Count }); }
                catch (Exception error) { SortManifestStore.SafeLog(log, "进度显示失败：" + error.Message); }
            }
            ReportProgress(0);
            try { result.LocationRecordPath = ExtensionSortRecord.Begin(root, result); }
            catch (Exception error)
            {
                result.LocationRecordFailed = true;
                result.Message = "移动意图保存失败，未移动任何文件：" + error.Message;
                result.EnumerationErrors.Add(result.Message);
                result.Skipped = files.Count;
                foreach (var item in result.Outcomes) if (item.Error.Length == 0) item.Error = result.Message;
                SortManifestStore.SafeLog(log, result.Message);
                return result;
            }

            // 每个后缀及其相对目录只创建一次；同名冲突交给无覆盖文件动作报告。
            var directoryErrors = new Dictionary<string, string>(PathComparer);
            var directories = new HashSet<string>(PathComparer);
            for (int index = 0; index < files.Count; index++)
                directories.Add(Path.GetDirectoryName(result.Outcomes[index].Target));
            foreach (string directory in directories)
            {
                try
                {
                    SortManifestStore.CheckPath(root, directory);
                    Directory.CreateDirectory(directory);
                }
                catch (Exception error) { directoryErrors[directory] = error.Message; }
            }

            long lastProgress = Stopwatch.GetTimestamp();
            var timer = Stopwatch.StartNew();
            // rename 只改目录项；机械盘多路争用目录/MFT反而更慢，统一顺序提交文件动作。
            for (int index = 0; index < files.Count; index++)
            {
                MediaFile file = files[index];
                ExtensionSortOutcome outcome = result.Outcomes[index];
                int previous = file.CategorySlot;
                try
                {
                    if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
                    if (outcome.Error.Length > 0) continue;
                    string parent = Path.GetDirectoryName(outcome.Target);
                    if (directoryErrors.TryGetValue(parent, out string directoryError)) throw new IOException(directoryError);
                    if (AppPaths.IsTestIsolationEnabled)
                    {
                        OrientationFileSafety.RequireIndependentFile(SortManifestStore.CheckPath(root, file.Path));
                        OrientationFileSafety.CheckIsolatedTarget(root, outcome.Target);
                    }
                    if (File.Exists(outcome.Target) || Directory.Exists(outcome.Target))
                        throw new IOException("分类目标已存在，未读取内容、未覆盖：" + outcome.Target);
                    MoveToDestination(root, file.Path, outcome.Target, outcome);
                    outcome.Copied = true;
                    outcome.Archive = file.OriginalArchivePath = outcome.Target;
                    result.Copied++;
                }
                catch (OperationCanceledException)
                {
                    result.Cancelled = true;
                    for (int pending = index; pending < files.Count; pending++)
                    {
                        var item = result.Outcomes[pending];
                        if (item.Error.Length != 0) continue;
                        item.Cancelled = true;
                        item.Error = "用户取消，未移动。";
                        result.Skipped++;
                    }
                    break;
                }
                catch (Exception error)
                {
                    file.Error = outcome.Error = error.Message;
                    counts[previous]--;
                    counts[file.CategorySlot]++;
                }
                finally
                {
                    if (!outcome.Cancelled)
                        pendingMoved[file.CategorySlot]++;
                    if (outcome.Error.Length > 0 && !outcome.Cancelled)
                        SortManifestStore.SafeLog(log, "整理失败：" + file.Path + "：" + outcome.Error);
                    if (!result.Cancelled && (index == 0 || index + 1 == files.Count || Stopwatch.GetElapsedTime(lastProgress).TotalMilliseconds >= 100))
                    {
                        lastProgress = Stopwatch.GetTimestamp();
                        ReportProgress(index + 1);
                    }
                }
            }
            double actionMilliseconds = timer.Elapsed.TotalMilliseconds;
            result.FillCounts(files);
            result.Review = result.Outcomes.Count(item => !item.Cancelled && item.Error.Length > 0) + result.EnumerationErrors.Count;
            result.Success = result.Review == 0 && !result.Cancelled;
            string state = result.Cancelled ? "已取消" : result.Success ? "完成" : "未全部完成";
            result.Message = $"按后缀整理{state}：移动 {result.Copied}，跳过 {result.Skipped}，失败 {result.Review} 项。";
            try { result.LocationRecordPath = ExtensionSortRecord.Save(root, result); }
            catch (Exception error)
            {
                result.Success = false;
                result.LocationRecordFailed = true;
                result.EnumerationErrors.Add("结果记录保存失败：" + error.Message);
                result.Message += " 结果记录保存失败：" + error.Message;
            }
            if (!result.LocationRecordFailed && result.LocationRecordPath.Length > 0)
            {
                LastUndoRecordPath = result.LocationRecordPath;
                if (result.Copied > 0) result.Message += "可在整理结果页一键撤销本批。";
            }
            try { LastReportPath = result.ReportPath = WriteReport(root, result); }
            catch (Exception error)
            {
                result.Success = false;
                result.Message += " JSON 清单保存失败：" + error.Message;
            }
            try { LastMarkdownReportPath = result.MarkdownReportPath = WriteMarkdownReport(root, result); }
            catch (Exception error)
            {
                result.Success = false;
                result.Message += " Markdown 报告保存失败：" + error.Message;
            }
            SortManifestStore.SafeLog(log, "整理批次收尾完成。");
            SortManifestStore.SafeLog(log, $"文件动作耗时 {actionMilliseconds:F1} ms；结果/报告 {timer.Elapsed.TotalMilliseconds - actionMilliseconds:F1} ms；顺序移动（同卷 rename，跨卷复制删源）；{result.Message}");
            return result;
        }

        private static OrientationSortOptions DirectionOptions(SorterOptions options, Action<string> log)
        {
            var tools = new ToolOptions { FfmpegPath = options.FfmpegPath, FfprobePath = options.FfprobePath };
            var direction = OrientationSortOptions.FromSettings(options, tools);
            direction.Log = log;
            // 隔离模式只在识别视频时核对本轮工具，禁止探测正式设置、程序目录或 PATH。
            if (AppPaths.IsTestIsolationEnabled) return direction;
            var probe = ToolLocator.LocateFfprobe(tools, false);
            var decoder = ToolLocator.LocateFfmpeg(tools, false);
            if (probe.Found) direction.FfprobePath = probe.Path;
            if (decoder.Found) direction.FfmpegPath = decoder.Path;
            return direction;
        }

        private sealed record ScanOptionsKey(bool Orientation, int OrientationMode, int GroupMode, int Workers,
            string OnnxModelPath, string FfmpegPath, string FfprobePath, bool EnableDirectMl,
            string HorizontalFolderName, string VerticalFolderName);

        private readonly record struct ScanStamp(long Length, long WriteTicks, string Identity);

        private sealed class ScanPlanCache
        {
            public string Root { get; init; } = string.Empty;
            public ScanOptionsKey Options { get; init; }
            public string[] Selected { get; init; }
            public bool Orientation { get; init; }
            public List<OrientationSortPlan> DirectionPlans { get; init; } = new();
            public List<MediaFile> ExtensionFiles { get; init; } = new();
            public Dictionary<string, ScanStamp> Stamps { get; init; } = new(PathComparer);
        }

        private void ClearScanCache()
        {
            lock (_scanCacheGate) _scanCache = null;
        }

        private static string NormalizeCacheRoot(string root) =>
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));

        private static ScanOptionsKey BuildScanOptionsKey(SorterOptions options) => new(
            options.SortByOrientation, options.OrientationMode, options.GroupMode, Math.Clamp(options.Workers, 1, 32),
            options.OnnxModelPath ?? string.Empty, options.FfmpegPath ?? string.Empty, options.FfprobePath ?? string.Empty,
            options.EnableDirectMl,
            SortBatchNaming.NormalizeOrientationFolderNames(options.HorizontalFolderName, options.VerticalFolderName).Horizontal,
            SortBatchNaming.NormalizeOrientationFolderNames(options.HorizontalFolderName, options.VerticalFolderName).Vertical);

        private static string[] NormalizeSelection(IEnumerable<string> selectedFiles)
        {
            if (selectedFiles is null) return null;
            return selectedFiles.Select(Path.GetFullPath).Distinct(PathComparer)
                .OrderBy(path => path, PathComparer).ToArray();
        }

        private static bool SelectionMatches(string[] cached, IReadOnlyCollection<string> requested)
        {
            if (cached is null) return requested is null;
            if (requested is null) return false;
            return cached.SequenceEqual(NormalizeSelection(requested), PathComparer);
        }

        private ScanPlanCache TakeMatchingScanCache(string root, SorterOptions options, IReadOnlyCollection<string> onlyFiles)
        {
            ScanPlanCache cache;
            lock (_scanCacheGate)
            {
                cache = _scanCache;
                _scanCache = null;
            }
            if (cache is null) return null;
            if (cache.Orientation != options.SortByOrientation) return null;
            if (!PathComparer.Equals(cache.Root, NormalizeCacheRoot(root))) return null;
            if (cache.Options != BuildScanOptionsKey(options)) return null;
            if (!SelectionMatches(cache.Selected, onlyFiles)) return null;
            return cache;
        }

        private static ScanStamp? CaptureStamp(string path)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0) return null;
                string identity = string.Empty;
                try { identity = IngestFileIdentity.Read(path); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception) { }
                return new ScanStamp(info.Length, info.LastWriteTimeUtc.Ticks, identity);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }
        }

        private static bool SameStamp(ScanStamp expected, ScanStamp actual) =>
            expected.Length == actual.Length && expected.WriteTicks == actual.WriteTicks
            && (expected.Identity.Length == 0 || actual.Identity.Length == 0
                || string.Equals(expected.Identity, actual.Identity, StringComparison.Ordinal));

        private static bool SamePathSet(IEnumerable<string> cached, IEnumerable<string> current)
        {
            var expected = new HashSet<string>(cached, PathComparer);
            return expected.SetEquals(current);
        }

        private static string ValidateScanCache(ScanPlanCache cache, SorterOptions options)
        {
            if (cache.Selected is null)
            {
                List<string> current;
                if (cache.Orientation)
                {
                    OrientationSortOptions direction = DirectionOptions(options, null);
                    current = OrientationSortService.EnumeratePlannedSources(cache.Root, direction).ToList();
                }
                else
                {
                    var errors = new List<string>();
                    current = Enumerate(cache.Root, options, null, null, null, null, errors).Select(file => file.Path).ToList();
                    if (errors.Count > 0)
                        return "扫描后目录无法完整枚举：" + string.Join("；", errors) + "；请重新扫描后再整理。";
                }
                if (!SamePathSet(cache.Stamps.Keys, current))
                    return "扫描后素材目录发生了新增、删除或改名，已停止整理；请重新扫描后再开始。";
            }
            foreach (var pair in cache.Stamps)
            {
                ScanStamp? actual = CaptureStamp(pair.Key);
                if (actual is null)
                    return "扫描后素材已不存在或不可读取：" + pair.Key + "；请重新扫描后再开始。";
                if (!SameStamp(pair.Value, actual.Value))
                    return "扫描后素材已被修改：" + pair.Key + "；请重新扫描后再开始。";
            }
            return string.Empty;
        }

        private static MediaFile CloneMediaFile(MediaFile file) => new()
        {
            TargetPath = file.TargetPath, FramesUsed = file.FramesUsed, AiConfidence = file.AiConfidence,
            OrientationProbabilities = file.OrientationProbabilities.ToArray(), DesiredRotation = file.DesiredRotation,
            RotationFixPlanned = file.RotationFixPlanned, Path = file.Path, IsVideo = file.IsVideo, Group = file.Group,
            GroupFolder = file.GroupFolder, RelativePath = file.RelativePath, Width = file.Width, Height = file.Height,
            Rotation = file.Rotation, DisplayWidth = file.DisplayWidth, DisplayHeight = file.DisplayHeight,
            ProbeSource = file.ProbeSource, Review = file.Review, Category = file.Category, Error = file.Error,
            OriginalArchivePath = file.OriginalArchivePath, SourceStateKnown = file.SourceStateKnown,
            SourceLength = file.SourceLength, SourceLastWriteUtcTicks = file.SourceLastWriteUtcTicks,
            CacheHit = file.CacheHit, IdentifyMilliseconds = file.IdentifyMilliseconds,
            VisualMilliseconds = file.VisualMilliseconds, FfprobeProcesses = file.FfprobeProcesses
        };

        private static MediaFile ProjectPlan(OrientationSortPlan plan) => new()
        {
            Path = plan.Source, Group = plan.GroupName, GroupFolder = plan.GroupFolder,
            RelativePath = Path.GetRelativePath(plan.GroupFolder, plan.Source),
            IsVideo = VideoExtensions.Contains(Path.GetExtension(plan.Source)),
            TargetPath = plan.Destination, ProbeSource = plan.OrientationSource,
            OriginalArchivePath = plan.Status == "original_archived" ? plan.ArchiveDestination ?? string.Empty : string.Empty,
            SourceLength = plan.SourceLength, SourceStateKnown = plan.SourceLength >= 0,
            SourceLastWriteUtcTicks = DateTime.UnixEpoch.Ticks + plan.SourceMtimeNanoseconds / 100,
            Width = plan.Width ?? 0, Height = plan.Height ?? 0, Rotation = plan.Rotation,
            DisplayWidth = plan.DisplayWidth ?? 0, DisplayHeight = plan.DisplayHeight ?? 0,
            FramesUsed = plan.FramesUsed, AiConfidence = plan.VisualScore, IdentifyMilliseconds = plan.IdentifyMilliseconds,
            VisualMilliseconds = plan.VisualMilliseconds, FfprobeProcesses = plan.FfprobeProcesses,
            Review = plan.Review, Error = plan.Error,
            Category = plan.Category switch
            {
                "horizontal" => MediaOrientation.Horizontal, "vertical" => MediaOrientation.Vertical,
                "square" => MediaOrientation.Square, "image" => MediaOrientation.Image, _ => MediaOrientation.Review
            }
        };

        private static void ReportDirection(OrientationSortProgress value, Action<SortProgress> progress) =>
            progress?.Invoke(new SortProgress
            {
                Percent = (int)value.Percent,
                Message = value.Message,
                IsBatchProgress = true,
                Counts = value.Counts,
                Copied = value.Copied,
                Stage = value.Stage,
                CompletedSlot = value.CompletedSlot,
                PreviousSlot = value.PreviousSlot,
                TotalPlanned = value.Total
            });

        private SortResult RunDirection(string root, SorterOptions options, Action<SortProgress> progress,
            Action<string> log, Func<bool> cancelled, IReadOnlyCollection<string> files, bool preview,
            IReadOnlyList<OrientationSortPlan> cachedPlans = null)
        {
            var service = new OrientationSortService();
            var direction = DirectionOptions(options, log);
            void Report(OrientationSortProgress value)
            {
                if (value.Counts is { } counts) lock (_countsGate) _lastLiveCounts = counts;
                ReportDirection(value, progress);
            }
            var batch = preview ? service.Preview(root, direction, files, Report, cancelled)
                : cachedPlans != null ? service.RunFromScan(root, direction, cachedPlans, progress: Report, isCancelled: cancelled,
                    manifestCreated: path =>
                    {
                        LastManifestPath = options.LastManifestPath = path;
                        log?.Invoke("方向整理清单：" + path);
                    })
                : service.Run(root, direction, files, progress: Report, isCancelled: cancelled,
                    manifestCreated: path =>
                    {
                        LastManifestPath = options.LastManifestPath = path;
                        log?.Invoke("方向整理清单：" + path);
                    });
            if (!preview) SortManifestStore.SafeLog(log, AppPaths.IsTestIsolationEnabled ? batch.Message : "方向整理完成；整理批次收尾完成。");
            LastReportPath = batch.ReportPath;
            LastMarkdownReportPath = batch.MarkdownReportPath;
            var result = new SortResult
            {
                DryRun = preview, Cancelled = batch.ExitCode == 130, Success = batch.Success, Message = batch.Message, ManifestPath = batch.ManifestPath,
                ReportPath = batch.ReportPath, MarkdownReportPath = batch.MarkdownReportPath,
                Copied = batch.Copied, Review = batch.Review, Skipped = batch.Skipped,
                Files = batch.Plans.Select(ProjectPlan).ToList()
            };
            result.FillCounts(result.Files);
            return result;
        }

        private static List<MediaFile> Enumerate(string root, SorterOptions options, HashSet<string> allowed,
            Action<string> log, Action<SortProgress> progress, Func<bool> isCancelled, List<string> errors)
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            int groupMode = options.GroupMode;
            var files = new List<MediaFile>();
            string rootName = new DirectoryInfo(root).Name;
            var dateRegex = new Regex("^\\d{4,6}$");
            void AddFile(string path, bool isLink = false)
            {
                string extension = Path.GetExtension(path);
                bool video = VideoExtensions.Contains(extension);
                if (!video && !ImageExtensions.Contains(extension)) return;
                if (AppPaths.IsTestIsolationEnabled)
                    OrientationFileSafety.RequireIndependentFile(SortManifestStore.CheckPath(root, path));
                var file = new MediaFile
                {
                    Path = path, IsVideo = video, Category = video ? MediaOrientation.Unknown : MediaOrientation.Image,
                    ProbeSource = "extension-only", Error = isLink ? "重解析点未读取，未移动。" : string.Empty
                };
                if (!isLink)
                {
                    try
                    {
                        var info = new FileInfo(path);
                        file.SourceLength = info.Length;
                        file.SourceLastWriteUtcTicks = info.LastWriteTimeUtc.Ticks;
                        file.SourceStateKnown = true;
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    { file.Error = "文件大小无法读取：" + error.Message; }
                }
                string relative = Path.GetRelativePath(root, path);
                string first = relative.Split(Path.DirectorySeparatorChar)[0];
                if (groupMode == 1 || dateRegex.IsMatch(rootName))
                { file.Group = rootName; file.GroupFolder = root; file.RelativePath = relative; }
                else if (dateRegex.IsMatch(first) && first != relative)
                { file.Group = first; file.GroupFolder = Path.Combine(root, first); file.RelativePath = Path.GetRelativePath(file.GroupFolder, path); }
                else if (groupMode != 2)
                { file.Group = rootName; file.GroupFolder = root; file.RelativePath = relative; }
                else return;
                file.TargetPath = BuildDestination(file);
                files.Add(file);
            }
            if (allowed != null)
            {
                foreach (string path in allowed)
                {
                    if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
                    try { AddFile(SortManifestStore.CheckPath(root, path)); }
                    catch (Exception error) { errors.Add(path + "：" + error.Message); }
                }
                return files;
            }
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
                string directory = pending.Pop();
                try
                {
                    foreach (FileSystemInfo entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
                    {
                        if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
                        bool link = (entry.Attributes & FileAttributes.ReparsePoint) != 0;
                        if ((entry.Attributes & FileAttributes.Directory) != 0)
                        {
                            if (link) errors.Add(entry.FullName + "：重解析目录未读取。");
                            else if (!IsCategoryFolder(entry.Name, new DirectoryInfo(directory).Name,
                                options.HorizontalFolderName, options.VerticalFolderName)) pending.Push(entry.FullName);
                        }
                        else AddFile(entry.FullName, link);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception error) { errors.Add(directory + "：目录枚举失败：" + error.Message); }
            }
            foreach (string error in errors) log?.Invoke(error);
            progress?.Invoke(new SortProgress { Message = $"后缀扫描完成：{files.Count} 个素材" });
            return files;
        }

        /// <summary>
        /// 二次扫描时跳过“已经整理过”的目录，避免把自己刚建好的归类夹再当素材切一层。
        /// 现在同时认三种形态：旧内部夹、旧“裸后缀”夹、定版“批次名+归类名”夹。
        /// </summary>
        internal static bool IsCategoryFolder(string name, string batchName, string horizontalFolderName = null,
            string verticalFolderName = null)
        {
            if (SorterStatePaths.LegacyFolders.Contains(name, StringComparer.OrdinalIgnoreCase)) return true;
            if (SkipFolderNames.Any(skip => name.EndsWith(skip, StringComparison.OrdinalIgnoreCase))) return true;

            string baseName = SortBatchNaming.BaseName(batchName);
            foreach (string extension in ImageExtensions.Concat(VideoExtensions))
            {
                string bare = extension.TrimStart('.');
                // 旧形态：裸后缀夹 / “批次名+后缀”；定版形态：“基名+后缀”。
                if (name.Equals(bare, StringComparison.OrdinalIgnoreCase)) return true;
                if (name.Equals(batchName + bare, StringComparison.OrdinalIgnoreCase)) return true;
                if (baseName.Length > 0 && name.Equals(baseName + bare, StringComparison.OrdinalIgnoreCase)) return true;
            }
            // 定版视频桶：基名 + 横版素材 / 竖版素材 / 方版素材。
            if (baseName.Length > 0 && name.StartsWith(baseName, StringComparison.OrdinalIgnoreCase)
                && SortBatchNaming.IsVideoBucketSuffix(name.Substring(baseName.Length), horizontalFolderName, verticalFolderName)) return true;
            return false;
        }

        // ------- 后缀整理的目标路径与文件动作 -------

        private static string BuildDestination(MediaFile file)
            => Path.Combine(file.GroupFolder, SortBatchNaming.ExtensionFolderName(file.GroupFolder, file.Path), file.RelativePath);

        private void MoveToDestination(string root, string source, string target, ExtensionSortOutcome outcome)
        {
            if (BeforeExtensionMove is { } verify)
            {
                // 收卡批次只接受身份不变的移动。回调返回后按此前身份锁定，拒绝并发换件。
                string id = IngestFileIdentity.Read(source);
                verify(source);
                using var locked = IngestFileIdentity.LockForMove(SortManifestStore.CheckPath(root, source), id);
                IngestFileIdentity.Move(locked, SortManifestStore.CheckPath(root, target));
                outcome.MoveMethod = "Rename";
                return;
            }
            // 不启用 MOVEFILE_COPY_ALLOWED 或覆盖；仅真正跨卷时才显式复制。
            int error = Rename(source, target);
            if (error == 0) { outcome.MoveMethod = "Rename"; return; }
            if (error != 17) throw new IOException("移动失败：" + source + " → " + target + "：" + new Win32Exception(error).Message);
            CopyAcrossVolumes(root, source, target, outcome);
        }

        internal static void CopyAcrossVolumes(string root, string source, string target, ExtensionSortOutcome outcome,
            Action beforeRemoval = null, Action<string> beforePublish = null)
        {
            string temporary = Path.Combine(Path.GetDirectoryName(target), ".后缀整理-" + Guid.NewGuid().ToString("N") + ".tmp");
            bool published = false;
            string temporaryId = null;
            try
            {
                SortManifestStore.CheckPath(root, source);
                SortManifestStore.CheckPath(root, temporary);
                SortFileIdentity sourceId, expected;
                // 复制期间禁止写入和改名。系统复制保留时间、属性和附加数据流。
                using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    sourceId = OrientationFileSafety.RenameIdentity(source);
                    expected = SortManifestStore.ReadIdentity(source);
                    temporaryId = OrientationFileSafety.CopyTemporary(source, temporary);
                }
                beforePublish?.Invoke(temporary);
                SortFileIdentity publishedId = OrientationFileSafety.PublishCopy(SortManifestStore.CheckPath(root, temporary),
                    temporaryId, SortManifestStore.CheckPath(root, target), expected);
                published = true;
                beforeRemoval?.Invoke();
                // 同一对受保护句柄复核两端文件 ID 和 SHA-256，删源也只对已核验句柄操作。
                OrientationFileSafety.VerifiedRemove(root, source, target, expected, sourceId: sourceId, backupId: publishedId);
                outcome.MoveMethod = "CopyDelete";
            }
            catch (Exception failure)
            {
                string message = "跨卷移动失败：" + source + " → " + target + "：" + failure.Message;
                if (published)
                {
                    outcome.RetainedCopy = true;
                    message += "；目标已发布，删源未确认。请核对两处文件，本次未撤回目标。";
                }
                else if (temporaryId != null)
                {
                    try
                    {
                        using var owned = IngestFileIdentity.LockForMove(SortManifestStore.CheckPath(root, temporary), temporaryId);
                        OrientationFileSafety.RemoveTemporary(owned.SafeFileHandle);
                    }
                    catch (Exception cleanup) { message += "；临时副本未清理：" + temporary + "：" + cleanup.Message; }
                }
                else if (File.Exists(temporary)) message += "；临时路径归属未确认：" + temporary;
                throw new IOException(message, failure);
            }
        }

        internal static int Rename(string source, string target)
            => MoveFileEx(ToNativePath(source), ToNativePath(target), 0) ? 0 : Marshal.GetLastWin32Error();

        private static string ToNativePath(string path)
        {
            string full = Path.GetFullPath(path);
            if (full.StartsWith(@"\\?\", StringComparison.Ordinal)) return full;
            return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full.Substring(2) : @"\\?\" + full;
        }

        [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool MoveFileEx(string source, string target, uint flags);

        private static string WriteReport(string root, ExtensionSortResult result)
        {
            string directory = SorterReportPaths.EnsureToday();
            string path = SorterReportPaths.NewPath(directory, "sorter", ".json");
            var payload = new
            {
                Schema = "mediatools.sorter.report.v1",
                Kind = "extension",
                GeneratedAt = DateTimeOffset.Now,
                Root = root,
                DryRun = result.DryRun,
                Cancelled = result.Cancelled,
                Success = result.Success,
                Message = result.Message,
                UndoSupported = !result.LocationRecordFailed && result.Copied > 0 && result.LocationRecordPath.Length > 0,
                LocationRecordPath = result.LocationRecordPath,
                UndoManifestPath = string.Empty,
                Summary = new
                {
                    Total = result.Outcomes.Count,
                    Copied = result.Copied,
                    Skipped = result.Skipped,
                    Review = result.Review,
                    HorizontalCount = result.HorizontalCount,
                    VerticalCount = result.VerticalCount,
                    SquareCount = result.SquareCount,
                    ImageRawCount = result.ImageRawCount,
                    ReviewCount = result.ReviewCount
                },
                Outcomes = result.Outcomes.Select(item => new
                {
                    Extension = Path.GetExtension(item.Source),
                    item.Source,
                    item.Target,
                    item.Copied,
                    item.Archive,
                    item.MoveMethod,
                    item.RetainedCopy,
                    item.Cancelled,
                    item.Error
                }).ToArray(),
                EnumerationErrors = result.EnumerationErrors.ToArray()
            };
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            JsonSerializer.Serialize(stream, payload, ReportJsonOptions);
            return path;
        }

        private static string WriteMarkdownReport(string root, ExtensionSortResult result)
        {
            if (string.IsNullOrWhiteSpace(result.ReportPath)) throw new IOException("JSON 清单路径尚未生成。");
            string path = SorterReportPaths.Check(Path.ChangeExtension(result.ReportPath, ".md"));
            using var writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(true));
            writer.WriteLine("# 素材整理报告");
            writer.WriteLine();
            writer.WriteLine("- 时间：" + DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture));
            writer.WriteLine("- 目录：" + MarkdownCell(root));
            writer.WriteLine("- 状态：" + (result.DryRun ? "预览，未移动文件" : result.Cancelled ? "已取消" : result.Success ? "完成" : "未全部完成"));
            writer.WriteLine("- 移动：" + result.Copied + "；未移动：" + result.Skipped + "；失败/未完成：" + result.Review);
            writer.WriteLine("- 机器清单（JSON）：" + MarkdownCell(result.ReportPath));
            if (result.LocationRecordPath.Length > 0)
                writer.WriteLine("- 位置记录（JSON）：" + MarkdownCell(result.LocationRecordPath));
            writer.WriteLine();
            writer.WriteLine("| 后缀 | 文件 | 结果 | 移动方式 | 说明 |");
            writer.WriteLine("| --- | --- | --- | --- | --- |");
            foreach (ExtensionSortOutcome item in result.Outcomes)
                writer.WriteLine("| " + MarkdownCell(Path.GetExtension(item.Source)) + " | " + MarkdownCell(item.Source)
                    + " | " + (item.Copied ? "已移动" : item.Cancelled ? "已取消，未移动" : item.Error.Length > 0 ? "失败/保留" : "未移动")
                    + " | " + MarkdownCell(item.MoveMethod) + " | " + MarkdownCell(item.Error) + " |");
            foreach (string error in result.EnumerationErrors)
                writer.WriteLine("| 目录 |  | 失败 |  | " + MarkdownCell(error) + " |");
            return path;
        }

        private static string MarkdownCell(string value) => (value ?? string.Empty).Replace("|", "\\|")
            .Replace("\r", " ").Replace("\n", " ").Replace("`", "\\`");

        private static readonly JsonSerializerOptions ReportJsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
    }
}
