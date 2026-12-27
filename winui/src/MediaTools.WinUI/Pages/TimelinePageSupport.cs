#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using MediaTools.Services.Resolve;
using MediaTools.Core.Settings;
using MediaTools.Modules.Resolve;

namespace MediaTools.WinUI.Pages
{
    /// <summary>时间线拆解明细列表项（变速 / 转场 / 特效 / 关键帧），零 UI 依赖便于自测。</summary>
    internal sealed record Stage4DetailItem(
        string Kind,
        string Badge,
        string TimeText,
        string Lane,
        string Title,
        string Detail,
        double JumpSeconds);

    /// <summary>只整理显示数据与启动快照；不扫描文件、不运行转换。</summary>
    internal static class TimelinePageSupport
    {
        /// <summary>
        /// 生成首次打开时间线页要扫描的草稿根目录列表：记住的目录优先，再拼默认剪映目录，按路径去重并排除同一目录或其重复写法。
        /// </summary>
        public static List<string> ResolveInitialDraftRoots(string? savedRoot, string? defaultRoot)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void AddIfExists(string? raw)
            {
                if (string.IsNullOrWhiteSpace(raw)) return;
                string full;
                try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw.Trim())); }
                catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
                { return; }
                bool exists = Directory.Exists(full)
                    || (File.Exists(full) && DraftDiscoveryService.IsDraftFileName(full));
                if (!exists) return;
                if (seen.Add(full)) result.Add(full);
            }
            AddIfExists(savedRoot);
            AddIfExists(defaultRoot);
            return result;
        }

        public static List<Stage4DetailItem> BuildDetails(Stage4Timeline timeline)
        {
            var items = new List<Stage4DetailItem>(timeline.DetailCount);
            static string FormatTime(double seconds)
            {
                if (!double.IsFinite(seconds) || seconds < 0) return "00:00.00";
                var span = TimeSpan.FromSeconds(seconds);
                return span.TotalHours >= 1
                    ? span.ToString(@"hh\:mm\:ss\.ff", CultureInfo.InvariantCulture)
                    : span.ToString(@"mm\:ss\.ff", CultureInfo.InvariantCulture);
            }

            foreach (var s in timeline.Speeds)
            {
                string title = s.IsCurve
                    ? (s.CurveName.Length > 0 ? $"曲线变速 · {s.CurveName}" : "曲线变速")
                    : s.IsReverse && Math.Abs(s.Speed - 1) <= 0.0001 ? "倒放" : $"变速 {s.Speed:0.##}x";
                items.Add(new Stage4DetailItem("speed", "变速", FormatTime(s.Start), s.Lane, title,
                    $"{s.ClipName} · {s.Summary}", s.Start));
            }
            foreach (var t in timeline.Transitions)
            {
                items.Add(new Stage4DetailItem("transition", "转场", FormatTime(t.Start), t.Lane, t.Name,
                    $"{t.ClipName} · {t.Summary}", t.Start));
            }
            foreach (var e in timeline.Effects)
            {
                items.Add(new Stage4DetailItem("effect", "特效", FormatTime(e.Start), e.Lane, e.Name,
                    $"{e.ClipName} · {e.Summary}", e.Start));
            }
            foreach (var k in timeline.Keyframes)
            {
                double jump = k.Points.Count > 0 && k.Points[0].TimelineTime is double firstTime ? firstTime : k.Start;
                items.Add(new Stage4DetailItem("keyframe", "关键帧", FormatTime(jump), k.Lane,
                    $"{k.PropertyLabel}（{k.Points.Count} 帧）", $"{k.ClipName} · {k.Summary}", jump));
            }
            items.Sort((a, b) =>
            {
                int cmp = a.JumpSeconds.CompareTo(b.JumpSeconds);
                if (cmp != 0) return cmp;
                return string.Compare(a.Lane, b.Lane, StringComparison.Ordinal);
            });
            return items;
        }

        // 旧服务把目录拼进双引号参数；用同目录的“.”避免尾反斜杠转义结束引号。
        public static string NormalizeOutputForService(string output) =>
            output.EndsWith('\\') ? output + "." : output;

        public static List<DraftEntry> Flatten(IEnumerable<ProjectEntry> projects)
        {
            var drafts = new List<DraftEntry>();
            foreach (ProjectEntry project in projects) drafts.AddRange(project.Drafts);
            return drafts;
        }

        public static ResolveOptions CreateOptions(string root, int mode, string output, bool openAfter) =>
            new ResolveOptions
            {
                DraftRoot = root,
                TimecodeMode = mode == 1 ? 1 : 0,
                OutputDirectory = output.Trim(),
                OpenOutputAfterConvert = openAfter
            };

        public static string OutputFor(DraftEntry draft, string output) =>
            string.IsNullOrWhiteSpace(output) ? draft.OutputDirectory : output.Trim();

        public static string DescribeResult(ConvertResult result, bool cancelled, string output)
        {
            if (result.Success)
                return "转换已完成，请核对新版本目录中的 XML 与报告。达芬奇导入效果需在达芬奇中检查。"
                    + (cancelled ? "\n收到较晚的取消请求，本次不自动打开目录。" : string.Empty);
            return cancelled ? "转换已取消，未发布本次结果。" : "转换失败，未发布本次结果，请处理上方原因后重试。";
        }

        public static TimeSpan RulerTime(long microseconds, int tick, int intervals)
        {
            // 末刻度必须等于精确时长：先四舍五入到毫秒再转 TimeSpan 会把不足半毫秒的尾巴截掉。
            if (tick == intervals)
                return TimeSpan.FromTicks(checked(microseconds * (TimeSpan.TicksPerMillisecond / 1000)));
            decimal position = (decimal)microseconds * tick / intervals;
            return TimeSpan.FromTicks(checked((long)Math.Round(position / 1000, MidpointRounding.AwayFromZero) * TimeSpan.TicksPerMillisecond));
        }

        /// <summary>预览标尺刻度一律带毫秒：短片、长片和超过一小时的片子都不再截成整秒。</summary>
        public static string FormatRulerTime(TimeSpan elapsed, double durationSeconds)
        {
            string format = durationSeconds >= 3600 ? @"hh\:mm\:ss\.fff" : @"mm\:ss\.fff";
            return elapsed.ToString(format, CultureInfo.InvariantCulture);
        }

        public static (string[] Rows, int Hidden) PreviewLanes(IEnumerable<Stage4Clip> clips)
        {
            var lanes = clips.Select(clip => clip.Lane).Distinct().ToArray();
            // 五行沿用原布局，额外轨道优先填空，再扩展到八行，更多的明确提示。
            var rows = new List<string> { "T1", "V2", "V1", "A1", "A2" };
            if (lanes.Any(lane => !rows.Contains(lane)))
            {
                var selected = lanes.OrderBy(lane => int.Parse(lane.AsSpan(1), CultureInfo.InvariantCulture)).Take(8);
                rows = selected.OrderBy(lane => lane[0] switch { 'T' => 0, 'V' => 1, _ => 2 })
                    .ThenBy(lane => int.Parse(lane.AsSpan(1), CultureInfo.InvariantCulture) * (lane[0] == 'V' ? -1 : 1)).ToList();
            }
            return (rows.ToArray(), Math.Max(0, lanes.Length - rows.Count));
        }

        /// <summary>按专业 NLE 顺序（T 升序 → V 降序 → A 升序）列出全部真实轨道，用于「展开全部轨道」。</summary>
        public static string[] AllLanes(IEnumerable<Stage4Clip> clips)
        {
            var lanes = clips.Select(clip => clip.Lane).Distinct().ToArray();
            if (lanes.Length == 0) return new[] { "T1", "V2", "V1", "A1", "A2" };
            return lanes
                .OrderBy(lane => lane[0] switch { 'T' => 0, 'V' => 1, _ => 2 })
                .ThenBy(lane => int.Parse(lane.AsSpan(1), CultureInfo.InvariantCulture) * (lane[0] == 'V' ? -1 : 1))
                .ToArray();
        }

        public static string DescribeFailure(string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return "转换器未返回原因，请展开诊断并保留输出目录后重试。";
            if (message.Contains("11.7") || message.Contains("11.8") || message.Contains("拒绝外部"))
                return "剪映 11.7 及以后版本可能拒绝外部解密。请用剪映另存明文草稿再转换。";
            if (message.Contains("videoeditor.dll", StringComparison.OrdinalIgnoreCase))
                return "此草稿已加密，本机缺少可用的剪映解密组件。请用剪映导出不加密的草稿后重试。";
            if (message.Contains("解密") || message.Contains("加密"))
                return "此草稿无法解密。请用剪映导出不加密的草稿后重试。";
            if (message.Contains("无法创建输出目录") || message.Contains("拒绝访问") || message.Contains("Access", StringComparison.OrdinalIgnoreCase))
                return "无法写入输出目录，请选择有写入权限的文件夹后重试。";
            string first = message.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)[0];
            if (first.Length <= 100 && !first.Contains(":\\") && !first.Contains("{\"")) return first;
            return "转换器未能完成此草稿，请展开诊断查看具体原因后重试。";
        }
    }

    /// <summary>后台投递有界数据，UI 限频取样；切页不积压调度回调。</summary>
    internal sealed class TimelineFeedback
    {
        public const int LineLimit = 80;
        private readonly object _gate = new object();
        private readonly Queue<string> _lines = new Queue<string>();
        private ConvertProgress? _pending;
        private int _totalLines;
        private string _firstProblem = string.Empty;

        public string FirstProblem { get { lock (_gate) return _firstProblem; } }
        public int RetainedLineCount { get { lock (_gate) return _lines.Count; } }

        public void ReportProgress(ConvertProgress progress)
        {
            lock (_gate)
                _pending = new ConvertProgress { Percent = progress.Percent, Message = progress.Message };
        }

        public ConvertProgress? TakeProgress()
        {
            lock (_gate)
            {
                ConvertProgress? progress = _pending;
                _pending = null;
                return progress;
            }
        }

        public void Log(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            // 成功日志后面常跟任意文件名，只识别消息前缀。零警告必须整行匹配。
            const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
            bool problem = Regex.IsMatch(line,
                @"^\s*(?:warnings?\b|errors?\b|警告|转换(?:调用)?失败|失败|异常|错误|未找到|缺失|回退|不匹配|基础 XML 已生成；片段 \d+，标记 \d+，警告 )", options)
                && !Regex.IsMatch(line, @"^\s*(?:Warnings:\s*0|基础 XML 已生成；片段 \d+，标记 \d+，警告 0。)\s*$", options);
            lock (_gate)
            {
                if (_firstProblem.Length == 0 && problem)
                    _firstProblem = Limit(line, 2048);
                _totalLines++;
                _lines.Enqueue(Limit(line, 512));
                while (_lines.Count > LineLimit) _lines.Dequeue();
            }
        }

        public string DescribeLog()
        {
            lock (_gate)
            {
                string header = _totalLines > LineLimit
                    ? $"已省略 {_totalLines - LineLimit} 条历史，仅保留最近 {LineLimit} 条；首条异常提示另行保留。\n" : string.Empty;
                if (_firstProblem.Length > 0) header += "首条异常提示：" + _firstProblem + "\n\n";
                return header + string.Join(Environment.NewLine, _lines);
            }
        }

        private static string Limit(string text, int count) => text.Length <= count
            ? text : text.Substring(0, count) + "…（该条过长，已截断）";
    }
}
