#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using MediaTools.Core.Settings;
using MediaTools.Modules.Sorter;

namespace MediaTools.WinUI.Pages
{
    /// <summary>只翻译服务数据，不探测、分类或搬运文件；与页面共用同一份可自测代码。</summary>
    internal static class SorterPageSupport
    {
        public static string DescribeOptions(SorterOptions options)
        {
            string mode = options.OrientationMode == 1 ? "准确" : "快速";
            string group = options.GroupMode switch
            {
                1 => "整个选中目录一组",
                2 => "按日期分组",
                _ => "自动识别日期文件夹"
            };
            return $"模式：{mode}　·　分组：{group}\n"
                + $"并发：{options.Workers}　·　抽帧：{options.AccurateSamples} 帧（仅准确模式）　·　核验后删除原件："
                + (options.DeleteOriginalsAfterVerify ? "开启" : "关闭");
        }

        // 最近目录/清单是索引，不影响识别；其它页面选项变化均废弃事前扫描。
        public static string CreateScanSignature(string root, SorterOptions options, bool openOutput, ToolOptions? tools = null) =>
            string.Join("\n", root.TrimEnd('\\', '/'),
                options.OrientationMode, options.GroupMode, options.Workers, options.AccurateSamples,
                options.DeleteOriginalsAfterVerify, openOutput, tools?.PythonPath, tools?.FfprobePath, tools?.FfmpegPath);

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
                    int category = CategoryIndex(file);
                    counts[category]++;
                    sizes[category] += Math.Max(0, file.SourceLength);
                    sizeUnknown |= !file.SourceStateKnown;
                }
                string Describe(int index) => counts[index].ToString("N0") + " 个 · " + FormatBytes(sizes[index]);
                groups.Add(new SorterScanGroup(group.Name,
                    "横版  " + Describe(0), "竖版  " + Describe(1), "方版  " + Describe(2), "图片  " + Describe(3),
                    (counts[4] > 0 ? "无法识别／需人工确认  " + Describe(4) : string.Empty)
                    + (sizeUnknown ? "\n部分文件体量未能确认。" : string.Empty)));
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

        private static int CategoryIndex(MediaFile file) => file.Review || file.Category == MediaOrientation.Review
            ? 4 : !file.IsVideo ? 3 : file.Category switch
            {
                MediaOrientation.Horizontal => 0,
                MediaOrientation.Vertical => 1,
                MediaOrientation.Square => 2,
                _ => 4
            };

        public static SorterViewState ResolveResultState(SortResult result, bool cancellationRequested) => result.Success
            ? SorterViewState.Completed : cancellationRequested ? SorterViewState.Stopped : SorterViewState.Failed;

        public static int[] GetCategoryCounts(IEnumerable<MediaFile> files)
        {
            // 前四项仅用于识别分布；第五项在比例带外单独说明，绝不冒充复制成功数。
            var counts = new int[5];
            foreach (MediaFile file in files)
            {
                int index = CategoryIndex(file);
                counts[index]++;
            }
            return counts;
        }

        public static string DescribeCategories(IEnumerable<MediaFile> files)
        {
            int horizontal = 0, vertical = 0, square = 0, image = 0, unknown = 0, review = 0;
            foreach (MediaFile file in files)
            {
                if (!file.IsVideo) { image++; continue; }
                switch (file.Category)
                {
                    case MediaOrientation.Horizontal: horizontal++; break;
                    case MediaOrientation.Vertical: vertical++; break;
                    case MediaOrientation.Square: square++; break;
                    case MediaOrientation.Review: review++; break;
                    default: unknown++; break;
                }
            }
            return $"识别统计：横版 {horizontal}　·　竖版 {vertical}　·　方版 {square}　·　图片 {image}\n"
                + $"无法识别 {unknown}　·　待确认分类 {review}（识别数，不代表成功搬运数）";
        }

