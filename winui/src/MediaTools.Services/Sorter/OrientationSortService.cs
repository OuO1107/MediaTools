#nullable enable

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using MediaTools.Core;
using MediaTools.Services.Sorter;

namespace MediaTools.Modules.Sorter
{
    public sealed class OrientationSortService
    {
        private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
        private static readonly HashSet<string> Videos = new HashSet<string>(new[]
        {
            ".mp4", ".mov", ".m4v", ".avi", ".mkv", ".webm", ".wmv", ".mpg", ".mpeg", ".mts", ".m2ts", ".3gp", ".flv", ".ts", ".vob", ".rm", ".rmvb"
        }, Paths);
        private static readonly HashSet<string> Images = new HashSet<string>(new[]
        {
            ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif", ".tif", ".tiff", ".heic", ".heif", ".dng", ".arw", ".cr2", ".cr3", ".nef", ".orf", ".rw2", ".raf", ".srw", ".pef"
        }, Paths);
        private static readonly IReadOnlyDictionary<string, string> Categories = new Dictionary<string, string>
        {
            ["horizontal"] = "横版素材", ["vertical"] = "竖版素材", ["square"] = "方版素材", ["review"] = "需人工确认", ["unknown"] = "无法识别"
        };

        public IReadOnlyList<OrientationSortPlan> Identify(string root, OrientationSortOptions options,
            IReadOnlyCollection<string>? sources = null, Action<OrientationSortProgress>? progress = null, Func<bool>? isCancelled = null)
        {
            root = Validate(root, options, false, true);
            var reporter = new Reporter(progress);
            return BuildPlans(root, options, sources, null, reporter, isCancelled, false, false);
        }

        public OrientationSortResult Preview(string root, OrientationSortOptions options,
            IReadOnlyCollection<string>? sources = null, Action<OrientationSortProgress>? progress = null, Func<bool>? isCancelled = null)
        {
            root = Validate(root, options, false, false);
            var reporter = new Reporter(progress);
            IReadOnlyList<OrientationSortPlan> plans = BuildPlans(root, options, sources, null, reporter, isCancelled, false, false);
            var result = new OrientationSortResult { Plans = plans, ExitCode = 0 };
            bool plannedSuccess = !plans.Any(plan => plan.Error.Length > 0 && !IsReview(plan));
            result.ExitCode = plannedSuccess ? 0 : 1;
            try
            {
                result.ReportPath = WriteReport(root, options, plans, result, dryRun: true, plannedSuccess);
                result.MarkdownReportPath = WriteMarkdownReport(root, plans, result.ReportPath, result, dryRun: true);
                reporter.Advance("report", "写入整理报告：" + result.ReportPath, 1, 1);
            }
            catch (Exception error)
            {
                result.ExitCode = 1;
                result.Message = "方向整理报告生成失败：" + error.Message;
            }
            if (result.ReportPath.Length == 0 || result.MarkdownReportPath.Length == 0) result.ExitCode = 1;
            Complete(result);
            return result;
        }

        public OrientationSortResult Run(string root, OrientationSortOptions options,
            IReadOnlyCollection<string>? sources = null, IReadOnlyCollection<OrientationSortPlan>? identified = null,
            SortManifestSession? manifest = null, Action<OrientationSortProgress>? progress = null, Func<bool>? isCancelled = null,
            Action<string>? manifestCreated = null) =>
            RunCore(root, options, sources, identified, manifest, progress, isCancelled, manifestCreated, false);

        internal OrientationSortResult RunFromScan(string root, OrientationSortOptions options,
            IReadOnlyList<OrientationSortPlan> identified, SortManifestSession? manifest = null,
            Action<OrientationSortProgress>? progress = null, Func<bool>? isCancelled = null,
            Action<string>? manifestCreated = null) =>
            RunCore(root, options, null, identified, manifest, progress, isCancelled, manifestCreated, true);

        private OrientationSortResult RunCore(string root, OrientationSortOptions options,
            IReadOnlyCollection<string>? sources, IReadOnlyCollection<OrientationSortPlan>? identified,
            SortManifestSession? manifest, Action<OrientationSortProgress>? progress, Func<bool>? isCancelled,
            Action<string>? manifestCreated, bool trustedIdentified)
        {
            root = Validate(root, options, true, false);
            if (sources != null && identified != null) throw new ArgumentException("sources 与 identified 必须互斥。");
            if (manifest != null && !SortManifestStore.SamePath(root, manifest.Root)) throw new ArgumentException("清单根目录不一致。", nameof(manifest));
            var result = new OrientationSortResult();
            bool ownsManifest = manifest == null;
            var reporter = new Reporter(progress);
            try
            {
                CheckCancelled(isCancelled);
                manifest ??= SortManifestSession.Create(root);
                result.ManifestPath = manifest.ManifestPath;
                manifest.EnsureWritable();
                manifestCreated?.Invoke(result.ManifestPath);
                long identifyStart = SorterPerfTrace.Start();
                IReadOnlyList<OrientationSortPlan> plans = BuildPlans(root, options, sources, identified, reporter, isCancelled, true, trustedIdentified);
                SorterPerfTrace.Stop("wall_identify", identifyStart);
                result.Plans = plans;
                long copyPhaseStart = SorterPerfTrace.Start();
                if (options.OrientationMode == OrientationDetectionMode.Fast && !options.DeleteOriginalsAfterVerify)
                {
                    int moveWorkers = Math.Min(Math.Clamp(options.Workers, 1, 32), 2);
                    Parallel(plans, moveWorkers, isCancelled, plan =>
                    {
                        int previous = Slot(plan);
                        CopyPlan(plan, options, manifest, isCancelled);
                        reporter.Advance("copy", (plan.Status == "moved" ? "移动分类：" : "处理分类：") + Path.GetFileName(plan.Source),
                            0, plans.Count, Slot(plan), previous, plan.WasCopied);
                    });
                }
                else
                {
                    using var pools = new SorterCopyPools(root, options.Workers);
                    options.Log?.Invoke($"复制分池：verify={pools.Verify.Capacity}; write={pools.Write.Capacity}; rotational={pools.Rotational}");
                    Parallel(plans, pools.Workers, isCancelled, plan =>
                    {
                        int previous = Slot(plan);
                        CopyPlan(plan, options, manifest, isCancelled, pools);
                        reporter.Advance("copy", (plan.Status == "moved" ? "移动分类：" : "处理分类：") + Path.GetFileName(plan.Source),
                            0, plans.Count, Slot(plan), previous, plan.WasCopied);
                    });
                }
                SorterPerfTrace.Stop("wall_copy", copyPhaseStart);
                long verifyStart = SorterPerfTrace.Start();
                (result.Verified, result.MissingOrBad) = Verify(plans, reporter, isCancelled);
                SorterPerfTrace.Stop("wall_verify", verifyStart);
                bool hasUnclassifiedVideo = plans.Any(plan =>
                    Videos.Contains(Path.GetExtension(plan.Source)) && IsReview(plan));
                if (options.DeleteOriginalsAfterVerify && result.MissingOrBad == 0 && !hasUnclassifiedVideo)
                    (result.Deleted, result.DeleteSkipped) = DeleteOriginals(plans, options.OrientationMode, manifest, reporter, isCancelled);
                bool plannedSuccess = result.MissingOrBad == 0 && !manifest.HasPending
                    && !plans.Any(plan => plan.Error.Length > 0 && !IsReview(plan));
                result.ExitCode = plannedSuccess ? 0 : 1;
                try
                {
                    result.ReportPath = WriteReport(root, options, plans, result, dryRun: false, plannedSuccess);
                    result.MarkdownReportPath = WriteMarkdownReport(root, plans, result.ReportPath, result, dryRun: false);
                    reporter.Advance("report", "写入整理报告：" + result.ReportPath, 1, 1);
                }
                catch (Exception error)
                {
                    result.ExitCode = 1;
                    result.Message = "方向整理报告生成失败：" + error.Message;
                }
                result.ExitCode = result.MissingOrBad == 0 && !manifest.HasPending
                    && !plans.Any(plan => plan.Error.Length > 0 && !IsReview(plan))
                    && result.ReportPath.Length > 0 && result.MarkdownReportPath.Length > 0 ? 0 : 1;
            }
            catch (OperationCanceledException) { result.ExitCode = 130; result.Message = "整理已取消；保留清单及尚未确认的 Pending 动作。"; }
            catch (Exception error) { result.ExitCode = 1; result.Message = "整理失败，保留清单供检查：" + error.Message; }
            finally
            {
                if (ownsManifest && manifest != null)
                {
                    try { manifest.Finish(result.ExitCode == 0); }
                    catch (Exception error) { result.ExitCode = 1; result.Message += "；无法保存批次结束状态：" + error.Message; }
                    finally { manifest.Dispose(); }
                }
            }
            Complete(result);
            return result;
        }

