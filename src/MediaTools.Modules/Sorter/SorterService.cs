using System;
using System.Collections.Generic;
using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core;
using MediaTools.Core.Logging;
using MediaTools.Core.Platform;
using MediaTools.Core.Settings;
using MediaTools.Modules.Scripting;
using MediaTools.Modules.Sorter.Probing;

namespace MediaTools.Modules.Sorter
{
    /// <summary>
    /// 素材整理。合并了两套旧实现：
    /// - 快速模式走内置 C# 实现（不依赖 Python，且独有 20 种图片 / RAW 后缀分类）
    /// - 准确模式全量抽帧核查；结论与元数据一致才归类，矛盾或拿不准则原位待确认。
    /// 内容链不可用时，准确模式明确回退为视频全人工确认。
    /// </summary>
    public class SorterService
    {
        private const string ModuleName = "Sorter";
        private const string DetectorVersion = "dual-mode-content-v5";
        private readonly Dictionary<ProbeCacheKey, MediaFile> _sessionCache = new Dictionary<ProbeCacheKey, MediaFile>();
        private readonly Dictionary<string, ProbeCacheKey> _cachedPaths = new Dictionary<string, ProbeCacheKey>(StringComparer.OrdinalIgnoreCase);
        private readonly object _cacheLock = new object();
        public int LastPythonLaunchAttempts { get; private set; }
        public int LastCacheInvalidations { get; private set; }
        public string LastManifestPath { get; private set; } = string.Empty;
        // 仅暴露本批已经返回的报告路径，清单收尾抛错时供跑后留存；不改变整理流程。
        public string LastReportPath { get; private set; } = string.Empty;

        private readonly record struct ProbeCacheKey(string Path, long Length, long LastWriteUtcTicks,
            int Mode, int Samples, string Detector, string Tools);

        public void ClearSessionCache()
        {
            lock (_cacheLock) { _sessionCache.Clear(); _cachedPaths.Clear(); }
        }

