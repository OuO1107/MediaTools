using System;
using MediaTools.Core.Settings;
using MediaTools.Services.Native;

namespace MediaTools.Core.Platform
{
    /// <summary>外部依赖探测结果。</summary>
    public class ToolStatus
    {
        public bool Found { get; set; }
        public string Path { get; set; }
        public string Version { get; set; }
        /// <summary>缺失时告诉用户"会怎样"，而不是只说"没找到"。</summary>
        public string Impact { get; set; }

        public ToolStatus()
        {
            Found = false;
            Path = string.Empty;
            Version = string.Empty;
            Impact = string.Empty;
        }
    }

    /// <summary>
    /// 外部工具定位。三级回退：设置里手动指定 → 程序目录 tools\ → PATH。
    /// </summary>
    public static class ToolLocator
    {
        public static ToolStatus LocateFfprobe(ToolOptions options, bool probeVersion = true)
            => Locate(options?.FfprobePath, "ffprobe.exe", probeVersion);

        public static ToolStatus LocateFfmpeg(ToolOptions options, bool probeVersion = true)
            => Locate(options?.FfmpegPath, "ffmpeg.exe", false);

        private static ToolStatus Locate(string configured, string exe, bool probeVersion)
        {
            var response = NativeBackendHost.Execute<object, ToolStatus>("common.tool.locate", new
            {
                configured,
                exe,
                probeVersion,
                toolsFolder = AppPaths.ToolsFolder,
                searchPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty
            });
            if (!response.Success || response.Payload is null)
                throw new InvalidOperationException(response.Error ?? "工具定位失败。");
            return response.Payload;
        }
    }
}
