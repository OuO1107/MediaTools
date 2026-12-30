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
                result.MarkdownReportPath = WriteMarkdownReport(root, options, plans, result.ReportPath, result, dryRun: true, plannedSuccess);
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
                    result.MarkdownReportPath = WriteMarkdownReport(root, options, plans, result.ReportPath, result, dryRun: false, plannedSuccess);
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
                SortPlanNative.NormalizeFolders(options.HorizontalFolderName, options.VerticalFolderName);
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
            CacheValidResponse validity = SortPlanNative.Call<CacheValidResponse>("sortplan.orientation.cache.valid", new
            {
                Mode = (int)options.OrientationMode,
                Entry = new
                {
                    cached.Width, cached.Height, cached.Rotation, cached.DisplayWidth, cached.DisplayHeight,
                    cached.VisualRotation, cached.VisualScore, cached.FramesUsed, cached.RequiresRotationFix,
                    cached.TargetRotation, cached.Category, cached.OrientationSource, cached.Error
                }
            });
            return validity.Valid;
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
            GroupResponse response = SortPlanNative.Call<GroupResponse>("sortplan.orientation.group", new
            {
                Root = root, Source = source,
                Options = new { GroupMode = (int)mode, DateFolderRegex = pattern.ToString() }
            });
            if (!response.Included) return null;
            return (response.GroupName, response.GroupFolder, response.RelativePath);
        }

        private static object OptionsPayload(OrientationSortOptions options) => new
        {
            GroupMode = (int)options.GroupMode, OrientationMode = (int)options.OrientationMode,
            DateFolderRegex = options.DateFolderRegex, Workers = options.Workers,
            SkipExisting = options.SkipExisting, OverwriteMismatched = options.OverwriteMismatched,
            DeleteOriginalsAfterVerify = options.DeleteOriginalsAfterVerify,
            HorizontalFolderName = options.HorizontalFolderName, VerticalFolderName = options.VerticalFolderName,
            EnableDirectMl = options.EnableDirectMl
        };

        private sealed record CacheContext(OrientationResultCache Store, string ModelPath, long ModelLength, long ModelMtimeTicks);

        private static OrientationSortPlan MakePlan(string root, string source, OrientationSortOptions options, Regex pattern,
            OrientationSortPlan? inherited, OrientationContentAnalyzer analyzer, CacheContext? cache, Func<bool>? isCancelled,
            IReadOnlyDictionary<string, OrientationMetadata>? batchProbe = null,
            IReadOnlyDictionary<string, OrientationContentResult>? batchContent = null,
            IReadOnlyDictionary<string, (long Length, long MtimeNanoseconds)>? batchStates = null)
        {
            CheckCancelled(isCancelled);
            _ = Group(root, source, pattern, options.GroupMode) ?? throw new InvalidOperationException("素材不属于当前分组。");
            var timer = Stopwatch.StartNew();
            (long actualLength, long actualMtime) = SourceState(source);
            long capturedLength = actualLength, capturedMtime = actualMtime;
            bool batchSourceChanged = false;
            if (batchStates != null && batchStates.TryGetValue(source, out var capturedState))
            {
                capturedLength = capturedState.Length;
                capturedMtime = capturedState.MtimeNanoseconds;
                batchSourceChanged = SourceState(source) != (capturedLength, capturedMtime);
            }
            bool image = Images.Contains(Path.GetExtension(source));
            OrientationMetadata? metadata = null;
            OrientationContentResult? content = null;
            OrientationCacheEntry? cachedEntry = null;
            double visualMilliseconds = 0;
            bool formatSupportsRotationFix = false;
            if (!batchSourceChanged && inherited == null && !image)
            {
                bool cacheHit = cache != null
                    && TryGetCache(source, capturedLength, capturedMtime, options, cache, out cachedEntry)
                    && cachedEntry != null;
                if (!cacheHit)
                {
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
                    if (options.OrientationMode == OrientationDetectionMode.Accurate)
                    {
                        var visualTimer = Stopwatch.StartNew();
                        int? displayWidth = metadata.DisplayWidth, displayHeight = metadata.DisplayHeight;
                        if (metadata.Rotation is 90 or 270) (displayWidth, displayHeight) = (displayHeight, displayWidth);
                        string preCategory = Classify(displayWidth, displayHeight);
                        bool? expectedRawSideways = preCategory is "horizontal" or "vertical"
                            && metadata.Rotation is 0 or 90 or 180 or 270
                            ? metadata.Rotation is 90 or 270 : null;
                        if (batchContent != null && batchContent.TryGetValue(source, out OrientationContentResult? preAnalyzed))
                            content = preAnalyzed;
                        else
                            content = analyzer.AnalyzeBatch(new[]
                            {
                                new OrientationAnalyzeItem(source, metadata.DurationSeconds, expectedRawSideways,
                                    metadata.Width, metadata.Height)
                            }, isCancelled)[0];
                        visualMilliseconds = visualTimer.Elapsed.TotalMilliseconds;
                        bool visualMismatch = preCategory is "horizontal" or "vertical" && content.Sideways.HasValue
                            && content.Sideways.Value != (metadata.Rotation is 90 or 270);
                        formatSupportsRotationFix = visualMismatch
                            && IsoBmffRotationWriter.TryPrepare(source, content.Rotation, out _);
                    }
                }
            }
            var payload = new
            {
                Root = root, Options = OptionsPayload(options), Source = source,
                Inherited = inherited == null ? null : SortPlanNative.PlanInput(inherited),
                Metadata = metadata == null ? null : new
                {
                    metadata.Width, metadata.Height, metadata.Rotation, metadata.DisplayWidth, metadata.DisplayHeight,
                    metadata.DurationSeconds, metadata.Error, metadata.InProcess
                },
                Content = content == null ? null : new
                {
                    content.Sideways, content.Rotation, content.Score, content.FramesUsed,
                    content.ThreeFramesAgree, content.Error
                },
                Cache = cachedEntry == null ? null : new
                {
                    cachedEntry.Width, cachedEntry.Height, cachedEntry.Rotation, cachedEntry.DisplayWidth,
                    cachedEntry.DisplayHeight, cachedEntry.VisualRotation, cachedEntry.VisualScore,
                    cachedEntry.FramesUsed, cachedEntry.RequiresRotationFix, cachedEntry.TargetRotation,
                    cachedEntry.Category, cachedEntry.OrientationSource, cachedEntry.Error
                },
                BatchStateChanged = batchSourceChanged,
                CapturedLength = capturedLength, CapturedMtimeNanoseconds = capturedMtime,
                CurrentLength = actualLength, CurrentMtimeNanoseconds = actualMtime,
                FormatSupportsRotationFix = formatSupportsRotationFix,
                IdentifyMilliseconds = timer.Elapsed.TotalMilliseconds,
                VisualMilliseconds = visualMilliseconds,
                ProbeProcesses = metadata == null ? 0 : metadata.InProcess ? 0 : 1
            };
            PlanResponse response = SortPlanNative.Call<PlanResponse>("sortplan.orientation.plan", payload, isCancelled);
            var plan = new OrientationSortPlan();
            SortPlanNative.ApplyPlan(plan, response.Plan!);
            if (AppPaths.IsTestIsolationEnabled && plan.Category != "review")
            {
                OrientationFileSafety.CheckIsolatedTarget(root, plan.Destination);
                OrientationFileSafety.CheckIsolatedTarget(root, plan.ArchiveDestination!);
            }
            if (response.CachePut && cache != null && metadata != null && content != null)
            {
                cache.Store.Put(new OrientationCacheEntry(
                    source, capturedLength, capturedMtime, cache.ModelPath, cache.ModelLength, cache.ModelMtimeTicks,
                    OrientationResultCache.PolicyVersion,
                    plan.Width, plan.Height, plan.Rotation, plan.DisplayWidth, plan.DisplayHeight,
                    metadata.DurationSeconds, content.Sideways, plan.VisualRotation, plan.VisualScore,
                    plan.FramesUsed, plan.Category, plan.OrientationSource, plan.Error,
                    content.ThreeFramesAgree, plan.RequiresRotationFix, plan.TargetRotation));
            }
            return plan;
        }

        private static string Classify(int? width, int? height) => width is null or <= 0 || height is null or <= 0 ? "unknown"
            : width > height ? "horizontal" : height > width ? "vertical" : "square";

        private static bool IsReview(OrientationSortPlan plan) => plan.Category is "review" or "unknown";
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

        private static ActionPlanResponse CopyDecision(OrientationSortPlan plan, OrientationSortOptions options,
            bool matches, bool samePath, bool targetExists, bool fastAllowed, Func<bool>? isCancelled)
        {
            ActionPlanResponse response = SortPlanNative.Call<ActionPlanResponse>("sortplan.orientation.copy.plan", new
            {
                Plan = SortPlanNative.PlanInput(plan), Options = OptionsPayload(options),
                Matches = matches, SamePath = samePath, TargetExists = targetExists, FastAllowed = fastAllowed
            }, isCancelled);
            SortPlanNative.ApplyPlan(plan, response.Plan!);
            return response;
        }

        private static void KeepReviewByPolicy(OrientationSortPlan plan, OrientationSortOptions options, Func<bool>? isCancelled)
        {
            _ = CopyDecision(plan, options, false, false, false, false, isCancelled);
        }

        private static void CopyPlan(OrientationSortPlan plan, OrientationSortOptions options, SortManifestSession manifest, Func<bool>? isCancelled,
            SorterCopyPools? pools = null)
        {
            CheckCancelled(isCancelled);
            manifest.EnsureWritable();
            bool fastMode = !options.DeleteOriginalsAfterVerify && options.OrientationMode == OrientationDetectionMode.Fast;
            ActionPlanResponse decision = CopyDecision(plan, options, Matches(plan),
                SortManifestStore.SamePath(plan.Source, plan.Destination), Exists(plan.Destination), fastMode, isCancelled);
            if (decision.Action == "return") return;
            if (AppPaths.IsTestIsolationEnabled)
            {
                OrientationFileSafety.RequireIndependentFile(SortManifestStore.CheckPath(manifest.Root, plan.Source));
                OrientationFileSafety.CheckIsolatedTarget(manifest.Root, plan.Destination);
            }
            manifest.CheckPaths(plan.Source, plan.Destination);
            if (decision.Action == "same_path") return;
            if (decision.Action == "fast_rename")
            {
                CheckCancelled(isCancelled);
                Directory.CreateDirectory(Path.GetDirectoryName(plan.Destination)!);
                SortFileIdentity identity = OrientationFileSafety.RenameIdentity(plan.Source);
                int move = manifest.BeginRename(plan.Source, plan.Destination, identity);
                manifest.EnsureWritable(); manifest.CheckPaths(plan.Source, plan.Destination);
                if (!Matches(plan) || OrientationFileSafety.RenameIdentity(plan.Source) != identity)
                {
                    manifest.Mark(move, "NotApplied");
                    KeepReviewByPolicy(plan, options, isCancelled);
                    return;
                }
                int error = SorterService.Rename(plan.Source, plan.Destination);
                bool sourceExists = Exists(plan.Source);
                bool identityOk = error == 0 && OrientationFileSafety.RenameIdentity(plan.Destination) == identity && !sourceExists;
                string win32Message = error == 0 ? string.Empty : new Win32Exception(error).Message;
                ActionPlanResponse renamed = SortPlanNative.Call<ActionPlanResponse>("sortplan.orientation.copy.renamed", new
                {
                    Plan = SortPlanNative.PlanInput(plan), ErrorCode = error, IdentityOk = identityOk,
                    SourceExists = sourceExists, Win32Message = win32Message
                }, isCancelled);
                SortPlanNative.ApplyPlan(plan, renamed.Plan!);
                if (error == 0)
                {
                    manifest.Mark(move, "Applied");
                    return;
                }
                manifest.Mark(move, "NotApplied");
                if (renamed.Action != "retry_copy") return;
                decision = CopyDecision(plan, options, Matches(plan),
                    SortManifestStore.SamePath(plan.Source, plan.Destination), Exists(plan.Destination), false, isCancelled);
                if (decision.Action == "return") return;
                if (decision.Action == "same_path") return;
            }
            if (decision.Action == "existing_copy")
            {
                ExistingCopy(plan, options, manifest, isCancelled);
                return;
            }
            if (decision.Action == "rotate_then_copy")
            {
                ApplyPlannedRotation(plan, manifest, isCancelled);
                if (IsReview(plan)) return;
                CopyPlan(plan, options, manifest, isCancelled, pools);
                return;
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
                if (!Matches(plan)) { KeepReviewByPolicy(plan, options, isCancelled); return; }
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
                ActionPlanResponse copiedDecision = SortPlanNative.Call<ActionPlanResponse>("sortplan.orientation.copy.copied", new
                {
                    Plan = SortPlanNative.PlanInput(plan), Verified = copied == expected
                }, isCancelled);
                SortPlanNative.ApplyPlan(plan, copiedDecision.Plan!);
                if (copiedDecision.Action == "throw") throw new IOException(plan.Error);
                manifest.Mark(entry, "Applied");
                if (!Matches(plan)) { KeepReviewByPolicy(plan, options, isCancelled); return; }
                if (!options.DeleteOriginalsAfterVerify) Archive(plan, manifest, isCancelled, expected, pin, pools);
            }
        }

        private static void ApplyPlannedRotation(OrientationSortPlan plan, SortManifestSession manifest, Func<bool>? isCancelled)
        {
            CheckCancelled(isCancelled);
            bool matches = Matches(plan);
            bool targetValid = plan.TargetRotation is 0 or 90 or 180 or 270;
            IsoBmffRotationEdit? edit = null;
            bool formatable = targetValid
                && IsoBmffRotationWriter.TryPrepare(plan.Source, plan.TargetRotation, out edit)
                && edit != null;
            SortFileIdentity? before = null, after = null;
            bool contentMatches = false;
            if (formatable && edit != null)
            {
                (before, after) = IsoBmffRotationWriter.ComputeIdentities(plan.Source, edit);
                contentMatches = matches && SortManifestStore.ReadIdentity(plan.Source) == before;
            }
            ActionPlanResponse prepared = SortPlanNative.Call<ActionPlanResponse>("sortplan.orientation.rotation.prepare", new
            {
                Plan = SortPlanNative.PlanInput(plan), Matches = matches, TargetValid = targetValid,
                Formatable = formatable, OriginalRotation = edit?.OriginalRotation ?? 0,
                ContentMatches = contentMatches
            }, isCancelled);
            SortPlanNative.ApplyPlan(plan, prepared.Plan!);
            if (prepared.Action != "proceed") return;
            int entry = manifest.BeginRotation(plan.Source, edit!.OriginalRotation, edit.TargetRotation,
                edit.OriginalMatrix, before!, after!);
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
                ActionPlanResponse failed = SortPlanNative.Call<ActionPlanResponse>("sortplan.orientation.rotation.failed", new
                {
                    Plan = SortPlanNative.PlanInput(plan), Restored = restored, Error = error.Message
                }, isCancelled);
                SortPlanNative.ApplyPlan(plan, failed.Plan!);
                if (restored)
                {
                    manifest.Mark(entry, "NotApplied");
                    return;
                }
                return;
            }
            (plan.SourceLength, plan.SourceMtimeNanoseconds) = SourceState(plan.Source);
            (long currentLength, long currentMtime) = SourceState(plan.Source);
            PlanOnlyResponse applied = SortPlanNative.Call<PlanOnlyResponse>("sortplan.orientation.rotation.applied", new
            {
                Plan = SortPlanNative.PlanInput(plan), SourceLength = plan.SourceLength,
                SourceMtimeNanoseconds = plan.SourceMtimeNanoseconds,
                CurrentLength = currentLength, CurrentMtimeNanoseconds = currentMtime
            }, isCancelled);
            SortPlanNative.ApplyPlan(plan, applied.Plan!);
            if (IsReview(plan)) return;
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
            bool sameSize = File.Exists(plan.Destination) && new FileInfo(plan.Destination).Length == new FileInfo(plan.Source).Length;
            ActionPlanResponse response = SortPlanNative.Call<ActionPlanResponse>("sortplan.orientation.existing", new
            {
                Plan = SortPlanNative.PlanInput(plan), DeleteOriginals = options.DeleteOriginalsAfterVerify, SameSize = sameSize
            }, isCancelled);
            SortPlanNative.ApplyPlan(plan, response.Plan!);
            if (response.Action == "archive") Archive(plan, manifest, isCancelled);
        }

        private static bool Archive(OrientationSortPlan plan, SortManifestSession manifest, Func<bool>? isCancelled,
            SortFileIdentity? verifiedExpected = null, OrientationFileSafety.SourcePin? pin = null, SorterCopyPools? pools = null)
        {
            if (IsReview(plan) || plan.ArchiveDestination == null) return false;
            CheckCancelled(isCancelled);
            manifest.EnsureWritable();
            manifest.CheckPaths(plan.Source, plan.Destination);
            manifest.CheckPaths(plan.Source, plan.ArchiveDestination);
            bool matches = Matches(plan);
            bool destinationExists = File.Exists(plan.Destination);
            bool contentMatches = false;
            if (verifiedExpected == null && matches && destinationExists)
            {
                SortFileIdentity expected = SortManifestStore.ReadIdentity(plan.Source);
                contentMatches = SortManifestStore.ReadIdentity(plan.Destination) == expected;
            }
            ActionPlanResponse decision = SortPlanNative.Call<ActionPlanResponse>("sortplan.orientation.archive.decide", new
            {
                Plan = SortPlanNative.PlanInput(plan), Matches = matches, DestinationExists = destinationExists,
                VerifiedExpected = verifiedExpected != null, ContentMatches = contentMatches
            }, isCancelled);
            SortPlanNative.ApplyPlan(plan, decision.Plan!);
            if (decision.Action != "proceed") return false;
            SortFileIdentity expectedIdentity;
            if (verifiedExpected != null) expectedIdentity = verifiedExpected;
            else expectedIdentity = SortManifestStore.ReadIdentity(plan.Source);
            Directory.CreateDirectory(Path.GetDirectoryName(plan.ArchiveDestination)!);
            int entry = manifest.Begin("Archive", plan.Source, plan.ArchiveDestination, expectedIdentity.Sha256, expectedIdentity.Length);
            manifest.EnsureWritable(); manifest.CheckPaths(plan.Source, plan.ArchiveDestination);
            try { OrientationFileSafety.CreateHardLink(plan.Source, plan.ArchiveDestination); }
            catch (Win32Exception error) when (error.NativeErrorCode is 80 or 183)
            {
                manifest.Mark(entry, "NotApplied");
                PlanOnlyResponse result = SortPlanNative.Call<PlanOnlyResponse>("sortplan.orientation.archive.result", new
                {
                    Plan = SortPlanNative.PlanInput(plan), Outcome = "target_exists", Error = error.Message
                }, isCancelled);
                SortPlanNative.ApplyPlan(plan, result.Plan!);
                return false;
            }
            try
            {
                if (!Matches(plan)) throw new IOException("归置前原件状态改变");
                manifest.EnsureWritable(); manifest.CheckPaths(plan.Source, plan.Destination);
                OrientationFileSafety.PreparedRemoval removal;
                using (pools?.Verify.Enter(null) ?? default)
                    removal = OrientationFileSafety.PrepareRemoval(manifest.Root, plan.Source, plan.ArchiveDestination, expectedIdentity, true, pin: pin);
                using (removal) manifest.CommitRemoval(entry, removal.Commit);
            }
            catch (Exception error)
            {
                PlanOnlyResponse result = SortPlanNative.Call<PlanOnlyResponse>("sortplan.orientation.archive.result", new
                {
                    Plan = SortPlanNative.PlanInput(plan), Outcome = "failed", Error = error.Message
                }, isCancelled);
                SortPlanNative.ApplyPlan(plan, result.Plan!);
                throw;
            }
            PlanOnlyResponse done = SortPlanNative.Call<PlanOnlyResponse>("sortplan.orientation.archive.result", new
            {
                Plan = SortPlanNative.PlanInput(plan), Outcome = "success", Error = string.Empty
            }, isCancelled);
            SortPlanNative.ApplyPlan(plan, done.Plan!);
            return true;
        }

        private static long? TryLength(string path) => File.Exists(path) ? new FileInfo(path).Length : null;

        private static (int Ok, int Bad) Verify(IReadOnlyList<OrientationSortPlan> plans, Reporter reporter, Func<bool>? isCancelled)
        {
            int ok = 0, bad = 0;
            for (int index = 0; index < plans.Count; index++)
            {
                CheckCancelled(isCancelled);
                OrientationSortPlan plan = plans[index];
                bool rotationRead = false;
                int rotation = 0;
                if (plan.RotationFixed && File.Exists(plan.Destination))
                    rotationRead = IsoBmffRotationWriter.TryReadRotation(plan.Destination, out rotation);
                var verified = SortPlanNative.Call<VerifyResponse>("sortplan.orientation.verify", new
                {
                    Plan = SortPlanNative.PlanInput(plan), SourceExists = Exists(plan.Source),
                    DestinationExists = File.Exists(plan.Destination),
                    ArchiveExists = plan.ArchiveDestination != null && File.Exists(plan.ArchiveDestination),
                    SourceLength = TryLength(plan.Source), DestinationLength = TryLength(plan.Destination),
                    ArchiveLength = plan.ArchiveDestination == null ? null : TryLength(plan.ArchiveDestination),
                    RotationReadOk = rotationRead, Rotation = rotation
                }, isCancelled);
                if (verified.Ok) ok++; else bad++;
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
                    bool video = Videos.Contains(Path.GetExtension(plan.Source));
                    bool simpleSkip = IsReview(plan) || !video || !OrientationRecognitionPolicy.Accepts(plan.OrientationSource, mode);
                    bool samePath = !simpleSkip && SortManifestStore.SamePath(plan.Source, plan.Destination);
                    if (!simpleSkip && !samePath)
                    {
                        manifest.EnsureWritable(); manifest.CheckPaths(plan.Source, plan.Destination);
                    }
                    bool matches = !simpleSkip && Matches(plan);
                    bool destinationExists = !simpleSkip && File.Exists(plan.Destination);
                    bool contentMatches = false;
                    if (!simpleSkip && !samePath && matches && destinationExists)
                    {
                        SortFileIdentity expected = SortManifestStore.ReadIdentity(plan.Source);
                        contentMatches = SortManifestStore.ReadIdentity(plan.Destination) == expected;
                    }
                    OrientationSortPlan _ = SortPlanNative.DeleteDecide(plan, (int)mode, samePath, matches,
                        destinationExists, contentMatches, out string action);
                    if (action != "delete") { skipped++; continue; }
                    manifest.EnsureWritable(); manifest.CheckPaths(plan.Source, plan.Destination);
                    SortFileIdentity expectedDelete = SortManifestStore.ReadIdentity(plan.Source);
                    if (SortManifestStore.ReadIdentity(plan.Destination) != expectedDelete)
                    {
                        PlanOnlyResponse mismatch = SortPlanNative.Call<PlanOnlyResponse>("sortplan.orientation.delete.result", new
                        {
                            Plan = SortPlanNative.PlanInput(plan), Outcome = "verification_changed"
                        }, isCancelled);
                        SortPlanNative.ApplyPlan(plan, mismatch.Plan!);
                        skipped++;
                        continue;
                    }
                    int entry = manifest.Begin("Delete", plan.Source, plan.Destination, expectedDelete.Sha256, expectedDelete.Length);
                    try
                    {
                        if (!Matches(plan)) throw new SortFileVerificationException("删除前原件状态改变");
                        manifest.EnsureWritable(); manifest.CheckPaths(plan.Source, plan.Destination);
                        manifest.CommitRemoval(entry, () => OrientationFileSafety.VerifiedRemove(manifest.Root, plan.Source, plan.Destination, expectedDelete));
                    }
                    catch (SortFileVerificationException)
                    {
                        manifest.Mark(entry, "NotApplied");
                        PlanOnlyResponse changed = SortPlanNative.Call<PlanOnlyResponse>("sortplan.orientation.delete.result", new
                        {
                            Plan = SortPlanNative.PlanInput(plan), Outcome = "verification_changed"
                        }, isCancelled);
                        SortPlanNative.ApplyPlan(plan, changed.Plan!);
                        skipped++;
                        continue;
                    }
                    PlanOnlyResponse removed = SortPlanNative.Call<PlanOnlyResponse>("sortplan.orientation.delete.result", new
                    {
                        Plan = SortPlanNative.PlanInput(plan), Outcome = "deleted"
                    }, isCancelled);
                    SortPlanNative.ApplyPlan(plan, removed.Plan!);
                    deleted++;
                }
                finally { reporter.Advance("delete", "删除原位置素材：" + Path.GetFileName(plan.Source), index + 1, plans.Count); }
            }
            return (deleted, skipped);
        }

        private static int Slot(OrientationSortPlan plan) => plan.Category switch
        {
            "horizontal" => 0, "vertical" => 1, "square" => 2, "image" => 3, _ => 4
        };

        private static ReportResponse RenderReport(string root, OrientationSortOptions options,
            IReadOnlyList<OrientationSortPlan> plans, OrientationSortResult result, bool dryRun, bool success, string reportPath)
            => SortPlanNative.Call<ReportResponse>("sortplan.report.orientation", new
            {
                Root = root, Options = OptionsPayload(options),
                Plans = plans.Select(SortPlanNative.PlanInput).ToArray(),
                ResultVerified = result.Verified, ResultMissingOrBad = result.MissingOrBad,
                ResultDeleted = result.Deleted, ResultDeleteSkipped = result.DeleteSkipped,
                ResultMessage = result.Message, ManifestPath = result.ManifestPath,
                ReportPath = reportPath, DryRun = dryRun, Success = success,
                GeneratedAt = DateTimeOffset.Now.ToString("O"),
                MarkdownTime = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture)
            });

        private static string WriteReport(string root, OrientationSortOptions options, IReadOnlyList<OrientationSortPlan> plans,
            OrientationSortResult result, bool dryRun, bool success)
        {
            string directory = SorterReportPaths.EnsureToday();
            string path = SorterReportPaths.NewPath(directory, "orientation", ".json");
            ReportResponse rendered = RenderReport(root, options, plans, result, dryRun, success, path);
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            writer.Write(rendered.Json);
            return path;
        }

        private static string WriteMarkdownReport(string root, OrientationSortOptions options,
            IReadOnlyList<OrientationSortPlan> plans, string jsonPath, OrientationSortResult result, bool dryRun, bool success)
        {
            if (string.IsNullOrWhiteSpace(jsonPath)) throw new IOException("JSON 清单路径尚未生成。");
            string path = SorterReportPaths.Check(Path.ChangeExtension(jsonPath, ".md"));
            ReportResponse rendered = RenderReport(root, options, plans, result, dryRun, success, jsonPath);
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(stream, new UTF8Encoding(true));
            writer.Write(rendered.Markdown);
            return path;
        }

        private static void Complete(OrientationSortResult result)
        {
            CompleteResponse completed = SortPlanNative.Call<CompleteResponse>("sortplan.orientation.complete", new
            {
                Plans = result.Plans.Select(SortPlanNative.PlanInput).ToArray(),
                ExitCode = result.ExitCode, Message = result.Message
            });
            result.Copied = completed.Copied;
            result.Skipped = completed.Skipped;
            result.Review = completed.Review;
            result.Success = completed.Success;
            result.Message = completed.Message;
            result.StatusCounts = completed.StatusCounts;
            result.Summary = completed.Summary.ToDictionary(item => item.Key,
                item => (IReadOnlyDictionary<string, int>)item.Value);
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
