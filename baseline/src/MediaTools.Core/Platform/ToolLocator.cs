using System;
using System.Diagnostics;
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
    /// 外部工具定位。三级回退：设置里手动指定 → 程序目录 tools\ → PATH / 常见安装位置。
    /// 三个旧仓库里都硬编码了 [PRIVATE_MEDIA_PATH] 与 ffmpeg 版本号，这里全部去掉。
    /// </summary>
    public static class ToolLocator
    {
        private const string ModuleName = "Tools";

        public static ToolStatus LocatePython(ToolOptions options)
        {
            ToolStatus status = Locate(options == null ? null : options.PythonPath, "python.exe", true);
            status.Impact = "素材整理准确模式与剪映时间线转换需要 Python 3.10+。缺失时准确模式会自动回退到元数据判定。";
            if (status.Found) status.Version = QueryVersion(status.Path, "--version");
            return status;
        }

        public static ToolStatus LocateFfprobe(ToolOptions options)
        {
            ToolStatus status = Locate(options == null ? null : options.FfprobePath, "ffprobe.exe", false);
            status.Impact = "素材时间码与旋转信息读取依赖 ffprobe。缺失时时间码留空，达芬奇里可能显示 00:00:00:00。";
            if (status.Found) status.Version = QueryVersion(status.Path, "-version");
            return status;
        }

        public static ToolStatus LocateFfmpeg(ToolOptions options)
        {
            ToolStatus status = Locate(options == null ? null : options.FfmpegPath, "ffmpeg.exe", false);
            status.Impact = "视频抽帧依赖 ffmpeg。缺失时准确模式无法抽帧。";
            return status;
        }

        private static ToolStatus Locate(string configured, string exeName, bool probeCommonInstalls)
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

            if (probeCommonInstalls)
            {
                string common = FindPythonInstall();
                if (common != null)
                {
                    status.Found = true;
                    status.Path = common;
                    return status;
                }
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
            catch
            {
            }
            return null;
        }

        /// <summary>Python 常见安装位置（避免依赖 PATH）。</summary>
        private static string FindPythonInstall()
        {
            string[] roots = new string[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Python"),
                Path.Combine(Environment.GetEnvironmentVariable("SystemDrive") ?? "C:", "Python313"),
                Path.Combine(Environment.GetEnvironmentVariable("SystemDrive") ?? "C:", "Python312"),
                Path.Combine(Environment.GetEnvironmentVariable("SystemDrive") ?? "C:", "Python311"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Python313"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Python312"),
            };

            for (int i = 0; i < roots.Length; i++)
            {
                try
                {
                    if (!Directory.Exists(roots[i])) continue;
                    string[] hits = Directory.GetFiles(roots[i], "python.exe", SearchOption.AllDirectories);
                    if (hits.Length > 0) return hits[0];
                }
                catch
                {
                }
            }
            return null;
        }

        private static string QueryVersion(string exe, string argument)
        {
            try
            {
                ProcessResult result = ExternalProcessRunner.Run(exe, argument, null, 8000);
                string text = (result.Stdout + " " + result.Stderr).Trim();
                if (text.Length > 60) text = text.Substring(0, 60);
                return text.Replace(Environment.NewLine, " ");
            }
            catch (Exception ex)
            {
                AppLog.Warn(ModuleName, "读取 " + exe + " 版本失败。", ex);
                return string.Empty;
            }
        }
    }
}
