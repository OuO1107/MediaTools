#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using MediaTools.Core.Settings;
using MediaTools.Modules.Sorter;

namespace MediaTools.WinUI.Pages
{
    /// <summary>只翻译服务数据，不探测、分类或搬运文件；与页面共用同一份可自测代码。</summary>
    internal static class SorterPageSupport
    {
        public static string DescribeOptions(SorterOptions options)
        {
            string group = options.GroupMode switch
            {
                1 => "整个选中目录一组",
                2 => "按日期分组",
                _ => "自动识别日期文件夹"
            };
            if (options.SortByOrientation) return options.OrientationMode == 1
                ? $"按方向分类（准确） · 分组：{group}\n按 SHA-256 校验后归档原件，待确认项留在原地。"
                : $"按方向分类（快速） · 分组：{group}\n同卷直接移动。撤销只恢复位置，不校验文件内容。";
            return $"按后缀分类　·　分组：{group}\n同卷移动，跨卷复制后删除源文件；同名保留原件。";
        }

        public static string DescribeAdvancedOptions(SorterOptions options) =>
            $"方向识别并发数：{Math.Clamp(options.Workers, 1, 32)}；ONNX 按实际置信度自动核验最多三帧。";

        // 最近目录/清单是索引，不影响识别；其它页面选项变化均废弃事前扫描。
        public static string CreateScanSignature(string root, SorterOptions options, bool openOutput, ToolOptions? tools = null) =>
            string.Join("\n", root.TrimEnd('\\', '/'),
                options.OrientationMode, options.GroupMode, options.Workers,
                options.SortByOrientation, options.DeleteOriginalsAfterVerify,
                options.EnableDirectMl, options.OnnxModelPath,
                openOutput, tools?.FfprobePath, tools?.FfmpegPath);

        public static IReadOnlyList<SorterScanGroup> BuildScanGroups(ScanSummary summary)
        {
            var groups = new List<SorterScanGroup>();
            var byGroup = summary.Files.ToLookup(file => file.Group);
            foreach (GroupSummary group in summary.Groups)
            {
                var files = byGroup[group.Name];
                var counts = new int[5];
                var sizes = new long[5];
                bool sizeUnknown = false;
                foreach (MediaFile file in files)
                {
                    int category = file.CategorySlot;
                    counts[category]++;
                    sizes[category] += Math.Max(0, file.SourceLength);
                    sizeUnknown |= !file.SourceStateKnown;
                }
                string Describe(int index) => counts[index].ToString("N0") + " 个 · " + FormatBytes(sizes[index]);
                if (group.Status == "按方向整理")
                {
                    string horizontal = "横版素材  " + Describe(0), vertical = "竖版素材  " + Describe(1);
                    string square = "方版素材  " + Describe(2), image = "图片  " + Describe(3), attention = "待确认  " + Describe(4);
                    groups.Add(new SorterScanGroup(group.Name, horizontal, vertical, square, image, string.Empty,
                        string.Join("  ·  ", horizontal, vertical, square, image, attention)));
                    continue;
                }
                string video = $"视频  {files.Count(file => file.IsVideo):N0} 个 · {FormatBytes(files.Where(file => file.IsVideo).Sum(file => file.SourceLength))}";
                string images = "图片  " + Describe(3);
                string warning = (files.Any(file => file.Error.Length > 0) ? "部分文件无法读取，请核对。" : string.Empty)
                    + (sizeUnknown ? "\n部分文件体量未能确认。" : string.Empty);
                groups.Add(new SorterScanGroup(group.Name,
                    video, string.Empty, string.Empty, images, warning,
                    video + "  ·  " + images));
            }
            return groups;
        }

        public static string FormatBytes(long value)
        {
            string[] units = { "B", "KiB", "MiB", "GiB", "TiB" };
            double size = value;
            int unit = 0;
            while (size >= 1024 && unit < units.Length - 1) { size /= 1024; unit++; }
            return size.ToString(unit == 0 ? "N0" : "0.##", CultureInfo.CurrentCulture) + " " + units[unit];
        }

        public static SorterViewState ResolveResultState(SortResult result, bool cancellationRequested) => result.Success
            ? SorterViewState.Completed : result.Cancelled || cancellationRequested ? SorterViewState.Stopped : SorterViewState.Failed;

        public static int[] GetCategoryCounts(IEnumerable<MediaFile> files)
        {
            // 前四项仅用于识别分布；第五项在比例带外单独说明，绝不冒充复制成功数。
            var counts = new int[5];
            foreach (MediaFile file in files) counts[file.CategorySlot]++;
            return counts;
        }

        public static MediaOrientation VisualCategory(MediaFile file) => file.CategorySlot switch
        {
            0 => MediaOrientation.Horizontal, 1 => MediaOrientation.Vertical, 2 => MediaOrientation.Square,
            3 => MediaOrientation.Image, _ => MediaOrientation.Review
        };

