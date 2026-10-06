using System;
using System.IO;
using System.Text;
using MediaTools.Core;
using MediaTools.Core.Logging;
using MediaTools.Core.Platform;
using MediaTools.Core.Settings;

namespace MediaTools.Modules.Resolve
{
    /// <summary>
    /// 剪映 → 达芬奇。C# 只负责编排与进度，真正的草稿解密和 XML 生成仍在 Python 里
    /// （依赖剪映 videoeditor.dll 的原生 ABI，放进 C# 进程风险更高）。
    /// </summary>
    public class ResolveConversionService
    {
        private const string ModuleName = "Resolve";

        public ConvertResult Convert(
            DraftEntry draft,
            ResolveOptions options,
            ToolStatus python,
            Action<ConvertProgress> progress,
            Action<string> log,
            Func<bool> isCancelled)
        {
            ConvertResult result = new ConvertResult();
            if (draft == null)
            {
                result.Message = "请先选择一条时间线。";
                return result;
            }
            if (python == null || !python.Found)
            {
                result.Message = "未找到 Python，无法转换。可在设置里手动指定 python.exe。";
                if (log != null) log(result.Message);
                return result;
            }

            string script = AppPaths.FindScript("jianying_resolve_pipeline.py");
            if (script == null)
            {
                result.Message = "未找到 jianying_resolve_pipeline.py。";
                if (log != null) log(result.Message);
                return result;
            }

            string output = string.IsNullOrEmpty(options.OutputDirectory)
                ? draft.OutputDirectory
                : options.OutputDirectory;
            try
            {
                Directory.CreateDirectory(output);
            }
            catch (Exception ex)
            {
                result.Message = "无法创建输出目录：" + ex.Message;
                return result;
            }

            StringBuilder args = new StringBuilder();
            args.Append("\"").Append(script).Append("\" ");
            args.Append("--input \"").Append(draft.JsonPath).Append("\" ");
            args.Append("--output \"").Append(output).Append("\" ");
            args.Append("--output-types ").Append(options.TimecodeMode == 1 ? "audio_comp" : "audio_df");

            if (log != null) log("启动转换：" + python.Path + " " + args);

            StringBuilder lastJsonEvent = new StringBuilder();

            RunningProcess process = ExternalProcessRunner.RunStreaming(
                python.Path, args.ToString(), null,
                delegate(string line)
                {
                    if (line == null) return;
                    if (line.StartsWith("PROGRESS:", StringComparison.Ordinal))
                    {
                        if (progress != null) progress(ParseProgress(line.Substring(9)));
                    }
                    else if (line.StartsWith("JSON:", StringComparison.Ordinal))
                    {
                        // 脚本的完成/错误事件走JSON: 前缀（与 PROGRESS 并存）。
                        // 只记下来给失败时定位用，不当进度用 ——
                        // 它的字段里没有 percent，当进度会让进度条乱跳。
                        if (line.Length > 5) lastJsonEvent.Append(line.Substring(5));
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
                System.Threading.Thread.Sleep(200);
            }

            // 必须等异步输出流排空，否则尾部几行 PROGRESS 会丢，
            // 转换进度条会卡在中途不走到 100%。详见 RunningProcess.WaitForExit 注释。
            process.WaitForExit();

            result.Success = process.ExitCode == 0;
            result.OutputDirectory = output;
            if (result.Success && progress != null)
            {
                // 收尾补一个 100%，防止脚本最后一步没emit 到 100 时进度条停在 90%。
                progress(new ConvertProgress { Percent = 100, Message = "转换完成" });
            }
            result.Message = result.Success
                ? "转换完成：" + output
                : "Python 退出码 " + process.ExitCode + "，请查看日志与报告。";

            // 失败时把脚本的 JSON 事件带进消息，省得用户去翻日志
            if (!result.Success && lastJsonEvent.Length > 0)
            {
                string extra = lastJsonEvent.ToString();
                if (extra.Length > 300) extra = extra.Substring(0, 300) + "...";
                result.Message += " 详情：" + extra;
            }

            AppLog.Info(ModuleName, result.Message);
            return result;
        }

        private static ConvertProgress ParseProgress(string json)
        {
            ConvertProgress p = new ConvertProgress();
            try
            {
                int percentIndex = json.IndexOf("\"percent\"", StringComparison.Ordinal);
                if (percentIndex >= 0)
                {
                    int start = json.IndexOf(':', percentIndex) + 1;
                    int end = json.IndexOfAny(new char[] { ',', '}' }, start);
                    if (end > start)
                    {
                        // percent 可能是小数（脚本 round(x, 1)），
                        // 只用 int.TryParse 会解析失败 → 进度恒为 0。
                        // 与 SorterService.ParseProgressLine 同一个坑。
                        string raw = json.Substring(start, end - start).Trim();
                        double d;
                        int v;
                        if (double.TryParse(raw, System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture, out d))
                        {
                            p.Percent = (int)Math.Round(d);
                        }
                        else if (int.TryParse(raw, out v))
                        {
                            p.Percent = v;
                        }
                    }
                }
                int messageIndex = json.IndexOf("\"message\"", StringComparison.Ordinal);
                if (messageIndex >= 0)
                {
                    int start = json.IndexOf(':', messageIndex) + 1;
                    int end = json.LastIndexOf('"');
                    if (end > start) p.Message = json.Substring(start, end - start).Trim(' ', '"', '}');
                }
            }
            catch
            {
            }
            return p;
        }
    }
}