        /// <summary>立即释放处于闲置状态的共享 ONNX 方向识别会话（无进行中任务时生效，下次使用自动重建）。</summary>
        public static void ReleaseIdleSharedSession() => OrientationContentAnalyzer.ReleaseIdleSharedSessionNow();

        private static string Validate(string root, OrientationSortOptions options, bool execute, bool identify)
        {
            ArgumentNullException.ThrowIfNull(options);
            (options.HorizontalFolderName, options.VerticalFolderName) =
                SortBatchNaming.NormalizeOrientationFolderNames(options.HorizontalFolderName, options.VerticalFolderName);
            SorterService.RequireIsolatedInputRoot(root);
            if (AppPaths.IsTestIsolationEnabled && options.ReportDirectory != "_orientation_sort_reports")
                throw new IOException("隔离模式禁止自定义方向报告目录。");
            root = SortManifestStore.CanonicalRoot(root);
            if (!Enum.IsDefined(options.GroupMode) || !Enum.IsDefined(options.OrientationMode)) throw new ArgumentException("分组或方向模式无效。");
            _ = new Regex(options.DateFolderRegex, RegexOptions.None, TimeSpan.FromSeconds(2));
            if (execute && options.OverwriteMismatched) throw new ArgumentException("执行时不允许覆盖已有分类件。");
            if (string.IsNullOrWhiteSpace(options.FfprobePath)) throw new ArgumentException("ffprobe 路径不能为空。");
            if (!identify)
            {
                if (string.IsNullOrWhiteSpace(options.ReportDirectory) || Path.IsPathRooted(options.ReportDirectory))
                    throw new ArgumentException("报告目录必须是根目录内的相对路径。");
                _ = SorterReportPaths.Today;
            }
            return root;
        }

        private static IReadOnlyList<OrientationSortPlan> BuildPlans(string root, OrientationSortOptions options,
            IReadOnlyCollection<string>? sources, IReadOnlyCollection<OrientationSortPlan>? identified,
            Reporter reporter, Func<bool>? isCancelled, bool execute, bool trustedIdentified)
        {
            reporter.Emit("scan", "正在扫描素材文件...", 0, 0);
            var inherited = new Dictionary<string, OrientationSortPlan>(Paths);
            if (AppPaths.IsTestIsolationEnabled && identified != null && !trustedIdentified)
                throw new IOException("隔离模式必须重新识别样本，不能复用外部识别清单。");
            if (identified != null)
                foreach (OrientationSortPlan plan in identified)
                {
                    if (plan == null) throw new ArgumentException("识别清单包含空条目。");
                    string source = SortManifestStore.CheckPath(root, plan.Source);
                    inherited.TryAdd(source, plan);
                }
            IEnumerable<string> input = identified != null ? inherited.Keys : sources ?? Enumerate(root, options, reporter, isCancelled);
            var pattern = new Regex(options.DateFolderRegex, RegexOptions.None, TimeSpan.FromSeconds(2));
            string[] selected = input.Select(path => SortManifestStore.CheckPath(root, path)).Distinct(Paths)
                .Where(path => SorterService.SupportsExtension(path) && Group(root, path, pattern, options.GroupMode) != null).ToArray();
            if (AppPaths.IsTestIsolationEnabled)
            {
                foreach (string source in selected)
                {
                    CheckCancelled(isCancelled);
                    OrientationFileSafety.RequireIndependentFile(source);
                }
                if (selected.Any(path => Videos.Contains(Path.GetExtension(path))))
                {
                    options.FfprobePath = OrientationFileSafety.IsolatedResource(options.FfprobePath, "ffprobe.exe");
                    if (options.OrientationMode == OrientationDetectionMode.Accurate)
                    {
                        options.FfmpegPath = OrientationFileSafety.IsolatedResource(options.FfmpegPath, "ffmpeg.exe");
                        options.OnnxModelPath = OrientationFileSafety.IsolatedResource(options.OnnxModelPath, "orientation.onnx");
                    }
                }
            }
            reporter.SetTotal((long)selected.Length * (execute ? options.DeleteOriginalsAfterVerify ? 4 : 3 : 1) + 1);
            reporter.Emit("scan", $"扫描完成：找到 {selected.Length} 个待处理素材", 0, selected.Length);
            var plans = new OrientationSortPlan[selected.Length];
            CacheContext? cache = null;
            if (!AppPaths.IsTestIsolationEnabled && options.OrientationMode == OrientationDetectionMode.Accurate)
            {
                string configuredModel = string.IsNullOrWhiteSpace(options.OnnxModelPath)
                    ? Path.Combine(AppContext.BaseDirectory, "Assets", "Models", "orientation.onnx")
                    : options.OnnxModelPath;
                if (OrientationResultCache.TryGetModelStamp(configuredModel, out string modelFull, out long modelLen, out long modelTicks))
                    cache = new CacheContext(new OrientationResultCache(), modelFull, modelLen, modelTicks);
            }
            using var analyzer = new OrientationContentAnalyzer(options);
            try
            {
                Dictionary<string, OrientationMetadata>? batchProbe = null;
                Dictionary<string, OrientationContentResult>? batchContent = null;
                Dictionary<string, (long Length, long MtimeNanoseconds)>? batchStates = null;
                if (options.OrientationMode == OrientationDetectionMode.Accurate && identified == null)
                {
                    var pending = new List<(int Index, string Source)>();
                    batchStates = new Dictionary<string, (long Length, long MtimeNanoseconds)>(Paths);
                    for (int index = 0; index < selected.Length; index++)
                    {
                        CheckCancelled(isCancelled);
                        string source = selected[index];
                        if (inherited.ContainsKey(source) || Images.Contains(Path.GetExtension(source))) continue;
                        (long length, long mtime) = SourceState(source);
                        if (cache != null && TryGetCache(source, length, mtime, options, cache, out _)) continue;
                        batchStates[source] = (length, mtime);
                        pending.Add((index, source));
                    }
                    if (pending.Count > 0)
                    {
                        long batchStart = SorterPerfTrace.Start();
                        batchProbe = new Dictionary<string, OrientationMetadata>(Paths);
                        OrientationMetadata[] probed = SorterNativeBackend.ProbeBatch(
                            pending.Select(item => item.Source).ToArray(), options.FfprobePath, isCancelled);
                        SorterPerfTrace.Stop("native_probe_batch", batchStart);
                        var analyzeItems = new OrientationAnalyzeItem[pending.Count];
                        for (int index = 0; index < pending.Count; index++)
                        {
                            string source = pending[index].Source;
                            OrientationMetadata metadata = probed[index];
                            batchProbe[source] = metadata;
                            int? displayWidth = metadata.DisplayWidth, displayHeight = metadata.DisplayHeight;
                            if (metadata.Rotation is 90 or 270) (displayWidth, displayHeight) = (displayHeight, displayWidth);
                            string category = Classify(displayWidth, displayHeight);
                            bool? expectedRawSideways = category is "horizontal" or "vertical" && metadata.Rotation is 0 or 90 or 180 or 270
                                ? metadata.Rotation is 90 or 270 : null;
                            analyzeItems[index] = new OrientationAnalyzeItem(source, metadata.DurationSeconds,
                                expectedRawSideways, metadata.Width, metadata.Height);
                        }
                        long analyzeStart = SorterPerfTrace.Start();
                        OrientationContentResult[] analyzed = analyzer.AnalyzeBatch(analyzeItems, isCancelled);
                        SorterPerfTrace.Stop("native_analyze_batch", analyzeStart);
                        batchContent = new Dictionary<string, OrientationContentResult>(Paths);
                        for (int index = 0; index < pending.Count; index++)
                            batchContent[pending[index].Source] = analyzed[index];
                    }
                }
                Action<int> identify = index =>
                {
                    string source = selected[index];
                    plans[index] = MakePlan(root, source, options, pattern, inherited.GetValueOrDefault(source), analyzer,
                        cache, isCancelled, batchProbe, batchContent, batchStates);
                    reporter.Advance("identify", "识别方向：" + Path.GetFileName(source), 0, selected.Length, Slot(plans[index]));
                };
                Parallel(Enumerable.Range(0, selected.Length), options.Workers, isCancelled, identify);
            }
            finally
            {
                cache?.Store.Flush();
            }
            return plans;
        }

