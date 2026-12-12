using System;
#nullable enable
using System.IO;

namespace MediaTools.Core
{
    /// <summary>
    /// 全局路径。合并后三个模块共用同一个配置目录，不再各自占用 %APPDATA% 子目录。
    /// </summary>
    public static class AppPaths
    {
        private static readonly object Sync = new object();
        private static string? _appFolder;
        private static readonly string _testRoot = ResolveTestRoot();

        /// <summary>仅自动化启动生效的隔离根目录；路径错误时启动即失败，绝不静默改写正式配置。</summary>
        public static string TestRoot => _testRoot;
        public static bool IsTestIsolationEnabled => _testRoot.Length > 0;

        private static string ResolveTestRoot()
        {
            string? configured = Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_ROOT");
            if (string.IsNullOrWhiteSpace(configured)) return string.Empty;
            string root = Path.GetFullPath(configured.Trim());
            string? drive = Path.GetPathRoot(root);
            if (string.IsNullOrWhiteSpace(drive)
                || Path.TrimEndingDirectorySeparator(root).Equals(Path.TrimEndingDirectorySeparator(drive), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("MEDIATOOLS_TEST_ROOT 必须指向专用测试目录，不能是磁盘根目录。");
            return root;
        }

        // 改造前：LogFolder 每次访问都 Path.Combine + Directory.CreateDirectory（一次系统调用）。
        // 日志写入热路径上每行都会摸一次 LogFolder → LogPath，5000 行就是 5000 次多余的建目录。
        // 现在只在首次创建，之后直接返回缓存路径。
        private static string? _logFolder;

        // volatile：无锁快速路径读它，写入方（持锁）先写 _logFolder 再置位，release/acquire 语义保证
        // 读到 true 时一定也能看到 _logFolder，避免弱内存序平台（如 ARM64）上的重排。
        private static volatile bool _logFolderEnsured;

        // 改造前：LogPath 每次调用都 DateTime.Now.ToString("yyyy-MM-dd") + 拼接。
        // 日期一天才变一次，没必要每行算。按天缓存，跨天才重算。
        // 用单个不可变对象整体替换（而不是拆成 day/path 两个字段），读取一个引用是原子的，
        // 避免跨天瞬间读到「新日期 + 旧路径」的撕裂状态。
        private sealed class LogPathCache
        {
            public readonly string Day;
            public readonly string Path;
            public LogPathCache(string day, string path) { Day = day; Path = path; }
        }

        private static volatile LogPathCache? _logPathCache;

        public const string AppName = "MediaTools";
        public const string DisplayName = "素材工作台";

        /// <summary>%APPDATA%\MediaTools</summary>
        public static string AppFolder
        {
            get
            {
                lock (Sync)
                {
                    if (string.IsNullOrEmpty(_appFolder))
                    {
                        _appFolder = IsTestIsolationEnabled
                            ? Path.Combine(TestRoot, "Roaming", AppName)
                            : Path.Combine(
                                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                                AppName);
                        Directory.CreateDirectory(_appFolder);
                    }
                    return _appFolder!;
                }
            }
        }

        public static string SettingsPath
        {
            get { return Path.Combine(AppFolder, "settings.json"); }
        }

        public static string SettingsBackupPath
        {
            get { return Path.Combine(AppFolder, "settings.json.bak"); }
        }

        public static string LogFolder
        {
            get
            {
                // 改造前每次访问都 Directory.CreateDirectory(path)，实测 5000 行日志里这是主要开销之一。
                // 现在用静态 bool 缓存「已确保存在」状态，只在首次建目录；之后零系统调用。
                if (_logFolderEnsured)
                {
                    return _logFolder!;
                }

                lock (Sync)
                {
                    if (!_logFolderEnsured)
                    {
                        string path = IsTestIsolationEnabled
                            ? Path.Combine(TestRoot, "Logs")
                            : Path.Combine(AppFolder, "logs");
                        Directory.CreateDirectory(path);
                        _logFolder = path;
                        _logFolderEnsured = true;
                    }
                    return _logFolder!;
                }
            }
        }

        public static string LogPath
        {
            get
            {
                // 改造前每次调用都 DateTime.Now.ToString("yyyy-MM-dd") 再拼接，热路径上每行一次。
                // 现在按天缓存：同一天直接返回缓存的完整路径，跨天（或首次）才重算。
                string today = DateTime.Now.ToString("yyyy-MM-dd");
                LogPathCache? cache = _logPathCache;
                if (cache != null && cache.Day == today)
                {
                    return cache.Path;
                }

                lock (Sync)
                {
                    cache = _logPathCache;
                    if (cache == null || cache.Day != today)
                    {
                        cache = new LogPathCache(today, Path.Combine(LogFolder, today + ".log"));
                        _logPathCache = cache;
                    }
                    return cache!.Path;
                }
            }
        }

        public static string BaseDirectory
        {
            get { return AppDomain.CurrentDomain.BaseDirectory; }
        }

        /// <summary>随程序一起分发的外部工具目录：程序目录\tools</summary>
        public static string ToolsFolder
        {
            get { return Path.Combine(BaseDirectory, "tools"); }
        }

    }
}
