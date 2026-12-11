#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using MediaTools.Core.Platform;
using MediaTools.Core.Settings;
using MediaTools.Modules.Resolve;

namespace MediaTools.WinUI.Pages
{
    /// <summary>只整理显示数据与启动快照；不扫描文件、不运行转换。</summary>
    internal static class TimelinePageSupport
    {
        public const string PythonLocationHint = "请在设置的外部工具组检查 Python 路径，需要可运行的 Python 3.10+；不会下载或安装依赖。";

        public static ToolStatus ProbePython(ToolOptions tools, Func<bool>? isCancelled = null)
        {
            if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
            string configured = tools.PythonPath?.Trim() ?? string.Empty;
            ToolStatus python = configured.Length > 0
                ? new ToolStatus { Path = configured, Found = File.Exists(configured) }
                : ToolLocator.LocatePython(tools, probeVersion: false);
            if (!python.Found)
            {
                python.Impact = (configured.Length > 0 ? "设置中的 Python 路径不存在。" : "未找到 Python。") + PythonLocationHint;
                return python;
            }
            // 实际启动而非只看文件存在／缓存的 --version；可识别应用商店占位符和坏解释器。
            ProcessResult probe = ExternalProcessRunner.Run(python.Path,
                "-c \"import sys; print('Python ' + '.'.join(map(str, sys.version_info[:3]))); sys.exit(0 if sys.version_info >= (3, 10) else 3)\"",
                null, 3000, isCancelled);
            if (probe.Cancelled) throw new OperationCanceledException();
            return EvaluatePython(python, probe);
        }

        public static ToolStatus EvaluatePython(ToolStatus candidate, ProcessResult probe)
        {
            string versionText = probe.Stdout.Trim();
            Match version = Regex.Match(versionText, @"^Python (\d+)\.(\d+)\.\d+$", RegexOptions.CultureInvariant);
            bool recent = version.Success && int.TryParse(version.Groups[1].Value, out int major)
                && int.TryParse(version.Groups[2].Value, out int minor) && (major > 3 || major == 3 && minor >= 10);
            bool ready = candidate.Found && probe.Failure == ProcessFailureReason.None
                && probe.ExitCode == 0 && !probe.TimedOut && !probe.Cancelled && recent;
            string reason = probe.TimedOut ? "Python 检查超时。"
                : probe.Failure == ProcessFailureReason.LaunchFailed ? "Python 无法启动：" + probe.LaunchError + "。"
                : version.Success && !recent ? "Python 版本过低，需要 3.10+。"
                : "Python 未能通过运行检查。";
            return new ToolStatus
            {
                Path = candidate.Path, Found = ready, Version = versionText,
                Impact = ready ? string.Empty : reason + PythonLocationHint
            };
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
                return "转换已完成，请核对输出目录中的 XML 与报告。"
                    + (cancelled ? "\n收到较晚的取消请求，本次不自动打开目录。" : string.Empty)
                    + "\n服务未提供本次产物数量；达芬奇导入效果需在达芬奇中检查。";
            return cancelled ? "转换已取消，部分输出可能保留；检查输出目录后再重试。"
                : "本次转换未完成；部分输出可能保留，请处理上方原因后重试。";
        }

        public static string DescribeFailure(string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return "转换器未返回原因，请展开诊断并保留输出目录后重试。";
            if (message.Contains("videoeditor.dll", StringComparison.OrdinalIgnoreCase))
                return "此草稿已加密，本机缺少可用的剪映解密组件。请用剪映导出不加密的草稿后重试。";
            if (message.Contains("解密") || message.Contains("加密"))
                return "此草稿无法解密。请用剪映导出不加密的草稿后重试。";
            if (message.Contains("未找到 Python") || message.Contains("Python 检查") || message.Contains("Python 无法"))
                return "Python 不可用，请到设置中选择可运行的 Python 3.10 或更新版本。";
            if (message.Contains("无法创建输出目录") || message.Contains("拒绝访问") || message.Contains("Access", StringComparison.OrdinalIgnoreCase))
                return "无法写入输出目录，请选择有写入权限的文件夹后重试。";
            if (message.Contains("未找到 jianying_resolve_pipeline.py"))
                return "转换组件缺失，请重新解压完整的 Studio 安装包后重试。";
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
            // 转换器的整行零警告摘要不是异常；正数摘要和其它告警仍须保留。
            bool hasWarning = line.Contains("warning", StringComparison.OrdinalIgnoreCase)
                && !Regex.IsMatch(line, @"^\s*Warnings:\s*0\s*$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            lock (_gate)
            {
                if (_firstProblem.Length == 0 && (line.Contains("失败") || line.Contains("异常")
                    || line.Contains("未找到") || line.Contains("缺失") || line.Contains("警告")
                    || line.Contains("回退") || line.Contains("不匹配")
                    || line.Contains("error", StringComparison.OrdinalIgnoreCase)
                    || hasWarning))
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
