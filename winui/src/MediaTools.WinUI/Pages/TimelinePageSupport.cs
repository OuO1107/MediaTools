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
            string target = "本次输出目录：" + output;
            if (result.Success)
                return "转换服务已返回成功。\n" + result.Message + "\n" + target
                    + (cancelled ? "\n取消请求晚于服务完成；本次未回滚，也不自动打开目录。" : string.Empty)
                    + "\n请核对 XML 与报告；这不代表达芬奇导入及全部剪映效果已验证。";
            return (cancelled ? "已取消（服务已返回，未核验部分产物）。" : "转换失败，可能已有部分输出。")
                + "\n" + result.Message + "\n" + target
                + "\n未提供完整产物计数，不自动删除或回滚。请核对日志与目录，未完成文件不要直接导入。"
                + (cancelled ? "\n既有服务只请求结束进程树，未确认所有子进程已退出；重试前请先核对。" : string.Empty);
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
