#nullable enable

using System;
using System.Collections.Generic;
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

        public static SorterViewState ResolveResultState(SortResult result, bool cancellationRequested) => result.Success
            ? SorterViewState.Completed : cancellationRequested ? SorterViewState.Stopped : SorterViewState.Failed;

        public static int[] GetCategoryCounts(IEnumerable<MediaFile> files)
        {
            // 前四项仅用于识别分布；第五项在比例带外单独说明，绝不冒充复制成功数。
            var counts = new int[5];
            foreach (MediaFile file in files)
            {
                int index = file.Review || file.Category == MediaOrientation.Review ? 4 : !file.IsVideo ? 3 : file.Category switch
                {
                    MediaOrientation.Horizontal => 0,
                    MediaOrientation.Vertical => 1,
                    MediaOrientation.Square => 2,
                    _ => 4
                };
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
    }

    internal enum SorterViewState { Waiting, Running, Completed, Failed, Stopped, Undoing, Undone }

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