        public static string DescribeResult(SortResult result)
        {
            // 准确模式中断且没收到 RESULT 时，默认零不是实际已执行数量。
            if (!result.Success)
            {
                if (result.Copied == 0 && result.Skipped == 0 && result.Review == 0
                    && result.Message.Contains("已取消", StringComparison.Ordinal))
                    return result.Message + "\n执行计数未知；请保留清单并逐项核对后重试。";
                return result.Message + $"\n已整理 {result.Copied} 项；请保留结果记录，处理失败项后重试。";
            }
            string warning = ReportWarning(result);
            return $"已整理 {result.Copied}　·　跳过 {result.Skipped}　·　需人工确认 {result.Review}"
                + (warning.Length > 0 ? "\n" + warning : string.Empty);
        }

        public static string ReportWarning(SortResult result) => result.Success && string.IsNullOrWhiteSpace(result.ReportPath)
            ? "报告未生成：服务未返回报告路径，也未返回该失败的具体原因。请检查输出目录权限，并保留清单核对。"
            : string.Empty;

        public static string DescribeFileProblems(IEnumerable<MediaFile> files)
        {
            int count = 0;
            var examples = new List<string>();
            foreach (MediaFile file in files)
            {
                if (string.IsNullOrWhiteSpace(file.Error)) continue;
                count++;
                if (examples.Count < 3) examples.Add(file.Path + "：" + file.Error);
            }
            if (count == 0) return string.Empty;
            return $"需核对的文件提示 {count} 项：\n" + string.Join(Environment.NewLine, examples)
                + (count > examples.Count ? "\n其余提示请核对服务报告/清单；不是所有文件均已成功处理。" : string.Empty);
        }

        public static string DescribeUndo(bool success, int restored, string message) =>
            $"恢复原件 {restored}　·　" + (success ? "失败批次 0" : "失败/停止批次 1；逐文件失败数未提供")
            + "\n" + message;

        /// <summary>取第一行（失败原因要贴在最显眼处，不能埋进长汇总串里）。</summary>
        public static string FirstLine(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            string trimmed = text!.Trim();
            int line = trimmed.IndexOfAny(new[] { '\r', '\n' });
            return line >= 0 ? trimmed[..line] : trimmed;
        }

        /// <summary>
        /// 失败/停止时的首要原因。优先用服务给出的第一条明确说明（例如“未找到 AI 方向模型 …”），
        /// 其次才用页面日志里的首条异常提示；都没有就明说没有原因，绝不含糊成“请核对日志”。
        /// </summary>
        public static string DescribeFailureReason(SortResult result, string firstProblem)
        {
            string message = FirstLine(result.Message);
            if (message.Length > 0) return message;
            if (!string.IsNullOrWhiteSpace(firstProblem)) return FirstLine(firstProblem);
            return "服务未返回具体原因；请保留清单和原件，核对后重试。";
        }

        /// <summary>
        /// 运行中的实时计数文案。五项与已写入副本分开说，避免“识别数”被当成“复制成功数”。
        /// </summary>
        public static string DescribeLiveCounts(IReadOnlyList<int> counts, int copied, bool running)
            => $"本批 {counts.Sum()} 项 · 已整理 {copied} 项 · 需处理 {counts[4]} 项"
                + (running ? "（进行中，数字持续刷新）" : string.Empty);
    }

    /// <summary>跑后留存原版逐文件报告；运行日志另存完整 CSV，与页面反馈共用回调。</summary>
    internal sealed class SorterRunReport : IDisposable
    {
        private readonly object _gate = new object();
        private StreamWriter? _writer;
        public string LogPath { get; private set; } = string.Empty;
        public string FileReportPath { get; private set; } = string.Empty;
        public string Error { get; private set; } = string.Empty;
        public bool LogIncomplete { get; private set; }

        private static void CheckReportPath(string path)
        {
            if (MediaTools.Core.AppPaths.IsTestIsolationEnabled && !MediaTools.Core.AppPaths.IsPathWithinTestRoot(path))
                throw new IOException("隔离报告和运行日志仅允许使用 TestRoot 内的无链接路径。");
        }

        public void Start(string directory)
        {
            lock (_gate)
            {
                try
                {
                    CheckReportPath(directory);
                    Directory.CreateDirectory(directory);
                    string path = Path.Combine(directory, "sorter_run_" + UniqueStamp() + ".csv");
                    _writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(true));
                    _writer.WriteLine("时间,运行日志");
                    _writer.Flush();
                    LogPath = path;
                }
                catch (Exception error)
                {
                    LogIncomplete = true;
                    CloseWriter();
                    RecordError("运行日志 CSV 未能创建：" + error.Message);
                }
            }
        }

        public void RecordError(string error)
        {
            lock (_gate) Error += (Error.Length > 0 ? "\n" : string.Empty) + error;
        }

