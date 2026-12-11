#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using MediaTools.Core;
using MediaTools.Core.Platform;
using MediaTools.Core.Settings;
using MediaTools.Modules.Scripting;

namespace MediaTools.Modules.Lut
{
    public sealed record LutSplitRequest(
        string Action,
        string InputPath,
        string OutputPath = "",
        string Mode = "color",
        int ColorStrength = 100,
        int LightStrength = 100,
        int Protect = 0,
        bool SlogConservative = false,
        string ImagePath = "");

    public sealed class LutSplitResult
    {
        public bool Success { get; init; }
        public bool Cancelled { get; init; }
        public string Message { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public int Size { get; init; }
        public IReadOnlyList<string> Outputs { get; init; } = Array.Empty<string>();
        public string Details { get; init; } = string.Empty;
    }

    /// <summary>沿用现有脚本进程与行协议；像素算法只在 Python 中实现。</summary>
    public sealed class LutSplitService
    {
        public const string ScriptName = "lut_split_pipeline.py";
        public const string DependencyHint = "需要 Python 3.10+、NumPy 和 Pillow；请在设置的外部工具组检查 Python 路径。应用不会自动安装依赖。";

        public static ToolStatus LocatePython(ToolOptions tools)
        {
            string configured = tools.PythonPath?.Trim() ?? string.Empty;
            ToolStatus python = configured.Length == 0
                ? ToolLocator.LocatePython(tools, probeVersion: false)
                : new ToolStatus { Path = configured, Found = File.Exists(configured) };
            if (!python.Found) python.Impact = "Python 路径不可用。" + DependencyHint;
            return python;
        }

        public LutSplitResult Run(LutSplitRequest request, ToolStatus python,
            Action<PythonProgress>? progress = null, Func<bool>? isCancelled = null)
        {
            if (!python.Found) return Failure(python.Impact + " " + DependencyHint);
            string? script = AppPaths.FindScript(ScriptName);
            if (script is null) return Failure("未找到 " + ScriptName + "，请检查程序 scripts 目录。");
            string arguments = CreateArguments(script, request);
            if (isCancelled?.Invoke() == true) return Failure("已取消。", cancelled: true);

            var lines = new Queue<string>();
            object gate = new object();
            string completion = string.Empty;
            string scriptError = string.Empty;
            void Log(string line)
            {
                lock (gate)
                {
                    lines.Enqueue(line.Length <= 2048 ? line : line.Substring(0, 2048) + "…");
                    while (lines.Count > 80) lines.Dequeue();
                }
            }
            string Details() { lock (gate) return string.Join(Environment.NewLine, lines); }

            RunningProcess process;
            try
            {
                process = ExternalProcessRunner.RunStreaming(python.Path, arguments, null,
                    line =>
                    {
                        if (line.StartsWith("PROGRESS:", StringComparison.Ordinal))
                        {
                            if (PythonProgressParser.TryParse(line.Substring(9), out PythonProgress parsed))
                                progress?.Invoke(parsed);
                            else Log("无法解析进度：" + line);
                            return;
                        }
                        Log(line);
                        if (!line.StartsWith("JSON:", StringComparison.Ordinal)) return;
                        try
                        {
                            using JsonDocument document = JsonDocument.Parse(line.Substring(5));
                            JsonElement root = document.RootElement;
                            string? kind = root.GetProperty("event").GetString();
                            if (kind == "completed") completion = line.Substring(5);
                            else if (kind == "error") scriptError = root.GetProperty("message").GetString() ?? "脚本处理失败。";
                        }
                        catch (Exception error) when (error is JsonException || error is InvalidOperationException || error is KeyNotFoundException)
                        {
                            Log("无法解析脚本事件：" + error.Message);
                        }
                    }, Log);
            }
            catch (Exception error)
            {
                return Failure("无法启动 Python：" + error.Message + " " + DependencyHint);
            }

            var timer = Stopwatch.StartNew();
            bool cancelled = false;
            bool timedOut = false;
            while (!process.HasExited)
            {
                cancelled = isCancelled?.Invoke() == true;
                timedOut = timer.Elapsed > TimeSpan.FromMinutes(5);
                if (cancelled || timedOut) { process.Kill(); break; }
                Thread.Sleep(100);
            }
            if (cancelled || timedOut)
            {
                // 取消不读取完成事件；终止失败也不能无界锁住页面。
                var stopping = Stopwatch.StartNew();
                while (!process.HasExited && stopping.Elapsed < TimeSpan.FromSeconds(3)) Thread.Sleep(50);
                string state = process.HasExited ? "进程已退出。" : "尚未确认进程退出；核对 Python 进程前请勿重试。";
                return Failure((cancelled ? "已请求取消。" : "LUT 处理超过 5 分钟，已请求终止。")
                    + state + "请核对目标目录中的部分产物；未回滚导出文件。", Details(), cancelled);
            }
            // 正常完成与剪映管线一致：排空异步输出，才能读取末条 JSON。
            process.WaitForExit();
            if (process.ExitCode != 0 || scriptError.Length > 0)
                return Failure((scriptError.Length > 0 ? scriptError : "Python 未能完成运行（退出码 " + process.ExitCode + "）。" + DependencyHint)
                    + "\n解释器：" + python.Path, Details());
            return ReadCompletion(request, completion, Details());
        }

