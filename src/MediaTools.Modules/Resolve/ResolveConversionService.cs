using System;
using System.IO;
using System.Text;
using System.Text.Json;
using MediaTools.Core;
using MediaTools.Core.Logging;
using MediaTools.Core.Platform;
using MediaTools.Core.Settings;
using MediaTools.Modules.Scripting;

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
                        // 解析统一走 Shared.PythonProgressParser（改造前本类自带一份
                        // ParseProgress 拷贝，与 SorterService 重复且静默吞掉解析失败）。
                        string json = line.Substring(9);
                        PythonProgress parsed;
                        if (PythonProgressParser.TryParse(json, out parsed))
                        {
                            if (progress != null)
                            {
                                progress(new ConvertProgress { Percent = parsed.Percent, Message = parsed.Message });
                            }
                        }
                        else if (log != null)
                        {
                            // 错误处理与 SorterService 统一：解析失败把原始行记进日志，
                            // 不再像改造前那样静默吞掉。
                            log(json);
                        }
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

            // 失败时把脚本的 JSON 事件转成一句能行动的原因，而不是让用户只看到
            // 「Python 退出码 1，请查看日志与报告」。改造前一律把 300 字原文 JSON 贴在
            // 消息后面，脚本真正写的解释（例如剪映 11.7+ 拒绝外部进程解密）会被截断，
            // 界面上就只剩「剪映草稿解密失败」一句无从下手的话。
            if (!result.Success && lastJsonEvent.Length > 0)
            {
                string extra = lastJsonEvent.ToString();
                string reason = TryReadScriptError(extra);
                if (reason.Length > 0)
                {
                    result.Message = "转换失败（Python 退出码 " + process.ExitCode + "）：" + reason;
                }
                else
                {
                    if (extra.Length > 300) extra = extra.Substring(0, 300) + "...";
                    result.Message += " 详情：" + extra;
                }
            }

            AppLog.Info(ModuleName, result.Message);
            return result;
        }

        /// <summary>
        /// 从脚本最后一条 JSON 事件里取出 error.message；取不到返回空串。
        /// 公开是为了让界面侧/自测能复用同一套「脚本 JSON → 人话」的翻译，
        /// 避免每处调用方各写一份截断逻辑（过去就是这样把真正原因截掉的）。
        /// </summary>
        public static string TryReadScriptError(string json)
        {
            if (string.IsNullOrEmpty(json)) return string.Empty;
            try
            {
                using (JsonDocument document = JsonDocument.Parse(json))
                {
                    JsonElement root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) return string.Empty;
                    JsonElement message;
                    if (!root.TryGetProperty("message", out message) || message.ValueKind != JsonValueKind.String)
                        return string.Empty;
                    return (message.GetString() ?? string.Empty).Trim();
                }
            }
            catch (JsonException)
            {
                return string.Empty;
            }
        }

    }
}