        /// <summary>
        /// 视频扩展名。用 <see cref="HashSet{T}"/> 而不是数组：
        /// 改造前是 <c>Array.IndexOf</c> 线性查找（17 + 20 = 37 项），
        /// 1 万文件要比较 37 万次；实测 100 万次查找 43.27 ms → HashSet 6.47 ms（6.7×）。
        /// </summary>
        private static readonly HashSet<string> VideoExtensions = new HashSet<string>(
            new string[]
            {
                ".mp4", ".mov", ".mkv", ".avi", ".webm", ".mts", ".m2ts", ".wmv",
                ".mpg", ".mpeg", ".flv", ".ts", ".vob", ".rm", ".rmvb", ".3gp", ".m4v"
            },
            StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> ImageExtensions = new HashSet<string>(
            new string[]
            {
                ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif", ".tif", ".tiff",
                ".heic", ".heif", ".dng", ".arw", ".cr2", ".cr3", ".nef", ".orf",
                ".rw2", ".raf", ".srw", ".pef"
            },
            StringComparer.OrdinalIgnoreCase);

        private static readonly string[] SkipFolderNames =
        {
            "横版素材", "竖版素材", "方版素材", "无法识别", "需人工确认", "原素材", "其他"
        };

        private sealed class AccurateIdentifyRow
        {
            public AccurateIdentifyRow() { }
            public string source { get; set; }
            public string category { get; set; }
            public int? width { get; set; }
            public int? height { get; set; }
            public int rotation { get; set; }
            public int? display_width { get; set; }
            public int? display_height { get; set; }
            public string orientation_source { get; set; }
            public bool review { get; set; }
            public string error { get; set; }
            public long source_length { get; set; }
            public long source_mtime_ns { get; set; }
            public double identify_ms { get; set; }
            public double visual_ms { get; set; }
            public int ffprobe_processes { get; set; }
        }

        private static readonly JsonSerializerOptions IdentifyJsonOptions =
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        private sealed class AccurateRunSummary
        {
            public AccurateRunSummary() { }
            public int copied { get; set; }
            public int skipped { get; set; }
            public int review { get; set; }
            public string report_path { get; set; }
        }

        /// <summary>与整理执行相同的只读识别段；供固定样本／性能对照，不创建报告或副本。</summary>
        public List<MediaFile> Identify(string root, SorterOptions options, ToolStatus python, ToolStatus ffprobe,
            Action<string> log, Action<SortProgress> progress = null, Func<bool> isCancelled = null)
        {
            List<MediaFile> files = Enumerate(root, options.GroupMode, log, progress, isCancelled);
            IdentifyFiles(root, files, options, python, ffprobe, progress, isCancelled, log);
            return files;
        }

        public ScanSummary Scan(string root, SorterOptions options, ToolStatus ffprobe, Action<string> log)
        {
            return Scan(root, options, null, ffprobe, log);
        }

        public ScanSummary Scan(
            string root,
            SorterOptions options,
            ToolStatus python,
            ToolStatus ffprobe,
            Action<string> log)
        {
            return Scan(root, options, python, ffprobe, log, null, null);
        }

        public ScanSummary Scan(
            string root,
            SorterOptions options,
            ToolStatus python,
            ToolStatus ffprobe,
            Action<string> log,
            Action<SortProgress> progress,
            Func<bool> isCancelled)
        {
            ScanSummary summary = new ScanSummary();
            summary.FfprobeAvailable = ffprobe != null && ffprobe.Found;

            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            {
                summary.Message = "目录不存在：" + root;
                return summary;
            }

            List<MediaFile> files = Enumerate(root, options.GroupMode, log, progress, isCancelled);
            summary.TotalFiles = files.Count;

            Dictionary<string, GroupSummary> map = new Dictionary<string, GroupSummary>();
            for (int i = 0; i < files.Count; i++)
            {
                GroupSummary group;
                if (!map.TryGetValue(files[i].Group, out group))
                {
                    group = new GroupSummary();
                    group.Name = files[i].Group;
                    group.Folder = files[i].GroupFolder;
                    map[files[i].Group] = group;
                }
                if (files[i].IsVideo) group.VideoCount++;
                else group.ImageCount++;
            }

            IdentifyFiles(root, files, options, python, ffprobe, progress, isCancelled, log);
            summary.Files.AddRange(files);
            foreach (MediaFile file in files)
            {
                if (!file.IsVideo) continue;
                GroupSummary group = map[file.Group];
                switch (file.Category)
                {
                    case MediaOrientation.Horizontal: group.Horizontal++; break;
                    case MediaOrientation.Vertical: group.Vertical++; break;
                    case MediaOrientation.Square: group.Square++; break;
                    default: group.Unknown++; break;
                }
                if (file.Review || file.Category == MediaOrientation.Unknown || file.Category == MediaOrientation.Review)
                {
                    group.Review++;
                }
            }

            // 汇总「需人工确认」。改造前这里是空的，所以统计条第二格恒为 0；
            // 口径：探测失败 / 宽高为 0 / 分类为 Unknown。
            int reviewTotal = 0;
            foreach (GroupSummary group in map.Values) reviewTotal += group.Review;
            summary.ReviewCount = reviewTotal;

            summary.Groups.AddRange(map.Values);
            if (log != null)
            {
                log(options.OrientationMode == 1
                    ? "准确模式：全部视频核查内容，矛盾或拿不准原位待确认；图片按扩展名归类。"
                    : "快速模式：按元数据归类，不核查画面内容；画面与元数据矛盾时可能分错。");
                log("探测路径：" + MediaProbeChain.DescribeStats() + "。");
                log("扫描完成：" + files.Count + " 个文件，" + map.Count + " 个分组。");
            }
            return summary;
        }

        /// <summary>
        /// 执行整理并保留本批次记录。两条搬运管线保持原语义；
        /// 快速路径的删除开关仍只保留源，不顺便改变旧行为。
        /// </summary>
        public SortResult Run(
            string root,
            SorterOptions options,
            ToolStatus python,
            ToolStatus ffprobe,
            Action<SortProgress> progress,
            Action<string> log,
            Func<bool> isCancelled,
            IReadOnlyCollection<string> onlyFiles = null)
        {
            // null 保持手动全量语义；空白名单绝不回退为全量。
            HashSet<string> allowed = onlyFiles == null ? null : new HashSet<string>(
                System.Linq.Enumerable.Select(onlyFiles, Path.GetFullPath),
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            LastManifestPath = string.Empty;
            LastReportPath = string.Empty;
            SortManifestSession session = null;
            try
            {
                session = SortManifestSession.Create(root);
                LastManifestPath = session.ManifestPath;
                options.LastManifestPath = session.ManifestPath;
                // 后续枚举、识别或 Python 异常时，调用方也能立即取得本次记录索引。
                SortResult result;
                if (options.OrientationMode == 1 && python != null && python.Found
                    && ffprobe != null && ffprobe.Found)
                    result = RunAccurate(root, options, python, ffprobe, progress, log, isCancelled, session, allowed);
                else
                {
                    if (options.OrientationMode == 1 && log != null)
                        log("准确模式内容核查不可用，回退为视频全人工确认，原位保留；缺少 Python 或 ffprobe。");
                    result = RunNative(root, options, ffprobe, progress, log, isCancelled, session, allowed);
                }
                LastReportPath = result.ReportPath;
                result.ManifestPath = session.ManifestPath;
                session.Finish(result.Success);
                return result;
            }
            catch (Exception ex)
            {
                if (ex is SortManifestException manifestError && !string.IsNullOrEmpty(manifestError.ManifestPath))
                {
                    LastManifestPath = manifestError.ManifestPath;
                    if (options != null) options.LastManifestPath = LastManifestPath;
                }
                if (session != null)
                {
                    try { session.Finish(false); }
                    catch (Exception recordError)
                    {
                        SortManifestStore.SafeLog(log, "整理原始失败：" + ex.Message
                            + "；中断状态也未能保存：" + recordError.Message + "；记录：" + LastManifestPath);
                    }
                }
                throw;
            }
            finally { session?.Dispose(); }
        }

        /// <summary>
        /// 预览：枚举 + 探测 + 生成 CSV 报告，但<b>不复制任何文件</b>。
        /// 用途是让用户在执行前看到「哪个文件会被归到哪个目录」，避免跑完 1 万个文件
        /// 才发现分组方式选错了（分组方式是三选一，选错代价很大）。
        /// 与 RunNative 的差别只有一处：不做 File.Copy —— 其余分支（目标为空算 Review、
        /// 目标已存在且大小相同算 Skipped、大小不同且开了删除原件算 Review）与
        /// RunNative 逐条对齐，保证预览统计与真正执行的结果一致。
        ///
        /// 注意：全程不创建任何分类输出目录（不调 Directory.CreateDirectory）。
        /// 唯一的目录创建发生在 WriteReport 内部 —— 那是报告目录 _orientation_sort_reports，
        /// 与「分类输出目录」无关，是写报告的必然前提。
        /// </summary>
        public SortResult Preview(
            string root,
            SorterOptions options,
            ToolStatus ffprobe,
            Action<SortProgress> progress,
            Action<string> log,
            Func<bool> isCancelled)
        {
            return Preview(root, options, null, ffprobe, progress, log, isCancelled);
        }

        public SortResult Preview(
            string root,
            SorterOptions options,
            ToolStatus python,
            ToolStatus ffprobe,
            Action<SortProgress> progress,
            Action<string> log,
            Func<bool> isCancelled)
        {
            SortResult result = new SortResult();
            List<MediaFile> files = Enumerate(root, options.GroupMode, log, progress, isCancelled);
            if (files.Count == 0)
            {
                result.Message = "没有找到可整理的文件。";
                return result;
            }

            IdentifyFiles(root, files, options, python, ffprobe, progress, isCancelled, log);
            result.Files.AddRange(files);
            int done = 0;
            int willAdd = 0;
            for (int i = 0; i < files.Count; i++)
            {
                if (isCancelled != null && isCancelled())
                {
                    result.Message = "已取消。";
                    return result;
                }

                MediaFile file = files[i];

                if (!file.Review && !SourceMatches(file))
                {
                    MarkSourceChanged(file);
                    result.Review++;
                    continue;
                }

                string target = BuildDestination(file);
                if (string.IsNullOrEmpty(target))
                {
                    result.Review++;
                }
                else
                {
                    try
                    {
                        if (File.Exists(target))
                        {
                            long a = new FileInfo(file.Path).Length;
                            long b = new FileInfo(target).Length;
                            if (a == b)
                            {
                                result.Skipped++;
                            }
                            else if (options.DeleteOriginalsAfterVerify)
                            {
                                // 与 RunNative 一致：大小不一致时不覆盖、不删除，交给人处理
                                result.Review++;
                                if (log != null) log("已存在但大小不同，跳过：" + file.Path);
                            }
                            else
                            {
                                result.Skipped++;
                            }
                        }
                        else
                        {
                            // 与 RunNative 唯一的差别：这里不 File.Copy，只累计「将新增」。
                            willAdd++;
                        }
                    }
                    catch (Exception ex)
                    {
                        // 只读探测长度也可能失败（文件被占用 / 枚举中被删），
                        // 与 RunNative 一样记日志后继续，不中断整轮预览。
                        if (log != null) log("预览失败：" + file.Path + " -> " + ex.Message);
                        AppLog.Error(ModuleName, "预览失败：" + file.Path, ex);
                    }
                }

                done++;
                if (progress != null && (done % 5 == 0 || done == files.Count))
                {
                    SortProgress p = new SortProgress();
                    p.Percent = (int)Math.Round(done * 100.0 / files.Count);
                    p.Message = "预览 " + done + " / " + files.Count;
                    progress(p);
                }
            }

            // 预览不复制任何文件，Copied 恒为 0（显式写出，避免被误读成「统计遗漏」）。
            result.Copied = 0;
            result.ReportPath = WriteReport(root, files);
            result.Success = true;
            result.Message = "预览：将新增 " + willAdd + "，跳过 " + result.Skipped
                + "，需人工确认 " + result.Review + "（未复制任何文件）";
            return result;
        }

        #region 内置实现（快速模式 + 图片分类）

        private SortResult RunNative(
            string root,
            SorterOptions options,
            ToolStatus ffprobe,
            Action<SortProgress> progress,
            Action<string> log,
            Func<bool> isCancelled,
            SortManifestSession session,
            HashSet<string> allowed)
        {
            SortResult result = new SortResult { ManifestPath = session.ManifestPath };
            List<MediaFile> files = Enumerate(root, options.GroupMode, log, progress, isCancelled, allowed);
            if (files.Count == 0)
            {
                result.Message = "没有找到可整理的文件。";
                return result;
            }

            IdentifyFiles(root, files, options, null, ffprobe, progress, isCancelled, log);
            result.Files.AddRange(files);
            Stopwatch writeTimer = Stopwatch.StartNew();
            int done = 0;
            for (int i = 0; i < files.Count; i++)
            {
                if (isCancelled != null && isCancelled())
                {
                    result.Message = "已取消。";
                    return result;
                }

                MediaFile file = files[i];

                // 写入前重新打开并核对源状态；缓存不能单独决定复制。
                if (!file.Review && !SourceMatches(file))
                {
                    MarkSourceChanged(file);
                    result.Review++;
                    continue;
                }

                string target = BuildDestination(file);
                bool categoryReady = false;
                if (string.IsNullOrEmpty(target))
                {
                    result.Review++;
                }
                else
                {
                    try
                    {
                        if (File.Exists(target))
                        {
                            long a = new FileInfo(file.Path).Length;
                            long b = new FileInfo(target).Length;
                            if (a == b)
                            {
                                result.Skipped++;
                                categoryReady = FilesEqual(file.Path, target);
                                if (!categoryReady)
                                {
                                    file.Error = "已有分类副本虽同长但内容不同，原件不归置";
                                    if (log != null) log(file.Error + "：" + file.Path);
                                }
                            }
                            else if (options.DeleteOriginalsAfterVerify)
                            {
                                // 大小不一致时不覆盖、不删除，交给人处理
                                result.Review++;
                                if (log != null) log("已存在但大小不同，跳过：" + file.Path);
                            }
                            else
                            {
                                result.Skipped++;
                            }
                        }
                        else
                        {
                            session.CopyFile(file.Path, target);
                            if (SourceMatches(file) && new FileInfo(target).Length == new FileInfo(file.Path).Length)
                            {
                                result.Copied++;
                                categoryReady = true;
                            }
                            else { MarkSourceChanged(file); result.Review++; }
                        }
                    }
                    catch (SortManifestException) { throw; }
                    catch (Exception ex)
                    {
                        if (log != null) log("复制失败：" + file.Path + " -> " + ex.Message);
                        AppLog.Error(ModuleName, "复制失败：" + file.Path, ex);
                    }
                    if (categoryReady && !options.DeleteOriginalsAfterVerify)
                        ArchiveClassifiedOriginal(file, target, log, session);
                }

                done++;
                if (progress != null && (done % 5 == 0 || done == files.Count))
                {
                    SortProgress p = new SortProgress();
                    p.Percent = (int)Math.Round(done * 100.0 / files.Count);
                    p.Message = "处理 " + done + " / " + files.Count;
                    progress(p);
                }
            }

            if (log != null) log("搬运阶段耗时：" + writeTimer.Elapsed.TotalMilliseconds.ToString("F1")
                + " ms；复制 " + result.Copied + "，原位待确认 " + result.Review);
            result.ReportPath = WriteReport(root, files);
            result.Success = true;
            result.Message = "完成：复制 " + result.Copied + "，跳过 " + result.Skipped
                + "，需人工确认 " + result.Review;
            return result;
        }

        #endregion

        #region 准确模式（Python + OpenCV）

        private SortResult RunAccurate(
            string root,
            SorterOptions options,
            ToolStatus python,
            ToolStatus ffprobe,
            Action<SortProgress> progress,
            Action<string> log,
            Func<bool> isCancelled,
            SortManifestSession session,
            HashSet<string> allowed)
        {
            SortResult result = new SortResult { ManifestPath = session.ManifestPath };
            string script = AppPaths.FindScript("sort_selected_folder_by_orientation.py");
            if (script == null)
            {
                result.Message = "准确模式内容核查不可用，回退为视频全人工确认，原位保留；未找到准确识别脚本。";
                if (log != null) log(result.Message);
                return RunNative(root, options, ffprobe, progress, log, isCancelled, session, allowed);
            }

            List<MediaFile> files = Enumerate(root, options.GroupMode, log, progress, isCancelled, allowed);
            if (files.Count == 0) { result.Message = "没有找到可整理的文件。"; return result; }
            IdentifyFiles(root, files, options, python, ffprobe, progress, isCancelled, log);
            result.Files.AddRange(files);
            List<AccurateIdentifyRow> identified = new List<AccurateIdentifyRow>();
            foreach (MediaFile file in files)
            {
                if (!SourceMatches(file)) MarkSourceChanged(file);
                identified.Add(new AccurateIdentifyRow
                {
                    source = file.Path,
                    category = file.Review ? "review" : file.Category.ToString().ToLowerInvariant(),
                    width = file.Width, height = file.Height, rotation = file.Rotation,
                    display_width = file.DisplayWidth, display_height = file.DisplayHeight,
                    orientation_source = file.ProbeSource, review = file.Review, error = file.Error,
                    source_length = file.SourceStateKnown ? file.SourceLength : -1,
                    source_mtime_ns = file.SourceStateKnown
                        ? (file.SourceLastWriteUtcTicks - DateTime.UnixEpoch.Ticks) * 100 : -1
                });
            }

            StringBuilder args = new StringBuilder();
            args.Append(QuoteArg(script)).Append(' ').Append(QuoteArg(root)).Append(' ');
            args.Append("--execute --identified-stdin --manifest ").Append(QuoteArg(session.ManifestPath)).Append(' ');
            args.Append("--group-mode ").Append(GroupModeName(options.GroupMode)).Append(" ");
            args.Append("--orientation-mode accurate --accurate-samples ").Append(options.AccurateSamples).Append(" ");
            args.Append("--workers ").Append(options.Workers).Append(" ");
            if (ffprobe != null && ffprobe.Found)
            {
                args.Append("--ffprobe ").Append(QuoteArg(ffprobe.Path)).Append(' ');
            }
            if (options.DeleteOriginalsAfterVerify)
            {
                args.Append("--delete-originals-after-verify ");
            }

            if (log != null) log("启动 Python 准确模式：" + python.Path + " " + args);

            bool receivedSummary = false;
            long lastActivity = Environment.TickCount64;
            RunningProcess process = null;
            Exception runFailure = null;
            Exception reloadFailure = null;
            bool executionStopped = false;
            bool writerReleased = false;
            try
            {
                string identifiedInput = JsonSerializer.Serialize(identified);
                // RunStreaming 会同步写 stdin，子进程先取 writer 再读 stdin，不能等返回后才交棒。
                session.ReleaseWriterForPython();
                writerReleased = true;
                process = ExternalProcessRunner.RunStreaming(
                python.Path, args.ToString(), null,
                delegate(string line)
                {
                    if (line == null) return;
                    Interlocked.Exchange(ref lastActivity, Environment.TickCount64);
                    if (line.StartsWith("RESULT:", StringComparison.Ordinal))
                    {
                        try
                        {
                            AccurateRunSummary summary = JsonSerializer.Deserialize<AccurateRunSummary>(line.Substring(7), IdentifyJsonOptions);
                            if (summary != null)
                            {
                                result.Copied = summary.copied;
                                result.Skipped = summary.skipped;
                                result.Review = summary.review;
                                result.ReportPath = summary.report_path ?? string.Empty;
                                LastReportPath = result.ReportPath;
                                receivedSummary = true;
                            }
                        }
                        catch (JsonException) { if (log != null) log("准确执行结果 JSON 无效。"); }
                        return;
                    }
                    if (line.StartsWith("PROGRESS:", StringComparison.Ordinal))
                    {
                        // 解析统一走 Shared.PythonProgressParser（改造前本类自带一份
                        // ParseProgressLine 拷贝，与 ResolveConversionService 重复）。
                        string json = line.Substring(9);
                        PythonProgress parsed;
                        if (PythonProgressParser.TryParse(json, out parsed))
                        {
                            if (progress != null)
                            {
                                SortProgress p = new SortProgress();
                                p.Percent = parsed.Percent;
                                p.Message = parsed.Message;
                                progress(p);
                            }
                        }
                        else if (log != null)
                        {
                            // 错误处理统一为「解析失败时把原始行写进日志」。
                            log(json);
                        }
                    }
                    else if (log != null)
                    {
                        log(line);
                    }
                },
                delegate(string line)
                {
                    if (line == null) return;
                    Interlocked.Exchange(ref lastActivity, Environment.TickCount64);
                    if (log != null) log(line);
                }, identifiedInput);

            while (!process.HasExited)
            {
                if (isCancelled != null && isCancelled())
                {
                    process.Kill();
                    process.WaitForExit();
                    result.Message = "已取消。";
                    executionStopped = true;
                    break;
                }
                if (Environment.TickCount64 - Interlocked.Read(ref lastActivity) >= 120000)
                {
                    process.Kill();
                    process.WaitForExit();
                    result.Message = "准确执行连续 120 秒无进度，已结束 Python 进程树。";
                    executionStopped = true;
                    break;
                }
                Thread.Sleep(200);
            }

            if (!executionStopped)
            {
                // 关键：必须调 WaitForExit()，它会等 stdout/stderr 的异步回调全部派发完。
                // 只等 HasExited 的话，尾部几行 PROGRESS 会丢，UI 进度条卡在中途不动。
                process.WaitForExit();

                result.Success = process.ExitCode == 0 && receivedSummary;
                result.Message = result.Success
                    ? "准确模式整理完成：复制 " + result.Copied + "，需人工确认 " + result.Review
                    : "Python 退出码 " + process.ExitCode + "，未收到有效执行结果时不引用旧报告，请查看日志。";
            }
            }
            catch (Exception ex) { runFailure = ex; }
            finally
            {
                // finally 只清理和收集异常，离开后再按原始失败优先的顺序传播。
                try
                {
                    if (process != null)
                    {
                        if (!process.HasExited) process.Kill();
                        process.WaitForExit();
                    }
                    if (process != null && !process.HasExited)
                        reloadFailure = new IOException("Python 尚未确认退出，未重取 writer，也未重读或补写记录。");
                    else
                    {
                        // 父 C# 的主锁始终保留；必须等真实子进程退出后先重取 writer，再读盘。
                        if (writerReleased) session.ReacquireWriterAfterPython();
                        session.Reload();
                    }
                }
                catch (Exception recordError) { reloadFailure = recordError; }
            }
            if (runFailure != null)
            {
                if (reloadFailure != null)
                    SortManifestStore.SafeLog(log, "Python 原始失败：" + runFailure.Message
                        + "；记录重读也失败：" + reloadFailure.Message);
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(runFailure).Throw();
            }
            if (reloadFailure != null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(reloadFailure).Throw();
            return result;
        }

        #endregion

        #region 扫描与分类

        private void IdentifyFiles(
            string root,
            List<MediaFile> files,
            SorterOptions options,
            ToolStatus python,
            ToolStatus ffprobe,
            Action<SortProgress> progress,
            Func<bool> isCancelled,
            Action<string> log)
        {
            MediaProbeChain.ResetStats();
            LastPythonLaunchAttempts = 0;
            LastCacheInvalidations = 0;
            Stopwatch identifyTimer = Stopwatch.StartNew();
            List<MediaFile> pending = new List<MediaFile>();
            Dictionary<MediaFile, ProbeCacheKey> keys = new Dictionary<MediaFile, ProbeCacheKey>();
            int hits = 0;
            int cacheInvalidated = 0;
            HashSet<string> observedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // 快速模式不依赖 Python；准确模式的缓存还绑定工具和脚本状态。
            string tools = ToolFingerprint(ffprobe);
            if (options.OrientationMode == 1) tools += "|" + ToolFingerprint(python);
            string script = options.OrientationMode == 1
                ? AppPaths.FindScript("sort_selected_folder_by_orientation.py") : null;
            if (script != null)
            {
                try
                {
                    FileInfo info = new FileInfo(script);
                    tools += "|" + script + ":" + info.Length + ":" + info.LastWriteTimeUtc.Ticks;
                }
                catch { tools += "|script-unconfirmed"; }
            }
            foreach (MediaFile file in files)
            {
                if (isCancelled != null && isCancelled()) throw new OperationCanceledException("识别已取消。");
                long length = 0, ticks = 0;
                // 两类素材均可能写入，识别前保存源状态，交接和复制时再次核对。
                file.SourceStateKnown = TryReadSourceState(file.Path, out length, out ticks);
                file.SourceLength = length;
                file.SourceLastWriteUtcTicks = ticks;
                if (!file.IsVideo) continue;
                ProbeCacheKey key;
                MediaFile cached = null;
                bool cacheReady = TryMakeCacheKey(file, options, tools, out key);
                string canonicalPath = Path.GetFullPath(file.Path).ToUpperInvariant();
                observedPaths.Add(canonicalPath);
                lock (_cacheLock)
                {
                    ProbeCacheKey previous;
                    if (_cachedPaths.TryGetValue(canonicalPath, out previous) && (!cacheReady || previous != key))
                    {
                        _sessionCache.Remove(previous);
                        _cachedPaths.Remove(canonicalPath);
                        cacheInvalidated++;
                    }
                    if (cacheReady)
                    {
                        keys[file] = key;
                        _sessionCache.TryGetValue(key, out cached);
                    }
                }
                if (cached != null)
                {
                    CopyProbeFields(cached, file);
                    file.CacheHit = true;
                    hits++;
                }
                else pending.Add(file);
            }

            // 当前根内已经删除／不再入选的文件同步失效；不清理其他根的会话条目。
            string rootPrefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            lock (_cacheLock)
            {
                List<string> removed = new List<string>();
                foreach (KeyValuePair<string, ProbeCacheKey> item in _cachedPaths)
                    if (item.Key.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) && !observedPaths.Contains(item.Key))
                        removed.Add(item.Key);
                foreach (string path in removed)
                {
                    _sessionCache.Remove(_cachedPaths[path]);
                    _cachedPaths.Remove(path);
                    cacheInvalidated++;
                }
            }

            bool accurateRequested = options.OrientationMode == 1;
            // 快速模式按元数据定案；准确模式交给全量内容链，不先做一轮重复探测。
            if (pending.Count > 0)
            {
                int completed = 0;
                try
                {
                    Parallel.For(0, pending.Count,
                        new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Math.Min(options.Workers, 32)) },
                        delegate(int index)
                        {
                            if (isCancelled != null && isCancelled()) return;
                            MediaFile file = pending[index];
                            Stopwatch timer = Stopwatch.StartNew();
                            if (!accurateRequested)
                                Probe(file, ffprobe != null && ffprobe.Found ? ffprobe.Path : null, isCancelled);
                            file.IdentifyMilliseconds = timer.Elapsed.TotalMilliseconds;
                            int done = Interlocked.Increment(ref completed);
                            if (progress != null && (done % 5 == 0 || done == pending.Count))
                                progress(new SortProgress { Percent = done * 100 / pending.Count,
                                    Message = "识别 " + done + " / " + pending.Count + "；会话复用 " + hits });
                        });
                }
                catch (AggregateException ex) when (isCancelled != null && isCancelled())
                {
                    throw new OperationCanceledException("识别已取消。", ex);
                }
            }
            List<MediaFile> ambiguous = new List<MediaFile>();
            if (accurateRequested)
            {
                foreach (MediaFile file in pending)
                    if (RequiresContentAnalysis(file)) ambiguous.Add(file);
            }
            bool accurateUsed = false;
            if (ambiguous.Count > 0 && python != null && python.Found && ffprobe != null && ffprobe.Found)
            {
                try
                {
                    accurateUsed = IdentifyAccurate(root, ambiguous, options, python, ffprobe, progress, isCancelled, log);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    if (log != null) log("准确模式内容核查不可用，回退人工确认：" + ex.Message);
                }
            }
            if (!accurateUsed)
            {
                foreach (MediaFile file in ambiguous)
                {
                    HoldForContentReview(file);
                }
                if (ambiguous.Count > 0 && log != null)
                    log("准确模式内容核查不可用，回退为视频全人工确认，原位保留；请检查依赖及前述错误。");
            }
            if (log != null)
                log("识别分流：元数据定案 " + (accurateRequested ? 0 : pending.Count)
                    + "，全量内容核查候选 " + ambiguous.Count + "，会话复用 " + hits);
            if (isCancelled != null && isCancelled()) throw new OperationCanceledException("识别已取消。");

            int invalidated = cacheInvalidated, reviews = 0, processes = 0;
            List<double> timings = new List<double>();
            Dictionary<string, int> sources = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (MediaFile file in files)
            {
                if (!file.Review && !SourceMatches(file)) { MarkSourceChanged(file); invalidated++; }
                ProbeCacheKey key;
                if (file.IsVideo && !file.CacheHit && !file.Review && file.Category != MediaOrientation.Unknown
                    && keys.TryGetValue(file, out key) && SourceMatches(file))
                {
                    MediaFile snapshot = new MediaFile();
                    CopyProbeFields(file, snapshot);
                    lock (_cacheLock)
                    {
                        if (_sessionCache.Count >= 50000) { _sessionCache.Clear(); _cachedPaths.Clear(); }
                        _sessionCache[key] = snapshot;
                        _cachedPaths[key.Path] = key;
                    }
                }
                if (!file.IsVideo) continue;
                processes += file.FfprobeProcesses;
                if (!file.CacheHit) timings.Add(file.IdentifyMilliseconds);
                string source = string.IsNullOrEmpty(file.ProbeSource) ? "unknown" : file.ProbeSource;
                sources[source] = sources.ContainsKey(source) ? sources[source] + 1 : 1;
                if (file.Review)
                {
                    reviews++;
                    if (log != null && reviews <= 5) log("Review / " + source + " / " + file.Path + "：" + file.Error);
                }
            }
            timings.Sort();
            LastCacheInvalidations = invalidated;
            if (log != null)
            {
                if (reviews > 5) log("另有 " + (reviews - 5) + " 条人工确认记录；逐文件原因见报告。");
                log("会话缓存：命中 " + hits + "，未命中 " + pending.Count + "，失效 " + invalidated
                    + "；Review " + reviews + "；ffprobe 启动尝试 " + processes);
                log("识别阶段耗时：" + identifyTimer.Elapsed.TotalMilliseconds.ToString("F1")
                    + " ms；逐文件 p50=" + Percentile(timings, 0.5).ToString("F1")
                    + " ms，p95=" + Percentile(timings, 0.95).ToString("F1")
                    + " ms；并发 " + Math.Max(1, Math.Min(options.Workers, 32)));
                foreach (KeyValuePair<string, int> item in sources)
                    log("识别来源：" + item.Key + "，" + item.Value + " 个视频");
            }
        }

