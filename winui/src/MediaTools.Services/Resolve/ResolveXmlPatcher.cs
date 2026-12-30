#nullable enable
using System;
using System.IO;
using MediaTools.Core;
using MediaTools.Core.Platform;
using MediaTools.Modules.Resolve;
using MediaTools.Services.Native;

namespace MediaTools.Modules.Resolve
{
    internal static class ResolveXmlPatcher
    {
        internal static ResolveXmlStatistics Patch(string inputXml, string outputXml,
            bool dropFrame, Action<string> log, Func<bool> isCancelled)
        {
            NativeResponse<PatchWire> response = ResolveNative.InvokeProgress<PatchWire, NativeLogEvent>(
                "resolve.patcher.patch",
                new { inputXml = inputXml ?? string.Empty, outputXml = outputXml ?? string.Empty, dropFrame },
                ev =>
                {
                    if (ev.Type == "log" && !string.IsNullOrEmpty(ev.Message)) log?.Invoke(ev.Message!);
                }, isCancelled);
            ResolveNative.EnsureSuccess(response);
            PatchStatsData data = response.Payload?.Stats ?? new PatchStatsData();
            var stats = new ResolveXmlStatistics
            {
                Expanded = data.Expanded,
                Timecodes = data.Timecodes,
                Clips = data.Clips,
                Video = data.Video,
                Audio = data.Audio,
                Paths = data.Paths,
                Missing = data.Missing
            };
            if (data.MissingSample != null) stats.MissingSample.AddRange(data.MissingSample);
            return stats;
        }
    }

    internal sealed record ResolveMediaInfo(ResolveFrameRate? Rate = null, bool HasAudio = false,
        int Channels = 0, int SampleRate = 0, long? Frames = null, long? Timecode = null,
        bool SourceDf = false, string Warning = "", long? VideoDuration = null, long? AudioDuration = null);

    /// <summary>探测可执行文件定位保留为系统环境边界，实际探测在原生后端执行。</summary>
    internal sealed class ResolveMediaProbe
    {
        private readonly Action<string>? _log;
        internal string FfprobePath { get; }
        internal ResolveMediaProbe(string? requested, Action<string>? log = null)
        {
            _log = log;
            FfprobePath = ResolveFfprobePath(requested);
        }
        internal void EmitLog(string line) => _log?.Invoke(line);
        internal static string ResolveFfprobePath(string? requested)
        {
            if (AppPaths.IsTestIsolationEnabled)
            {
                ToolStatus probe = ToolLocator.LocateFfprobe(null, probeVersion: false);
                if (probe.Found && Path.IsPathFullyQualified(probe.Path) && !probe.Path.StartsWith(@"\\", StringComparison.Ordinal)
                    && !Path.GetFullPath(probe.Path).StartsWith(AppPaths.TestRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return probe.Path;
                return string.Empty;
            }
            if (!string.IsNullOrWhiteSpace(requested)) return requested!;
            string baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
            foreach (string candidate in new[] {
                Path.Combine(baseDirectory, "tools", "ffprobe.exe"),
                Path.Combine(baseDirectory, "_tools", "ffmpeg", "ffmpeg-8.1.1-essentials_build", "bin", "ffprobe.exe"),
                Path.GetFullPath(Path.Combine(baseDirectory, "..", "_tools", "ffmpeg", "ffmpeg-8.1.1-essentials_build", "bin", "ffprobe.exe"))
            }) if (File.Exists(candidate)) return candidate;
            return "ffprobe";
        }
    }

    internal sealed class PatchWire { public PatchStatsData? Stats { get; set; } }
    internal sealed class PatchStatsData
    {
        public int Expanded { get; set; }
        public int Timecodes { get; set; }
        public int Clips { get; set; }
        public int Video { get; set; }
        public int Audio { get; set; }
        public int Paths { get; set; }
        public int Missing { get; set; }
        public System.Collections.Generic.List<string>? MissingSample { get; set; }
    }
}
