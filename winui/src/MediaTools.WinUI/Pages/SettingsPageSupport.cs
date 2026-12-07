#nullable enable
using System;
using System.IO;
using System.Linq;
using MediaTools.Core.Platform;
using MediaTools.Core.Settings;

namespace MediaTools.WinUI.Pages;

internal static class SettingsPageSupport
{
    internal static ToolStatus Probe(ToolOptions options, string tool)
    {
        if (tool == "python")
        {
            var python = TimelinePageSupport.ProbePython(options);
            if (!python.Found) return python;
            var modules = ExternalProcessRunner.Run(python.Path,
                "-c \"import importlib.util; print(str(int(importlib.util.find_spec('numpy') is not None)) + '|' + str(int(importlib.util.find_spec('PIL') is not None)))\"", null, 3000);
            string[] found = modules.Stdout.Trim().Split('|');
            python.Version += modules.Failure == ProcessFailureReason.None && found.Length == 2
                ? " · NumPy " + (found[0] == "1" ? "OK" : "缺失") + " / Pillow " + (found[1] == "1" ? "OK" : "缺失")
                : " · 扩展依赖未通过检查";
            return python;
        }
        string configured = tool == "ffprobe" ? options.FfprobePath : options.FfmpegPath;
        var result = string.IsNullOrWhiteSpace(configured) ? tool == "ffprobe" ? ToolLocator.LocateFfprobe(options, false) : ToolLocator.LocateFfmpeg(options, false)
            : new ToolStatus { Path = configured, Found = File.Exists(configured) };
        if (!result.Found) { result.Impact = "未找到 · 缺失时功能降级"; return result; }
        var probe = ExternalProcessRunner.Run(result.Path, "-version", null, 3000);
        string line = (probe.Stdout + "\n" + probe.Stderr).Split('\n').FirstOrDefault(l => l.StartsWith(tool + " version ", StringComparison.Ordinal)) ?? "";
        result.Found = probe.Failure == ProcessFailureReason.None && line.Length > 0;
        result.Version = line.Length > 100 ? line[..100] : line;
        result.Impact = probe.TimedOut ? "运行检查超时" : "未通过运行检查";
        return result;
    }
}