        private static bool RequiresContentAnalysis(MediaFile file)
        {
            // 准确模式不再用宽高、旋转或方形门筛掉视频。
            return file.IsVideo;
        }

        private static void HoldForContentReview(MediaFile file)
        {
            file.Category = MediaOrientation.Review;
            file.Review = true;
            file.ProbeSource = "accurate_unavailable_review";
            file.Error = "准确模式内容核查不可用，回退为视频全人工确认，原位保留";
        }

        private static double Percentile(List<double> values, double fraction)
        {
            return values.Count == 0 ? 0 : values[Math.Max(0, (int)Math.Ceiling(values.Count * fraction) - 1)];
        }

        private static string ToolFingerprint(ToolStatus tool)
        {
            if (tool == null || !tool.Found) return "missing";
            try
            {
                FileInfo info = new FileInfo(tool.Path);
                return tool.Path + ":" + tool.Version + ":" + info.Length + ":" + info.LastWriteTimeUtc.Ticks;
            }
            catch { return tool.Path + ":" + tool.Version + ":unconfirmed"; }
        }

        private static bool TryReadSourceState(string path, out long length, out long ticks)
        {
            length = ticks = 0;
            try
            {
                // FileShare.Read 不容许已有写句柄；无法确认的活动文件不复用。
                using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    FileInfo info = new FileInfo(path);
                    length = stream.Length;
                    ticks = info.LastWriteTimeUtc.Ticks;
                    return info.Exists && length > 0 && ticks > DateTime.UnixEpoch.Ticks;
                }
            }
            catch { return false; }
        }