        public static string DescribeResult(SortResult result)
        {
            // 准确模式中断且没收到 RESULT 时，默认零不是实际已执行数量。
            if (!result.Success)
                return result.Message + "\n整理未完成，最终复制/跳过/人工确认计数未知；请保留清单核对已执行项。";
            string warning = ReportWarning(result);
            return $"复制 {result.Copied}　·　跳过 {result.Skipped}　·　需人工确认 {result.Review}"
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
            => $"识别 {counts.Sum()} 项 · 已写入副本 {copied} 项 · 待确认 {counts[4]} 项"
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

        public void Start(string directory)
        {
            lock (_gate)
            {
                try
                {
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
        string SquareText, string ImageText, string AttentionText);

    internal enum SorterViewState { Waiting, Scanning, Running, Completed, Failed, Stopped, Undoing, Undone }

    internal sealed record SorterProgressView(int Percent, string Message, bool IsIndeterminate);

    /// <summary>后台只投递数据；UI 定时取最新阶段进度，避免逐文件回调淹没调度队列。</summary>
    internal sealed class SorterFeedback
    {
        public const int LineLimit = 80;
        private readonly object _gate = new object();
        private readonly Queue<string> _lines = new Queue<string>();
        private SorterProgressView? _pending;
        private readonly bool _accurate;
        private readonly bool _deleteOriginals;
        private bool _executing;
        private int _percent;
        private int _stage;
        private int _totalLines;
        private string _firstProblem = string.Empty;
        private static readonly Regex Counter = new Regex(@"(\d+)\s*/\s*(\d+)", RegexOptions.CultureInvariant);

        private int[]? _counts;

        /// <summary>最近一条携带五项计数的进度快照；UI 线程定时取用，避免跨线程刷界面。</summary>
        public int[]? LatestCounts { get { lock (_gate) return _counts; } }

        public SorterFeedback(bool accurate = false, bool deleteOriginals = false)
        {
            _accurate = accurate;
            _deleteOriginals = deleteOriginals;
        }

        public int RetainedLineCount { get { lock (_gate) return _lines.Count; } }
        public string FirstProblem { get { lock (_gate) return _firstProblem; } }

        public void ReportProgress(SortProgress value)
        {
            lock (_gate)
            {
                // 五项实时计数单独留存：页面按 120ms 节拍取用，不跟着消息文本走。
                if (value.Counts is { Length: >= 5 } counts) _counts = (int[])counts.Clone();
                string message = value.Message ?? string.Empty;
                if (message.StartsWith("识别 ", StringComparison.Ordinal))
                    SetProgress(1, 0, _accurate ? 5 : 40, message,
                        _accurate ? "准备内容识别（预检）：" : "识别：");
                else if (message.StartsWith("识别方向 ", StringComparison.Ordinal) && !_executing)
                    SetProgress(2, _accurate ? 5 : 0, 40, message, "内容识别：");
                else if (message.StartsWith("处理 ", StringComparison.Ordinal))
                    SetProgress(3, 40, 95, message, "搬运与核验：");
                else if (message.StartsWith("复制分类 ", StringComparison.Ordinal))
                {
                    _executing = true;
                    SetProgress(3, 40, 75, message, "搬运：");
                }
                else if (message.StartsWith("校验副本 ", StringComparison.Ordinal))
                    SetProgress(4, 75, _deleteOriginals ? 85 : 90, message, "核验：");
                else if (message.StartsWith("删除原位置素材 ", StringComparison.Ordinal))
                {
                    SetProgress(5, 85, 94, message, "核验后清理：");
                }
                else if (message.StartsWith("写入整理报告", StringComparison.Ordinal))
                    SetBoundary(7, 99, "报告已写入，正在完成清单收尾…");
                else if (_executing && (message.StartsWith("扫描", StringComparison.Ordinal)
                    || message.StartsWith("识别方向", StringComparison.Ordinal)))
                    SetBoundary(3, 40, "正在准备搬运…");
                else if (message.StartsWith("枚举", StringComparison.Ordinal)
                    || message.StartsWith("扫描", StringComparison.Ordinal))
                    SetBoundary(0, 0, message);
                else
                    // 不认识的上游消息没有可信全程分母：显示真实文字与不定条，不猜百分比。
                    _pending = new SorterProgressView(_percent, message, true);
            }
        }

        private void SetProgress(int stage, int start, int end, string message, string label)
        {
            if (stage < _stage) return; // 并发识别的迟到回调不能把搬运阶段拉回去。
            Match counter = Counter.Match(message);
            int current = 0, total = 0;
            bool known = counter.Success && int.TryParse(counter.Groups[1].Value, out current)
                && int.TryParse(counter.Groups[2].Value, out total) && total > 0 && current <= total;
            int candidate = start;
            if (known) candidate += (int)((end - start) * (double)current / total);
            // 回调中的100只属于某个阶段；清单收尾未返回前上限99。
            int next = Math.Clamp(Math.Max(_percent, candidate), 0, 99);
            if (stage == _stage && known && candidate < _percent) return;
            _stage = stage;
            _percent = next;
            _pending = new SorterProgressView(next, label + message, !known);
        }

        private void SetBoundary(int stage, int percent, string message)
        {
            if (stage < _stage) return;
            _stage = stage;
            _percent = Math.Max(_percent, percent);
            _pending = new SorterProgressView(_percent, message, true);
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
                if (line.StartsWith("识别阶段耗时：", StringComparison.Ordinal))
                    SetBoundary(3, 40, "识别已结束，正在准备搬运与核验…");
                else if (line.StartsWith("启动 Python 准确模式：", StringComparison.Ordinal))
                {
                    _executing = true;
                    SetBoundary(3, 40, "正在准备搬运与核验…");
                }
                else if (line.StartsWith("搬运阶段耗时：", StringComparison.Ordinal))
                    SetBoundary(7, 95, "搬运与核验已结束，正在保存报告与清单…");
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
