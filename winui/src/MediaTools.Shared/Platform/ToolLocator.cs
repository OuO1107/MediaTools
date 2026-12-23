using System;
using System.Collections.Generic;
using System.IO;
using MediaTools.Core.Logging;
using MediaTools.Core.Settings;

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
        private const string ModuleName = "Tools";

        /// <summary>
        /// 缓存版本查询结果，包括失败时的空串，避免重复启动进程或等待超时。
        /// 键包含可执行文件路径和参数，不混用不同查询的结果。
        /// </summary>
        private static readonly Dictionary<string, string> VersionCache = new Dictionary<string, string>();
        private static readonly object VersionCacheLock = new object();

        /// <param name="options">外部工具路径设置；指定路径存在时优先使用。</param>
        /// <param name="probeVersion">是否启动进程读取版本；启动路径可仅检查文件存在性。</param>
        public static ToolStatus LocateFfprobe(ToolOptions options, bool probeVersion = true)
        {
            ToolStatus status = Locate(options == null ? null : options.FfprobePath, "ffprobe.exe");
            status.Impact = "素材时间码与旋转信息读取依赖 ffprobe。缺失时时间码留空，达芬奇里可能显示 00:00:00:00。";
            if (status.Found && probeVersion) status.Version = QueryVersion(status.Path, "-version");
            return status;
        }

        /// <summary>
        /// ffmpeg 目前不读版本号（现有实现只做存在性判断），probeVersion 参数
        /// 仅为与 LocateFfprobe 保持一致的调用签名，不影响行为。
        /// </summary>
        public static ToolStatus LocateFfmpeg(ToolOptions options, bool probeVersion = true)
        {
            ToolStatus status = Locate(options == null ? null : options.FfmpegPath, "ffmpeg.exe");
            status.Impact = "视频抽帧依赖 ffmpeg。缺失时准确模式无法抽帧。";
            return status;
        }

        private static ToolStatus Locate(string configured, string exeName)
        {
            ToolStatus status = new ToolStatus();

            if (!string.IsNullOrEmpty(configured) && File.Exists(configured))
            {
                status.Found = true;
                status.Path = configured;
                return status;
            }

            string bundled = Path.Combine(AppPaths.ToolsFolder, exeName);
            if (File.Exists(bundled))
            {
                status.Found = true;
                status.Path = bundled;
                return status;
            }

            string onPath = FindOnPath(exeName);
            if (onPath != null)
            {
                status.Found = true;
                status.Path = onPath;
                return status;
            }

            status.Path = exeName;
            return status;
        }

        private static string FindOnPath(string exeName)
        {
            try
            {
                string path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
                string[] dirs = path.Split(Path.PathSeparator);
                for (int i = 0; i < dirs.Length; i++)
                {
                    if (string.IsNullOrWhiteSpace(dirs[i])) continue;
                    string candidate = Path.Combine(dirs[i].Trim().Trim('"'), exeName);
                    if (File.Exists(candidate)) return candidate;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
                AppLog.Warn(ModuleName, "在 PATH 中查找 " + exeName + " 失败。", ex);
            }
            return null;
        }

        private static string QueryVersion(string exe, string argument)
        {
            // 路径和参数共同确定一次版本查询。
            string key = exe + "\u0000" + argument;

            lock (VersionCacheLock)
            {
                string cached;
                if (VersionCache.TryGetValue(key, out cached)) return cached;
            }

            string version;
            try
            {
                // 限时读取版本；失败时版本列留空，不影响主流程。
                ProcessResult result = ExternalProcessRunner.Run(exe, argument, null, 500);
                string text = (result.Stdout + " " + result.Stderr).Trim();
                if (text.Length > 60) text = text.Substring(0, 60);
                version = text.Replace(Environment.NewLine, " ");
            }
            catch (Exception ex)
            {
                AppLog.Warn(ModuleName, "读取 " + exe + " 版本失败。", ex);
                version = string.Empty;
            }

            lock (VersionCacheLock)
            {
                VersionCache[key] = version;
            }
            return version;
        }
    }
}