        private static bool SourceMatches(MediaFile file)
        {
            long length, ticks;
            return file.SourceStateKnown && TryReadSourceState(file.Path, out length, out ticks)
                && file.SourceLength == length && file.SourceLastWriteUtcTicks == ticks;
        }

        private static void MarkSourceChanged(MediaFile file)
        {
            file.Review = true;
            file.Category = MediaOrientation.Review;
            file.Error = "源文件状态无法确认或识别后已变化，需重新扫描；未依据缓存写入";
            file.CacheHit = false;
        }

        private static bool TryMakeCacheKey(MediaFile file, SorterOptions options, string tools, out ProbeCacheKey key)
        {
            key = default;
            // 刚写完的文件先识别但不入缓存；同会话的长度＋mtime 也不是内容身份保证。
            if (!file.SourceStateKnown || tools.Contains("unconfirmed", StringComparison.Ordinal)
                || DateTime.UtcNow.Ticks - file.SourceLastWriteUtcTicks < TimeSpan.TicksPerSecond * 2)
                return false;
            key = new ProbeCacheKey(Path.GetFullPath(file.Path).ToUpperInvariant(), file.SourceLength,
                file.SourceLastWriteUtcTicks, options.OrientationMode, Math.Max(3, Math.Min(options.AccurateSamples, 10)),
                DetectorVersion, tools);
            return true;
        }