        private static bool TryGetCache(string source, long length, long mtimeNanoseconds, OrientationSortOptions options,
            CacheContext cache, out OrientationCacheEntry? cached)
        {
            cached = null;
            if (options.OrientationMode != OrientationDetectionMode.Accurate) return false;
            if (!cache.Store.TryGet(source, length, mtimeNanoseconds,
                    cache.ModelPath, cache.ModelLength, cache.ModelMtimeTicks, out cached) || cached is null)
                return false;
            return cached.Category == "review"
                || (IsAxis(cached.Category)
                    && OrientationRecognitionPolicy.Accepts(cached.OrientationSource, options.OrientationMode)
                    && cached.FramesUsed >= (cached.RequiresRotationFix ? 3 : 1)
                    && (!string.Equals(cached.OrientationSource, OrientationRecognitionPolicy.OnnxCorrectsMetadata, StringComparison.Ordinal)
                        || cached.RequiresRotationFix));
        }

        private static IReadOnlyCollection<string> Enumerate(string root, OrientationSortOptions options, Reporter reporter,
            Func<bool>? isCancelled)
        {
            CheckCancelled(isCancelled);
            SortManifestStore.CheckPath(root, Path.Combine(root, ".orientation-path-check"));
            SorterNativeEnumerateResult native = SorterNativeBackend.Enumerate(root,
                Images.ToArray(), Videos.ToArray(), SorterStatePaths.LegacyFolders, SorterService.SkipFolderNames,
                options.HorizontalFolderName, options.VerticalFolderName, isCancelled);
            var result = new List<string>(native.Files.Length);
            foreach (string file in native.Files)
            {
                CheckCancelled(isCancelled);
                result.Add(SortManifestStore.CheckPath(root, file));
            }
            result.Sort(Paths);
            reporter.Emit("scan", $"枚举完成：检查 {native.CheckedFiles} 个文件，找到 {result.Count} 个素材",
                native.CheckedFiles, native.CheckedFiles);
            return result;
        }

        internal static IReadOnlyList<string> EnumeratePlannedSources(string root, OrientationSortOptions options, Func<bool>? isCancelled = null)
        {
            var reporter = new Reporter(null);
            IReadOnlyCollection<string> enumerated = Enumerate(root, options, reporter, isCancelled);
            var pattern = new Regex(options.DateFolderRegex, RegexOptions.None, TimeSpan.FromSeconds(2));
            return enumerated
                .Where(path => SorterService.SupportsExtension(path) && Group(root, path, pattern, options.GroupMode) != null)
                .ToArray();
        }

        private static (string Name, string Folder, string Relative)? Group(string root, string source, Regex pattern, OrientationGroupMode mode)
        {
            string rootName = new DirectoryInfo(root).Name.Trim();
            if (rootName.Length == 0) rootName = "已选文件夹";
            string relative = Path.GetRelativePath(root, source);
            if (mode == OrientationGroupMode.Selected || pattern.IsMatch(new DirectoryInfo(root).Name)) return (rootName, root, relative);
            string[] parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (parts.Length > 1 && pattern.IsMatch(parts[0]))
            {
                string folder = Path.Combine(root, parts[0]);
                return (parts[0], folder, Path.GetRelativePath(folder, source));
            }
            return mode == OrientationGroupMode.Date ? null : (rootName, root, relative);
        }

        private sealed record CacheContext(OrientationResultCache Store, string ModelPath, long ModelLength, long ModelMtimeTicks);