        public static string CreateArguments(string script, LutSplitRequest request)
        {
            if (request.Action is not ("inspect" or "export" or "preview")) throw new ArgumentException("未知 LUT 操作。");
            if (request.Mode is not ("color" or "light" or "original" or "rebuild" or "all")) throw new ArgumentException("未知 LUT 模式。");
            if (request.Mode == "all" && request.Action != "export") throw new ArgumentException("全部模式仅用于导出。");
            if (request.ColorStrength is < 0 or > 200 || request.LightStrength is < 0 or > 200 || request.Protect is < 0 or > 100)
                throw new ArgumentException("LUT 参数超出范围。");
            if (string.IsNullOrWhiteSpace(request.InputPath)) throw new ArgumentException("请先选择 .cube LUT。");
            if (request.Action != "inspect" && string.IsNullOrWhiteSpace(request.OutputPath)) throw new ArgumentException("请选择输出路径。");
            if (request.Action == "preview" && string.IsNullOrWhiteSpace(request.ImagePath)) throw new ArgumentException("请选择参考图片。");
            var args = new StringBuilder(QuoteArgument(script));
            args.Append(" --action ").Append(request.Action).Append(" --input ").Append(QuoteArgument(request.InputPath));
            args.Append(" --mode ").Append(request.Mode);
            args.Append(" --color-strength ").Append(request.ColorStrength.ToString(CultureInfo.InvariantCulture));
            args.Append(" --light-strength ").Append(request.LightStrength.ToString(CultureInfo.InvariantCulture));
            args.Append(" --protect ").Append(request.Protect.ToString(CultureInfo.InvariantCulture));
            if (request.OutputPath.Length > 0) args.Append(" --output ").Append(QuoteArgument(request.OutputPath));
            if (request.ImagePath.Length > 0) args.Append(" --image ").Append(QuoteArgument(request.ImagePath));
            if (request.SlogConservative) args.Append(" --slog-conservative");
            return args.ToString();
        }

        // ProcessStartInfo.Arguments 的 Windows 引号规则，包含尾反斜杠和内嵌引号。
        public static string QuoteArgument(string value)
        {
            if (value.IndexOfAny(new[] { '\0', '\r', '\n' }) >= 0) throw new ArgumentException("路径含无效控制字符。");
            var quoted = new StringBuilder("\"");
            int slashes = 0;
            foreach (char character in value)
            {
                if (character == '\\') { slashes++; continue; }
                quoted.Append('\\', character == '"' ? slashes * 2 + 1 : slashes);
                quoted.Append(character);
                slashes = 0;
            }
            quoted.Append('\\', slashes * 2).Append('"');
            return quoted.ToString();
        }

        public static string SuggestedFileName(string input, string mode, int color, int light, int protect) =>
            Path.GetFileNameWithoutExtension(input) + "_" + mode
            + "_C" + color.ToString("D3", CultureInfo.InvariantCulture)
            + "_L" + light.ToString("D3", CultureInfo.InvariantCulture)
            + "_P" + protect.ToString("D3", CultureInfo.InvariantCulture) + ".cube";

        public static LutSplitResult ReadCompletion(LutSplitRequest request, string json, string details = "")
        {
            if (json.Length == 0) return Failure("脚本未返回完成事件，不能确认产物。", details);
            try
            {
                using JsonDocument document = JsonDocument.Parse(json);
                JsonElement root = document.RootElement;
                if (root.GetProperty("event").GetString() != "completed") return Failure("脚本没有确认完成。", details);
                int size = root.GetProperty("size").GetInt32();
                if (size <= 1) return Failure("脚本返回的 LUT 尺寸无效。", details);
                var outputs = new List<string>();
                foreach (JsonElement output in root.GetProperty("outputs").EnumerateArray())
                {
                    string path = output.GetString() ?? string.Empty;
                    if (!Path.IsPathFullyQualified(path) || !File.Exists(path) || new FileInfo(path).Length == 0)
                        return Failure("脚本报告的输出缺失或为空：" + path, details);
                    outputs.Add(path);
                }
                int expected = request.Action == "inspect" ? 0 : request.Action == "preview" ? 2 : request.Mode == "all" ? 4 : 1;
                if (outputs.Count != expected) return Failure("脚本返回的产物数量不匹配，预期 " + expected + " 份。", details);
                return new LutSplitResult
                {
                    Success = true, Title = root.GetProperty("title").GetString() ?? string.Empty, Size = size,
                    Outputs = outputs, Details = details,
                    Message = request.Action == "inspect" ? "LUT 已加载。" : request.Action == "preview" ? "静态预览已更新。" : "已导出 " + outputs.Count + " 份 LUT。"
                };
            }
            catch (Exception error) when (error is JsonException || error is InvalidOperationException || error is KeyNotFoundException || error is IOException || error is UnauthorizedAccessException || error is FormatException)
            {
                return Failure("完成事件或产物校验失败：" + error.Message, details);
            }
        }

        private static LutSplitResult Failure(string message, string details = "", bool cancelled = false) =>
            new LutSplitResult { Message = message, Details = details, Cancelled = cancelled };
    }
}