        private static void CopyProbeFields(MediaFile source, MediaFile target)
        {
            target.Width = source.Width;
            target.Height = source.Height;
            target.Rotation = source.Rotation;
            target.DisplayWidth = source.DisplayWidth;
            target.DisplayHeight = source.DisplayHeight;
            target.Category = source.Category;
            target.ProbeSource = source.ProbeSource;
            target.Error = source.Error;
            target.Review = source.Review;
            // 来源和分组保持当前枚举的值；命中时实际探测耗时与进程数为零。
        }

        private bool IdentifyAccurate(
            string root,
            List<MediaFile> files,
            SorterOptions options,
            ToolStatus python,
            ToolStatus ffprobe,
            Action<SortProgress> progress,
            Func<bool> isCancelled,
            Action<string> log)
        {
            string script = AppPaths.FindScript("sort_selected_folder_by_orientation.py");
            if (script == null)
            {
                if (log != null) log("未找到准确识别脚本。");
                return false;
            }

            StringBuilder args = new StringBuilder();
            args.Append(QuoteArg(script)).Append(' ').Append(QuoteArg(root)).Append(' ');
            args.Append("--identify-json --sources-stdin --group-mode ").Append(GroupModeName(options.GroupMode));
            args.Append(" --orientation-mode accurate --accurate-samples ").Append(options.AccurateSamples);
            args.Append(" --workers ").Append(options.Workers);
            args.Append(" --ffprobe ").Append(QuoteArg(ffprobe.Path));

            Dictionary<string, AccurateIdentifyRow> rows = new Dictionary<string, AccurateIdentifyRow>(StringComparer.OrdinalIgnoreCase);
            object rowsLock = new object();
            int exitCode = -1;
            string processError = string.Empty;
            long lastActivity = Environment.TickCount64;
            List<string> inputSources = new List<string>();
            foreach (MediaFile file in files) if (file.IsVideo) inputSources.Add(file.Path);
            LastPythonLaunchAttempts++;
            RunningProcess process = ExternalProcessRunner.RunStreaming(
                python.Path,
                args.ToString(),
                null,
                delegate(string line)
                {
                    if (line == null) return;
                    Interlocked.Exchange(ref lastActivity, Environment.TickCount64);
                    if (line.StartsWith("PROGRESS:", StringComparison.Ordinal))
                    {
                        PythonProgress parsed;
                        if (PythonProgressParser.TryParse(line.Substring(9), out parsed) && progress != null)
                        {
                            SortProgress update = new SortProgress();
                            update.Percent = parsed.Percent;
                            update.Message = parsed.Message;
                            progress(update);
                            return;
                        }
                        if (log != null) log("准确识别进度无法解析：" + line);
                        return;
                    }
                    try
                    {
                        AccurateIdentifyRow row = JsonSerializer.Deserialize<AccurateIdentifyRow>(line, IdentifyJsonOptions);
                        if (row != null && !string.IsNullOrEmpty(row.source))
                        {
                            lock (rowsLock) rows[Path.GetFullPath(row.source)] = row;
                        }
                        else if (log != null) log("准确识别返回了空结果行。");
                    }
                    catch (JsonException)
                    {
                        if (log != null) log("准确识别输出无法解析：" + line);
                        processError = "准确识别 JSON 输出无效";
                    }
                },
                delegate(string line)
                {
                    if (line == null) return;
                    Interlocked.Exchange(ref lastActivity, Environment.TickCount64);
                    if (line.StartsWith("PROGRESS:", StringComparison.Ordinal))
                    {
                        PythonProgress parsed;
                        if (PythonProgressParser.TryParse(line.Substring(9), out parsed) && progress != null)
                        {
                            SortProgress update = new SortProgress();
                            update.Percent = parsed.Percent;
                            update.Message = parsed.Message;
                            progress(update);
                            return;
                        }
                    }
                    if (log != null) log(line);
                }, JsonSerializer.Serialize(inputSources));

            while (!process.HasExited)
            {
                if (isCancelled != null && isCancelled())
                {
                    process.Kill();
                    process.WaitForExit();
                    throw new OperationCanceledException("准确识别已取消。");
                }
                if (Environment.TickCount64 - Interlocked.Read(ref lastActivity) >= 120000)
                {
                    process.Kill();
                    process.WaitForExit();
                    if (log != null) log("准确识别连续 120 秒无进度，已结束 Python 进程树；回落结果将标 Review。");
                    return false;
                }
                Thread.Sleep(100);
            }
            process.WaitForExit();
            exitCode = process.ExitCode;
            if (exitCode != 0 || !string.IsNullOrEmpty(processError))
            {
                if (log != null) log("准确识别失败，退出码 " + exitCode + "。" + processError);
                return false;
            }

            foreach (MediaFile file in files)
            {
                if (!file.IsVideo) continue;
                AccurateIdentifyRow row;
                if (!rows.TryGetValue(Path.GetFullPath(file.Path), out row))
                {
                    file.Category = MediaOrientation.Review;
                    file.Review = true;
                    file.ProbeSource = "python-identify-missing";
                    file.Error = "准确识别未返回该文件";
                    continue;
                }
                file.Width = row.width ?? 0;
                file.Height = row.height ?? 0;
                file.Rotation = row.rotation;
                file.DisplayWidth = row.display_width ?? 0;
                file.DisplayHeight = row.display_height ?? 0;
                file.ProbeSource = string.IsNullOrEmpty(row.orientation_source) ? "python-identify" : row.orientation_source;
                file.Error = row.error ?? string.Empty;
                file.Review = row.review;
                file.Category = ParseCategory(row.category);
                file.IdentifyMilliseconds += row.identify_ms;
                file.VisualMilliseconds = row.visual_ms;
                file.FfprobeProcesses += row.ffprobe_processes;
                if (file.Category == MediaOrientation.Unknown || file.Category == MediaOrientation.Review || file.Review
                    || file.ProbeSource != "visual_agrees_metadata_v5" || !string.IsNullOrEmpty(file.Error))
                {
                    file.Review = true;
                    file.Category = MediaOrientation.Review;
                }
                if (row.source_length != file.SourceLength
                    || row.source_mtime_ns != (file.SourceLastWriteUtcTicks - DateTime.UnixEpoch.Ticks) * 100)
                    MarkSourceChanged(file);
            }
            if (log != null) log("识别路径：Python Identify（只读 JSON），未写报告、未复制文件。");
            return true;
        }