        private static OrientationSortPlan MakePlan(string root, string source, OrientationSortOptions options, Regex pattern,
            OrientationSortPlan? inherited, OrientationContentAnalyzer analyzer, CacheContext? cache, Func<bool>? isCancelled,
            IReadOnlyDictionary<string, OrientationMetadata>? batchProbe = null,
            IReadOnlyDictionary<string, OrientationContentResult>? batchContent = null,
            IReadOnlyDictionary<string, (long Length, long MtimeNanoseconds)>? batchStates = null)
        {
            CheckCancelled(isCancelled);
            var group = Group(root, source, pattern, options.GroupMode)!.Value;
            var timer = Stopwatch.StartNew();
            var plan = new OrientationSortPlan { Source = source, GroupName = group.Name, GroupFolder = group.Folder, OrientationSource = OrientationRecognitionPolicy.Metadata };
            (long capturedLength, long capturedMtime) = SourceState(source);
            bool batchSourceChanged = false;
            if (batchStates != null && batchStates.TryGetValue(source, out var capturedState))
            {
                capturedLength = capturedState.Length;
                capturedMtime = capturedState.MtimeNanoseconds;
                // 预探测/推理前采集的状态与使用结果时不一致：禁止旧帧结果参与归类或写入缓存。
                batchSourceChanged = SourceState(source) != (capturedLength, capturedMtime);
            }
            (plan.SourceLength, plan.SourceMtimeNanoseconds) = (capturedLength, capturedMtime);
            bool image = Images.Contains(Path.GetExtension(source));
            if (batchSourceChanged)
            {
                plan.Category = "review"; plan.OrientationSource = "source_changed_review";
                plan.Error = "source changed during identify; manual review required";
            }
            else if (inherited != null)
            {
                plan.Width = inherited.Width; plan.Height = inherited.Height; plan.Rotation = inherited.Rotation;
                plan.DisplayWidth = inherited.DisplayWidth; plan.DisplayHeight = inherited.DisplayHeight;
                plan.VisualRotation = inherited.VisualRotation; plan.VisualScore = inherited.VisualScore;
                plan.FramesUsed = inherited.FramesUsed;
                plan.RequiresRotationFix = inherited.RequiresRotationFix;
                plan.TargetRotation = inherited.TargetRotation;
                plan.RotationFixed = inherited.RotationFixed;
                plan.Category = inherited.Category ?? "review";
                plan.OrientationSource = string.IsNullOrEmpty(inherited.OrientationSource) ? "session_identify" : inherited.OrientationSource;
                plan.Error = inherited.Error ?? string.Empty;
                if (inherited.Review || !(Categories.ContainsKey(plan.Category) || plan.Category == "image")) plan.Category = "review";
                if (!image && plan.Category != "review")
                {
                    string rejection = OrientationRecognitionPolicy.InheritedRejectionReason(options.OrientationMode,
                        plan.Category, plan.OrientationSource, plan.FramesUsed, plan.RequiresRotationFix);
                    if (rejection.Length > 0) { plan.Category = "review"; plan.Error = rejection; }
                }
                if (plan.SourceLength < 0 || inherited.SourceLength != plan.SourceLength || inherited.SourceMtimeNanoseconds != plan.SourceMtimeNanoseconds)
                { plan.Category = "review"; plan.Error = "source changed after session identify; manual review required"; }
            }
            else if (image) { plan.Category = "image"; plan.OrientationSource = "extension"; }
            else
            {
                bool cacheHit = false;
                if (cache != null
                    && TryGetCache(source, plan.SourceLength, plan.SourceMtimeNanoseconds, options, cache, out OrientationCacheEntry? cached)
                    && cached != null)
                {
                    plan.Width = cached.Width; plan.Height = cached.Height; plan.Rotation = cached.Rotation;
                    plan.DisplayWidth = cached.DisplayWidth; plan.DisplayHeight = cached.DisplayHeight;
                    plan.VisualRotation = cached.VisualRotation; plan.VisualScore = cached.VisualScore;
                    plan.FramesUsed = cached.FramesUsed;
                    plan.RequiresRotationFix = cached.RequiresRotationFix;
                    plan.TargetRotation = cached.TargetRotation;
                    plan.Category = cached.Category;
                    plan.OrientationSource = cached.OrientationSource;
                    plan.Error = cached.Error ?? string.Empty;
                    plan.FfprobeProcesses = 0;
                    plan.VisualMilliseconds = 0;
                    cacheHit = true;
                }
                if (!cacheHit)
                {
                    OrientationMetadata metadata;
                    if (batchProbe != null && batchProbe.TryGetValue(source, out OrientationMetadata? preProbed))
                    {
                        metadata = preProbed;
                    }
                    else
                    {
                        long probeStart = SorterPerfTrace.Start();
                        metadata = OrientationMetadataProbe.Probe(source, options.FfprobePath, isCancelled);
                        SorterPerfTrace.Stop("probe", probeStart);
                    }
                    plan.FfprobeProcesses = metadata.InProcess ? 0 : 1; plan.Width = metadata.Width; plan.Height = metadata.Height;
                    plan.Rotation = metadata.Rotation; plan.Error = metadata.Error;
                    plan.DisplayWidth = metadata.DisplayWidth; plan.DisplayHeight = metadata.DisplayHeight;
                    if (metadata.Rotation is 90 or 270) (plan.DisplayWidth, plan.DisplayHeight) = (plan.DisplayHeight, plan.DisplayWidth);
                    plan.Category = Classify(plan.DisplayWidth, plan.DisplayHeight);
                    if (options.OrientationMode == OrientationDetectionMode.Accurate)
                    {
                        var visualTimer = Stopwatch.StartNew();
                        // 与下方冲突公式等价：未旋转帧上视觉判为竖向应等于容器旋转标记是否为 90/270。
                        bool? expectedRawSideways = plan.Category is "horizontal" or "vertical" && plan.Rotation is 0 or 90 or 180 or 270
                            ? plan.Rotation is 90 or 270
                            : null;
                        OrientationContentResult content;
                        if (batchContent != null && batchContent.TryGetValue(source, out OrientationContentResult? preAnalyzed))
                            content = preAnalyzed;
                        else
                            content = analyzer.AnalyzeBatch(new[]
                            {
                                new OrientationAnalyzeItem(source, metadata.DurationSeconds, expectedRawSideways, plan.Width, plan.Height)
                            }, isCancelled)[0];
                        plan.VisualMilliseconds = visualTimer.Elapsed.TotalMilliseconds;
                        plan.FramesUsed = content.FramesUsed;
                        plan.VisualRotation = content.Rotation; plan.VisualScore = Math.Round(content.Score, 2);
                        string visualError = string.Empty;
                        if (!content.Sideways.HasValue)
                        {
                            bool unavailable = content.Error.StartsWith("accurate mode unavailable:", StringComparison.Ordinal);
                            plan.Category = "review";
                            plan.OrientationSource = unavailable ? "accurate_unavailable_review" : "visual_low_confidence_review";
                            visualError = (unavailable ? "准确模式内容核查不可用，回退人工确认，原位保留；" : "内容核查拿不准，原位保留待人工确认；") + content.Error;
                        }
                        else if (content.Error.Length > 0 || plan.Category == "unknown" || plan.Rotation is not (0 or 90 or 180 or 270))
                        {
                            plan.Category = "review"; plan.OrientationSource = "metadata_unknown_review";
                            visualError = content.Error.Length > 0 ? content.Error : "invalid metadata dimensions or rotation; manual review required";
                        }
                        else
                        {
                            bool visualMismatch = plan.Category is "horizontal" or "vertical"
                                && content.Sideways.Value != (plan.Rotation is 90 or 270);
                            OrientationVisualDecision decision = OrientationRecognitionPolicy.DecideVisual(
                                plan.Category, plan.Rotation, content,
                                visualMismatch && IsoBmffRotationWriter.TryPrepare(source, content.Rotation, out _));
                            plan.Category = decision.Category;
                            plan.OrientationSource = decision.OrientationSource;
                            if (decision.RequiresRotationFix)
                            {
                                plan.RequiresRotationFix = true;
                                plan.TargetRotation = decision.TargetRotation;
                            }
                            if (decision.Error.Length > 0) visualError = decision.Error;
                        }
                        if (visualError.Length > 0) plan.Error = (plan.Error + "; " + visualError).Trim(';', ' ');
                        if (cache != null && Matches(plan)
                            && string.IsNullOrEmpty(metadata.Error)
                            && !string.Equals(plan.OrientationSource, "accurate_unavailable_review", StringComparison.Ordinal))
                        {
                            cache.Store.Put(new OrientationCacheEntry(
                                source, plan.SourceLength, plan.SourceMtimeNanoseconds,
                                cache.ModelPath, cache.ModelLength, cache.ModelMtimeTicks,
                                OrientationResultCache.PolicyVersion,
                                plan.Width, plan.Height, plan.Rotation, plan.DisplayWidth, plan.DisplayHeight,
                                metadata.DurationSeconds, content.Sideways, plan.VisualRotation, plan.VisualScore,
                                plan.FramesUsed, plan.Category, plan.OrientationSource, plan.Error,
                                content.ThreeFramesAgree, plan.RequiresRotationFix, plan.TargetRotation));
                        }
                    }
                }
            }
            if (image)
            {
                plan.Width = plan.Height = plan.DisplayWidth = plan.DisplayHeight = null;
                plan.Rotation = 0; plan.OrientationSource = "extension";
                if (plan.Category != "review") plan.Category = "image";
            }
            if (plan.Error.Length > 0 || plan.Category == "unknown") plan.Category = "review";
            plan.CategoryName = plan.Category == "image"
                ? Path.GetExtension(source).Substring(1).ToLowerInvariant()
                : CategoryFolderName(plan.Category, options);
            string batchName = SortBatchNaming.BaseName(group.Folder);
            plan.Destination = Path.Combine(group.Folder, batchName + plan.CategoryName, group.Relative);
            plan.ArchiveDestination = Path.Combine(group.Folder, batchName + "原素材", group.Relative);
            if (AppPaths.IsTestIsolationEnabled && plan.Category != "review")
            {
                // 分类目录可能在枚举时被跳过，读取同名文件大小前仍须检查整条目标路径。
                OrientationFileSafety.CheckIsolatedTarget(root, plan.Destination);
                OrientationFileSafety.CheckIsolatedTarget(root, plan.ArchiveDestination);
            }
            if (plan.Category == "review") { KeepForReview(plan, plan.Error); plan.ArchiveDestination = null; }
            else if (Directory.Exists(plan.Destination)) KeepForReview(plan, "分类目标已被同名目录占用。");
            else if (File.Exists(plan.Destination))
                plan.Status = new FileInfo(source).Length == new FileInfo(plan.Destination).Length ? "exists_same_size"
                    : options.SkipExisting ? "exists_different_size_skipped" : "exists_different_size_not_copied";
            plan.IdentifyMilliseconds = timer.Elapsed.TotalMilliseconds;
            return plan;
        }