        public void Log(string line)
        {
            lock (_gate)
            {
                if (_writer is null) return;
                try
                {
                    _writer.WriteLine(Csv(DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture)) + "," + Csv(line));
                    _writer.Flush();
                }
                catch (Exception error)
                {
                    LogIncomplete = true;
                    RecordError("运行日志 CSV 写入失败：" + error.Message);
                    CloseWriter();
                }
            }
        }

        public void PreserveFileReport(string source, string directory)
        {
            if (string.IsNullOrWhiteSpace(source)) return;
            try
            {
                CheckReportPath(source);
                CheckReportPath(directory);
                Directory.CreateDirectory(directory);
                // 服务源名已带唯一批次标识；完整保留，再加留存标识以支持同一批重复留存。
                string destination = Path.Combine(directory, Path.GetFileNameWithoutExtension(source) + "_" + UniqueStamp() + ".csv");
                File.Copy(source, destination, overwrite: false);
                FileReportPath = destination;
            }
            catch (Exception error) { RecordError("逐文件 CSV 留存失败（源报告：" + source + "）：" + error.Message); }
        }

        private static string UniqueStamp() => DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture)
            + "_" + Guid.NewGuid().ToString("N");
        private static string Csv(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";

        private void CloseWriter()
        {
            StreamWriter? writer = _writer;
            _writer = null;
            try { writer?.Dispose(); }
            catch (Exception error) { LogIncomplete = true; RecordError("运行日志 CSV 关闭失败：" + error.Message); }
        }

        public void Dispose() { lock (_gate) CloseWriter(); }
    }

    internal sealed record SorterScanGroup(string Name, string HorizontalText, string VerticalText,
        string SquareText, string ImageText, string AttentionText, string SummaryText);

    internal enum SorterViewState { Waiting, Scanning, Running, Completed, Failed, Stopped, Undoing, Undone }

    internal sealed record SorterProgressView(int Percent, string Message, bool IsIndeterminate, int[]? Counts, int Copied);

    /// <summary>后台只投递数据；UI 定时取最新阶段进度，避免逐文件回调淹没调度队列。</summary>
    internal sealed class SorterFeedback
    {
        public const int LineLimit = 80;
        private readonly object _gate = new object();
        private readonly Queue<string> _lines = new Queue<string>();
        private SorterProgressView? _pending;
        private int _percent;
        private int _totalLines;
        private string _firstProblem = string.Empty;

        private int[]? _counts;
        private int _copied;

        /// <summary>最近一条携带五项计数的进度快照；UI 线程定时取用，避免跨线程刷界面。</summary>
        public int[]? LatestCounts { get { lock (_gate) return _counts; } }

        public int RetainedLineCount { get { lock (_gate) return _lines.Count; } }
        public string FirstProblem { get { lock (_gate) return _firstProblem; } }

        public SorterProgressView ReportProgress(SortProgress value)
        {
            lock (_gate)
            {
                // 一次回调内冻结分类数和已整理数；纯消息沿用上次完整快照。
                if (value.Counts is { Length: >= 5 } counts)
                {
                    _counts = (int[])counts.Clone();
                    _copied = value.Copied;
                }
                string message = value.Message ?? string.Empty;
                if (value.IsBatchProgress)
                {
                    _percent = Math.Clamp(value.Percent, _percent, 99);
                    _pending = new SorterProgressView(_percent, message, false, _counts, _copied);
                }
                else
                    // 进度源未提供整批比例时显示不定条，不从消息文本推算百分比。
                    _pending = new SorterProgressView(_percent, message, true, _counts, _copied);
                return _pending!;
            }
        }

        public SorterProgressView? PeekProgress() { lock (_gate) return _pending; }

        public SorterProgressView? TakeProgress()
        {
            lock (_gate)
            {
                SorterProgressView? value = _pending;
                _pending = null;
                return value;
            }
        }

        public void Log(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            lock (_gate)
            {
                if (_firstProblem.Length == 0 && (line.Contains("失败") || line.Contains("异常")
                    || line.Contains("不可用") || line.Contains("回退") || line.Contains("拒绝")
                    || line.Contains("未能") || line.Contains("内容不同")))
                    _firstProblem = Limit(line, 2048);
                _totalLines++;
                _lines.Enqueue(Limit(line, 256));
                while (_lines.Count > LineLimit) _lines.Dequeue();
            }
        }

        public string DescribeLog()
        {
            lock (_gate)
            {
                string header = _totalLines > LineLimit
                    ? $"已省略 {_totalLines - LineLimit} 条普通历史，仅保留最近 {LineLimit} 条；首条异常提示另行保留。\n" : string.Empty;
                if (_firstProblem.Length > 0) header += "首条异常提示：" + _firstProblem + "\n\n";
                return header + string.Join(Environment.NewLine, _lines);
            }
        }

        private static string Limit(string text, int count) => text.Length <= count
            ? text : text.Substring(0, count) + "…（该条过长，已截断）";
    }
}