        private static string QuoteArg(string value)
        {
            // Windows 命令行的尾部反斜杠必须成对，避免盘符根目录吃掉结束引号。
            StringBuilder quoted = new StringBuilder("\"");
            int slashes = 0;
            foreach (char ch in value ?? string.Empty)
            {
                if (ch == '\\') { slashes++; continue; }
                quoted.Append('\\', ch == '"' ? slashes * 2 + 1 : slashes).Append(ch);
                slashes = 0;
            }
            return quoted.Append('\\', slashes * 2).Append('"').ToString();
        }

        private static MediaOrientation ParseCategory(string value)
        {
            if (string.Equals(value, "horizontal", StringComparison.OrdinalIgnoreCase)) return MediaOrientation.Horizontal;
            if (string.Equals(value, "vertical", StringComparison.OrdinalIgnoreCase)) return MediaOrientation.Vertical;
            if (string.Equals(value, "square", StringComparison.OrdinalIgnoreCase)) return MediaOrientation.Square;
            if (string.Equals(value, "review", StringComparison.OrdinalIgnoreCase)) return MediaOrientation.Review;
            if (string.Equals(value, "image", StringComparison.OrdinalIgnoreCase)) return MediaOrientation.Image;
            return MediaOrientation.Unknown;
        }

        /// <summary>
        /// 枚举素材文件。
        ///
        /// <b>改造要点（性能）</b>：用 <c>EnumerateFileSystemInfos()</c> <b>一次</b>拿到目录项与文件项。
        /// 改造前是 <c>GetDirectories()</c> + <c>GetFiles()</c> 两次系统调用 ——
        /// 等价于把同一个目录枚举两遍，而且两者都返回全量数组（内存峰值更高）。
        /// 实测 1 万文件：两遍 16.91 ms → 一遍 9.34 ms（1.81×）。
        /// </summary>
        private static List<MediaFile> Enumerate(
            string root,
            int groupMode,
            Action<string> log,
            Action<SortProgress> progress,
            Func<bool> isCancelled,
            HashSet<string> allowed = null)
        {
            List<MediaFile> files = new List<MediaFile>();
            Stopwatch enumerateTimer = Stopwatch.StartNew();
            string rootName = new DirectoryInfo(root).Name;
            Regex dateRegex = new Regex("^\\d{4,6}$");

            Stack<string> pending = new Stack<string>();
            pending.Push(root);
            int inspected = 0;
            while (pending.Count > 0)
            {
                if (isCancelled != null && isCancelled()) throw new OperationCanceledException("枚举已取消。");
                string dir = pending.Pop();

                try
                {
                    foreach (FileSystemInfo entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                    {
                        if (isCancelled != null && isCancelled()) throw new OperationCanceledException("枚举已取消。");
                        inspected++;
                        if (progress != null && inspected % 128 == 0)
                        {
                            SortProgress update = new SortProgress();
                            update.Message = "枚举目录：已检查 " + inspected + " 项";
                            progress(update);
                        }
                        DirectoryInfo child = entry as DirectoryInfo;
                        if (child != null)
                        {
                            if ((child.Attributes & FileAttributes.ReparsePoint) != 0)
                            {
                                if (log != null) log("跳过目录重解析点：" + child.FullName);
                                continue;
                            }
                            // 分类目录是自己上一次的产物，不再往下走（详见 IsCategoryFolder 注释）
                            if (!IsCategoryFolder(child.Name, child.Parent.Name)) pending.Push(child.FullName);
                            continue;
                        }

                        if (allowed != null && !allowed.Contains(entry.FullName)) continue;
                        string extension = entry.Extension.ToLowerInvariant();
                        bool isVideo = VideoExtensions.Contains(extension);
                        bool isImage = ImageExtensions.Contains(extension);
                        if (!isVideo && !isImage) continue;

                        MediaFile file = new MediaFile();
                        file.Path = entry.FullName;
                        file.IsVideo = isVideo;
                        file.Category = isImage ? MediaOrientation.Image : MediaOrientation.Unknown;
                        ResolveGroup(file, root, rootName, dateRegex, groupMode);
                        if (string.IsNullOrEmpty(file.Group)) continue;
                        files.Add(file);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch
                {
                    // 目录不可读（权限 / 枚举中被删除）时跳过这一层，与改造前行为一致
                }
            }

            if (log != null) log("枚举到 " + files.Count + " 个素材文件；枚举耗时 "
                + enumerateTimer.Elapsed.TotalMilliseconds.ToString("F1") + " ms。");
            if (progress != null)
            {
                SortProgress update = new SortProgress();
                update.Percent = 0;
                update.Message = "枚举完成：" + inspected + " 项，素材 " + files.Count + " 个";
                progress(update);
            }
            return files;
        }

        private static void ResolveGroup(MediaFile file, string root, string rootName, Regex dateRegex, int groupMode)
        {
            string relative = file.Path.Substring(root.Length).TrimStart('\\', '/');
            if (groupMode == 1 || dateRegex.IsMatch(rootName))
            {
                file.Group = rootName;
                file.GroupFolder = root;
                file.RelativePath = relative;
                return;
            }

            int separator = relative.IndexOf('\\');
            string first = separator > 0 ? relative.Substring(0, separator) : relative;
            if (dateRegex.IsMatch(first))
            {
                file.Group = first;
                file.GroupFolder = Path.Combine(root, first);
                file.RelativePath = separator > 0 ? relative.Substring(separator + 1) : string.Empty;
                return;
            }

            if (groupMode == 2)
            {
                file.Group = string.Empty;
                file.GroupFolder = string.Empty;
                file.RelativePath = relative;
                return;
            }

            file.Group = rootName;
            file.GroupFolder = root;
            file.RelativePath = relative;
        }

        private static bool IsCategoryFolder(string name, string batchName = null)
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (string.Equals(name, SortManifestStore.BatchFolder, StringComparison.OrdinalIgnoreCase)) return true;
            foreach (string skip in SkipFolderNames)
            {
                if (name.EndsWith(skip, StringComparison.OrdinalIgnoreCase)) return true;
            }

            // 兼容旧扩展名目录，并且只跳过“当前父目录名＋扩展名”的新产物。
            // 不按任意后缀猜测，否则会误跳过用户自己的 myarw 等普通目录。
            foreach (string extension in ImageExtensions)
            {
                string category = extension.TrimStart('.');
                if (string.Equals(name, category, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrEmpty(batchName)
                        && string.Equals(name, batchName + category, StringComparison.OrdinalIgnoreCase)))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// 读取宽高与旋转，然后判定画面方向。
        ///
        /// <b>改造要点（性能）</b>：先走进程内容器头解析，失败才回落 ffprobe。
        /// 改造前每个文件都要启动一次 ffprobe 进程；本机实测单文件 145.75 ms，
        /// 其中 139.98 ms（96%）是 <c>CreateProcess</c> + DLL 加载，解析只占 5.77 ms。
        /// 进程内解析把这一项降到 1–3 ms 量级。
        ///
        /// <b>正确性策略</b>：进程内解析不支持的容器（.mts / .vob / .rmvb / .wmv …）
        /// 或结构异常的文件，一律回落 ffprobe 走原路径 —— 宁可慢，不可错。
        /// 回落比例由 <see cref="MediaProbeChain.DescribeStats"/> 统计并写进日志，
        /// 不是静默降级。
        /// </summary>
        private static bool FilesEqual(string leftPath, string rightPath)
        {
            try
            {
                using (FileStream left = new FileStream(leftPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (FileStream right = new FileStream(rightPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (left.Length != right.Length) return false;
                    byte[] leftBuffer = new byte[81920];
                    byte[] rightBuffer = new byte[81920];
                    while (true)
                    {
                        int leftRead = left.Read(leftBuffer, 0, leftBuffer.Length);
                        int rightRead = right.Read(rightBuffer, 0, rightBuffer.Length);
                        if (leftRead != rightRead) return false;
                        if (leftRead == 0) return true;
                        for (int index = 0; index < leftRead; index++)
                            if (leftBuffer[index] != rightBuffer[index]) return false;
                    }
                }
            }
            catch { return false; }
        }

        private static void ArchiveClassifiedOriginal(MediaFile file, string classifiedPath, Action<string> log,
            SortManifestSession session = null)
        {
            if (!SourceMatches(file) || !File.Exists(classifiedPath)
                || new FileInfo(file.Path).Length != new FileInfo(classifiedPath).Length
                || !FilesEqual(file.Path, classifiedPath))
            {
                file.Error = "分类副本无法校验，原件保持原位";
                if (log != null) log(file.Error + "：" + file.Path);
                return;
            }
            string archive = BuildOriginalArchiveDestination(file);
            if (File.Exists(archive))
            {
                file.Error = "原素材归置目标已存在，未覆盖，原件保持原位";
                if (log != null) log(file.Error + "：" + archive);
                return;
            }
            try
            {
                if (session != null) session.MoveOriginal(file.Path, archive);
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(archive));
                    File.Move(file.Path, archive);
                }
                file.OriginalArchivePath = archive;
                if (log != null) log("已归置原素材：" + archive);
            }
            catch (SortManifestException) { throw; }
            catch (Exception ex)
            {
                file.Error = "原素材归置失败，原件保持或回退原位：" + ex.Message;
                if (log != null) log("原素材归置失败，原件保持或回退原位：" + file.Path + " -> " + archive);
                AppLog.Warn(ModuleName, "已分类原件归置失败。", ex);
            }
        }

        private static void Probe(MediaFile file, string ffprobe, Func<bool> isCancelled)
        {
            MediaProbeResult header;
            if (MediaProbeChain.TryProbeInProcess(file.Path, out header))
            {
                file.Width = header.Width;
                file.Height = header.Height;
                file.Rotation = header.Rotation;
                file.DisplayWidth = header.DisplayWidth;
                file.DisplayHeight = header.DisplayHeight;
                file.ProbeSource = string.IsNullOrEmpty(header.Source) ? "container-header" : header.Source;
                file.Error = header.Error ?? string.Empty;
                file.Review = header.Review;
            }
            else
            {
                ProbeWithFfprobe(file, ffprobe, isCancelled);
                if (header.Review)
                {
                    file.Review = true;
                    file.Error = string.Join("；", new[] { header.Error, file.Error }).Trim('；');
                }
            }

            int width = file.DisplayWidth > 0 ? file.DisplayWidth : file.Width;
            int height = file.DisplayHeight > 0 ? file.DisplayHeight : file.Height;
            if (file.Rotation % 180 == 90)
            {
                int swap = width; width = height; height = swap;
            }
            file.DisplayWidth = width;
            file.DisplayHeight = height;
            if (width <= 0 || height <= 0)
            {
                file.Category = MediaOrientation.Unknown;
                file.Review = true;
                if (string.IsNullOrEmpty(file.Error)) file.Error = "未取得有效显示尺寸";
            }
            else if (width > height) file.Category = MediaOrientation.Horizontal;
            else if (height > width) file.Category = MediaOrientation.Vertical;
            else file.Category = MediaOrientation.Square;
            if (file.Review && width > 0 && height > 0) file.Category = MediaOrientation.Review;
        }

        /// <summary>
        /// 第一视频流的结构化兜底。异常显示变换保留 Review，不改取后续视频流。
        /// </summary>
        private static void ProbeWithFfprobe(MediaFile file, string ffprobe, Func<bool> isCancelled)
        {
            if (string.IsNullOrEmpty(ffprobe))
            {
                file.ProbeSource = "unavailable-ffprobe";
                file.Error = "进程内容器识别失败，ffprobe 不可用";
                file.Category = MediaOrientation.Unknown;
                file.Review = true;
                return;
            }
            string arguments = "-v error -select_streams v:0 -show_entries "
                + "stream=width,height,sample_aspect_ratio,display_aspect_ratio:stream_tags=rotate:stream_side_data=rotation,displaymatrix "
                + "-of json \"" + file.Path + "\"";
            file.FfprobeProcesses++;
            ProcessResult result = ExternalProcessRunner.Run(ffprobe, arguments, null, 15000, isCancelled);
            file.ProbeSource = "ffprobe";
            if (result.Cancelled) throw new OperationCanceledException("ffprobe 已取消。");
            if (result.TimedOut || result.Failure != ProcessFailureReason.None || result.ExitCode != 0)
            {
                file.Category = MediaOrientation.Unknown;
                file.Review = true;
                file.Error = result.Failure == ProcessFailureReason.TimedOut
                    ? "ffprobe 超时"
                    : (string.IsNullOrEmpty(result.LaunchError) ? result.Stderr.Trim() : result.LaunchError);
                if (string.IsNullOrEmpty(file.Error)) file.Error = "ffprobe 退出码 " + result.ExitCode;
                return;
            }
            try
            {
                using (JsonDocument document = JsonDocument.Parse(result.Stdout ?? "{}"))
                {
                    JsonElement streams;
                    if (document.RootElement.ValueKind != JsonValueKind.Object
                        || !document.RootElement.TryGetProperty("streams", out streams)
                        || streams.ValueKind != JsonValueKind.Array || streams.GetArrayLength() == 0)
                    {
                        file.Error = "ffprobe 未发现视频轨";
                        file.Review = true;
                        return;
                    }
                    JsonElement stream = streams[0];
                    if (stream.ValueKind != JsonValueKind.Object) throw new JsonException("视频流必须是对象");
                    file.Width = ReadJsonInt(stream, "width");
                    file.Height = ReadJsonInt(stream, "height");
                    string transformError;
                    file.Rotation = ReadJsonRotation(stream, out transformError);
                    file.DisplayWidth = file.Width;
                    file.DisplayHeight = file.Height;
                    JsonElement ratio;
                    double aspect;
                    if (stream.TryGetProperty("sample_aspect_ratio", out ratio) && TryReadRatio(ratio, out aspect))
                        file.DisplayWidth = CheckedDisplayWidth(file.Width * aspect);
                    else if (stream.TryGetProperty("display_aspect_ratio", out ratio) && TryReadRatio(ratio, out aspect))
                        file.DisplayWidth = CheckedDisplayWidth(file.Height * aspect);
                    if (!string.IsNullOrEmpty(transformError))
                    {
                        file.Error = transformError;
                        file.Review = true;
                    }
                }
            }
            catch (JsonException ex)
            {
                file.Error = "ffprobe JSON 无效：" + ex.Message;
                file.Review = true;
            }
        }

        private static int ReadJsonInt(JsonElement element, string name)
        {
            JsonElement value;
            if (!element.TryGetProperty(name, out value)) return 0;
            int result;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out result)) return result;
            return value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out result) ? result : 0;
        }

        private static int CheckedDisplayWidth(double width)
        {
            return double.IsFinite(width) && width >= 1 && width <= int.MaxValue ? (int)Math.Round(width) : 0;
        }

        private static bool TryReadRatio(JsonElement value, out double ratio)
        {
            ratio = 0;
            string[] parts = value.ToString().Split(':');
            double numerator, denominator;
            if (parts.Length != 2
                || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out numerator)
                || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out denominator)
                || numerator <= 0 || denominator <= 0) return false;
            ratio = numerator / denominator;
            return double.IsFinite(ratio) && ratio > 0;
        }