        private static string Classify(int? width, int? height) => width is null or <= 0 || height is null or <= 0 ? "unknown"
            : width > height ? "horizontal" : height > width ? "vertical" : "square";

        private static bool IsAxis(string category) => category is "horizontal" or "vertical" or "square";
        private static bool IsReview(OrientationSortPlan plan) => plan.Category is "review" or "unknown";
        private static string CategoryFolderName(string category, OrientationSortOptions options)
            => category == "horizontal" ? options.HorizontalFolderName
                : category == "vertical" ? options.VerticalFolderName
                : Categories.TryGetValue(category, out string? name) ? name : "其他";

        private static (long Length, long Nanoseconds) SourceState(string path)
        {
            try
            {
                var file = new FileInfo(path);
                return file.Exists ? (file.Length, checked((file.LastWriteTimeUtc.Ticks - DateTime.UnixEpoch.Ticks) * 100)) : (-1, -1);
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is OverflowException) { return (-1, -1); }
        }

        private static bool Matches(OrientationSortPlan plan) => plan.SourceLength >= 0
            && SourceState(plan.Source) == (plan.SourceLength, plan.SourceMtimeNanoseconds);

        private static void KeepForReview(OrientationSortPlan plan, string? error = null)
        {
            plan.Category = "review"; plan.CategoryName = "需人工确认（原位保留）"; plan.Review = true;
            plan.Status = "manual_review_original_kept"; plan.Destination = plan.Source;
            plan.Error = error ?? "source changed before or during write; manual review required";
        }

