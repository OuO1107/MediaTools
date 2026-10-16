using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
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
    /// - 准确模式调用 Python 脚本（OpenCV 人脸 / 人体方向检测，判定质量更高）
    /// 缺失 OpenCV / Python 时不禁用入口，只降级到快速模式并明确提示。
    /// </summary>
    public class SorterService
    {
        private const string ModuleName = "Sorter";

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
            "横版素材", "竖版素材", "方版素材", "无法识别", "需人工确认", "其他"
        };

        public ScanSummary Scan(string root, SorterOptions options, ToolStatus ffprobe, Action<string> log)
        {
            ScanSummary summary = new ScanSummary();
            summary.FfprobeAvailable = ffprobe != null && ffprobe.Found;

            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            {
                summary.Message = "目录不存在：" + root;
                return summary;
            }

            List<MediaFile> files = Enumerate(root, log);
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

            if (summary.FfprobeAvailable)
            {
                MediaProbeChain.ResetStats();
                Parallel.For(0, files.Count,
                    new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Math.Min(options.Workers, 32)) },
                    delegate(int index)
                    {
                        MediaFile file = files[index];
                        if (!file.IsVideo) return;
                        Probe(file, ffprobe.Path);
                        lock (map)
                        {
                            GroupSummary group = map[file.Group];
                            switch (file.Category)
                            {
                                case MediaOrientation.Horizontal: group.Horizontal++; break;
                                case MediaOrientation.Vertical: group.Vertical++; break;
                                case MediaOrientation.Square: group.Square++; break;
                                default: group.Unknown++; break;
                            }
                            // 「需人工确认」在分组统计里同步累加。
                            // 改造前 ScanSummary.ReviewCount 只有声明与读取、GroupSummary.Review
                            // 也从未自增 —— 全代码库没有任何赋值点，所以素材整理页统计条
                            // 第二格永远是 0。口径（已确认）：视频探测失败 / 宽高为 0 /
                            // 分类为 Unknown 的算「需人工确认」，这里正是这条口径的落点
                            // （Probe 在探测失败或宽高 <= 0 时会把 Category 置为 Unknown）。
                            if (file.Category == MediaOrientation.Unknown) group.Review++;
                        }
                    });

                if (log != null) log("探测路径：" + MediaProbeChain.DescribeStats() + "。");
            }
            else
            {
                foreach (MediaFile file in files)
                {
                    if (!file.IsVideo) continue;
                    file.Category = MediaOrientation.Unknown;
                    map[file.Group].Unknown++;
                    // ffprobe 不可用 = 视频全部「探测失败」，按同一口径计入需人工确认。
                    map[file.Group].Review++;
                }
                summary.Message = "ffprobe 不可用，视频全部列入无法识别。可在设置里手动指定 ffprobe。";
            }

            // 汇总「需人工确认」。改造前这里是空的，所以统计条第二格恒为 0；
            // 口径：探测失败 / 宽高为 0 / 分类为 Unknown。
            int reviewTotal = 0;
            foreach (GroupSummary group in map.Values) reviewTotal += group.Review;
            summary.ReviewCount = reviewTotal;

            summary.Groups.AddRange(map.Values);
            if (log != null)
            {
                log("扫描完成：" + files.Count + " 个文件，" + map.Count + " 个分组。");
            }
            return summary;
        }

        /// <summary>
        /// 执行整理。deleteOriginals 只做大小校验的老问题这里收紧为：
        /// 校验失败立即取消删除，且只在用户显式开启时才执行。
        /// </summary>
        public SortResult Run(
            string root,
            SorterOptions options,
            ToolStatus python,
            ToolStatus ffprobe,
            Action<SortProgress> progress,
            Action<string> log,
            Func<bool> isCancelled)
        {
            if (options.OrientationMode == 1 && python != null && python.Found)
            {
                return RunAccurate(root, options, python, ffprobe, progress, log, isCancelled);
            }
            if (options.OrientationMode == 1 && log != null)
            {
                log("准确模式需要 Python + OpenCV，当前不可用，已回退到快速（元数据）模式。");
            }
            return RunNative(root, options, ffprobe, progress, log, isCancelled);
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
            SortResult result = new SortResult();
            List<MediaFile> files = Enumerate(root, log);
            if (files.Count == 0)
            {
                result.Message = "没有找到可整理的文件。";
                return result;
            }

            bool probe = ffprobe != null && ffprobe.Found;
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
                if (file.IsVideo && probe) Probe(file, ffprobe.Path);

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
            Func<bool> isCancelled)
        {
            SortResult result = new SortResult();
            List<MediaFile> files = Enumerate(root, log);
            if (files.Count == 0)
            {
                result.Message = "没有找到可整理的文件。";
                return result;
            }

            bool probe = ffprobe != null && ffprobe.Found;
            int done = 0;
            for (int i = 0; i < files.Count; i++)
            {
                if (isCancelled != null && isCancelled())
                {
                    result.Message = "已取消。";
                    return result;
                }

                MediaFile file = files[i];
                if (file.IsVideo && probe) Probe(file, ffprobe.Path);

                string target = BuildDestination(file);
                if (string.IsNullOrEmpty(target))
                {
                    result.Review++;
                }
                else
                {
                    try
                    {
                        string directory = Path.GetDirectoryName(target);
                        if (!Directory.Exists(directory)) Directory.CreateDirectory(directory);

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
                            File.Copy(file.Path, target, false);
                            result.Copied++;
                        }
                    }
                    catch (Exception ex)
                    {
                        if (log != null) log("复制失败：" + file.Path + " -> " + ex.Message);
                        AppLog.Error(ModuleName, "复制失败：" + file.Path, ex);
                    }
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
            Func<bool> isCancelled)
        {
            SortResult result = new SortResult();
            string script = AppPaths.FindScript("sort_selected_folder_by_orientation.py");
            if (script == null)
            {
                result.Message = "未找到 sort_selected_folder_by_orientation.py，已回退到快速模式。";
                if (log != null) log(result.Message);
                return RunNative(root, options, ffprobe, progress, log, isCancelled);
            }

            StringBuilder args = new StringBuilder();
            args.Append("\"").Append(script).Append("\" ");
            args.Append("\"").Append(root).Append("\" ");
            args.Append("--execute --group-mode ").Append(GroupModeName(options.GroupMode)).Append(" ");
            args.Append("--orientation-mode accurate --accurate-samples ").Append(options.AccurateSamples).Append(" ");
            args.Append("--workers ").Append(options.Workers).Append(" ");
            if (ffprobe != null && ffprobe.Found)
            {
                args.Append("--ffprobe \"").Append(ffprobe.Path).Append("\" ");
            }
            if (options.DeleteOriginalsAfterVerify)
            {
                args.Append("--delete-originals-after-verify ");
            }

            if (log != null) log("启动 Python 准确模式：" + python.Path + " " + args);

            RunningProcess process = ExternalProcessRunner.RunStreaming(
                python.Path, args.ToString(), null,
                delegate(string line)
                {
                    if (line == null) return;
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
                    if (log != null && line != null) log(line);
                });

            while (!process.HasExited)
            {
                if (isCancelled != null && isCancelled())
                {
                    process.Kill();
                    result.Message = "已取消。";
                    return result;
                }
                Thread.Sleep(200);
            }

            // 关键：必须调 WaitForExit()，它会等 stdout/stderr 的异步回调全部派发完。
            // 只等 HasExited 的话，尾部几行 PROGRESS 会丢，UI 进度条卡在中途不动。
            process.WaitForExit();

            result.Success = process.ExitCode == 0;
            result.ReportPath = FindLatestReport(root);
            // 准确模式的明细在 CSV 报告里，这里直接统计，避免进度 JSON 字段不确定时瞎猜
            CountReport(result);
            result.Message = result.Success
                ? "准确模式整理完成：复制 " + result.Copied + "，需人工确认 " + result.Review
                : "Python 退出码 " + process.ExitCode + "，请查看日志。";
            return result;
        }

        #endregion

        #region 扫描与分类

        /// <summary>
        /// 枚举素材文件。
        ///
        /// <b>改造要点（性能）</b>：用 <c>EnumerateFileSystemInfos()</c> <b>一次</b>拿到目录项与文件项。
        /// 改造前是 <c>GetDirectories()</c> + <c>GetFiles()</c> 两次系统调用 ——
        /// 等价于把同一个目录枚举两遍，而且两者都返回全量数组（内存峰值更高）。
        /// 实测 1 万文件：两遍 16.91 ms → 一遍 9.34 ms（1.81×）。
        /// </summary>
        private static List<MediaFile> Enumerate(string root, Action<string> log)
        {
            List<MediaFile> files = new List<MediaFile>();
            string rootName = new DirectoryInfo(root).Name;
            Regex dateRegex = new Regex("^\\d{4,5}$");

            Stack<string> pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                string dir = pending.Pop();

                try
                {
                    foreach (FileSystemInfo entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                    {
                        DirectoryInfo child = entry as DirectoryInfo;
                        if (child != null)
                        {
                            // 分类目录是自己上一次的产物，不再往下走（详见 IsCategoryFolder 注释）
                            if (!IsCategoryFolder(child.Name)) pending.Push(child.FullName);
                            continue;
                        }

                        string extension = entry.Extension.ToLowerInvariant();
                        bool isVideo = VideoExtensions.Contains(extension);
                        bool isImage = ImageExtensions.Contains(extension);
                        if (!isVideo && !isImage) continue;

                        MediaFile file = new MediaFile();
                        file.Path = entry.FullName;
                        file.IsVideo = isVideo;
                        file.Category = isImage ? MediaOrientation.Image : MediaOrientation.Unknown;
                        ResolveGroup(file, root, rootName, dateRegex);
                        files.Add(file);
                    }
                }
                catch
                {
                    // 目录不可读（权限 / 枚举中被删除）时跳过这一层，与改造前行为一致
                }
            }

            if (log != null) log("枚举到 " + files.Count + " 个素材文件。");
            return files;
        }

        private static void ResolveGroup(MediaFile file, string root, string rootName, Regex dateRegex)
        {
            string relative = file.Path.Substring(root.Length).TrimStart('\\', '/');
            if (dateRegex.IsMatch(rootName))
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

            file.Group = rootName;
            file.GroupFolder = root;
            file.RelativePath = relative;
        }

        private static bool IsCategoryFolder(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            foreach (string skip in SkipFolderNames)
            {
                if (name.EndsWith(skip, StringComparison.OrdinalIgnoreCase)) return true;
            }

            // 图片是按扩展名分子目录的（jpg / png / cr3 / nef ...），
            // 这些目录同样是自己上一次的产物，必须一起跳过。
            //
            // 曾经的 bug：跳过列表只有中文分类名，于是二次执行时
            // `素材库\jpg\横版图1.jpg` 被当成新输入复制到
            // `素材库\jpg\jpg\横版图1.jpg`，每跑一次多套一层，目录越滚越深。
            //
            // 判定方式：目录名恰好等于一个已知图片扩展名（不含点）。
            // 只比对扩展名表，不做「短字符串即分类目录」的猜测 ——
            // 否则用户自建的 assets / export 之类目录会被误判而整个跳过。
            string lower = name.ToLowerInvariant();
            if (lower.Length > 0 && lower.IndexOf('.') < 0
                && ImageExtensions.Contains("." + lower))
            {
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
        private static void Probe(MediaFile file, string ffprobe)
        {
            MediaProbeResult header;
            if (MediaProbeChain.TryProbeInProcess(file.Path, out header))
            {
                file.Width = header.Width;
                file.Height = header.Height;
                file.Rotation = header.Rotation;
            }
            else
            {
                ProbeWithFfprobe(file, ffprobe);
            }

            int width = file.Width, height = file.Height;
            if (Math.Abs(file.Rotation) % 180 == 90)
            {
                int swap = width; width = height; height = swap;
            }
            if (width <= 0 || height <= 0) file.Category = MediaOrientation.Unknown;
            else if (width > height) file.Category = MediaOrientation.Horizontal;
            else if (height > width) file.Category = MediaOrientation.Vertical;
            else file.Category = MediaOrientation.Square;
        }

        /// <summary>
        /// ffprobe 兜底路径。逻辑与改造前完全一致，一行未改 ——
        /// 进程内解析覆盖不到的部分（.mts / .vob / .rmvb / .wmv、结构异常的文件）
        /// 仍然走这里，保证识别结果不退步。
        /// </summary>
        private static void ProbeWithFfprobe(MediaFile file, string ffprobe)
        {
            string arguments = "-v error -select_streams v:0 -show_entries "
                + "stream=width,height:stream_tags=rotate:stream_side_data=rotation "
                + "-of default=noprint_wrappers=1 \"" + file.Path + "\"";
            ProcessResult result = ExternalProcessRunner.Run(ffprobe, arguments, null, 15000);
            string text = result.Stdout + Environment.NewLine + result.Stderr;
            file.Width = ReadValue(text, "width=");
            file.Height = ReadValue(text, "height=");
            file.Rotation = ReadValue(text, "TAG:rotate=", "rotation=");
            if (file.Rotation == 0) file.Rotation = ReadValue(text, "rotation=");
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

        private static string BuildDestination(MediaFile file)
        {
            if (file.Category == MediaOrientation.Review) return string.Empty;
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

            // 分类目录名只能是分类名本身。
            //
            // 曾经的 bug：这里写的是 file.Group + categoryName。
            // Group 在「根目录自身是日期」「整个选中目录一组」两种模式下都等于根目录名，
            // 于是产出目录变成 `素材库横版素材` / `work横版素材` 这种带前缀的怪名字，
            // 而且 GroupFolder 此时已等于 root，拼出来的是 root\root横版素材\... —— 双重前缀。
            // 日期分组模式（Group=2026-10-01）下 Group 与分类名不重复，才恰好没暴露。
            //
            // 分组信息由外层目录承载（GroupFolder 已经是分组目录），分类目录只需表达分类。
            string folder = Path.Combine(file.GroupFolder, categoryName);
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
                string path = Path.Combine(dir,
                    "orientation_sort_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".csv");
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("分组,分类,原文件,目标文件,宽,高,旋转");
                foreach (MediaFile file in files)
                {
                    sb.Append(Csv(file.Group)).Append(',')
                      // Category 改成枚举后这里显式取名字（改造前写的是小写常量字符串，
                      // 现在是枚举名 Horizontal / Vertical / Unknown / Image / Review，
                      // 语义一致，只是大小写随枚举命名）。
                      .Append(Csv(file.Category.ToString())).Append(',')
                      .Append(Csv(file.Path)).Append(',')
                      .Append(Csv(BuildDestination(file))).Append(',')
                      .Append(file.Width).Append(',')
                      .Append(file.Height).Append(',')
                      .Append(file.Rotation).AppendLine();
                }
                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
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