        private static int ReadJsonRotation(JsonElement stream, out string error)
        {
            error = string.Empty;
            List<JsonElement> candidates = new List<JsonElement>();
            JsonElement tags, rotate;
            if (stream.TryGetProperty("tags", out tags) && tags.ValueKind == JsonValueKind.Object
                && tags.TryGetProperty("rotate", out rotate)) candidates.Add(rotate);
            JsonElement sideData;
            if (stream.TryGetProperty("side_data_list", out sideData) && sideData.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in sideData.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) { error = "ffprobe 显示变换结构无效"; continue; }
                    if (item.TryGetProperty("rotation", out rotate)) candidates.Add(rotate);
                    JsonElement matrix;
                    if (item.TryGetProperty("displaymatrix", out matrix) && !IsSupportedDisplayMatrix(matrix.ToString()))
                        error = "ffprobe 显示矩阵非正交或不受支持，需人工确认";
                }
            }
            int selected = 0;
            for (int i = 0; i < candidates.Count; i++)
            {
                double angle;
                if (!double.TryParse(candidates[i].ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out angle)
                    || !double.IsFinite(angle))
                {
                    error = "ffprobe 旋转角无效";
                    continue;
                }
                angle = ((angle % 360) + 360) % 360;
                double snapped = Math.Round(angle / 90) * 90;
                if (Math.Abs(angle - snapped) > 0.01) error = "ffprobe 非直角旋转需人工确认";
                selected = ((int)snapped) % 360;
            }
            return selected;
        }

        private static bool IsSupportedDisplayMatrix(string text)
        {
            List<int> values = new List<int>();
            foreach (string row in text.Split('\n'))
            {
                int colon = row.IndexOf(':');
                if (colon < 0) continue;
                foreach (Match match in Regex.Matches(row.Substring(colon + 1), @"-?\d+"))
                {
                    int value;
                    if (!int.TryParse(match.Value, out value)) return false;
                    values.Add(value);
                }
            }
            return values.Count == 9 && ContainerHeaderProbe.IsOrthogonalRotationMatrix(
                values[0], values[1], values[2], values[3], values[4], values[5], values[6], values[7], values[8]);
        }

        private static int ReadValue(string text, params string[] keys)
        {
            string[] lines = text.Split(new char[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string line in lines)
            {
                foreach (string key in keys)
                {
                    if (line.StartsWith(key, StringComparison.OrdinalIgnoreCase))
                    {
                        int value;
                        if (int.TryParse(line.Substring(key.Length).Trim(), out value)) return value;
                    }
                }
            }
            return 0;
        }

        private static string BuildOriginalArchiveDestination(MediaFile file)
        {
            string batchName = new DirectoryInfo(file.GroupFolder).Name;
            string folder = Path.Combine(file.GroupFolder, batchName + "原素材");
            if (string.IsNullOrEmpty(file.RelativePath)) return Path.Combine(folder, Path.GetFileName(file.Path));
            return Path.Combine(folder, file.RelativePath);
        }

        private static string BuildDestination(MediaFile file)
        {
            // Review 标记优先于分类枚举：Unknown + Review 也必须原位保留，不能建目录或复制。
            if (file.Review || file.Category == MediaOrientation.Review) return string.Empty;
            // 防御旧会话或外部清单只带 Unknown、漏带布尔 Review 的情况。
            if (file.Category == MediaOrientation.Unknown) return string.Empty;
            // 外部清单不能把视频伪装为图片。
            if (file.IsVideo && file.Category == MediaOrientation.Image) return string.Empty;
            string categoryName;
            if (file.IsVideo)
            {
                // Unknown → 「无法识别」由映射表给出（与改造前显式分支等价）。
                categoryName = MediaOrientationText.FolderName(file.Category);
            }
            else
            {
                categoryName = Path.GetExtension(file.Path).TrimStart('.').ToLowerInvariant();
                if (string.IsNullOrEmpty(categoryName)) categoryName = "img";
            }

            // 分类目录仍位于批次内部；统一加上实际批次文件夹名。
            string batchName = new DirectoryInfo(file.GroupFolder).Name;
            string folder = Path.Combine(file.GroupFolder, batchName + categoryName);
            if (string.IsNullOrEmpty(file.RelativePath)) return Path.Combine(folder, Path.GetFileName(file.Path));
            return Path.Combine(folder, file.RelativePath);
        }

        #endregion

        #region 报告

        private static string WriteReport(string root, List<MediaFile> files)
        {
            try
            {
                string dir = Path.Combine(root, "_orientation_sort_reports");
                Directory.CreateDirectory(dir);
                // 源报告即按批次唯一命名，避免同秒后批覆盖前批的精确路径。
                string path = Path.Combine(dir,
                    "orientation_sort_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)
                    + "_" + Guid.NewGuid().ToString("N") + ".csv");
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("分组,分类,原文件,分类副本,原素材归置,宽,高,旋转,显示宽,显示高,识别来源,Review,失败原因");
                foreach (MediaFile file in files)
                {
                    sb.Append(Csv(file.Group)).Append(',')
                      // Category 改成枚举后这里显式取名字（改造前写的是小写常量字符串，
                      // 现在是枚举名 Horizontal / Vertical / Unknown / Image / Review，
                      // 语义一致，只是大小写随枚举命名）。
                      .Append(Csv(file.Category.ToString())).Append(',')
                      .Append(Csv(file.Path)).Append(',')
                      .Append(Csv(BuildDestination(file))).Append(',')
                      .Append(Csv(file.OriginalArchivePath)).Append(',')
                      .Append(file.Width).Append(',')
                      .Append(file.Height).Append(',')
                      .Append(file.Rotation).Append(',')
                      .Append(file.DisplayWidth).Append(',')
                      .Append(file.DisplayHeight).Append(',')
                      .Append(Csv(file.ProbeSource)).Append(',')
                      .Append(file.Review ? "true" : "false").Append(',')
                      .Append(Csv(file.Error)).AppendLine();
                }
                // 排他创建兜底：即使路径已存在也只报失败，绝不覆写另一批报告。
                using (var writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(true)))
                {
                    writer.Write(sb.ToString());
                }
                return path;
            }
            catch (Exception ex)
            {
                AppLog.Error(ModuleName, "写入整理报告失败。", ex);
                return string.Empty;
            }
        }

        private static string Csv(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            if (value.IndexOfAny(new char[] { ',', '"', '\n' }) < 0) return value;
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }

        private static void CountReport(SortResult result)
        {
            if (string.IsNullOrEmpty(result.ReportPath) || !File.Exists(result.ReportPath)) return;
            try
            {
                string[] lines = File.ReadAllLines(result.ReportPath, Encoding.UTF8);
                for (int i = 1; i < lines.Length; i++)
                {
                    if (lines[i].Length == 0) continue;
                    if (lines[i].IndexOf("需人工确认", StringComparison.Ordinal) >= 0) result.Review++;
                    else result.Copied++;
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn(ModuleName, "统计整理报告失败。", ex);
            }
        }

        private static string FindLatestReport(string root)
        {
            try
            {
                string dir = Path.Combine(root, "_orientation_sort_reports");
                if (!Directory.Exists(dir)) return string.Empty;
                string[] files = Directory.GetFiles(dir, "orientation_sort_*.csv");
                if (files.Length == 0) return string.Empty;
                Array.Sort(files);
                return files[files.Length - 1];
            }
            catch
            {
                return string.Empty;
            }
        }

        #endregion

        private static string GroupModeName(int groupMode)
        {
            if (groupMode == 1) return "selected";
            if (groupMode == 2) return "date";
            return "auto";
        }
    }
}
