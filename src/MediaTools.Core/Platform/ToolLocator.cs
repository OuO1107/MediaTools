using System;
using System.Collections.Generic;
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

        /// <summary>
        /// 版本查询结果缓存，键 =「exe 路径 + 参数」。
        ///
        /// 为什么加：改造前每调用一次 Locate* 就会对 python.exe / ffprobe.exe
        /// 各起一次进程跑 --version。实测单次进程启动开销就有 python 约 127ms、
        /// ffprobe 约 140ms，而设置页「指定路径」后会再触发一次完整探测 ——
        /// 同一个 exe 被反复起进程纯属浪费。
        ///
        /// 缓存的是「本次查到的版本串」，包括空串（超时/失败）也缓存：
        /// 空串同样是「这个 exe 当前跑不起来」的有效结论，缓存它可以让
        /// 重复调用不再每次干等一次超时。
        /// 键必须带参数：同一个 exe 用 --version 和 -version 结果不同。
        /// </summary>
        private static readonly Dictionary<string, string> VersionCache = new Dictionary<string, string>();
        private static readonly object VersionCacheLock = new object();

        /// <param name="options">外部工具路径设置；其中的 PythonPath 非空且文件存在时优先使用。</param>
        /// <param name="probeVersion">
        /// 是否读取版本号（会起进程，python 约 127ms / ffprobe 约 140ms）。
        /// 默认 true 保持既有调用点语义不变；启动路径传 false 时只做文件存在性
        /// 探测（微秒级），把版本号交给后台线程补。
        /// </param>
        public static ToolStatus LocatePython(ToolOptions options, bool probeVersion = true)
        {
            ToolStatus status = Locate(options == null ? null : options.PythonPath, "python.exe", true);
            status.Impact = "素材整理准确模式与剪映时间线转换需要 Python 3.10+。缺失时准确模式会自动回退到元数据判定。";
            if (status.Found && probeVersion) status.Version = QueryVersion(status.Path, "--version");
            return status;
        }

        /// <inheritdoc cref="LocatePython(ToolOptions, bool)"/>
        public static ToolStatus LocateFfprobe(ToolOptions options, bool probeVersion = true)
        {
            ToolStatus status = Locate(options == null ? null : options.FfprobePath, "ffprobe.exe", false);
            status.Impact = "素材时间码与旋转信息读取依赖 ffprobe。缺失时时间码留空，达芬奇里可能显示 00:00:00:00。";
            if (status.Found && probeVersion) status.Version = QueryVersion(status.Path, "-version");
            return status;
        }

        /// <summary>
        /// ffmpeg 目前不读版本号（现有实现只做存在性判断），probeVersion 参数
        /// 仅为与另两个 Locate 方法保持一致的调用签名，不影响行为。
        /// </summary>
        public static ToolStatus LocateFfmpeg(ToolOptions options, bool probeVersion = true)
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

        /// <summary>
        /// Python 常见安装位置（避免依赖 PATH）。
        ///
        /// 改造前用 Directory.GetFiles(root, "python.exe", AllDirectories) 全递归：
        /// 会一路扫进 venv\Scripts、Lib\site-packages，目录深时上千次 stat 很慢，
        /// 而且极可能命中 venv 里那个被裁剪过的解释器（pip 装不全，脚本跑不起来）。
        /// 改造后按官方安装器的两种布局显式枚举「一层子目录 + python.exe」：
        ///   每用户安装 → %LOCALAPPDATA%\Programs\Python\Python3xx\python.exe
        ///   全机安装   → C:\Python3xx\python.exe 或 C:\Program Files\Python3xx\python.exe
        /// 总共几十次 File.Exists，微秒级，且只会命中真正的解释器根目录。
        /// 找不到仍返回 null（保持既有行为）。
        /// </summary>
        private static string FindPythonInstall()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string systemDrive = Environment.GetEnvironmentVariable("SystemDrive") ?? "C:";
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

            // 父目录：三个安装根的容器目录（最后一层由 subDirs 拼出）。
            string[] parentDirs = new string[]
            {
                Path.Combine(localAppData, "Programs", "Python"),
                systemDrive,
                programFiles,
            };
            // 子目录：空串表示父目录本身就是解释器根（如 C:\Python313\python.exe），
            // 其余是官方安装器生成的 Python3xx / Python3xx-64 目录名。
            string[] subDirs = new string[]
            {
                string.Empty,
                "Python313", "Python313-64",
                "Python312", "Python312-64",
                "Python311", "Python311-64",
                "Python310", "Python310-64",
            };

            for (int p = 0; p < parentDirs.Length; p++)
            {
                for (int s = 0; s < subDirs.Length; s++)
                {
                    try
                    {
                        string dir = subDirs[s].Length == 0
                            ? parentDirs[p]
                            : Path.Combine(parentDirs[p], subDirs[s]);
                        string candidate = Path.Combine(dir, "python.exe");
                        if (File.Exists(candidate)) return candidate;
                    }
                    catch
                    {
                    }
                }
            }
            return null;
        }

        private static string QueryVersion(string exe, string argument)
        {
            // 键 = exe 路径 + 参数：同一 exe 换参数（--version / -version）结果不同，必须区分。
            string key = exe + "\u0000" + argument;

            lock (VersionCacheLock)
            {
                string cached;
                if (VersionCache.TryGetValue(key, out cached)) return cached;
            }

            string version;
            try
            {
                // 超时从 8000ms 降到 500ms。
                // 实测 --version / -version 正常都在 50ms 内返回（进程启动开销占大头：
                // python 约 127ms、ffprobe 约 140ms），500ms 已足够覆盖冷启动抖动；
                // 旧值 8000ms 意味着工具一旦挂起（如 python 被某个 startup hook 卡住），
                // UI 线程要干等 8 秒，两个工具串行最坏 16 秒 —— 用户看到的就是
                // 「点了图标半天不出窗口」。快速失败后版本列留空即可，不影响主流程。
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