        private static void CopyPlan(OrientationSortPlan plan, OrientationSortOptions options, SortManifestSession manifest, Func<bool>? isCancelled,
            SorterCopyPools? pools = null)
        {
            CheckCancelled(isCancelled);
            manifest.EnsureWritable();
            if (IsReview(plan)) { KeepForReview(plan, plan.Error); return; }
            if (Videos.Contains(Path.GetExtension(plan.Source)) && (!IsAxis(plan.Category)
                || !OrientationRecognitionPolicy.Accepts(plan.OrientationSource, options.OrientationMode)))
            { KeepForReview(plan, "视频缺少当前策略的有效识别结论，原位保留待人工确认"); return; }
            if (AppPaths.IsTestIsolationEnabled)
            {
                OrientationFileSafety.RequireIndependentFile(SortManifestStore.CheckPath(manifest.Root, plan.Source));
                OrientationFileSafety.CheckIsolatedTarget(manifest.Root, plan.Destination);
            }
            if (!Matches(plan)) { KeepForReview(plan); return; }
            if (SortManifestStore.SamePath(plan.Source, plan.Destination)) return;
            manifest.CheckPaths(plan.Source, plan.Destination);
            if (!options.DeleteOriginalsAfterVerify && options.OrientationMode == OrientationDetectionMode.Fast)
            {
                if (Exists(plan.Destination)) { KeepForReview(plan, "分类目标已存在，未覆盖，源文件保留。"); return; }
                CheckCancelled(isCancelled);
                Directory.CreateDirectory(Path.GetDirectoryName(plan.Destination)!);
                SortFileIdentity identity = OrientationFileSafety.RenameIdentity(plan.Source);
                int move = manifest.BeginRename(plan.Source, plan.Destination, identity);
                manifest.EnsureWritable(); manifest.CheckPaths(plan.Source, plan.Destination);
                if (!Matches(plan) || OrientationFileSafety.RenameIdentity(plan.Source) != identity)
                { manifest.Mark(move, "NotApplied"); KeepForReview(plan); return; }
                int error = SorterService.Rename(plan.Source, plan.Destination);
                if (error == 0)
                {
                    if (OrientationFileSafety.RenameIdentity(plan.Destination) != identity || Exists(plan.Source))
                        throw new IOException("移动后文件身份发生变化，请保留清单核对。");
                    manifest.Mark(move, "Applied");
                    plan.Status = "moved"; plan.WasCopied = true; plan.ArchiveDestination = null;
                    return;
                }
                manifest.Mark(move, "NotApplied");
                if (error != 17) { KeepForReview(plan, "同盘移动失败，未覆盖目标，原件保留。" + new Win32Exception(error).Message); return; }
            }
            if (Exists(plan.Destination))
            {
                if (plan.RequiresRotationFix && !plan.RotationFixed)
                { KeepForReview(plan, "分类目标已存在，未覆盖；方向修正未执行，原件保留。"); return; }
                ExistingCopy(plan, options, manifest, isCancelled); return;
            }
            if (plan.RequiresRotationFix && !plan.RotationFixed)
            {
                ApplyPlannedRotation(plan, manifest, isCancelled);
                if (IsReview(plan)) return;
            }
            OrientationFileSafety.SourcePin? pin;
            SortFileIdentity expected;
            using (pools?.Verify.Enter(null) ?? default)
            {
                pin = options.DeleteOriginalsAfterVerify ? null : OrientationFileSafety.SourcePin.TryOpen(plan.Source);
                expected = pin?.Identity ?? SortManifestStore.ReadIdentity(plan.Source);
            }
            using (pin)
            {
                if (!Matches(plan)) { KeepForReview(plan); return; }
                Directory.CreateDirectory(Path.GetDirectoryName(plan.Destination)!);
                int entry = manifest.Begin("Copy", plan.Source, plan.Destination, expected.Sha256, expected.Length);
                manifest.EnsureWritable();
                manifest.CheckPaths(plan.Source, plan.Destination);
                SorterPool.Lease writing = pools?.Write.Enter(null) ?? default;
                try
                {
                    FileStream target;
                    try { target = new FileStream(plan.Destination, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1, FileOptions.SequentialScan); }
                    catch (IOException error) when (IsAlreadyExists(error))
                    {
                        writing.Dispose();
                        writing = default;
                        pin?.Dispose();
                        manifest.Mark(entry, "NotApplied");
                        ExistingCopy(plan, options, manifest, isCancelled);
                        return;
                    }
                    using (target)
                    {
                        long copyStart = SorterPerfTrace.Start();
                        if (expected.Length > 0) target.SetLength(expected.Length);
                        if (pin != null) pin.CopyTo(target);
                        else
                        {
                            using var source = new FileStream(plan.Source, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
                            source.CopyTo(target, 1024 * 1024);
                        }
                        if (target.Length != target.Position) target.SetLength(target.Position);
                        target.Flush(true);
                        SorterPerfTrace.Stop("copy_write", copyStart);
                    }
                }
                finally { writing.Dispose(); }
                File.SetLastWriteTimeUtc(plan.Destination, File.GetLastWriteTimeUtc(plan.Source));
                File.SetLastAccessTimeUtc(plan.Destination, File.GetLastAccessTimeUtc(plan.Source));
                File.SetAttributes(plan.Destination, File.GetAttributes(plan.Source));
                SortFileIdentity copied;
                using (pools?.Verify.Enter(null) ?? default) copied = SortManifestStore.ReadIdentity(plan.Destination);
                if (copied != expected)
                {
                    plan.Status = "copy_verification_failed"; plan.Error = "分类副本 SHA256 核验失败，保留 Pending，原件不动";
                    throw new IOException(plan.Error);
                }
                manifest.Mark(entry, "Applied");
                plan.Status = "copied"; plan.WasCopied = true;
                if (!Matches(plan)) { KeepForReview(plan); return; }
                if (!options.DeleteOriginalsAfterVerify) Archive(plan, manifest, isCancelled, expected, pin, pools);
            }
        }

        private static void ApplyPlannedRotation(OrientationSortPlan plan, SortManifestSession manifest, Func<bool>? isCancelled)
        {
            CheckCancelled(isCancelled);
            if (!Matches(plan)) { KeepForReview(plan); return; }
            if (plan.TargetRotation is not (0 or 90 or 180 or 270)
                || !IsoBmffRotationWriter.TryPrepare(plan.Source, plan.TargetRotation, out IsoBmffRotationEdit? edit)
                || edit is null || edit.OriginalRotation != plan.Rotation)
            {
                KeepForReview(plan, "旋转标记已变化或格式不支持原位修正，原件保留待人工确认");
                return;
            }
            (SortFileIdentity before, SortFileIdentity after) = IsoBmffRotationWriter.ComputeIdentities(plan.Source, edit);
            if (!Matches(plan) || SortManifestStore.ReadIdentity(plan.Source) != before)
            { KeepForReview(plan, "修正前文件内容发生变化，原件保留"); return; }
            int entry = manifest.BeginRotation(plan.Source, edit.OriginalRotation, edit.TargetRotation,
                edit.OriginalMatrix, before, after);
            manifest.EnsureWritable();
            try
            {
                CheckCancelled(isCancelled);
                IsoBmffRotationWriter.Apply(plan.Source, edit);
                if (SortManifestStore.ReadIdentity(plan.Source) != after
                    || !IsoBmffRotationWriter.TryReadRotation(plan.Source, out int verified)
                    || verified != plan.TargetRotation)
                    throw new IOException("旋转修正后文件指纹或方向复核不一致。");
                manifest.Mark(entry, "Applied");
            }
            catch (Exception error)
            {
                bool restored = false;
                try
                {
                    restored = SortManifestStore.ReadIdentity(plan.Source) == before
                        && IsoBmffRotationWriter.TryReadRotation(plan.Source, out int original)
                        && original == edit.OriginalRotation;
                }
                catch (Exception) { }
                if (restored)
                {
                    manifest.Mark(entry, "NotApplied");
                    KeepForReview(plan, "旋转修正失败，已恢复原旋转标记：" + error.Message);
                    return;
                }
                throw new IOException("旋转修正结果无法确认，保留 Pending 供人工核对：" + error.Message, error);
            }
            plan.Rotation = plan.TargetRotation;
            if (plan.Rotation is 90 or 270 && plan.Width.HasValue && plan.Height.HasValue)
                (plan.DisplayWidth, plan.DisplayHeight) = (plan.Height, plan.Width);
            else
                (plan.DisplayWidth, plan.DisplayHeight) = (plan.Width, plan.Height);
            plan.RotationFixed = true;
            (plan.SourceLength, plan.SourceMtimeNanoseconds) = SourceState(plan.Source);
            if (!Matches(plan))
            { KeepForReview(plan, "旋转修正后源文件状态无法确认"); return; }
            CheckCancelled(isCancelled);
        }

        private static bool Exists(string path)
        {
            try { _ = File.GetAttributes(path); return true; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        private static bool IsAlreadyExists(IOException error) => (error.HResult & 0xffff) is 80 or 183;

        private static void ExistingCopy(OrientationSortPlan plan, OrientationSortOptions options, SortManifestSession manifest, Func<bool>? isCancelled)
        {
            if (File.Exists(plan.Destination) && new FileInfo(plan.Destination).Length == new FileInfo(plan.Source).Length)
            {
                plan.Status = "exists_same_size";
                if (!options.DeleteOriginalsAfterVerify) Archive(plan, manifest, isCancelled);
            }
            else plan.Status = "exists_different_size_not_copied";
        }

        private static bool Archive(OrientationSortPlan plan, SortManifestSession manifest, Func<bool>? isCancelled,
            SortFileIdentity? verifiedExpected = null, OrientationFileSafety.SourcePin? pin = null, SorterCopyPools? pools = null)
        {
            if (IsReview(plan) || plan.ArchiveDestination == null) return false;
            CheckCancelled(isCancelled);
            manifest.EnsureWritable();
            manifest.CheckPaths(plan.Source, plan.Destination);
            manifest.CheckPaths(plan.Source, plan.ArchiveDestination);
            if (!Matches(plan) || !File.Exists(plan.Destination))
            { plan.Status = "archive_source_or_copy_unverified"; plan.Error = "分类副本或原件状态无法确认，原件保留原位"; return false; }
            SortFileIdentity expected;
            if (verifiedExpected != null)
            {
                expected = verifiedExpected;
            }
            else
            {
                expected = SortManifestStore.ReadIdentity(plan.Source);
                if (SortManifestStore.ReadIdentity(plan.Destination) != expected)
                { plan.Status = "archive_existing_copy_content_mismatch"; plan.Error = "分类副本 SHA256 不匹配，原件保留原位"; return false; }
            }
            if (!Matches(plan)) { KeepForReview(plan); return false; }
            Directory.CreateDirectory(Path.GetDirectoryName(plan.ArchiveDestination)!);
            int entry = manifest.Begin("Archive", plan.Source, plan.ArchiveDestination, expected.Sha256, expected.Length);
            manifest.EnsureWritable(); manifest.CheckPaths(plan.Source, plan.ArchiveDestination);
            try { OrientationFileSafety.CreateHardLink(plan.Source, plan.ArchiveDestination); }
            catch (Win32Exception error) when (error.NativeErrorCode is 80 or 183)
            {
                manifest.Mark(entry, "NotApplied"); plan.Status = "archive_target_exists_source_kept";
                plan.Error = "原素材归置目标已存在，未覆盖，源文件保留"; return false;
            }
            try
            {
                if (!Matches(plan)) throw new IOException("归置前原件状态改变");
                manifest.EnsureWritable(); manifest.CheckPaths(plan.Source, plan.Destination);
                OrientationFileSafety.PreparedRemoval removal;
                using (pools?.Verify.Enter(null) ?? default)
                    removal = OrientationFileSafety.PrepareRemoval(manifest.Root, plan.Source, plan.ArchiveDestination, expected, true, pin: pin);
                using (removal) manifest.CommitRemoval(entry, removal.Commit);
            }
            catch (Exception error)
            {
                plan.Status = "archive_failed"; plan.Error = "原素材归置未确认完成，保留 Pending: " + error.Message;
                throw;
            }
            plan.Status = "original_archived";
            return true;
        }

        private static (int Ok, int Bad) Verify(IReadOnlyList<OrientationSortPlan> plans, Reporter reporter, Func<bool>? isCancelled)
        {
            int ok = 0, bad = 0;
            for (int index = 0; index < plans.Count; index++)
            {
                CheckCancelled(isCancelled);
                OrientationSortPlan plan = plans[index];
                bool sourceOk = plan.Status == "moved"
                    ? !Exists(plan.Source) && File.Exists(plan.Destination) && new FileInfo(plan.Destination).Length == plan.SourceLength
                    : plan.Status == "original_archived"
                    ? plan.ArchiveDestination != null && File.Exists(plan.ArchiveDestination) && !Exists(plan.Source)
                        && File.Exists(plan.Destination) && new FileInfo(plan.ArchiveDestination).Length == new FileInfo(plan.Destination).Length
                    : File.Exists(plan.Destination) && File.Exists(plan.Source)
                        && new FileInfo(plan.Source).Length == new FileInfo(plan.Destination).Length;
                bool rotationOk = !plan.RotationFixed || (File.Exists(plan.Destination)
                    && IsoBmffRotationWriter.TryReadRotation(plan.Destination, out int rotation)
                    && rotation == plan.TargetRotation);
                if (sourceOk && rotationOk) ok++; else bad++;
                reporter.Advance("verify", "校验分类：" + Path.GetFileName(plan.Source), index + 1, plans.Count);
            }
            return (ok, bad);
        }

        private static (int Deleted, int Skipped) DeleteOriginals(IReadOnlyList<OrientationSortPlan> plans,
            OrientationDetectionMode mode, SortManifestSession manifest, Reporter reporter, Func<bool>? isCancelled)
        {
            int deleted = 0, skipped = 0;
            for (int index = 0; index < plans.Count; index++)
            {
                CheckCancelled(isCancelled);
                OrientationSortPlan plan = plans[index];
                try
                {
                    if (IsReview(plan) || !Videos.Contains(Path.GetExtension(plan.Source)))
                    { skipped++; if (IsReview(plan)) KeepForReview(plan, plan.Error); else plan.Status = "image_original_kept"; continue; }
                    if (!OrientationRecognitionPolicy.Accepts(plan.OrientationSource, mode))
                    { skipped++; KeepForReview(plan, "视频缺少当前策略的有效识别结论，原位保留待人工确认"); continue; }
                    if (SortManifestStore.SamePath(plan.Source, plan.Destination)) { skipped++; continue; }
                    manifest.EnsureWritable(); manifest.CheckPaths(plan.Source, plan.Destination);
                    if (!Matches(plan) || !File.Exists(plan.Destination)) { skipped++; continue; }
                    SortFileIdentity expected = SortManifestStore.ReadIdentity(plan.Source);
                    if (SortManifestStore.ReadIdentity(plan.Destination) != expected)
                    { plan.Status = "delete_copy_content_mismatch"; plan.Error = "分类副本 SHA256 不匹配，未删除原件"; skipped++; continue; }
                    int entry = manifest.Begin("Delete", plan.Source, plan.Destination, expected.Sha256, expected.Length);
                    try
                    {
                        if (!Matches(plan)) throw new SortFileVerificationException("删除前原件状态改变");
                        manifest.EnsureWritable(); manifest.CheckPaths(plan.Source, plan.Destination);
                        manifest.CommitRemoval(entry, () => OrientationFileSafety.VerifiedRemove(manifest.Root, plan.Source, plan.Destination, expected));
                    }
                    catch (SortFileVerificationException)
                    {
                        manifest.Mark(entry, "NotApplied"); plan.Status = "delete_verification_changed";
                        plan.Error = "删除前文件发生变化，未删除原件"; skipped++; continue;
                    }
                    plan.Status = "original_deleted_after_verify"; deleted++;
                }
                finally { reporter.Advance("delete", "删除原位置素材：" + Path.GetFileName(plan.Source), index + 1, plans.Count); }
            }
            return (deleted, skipped);
        }

        private static int Slot(OrientationSortPlan plan) => plan.Category switch
        {
            "horizontal" => 0, "vertical" => 1, "square" => 2, "image" => 3, _ => 4
        };

        private static string WriteReport(string root, OrientationSortOptions options, IReadOnlyList<OrientationSortPlan> plans,
            OrientationSortResult result, bool dryRun, bool success)
        {
            string directory = SorterReportPaths.EnsureToday();
            string path = SorterReportPaths.NewPath(directory, "orientation", ".json");
            var payload = new
            {
                Schema = "mediatools.sorter.report.v1",
                Kind = "orientation",
                GeneratedAt = DateTimeOffset.Now,
                Root = root,
                Mode = options.OrientationMode.ToString().ToLowerInvariant(),
                Workers = Math.Clamp(options.Workers, 1, 32),
                DirectMlRequested = options.EnableDirectMl,
                DryRun = dryRun,
                Success = success,
                ExitCode = success ? 0 : 1,
                Message = result.Message,
                UndoSupported = !dryRun && result.ManifestPath.Length > 0,
                ManifestPath = result.ManifestPath,
                Summary = new
                {
                    Total = plans.Count,
                    Copied = plans.Count(plan => plan.WasCopied),
                    Skipped = plans.Count(plan => !plan.WasCopied && plan.Category != "review"),
                    Review = plans.Count(plan => plan.Category == "review"),
                    Verified = result.Verified,
                    MissingOrBad = result.MissingOrBad,
                    Deleted = result.Deleted,
                    DeleteSkipped = result.DeleteSkipped,
                    FramesUsed = plans.Sum(plan => plan.FramesUsed),
                    RotationFixed = plans.Count(plan => plan.RotationFixed),
                    VisualMilliseconds = Math.Round(plans.Sum(plan => plan.VisualMilliseconds), 2)
                },
                Plans = plans.Select(plan => new
                {
                    plan.GroupName,
                    plan.GroupFolder,
                    plan.Category,
                    plan.CategoryName,
                    plan.Status,
                    plan.Width,
                    plan.Height,
                    plan.Rotation,
                    plan.DisplayWidth,
                    plan.DisplayHeight,
                    plan.OrientationSource,
                    plan.VisualRotation,
                    plan.VisualScore,
                    plan.RequiresRotationFix,
                    plan.TargetRotation,
                    plan.RotationFixed,
                    plan.Source,
                    plan.Destination,
                    ArchiveDestination = plan.Status == "original_archived" ? plan.ArchiveDestination ?? string.Empty : string.Empty,
                    plan.Error,
                    plan.FramesUsed,
                    plan.WasCopied,
                    plan.Review,
                    plan.SourceLength,
                    plan.SourceMtimeNanoseconds,
                    plan.IdentifyMilliseconds,
                    plan.VisualMilliseconds,
                    plan.FfprobeProcesses
                }).ToArray()
            };
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            JsonSerializer.Serialize(stream, payload, ReportJsonOptions);
            return path;
        }

        private static string WriteMarkdownReport(string root, IReadOnlyList<OrientationSortPlan> plans, string jsonPath,
            OrientationSortResult result, bool dryRun)
        {
            if (string.IsNullOrWhiteSpace(jsonPath)) throw new IOException("JSON 清单路径尚未生成。");
            string path = SorterReportPaths.Check(Path.ChangeExtension(jsonPath, ".md"));
            using var writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(true));
            writer.WriteLine("# 方向整理报告");
            writer.WriteLine();
            writer.WriteLine("- 时间：" + DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture));
            writer.WriteLine("- 目录：" + MarkdownCell(root));
            writer.WriteLine("- 状态：" + (dryRun ? "预览，未移动文件" : result.MissingOrBad == 0 ? "完成" : "未全部完成"));
            writer.WriteLine("- 总计：" + plans.Count + "；待确认：" + plans.Count(plan => IsReview(plan)));
            writer.WriteLine("- 实际抽帧：" + plans.Sum(plan => plan.FramesUsed) + " 帧");
            if (!dryRun)
                writer.WriteLine("- 已删除原件：" + result.Deleted + "；跳过删除：" + result.DeleteSkipped);
            if (plans.Any(plan => plan.Status == "moved"))
                writer.WriteLine("- 快速同卷移动只按文件标识、时间和长度核对。撤销只恢复位置，不校验文件内容。");
            writer.WriteLine("- 机器清单（JSON）：" + MarkdownCell(jsonPath));
            if (!dryRun && result.ManifestPath.Length > 0)
                writer.WriteLine("- 撤销清单（JSON）：" + MarkdownCell(result.ManifestPath));
            writer.WriteLine();
            writer.WriteLine("| 分类 | 数量 | 文件 | 识别来源 | 抽帧数 | 说明 |");
            writer.WriteLine("| --- | ---: | --- | --- | ---: | --- |");
            foreach (IGrouping<string, OrientationSortPlan> group in plans.GroupBy(plan => plan.CategoryName))
            {
                writer.WriteLine("| " + MarkdownCell(group.Key) + " | " + group.Count() + " |  |  |  |  |");
                foreach (OrientationSortPlan plan in group)
                    writer.WriteLine("|  |  | " + MarkdownCell(plan.Source) + " | " + MarkdownCell(plan.OrientationSource)
                        + " | " + plan.FramesUsed + " | " + MarkdownCell(plan.Error) + " |");
            }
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

        private static void Complete(OrientationSortResult result)
        {
            result.Copied = result.Plans.Count(plan => plan.WasCopied);
            result.Skipped = result.Plans.Count(plan => !plan.WasCopied && plan.Category != "review");
            result.Review = result.Plans.Count(plan => plan.Category == "review");
            result.StatusCounts = result.Plans.GroupBy(plan => plan.Status).ToDictionary(group => group.Key, group => group.Count());
            result.Summary = result.Plans.GroupBy(plan => plan.GroupName).ToDictionary(group => group.Key,
                group => (IReadOnlyDictionary<string, int>)group.GroupBy(plan => plan.CategoryName).ToDictionary(category => category.Key, category => category.Count()));
            result.Success = result.ExitCode == 0;
            if (result.Message.Length == 0) result.Message = $"方向整理{(result.Success ? "完成" : "未全部完成")}：已分类 {result.Copied}，跳过 {result.Skipped}，待确认 {result.Review}。";
        }

        private static void CheckCancelled(Func<bool>? isCancelled)
        {
            if (isCancelled?.Invoke() == true) throw new OperationCanceledException("用户已取消。");
        }

        private static void Parallel<T>(IEnumerable<T> items, int workers, Func<bool>? isCancelled, Action<T> action)
        {
            try
            {
                System.Threading.Tasks.Parallel.ForEach(items, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(workers, 1, 32) }, (item, state) =>
                {
                    if (state.ShouldExitCurrentIteration) return;
                    try { CheckCancelled(isCancelled); action(item); }
                    catch { state.Stop(); throw; }
                });
            }
            catch (AggregateException error)
            {
                Exception[] failures = error.Flatten().InnerExceptions.ToArray();
                Exception failure = failures.FirstOrDefault(item => item is not OperationCanceledException) ?? failures[0];
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                throw;
            }
        }

        // 准确模式的识别线程大多在等待外部解码进程，用独立线程立即铺开，避免线程池逐步扩容拖慢合批。
        private static void ParallelBlocking(int count, int workers, Func<bool>? isCancelled, Action<int> action)
        {
            int threads = Math.Min(count, Math.Clamp(workers, 1, 32));
            if (threads <= 1) { Parallel(Enumerable.Range(0, count), 1, isCancelled, action); return; }
            int next = -1;
            int stopped = 0;
            var failures = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
            var tasks = new Task[threads];
            for (int worker = 0; worker < threads; worker++)
            {
                tasks[worker] = Task.Factory.StartNew(() =>
                {
                    while (System.Threading.Volatile.Read(ref stopped) == 0)
                    {
                        int index = System.Threading.Interlocked.Increment(ref next);
                        if (index >= count) return;
                        try { CheckCancelled(isCancelled); action(index); }
                        catch (Exception error)
                        {
                            System.Threading.Interlocked.Exchange(ref stopped, 1);
                            failures.Enqueue(error);
                            return;
                        }
                    }
                }, System.Threading.CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
            Task.WaitAll(tasks);
            if (failures.IsEmpty) return;
            Exception[] errors = failures.ToArray();
            Exception failure = errors.FirstOrDefault(item => item is not OperationCanceledException) ?? errors[0];
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }

        private sealed class Reporter
        {
            private readonly object _mutex = new object();
            private readonly Action<OrientationSortProgress>? _progress;
            private readonly Dictionary<string, int> _stageCounts = new Dictionary<string, int>();
            private long _completed, _total;
            private int _copied;

            internal Reporter(Action<OrientationSortProgress>? progress) { _progress = progress; }
            internal void SetTotal(long total) { lock (_mutex) _total = total; }
            private readonly int[] _counts = new int[5];
            internal void Emit(string stage, string message, int current, int total, int completedSlot = -1, int previousSlot = -1)
            {
                lock (_mutex) _progress?.Invoke(new OrientationSortProgress
                {
                    Stage = stage, Message = message, Current = current, Total = total, Completed = _completed, TotalUnits = _total,
                    Counts = stage == "scan" ? null : (int[])_counts.Clone(), Copied = _copied,
                    CompletedSlot = completedSlot,
                    PreviousSlot = previousSlot,
                    Percent = _total == 0 ? 0 : Math.Min(100, Math.Round(_completed * 100.0 / _total, 1))
                });
            }
            internal void Advance(string stage, string message, int current, int total, int slot = -1, int previous = -1, bool copied = false)
            {
                lock (_mutex)
                {
                    if (copied) _copied++;
                    if (previous >= 0) _counts[previous]--;
                    if (slot >= 0) _counts[slot]++;
                    _completed++;
                    int stageCount = _stageCounts.GetValueOrDefault(stage) + 1;
                    _stageCounts[stage] = stageCount;
                    Emit(stage, message, current == 0 ? stageCount : current, total, completedSlot: slot, previousSlot: previous);
                }
            }
        }
    }
}
