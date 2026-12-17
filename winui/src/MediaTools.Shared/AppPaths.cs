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

        /// <summary>仅允许隔离操作的根路径位于测试目录内，且路径链上没有目录联接。</summary>
        public static bool IsPathWithinTestRoot(string path)
        {
            if (!IsTestIsolationEnabled || string.IsNullOrWhiteSpace(path)) return false;
            try
            {
                string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                string root = Path.TrimEndingDirectorySeparator(TestRoot);
                if (!fullPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return false;
                string? cursor = fullPath;
                while (cursor is not null && !cursor.Equals(root, StringComparison.OrdinalIgnoreCase))
                {
                    if ((Directory.Exists(cursor) || File.Exists(cursor))
                        && (File.GetAttributes(cursor) & FileAttributes.ReparsePoint) != 0) return false;
                    cursor = Path.GetDirectoryName(cursor);
                }
                return cursor is not null && (File.GetAttributes(root) & FileAttributes.ReparsePoint) == 0;
            }
            catch { return false; }
        }

        private static string ResolveTestRoot()
        {
            string? configured = Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_ROOT");
            if (string.IsNullOrWhiteSpace(configured))
            {
                foreach (string argument in Environment.GetCommandLineArgs())
                {
                    const string prefix = "--studio-test-root=";
                    if (argument.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        configured = argument[prefix.Length..];
                        break;
                    }
                }
            }
            if (string.IsNullOrWhiteSpace(configured)) return string.Empty;
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured.Trim()));
            string? drive = Path.GetPathRoot(root);
            if (string.IsNullOrWhiteSpace(drive)
                || root.Equals(Path.TrimEndingDirectorySeparator(drive), StringComparison.OrdinalIgnoreCase))

                throw new InvalidOperationException("MEDIATOOLS_TEST_ROOT 必须指向专用测试目录，不能是磁盘根目录。");
            if (File.Exists(root)) throw new InvalidOperationException("MEDIATOOLS_TEST_ROOT 必须是目录，不能是文件路径。");
            string[] protectedRoots =
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                AppContext.BaseDirectory
            };
            foreach (string protectedPath in protectedRoots)
            {
                if (string.IsNullOrWhiteSpace(protectedPath)) continue;
                string fullProtected = Path.TrimEndingDirectorySeparator(Path.GetFullPath(protectedPath));
                if (IsSameOrWithin(root, fullProtected) || IsSameOrWithin(fullProtected, root))
                    throw new InvalidOperationException("MEDIATOOLS_TEST_ROOT 不能与正式配置、公共数据或程序目录重叠。");
            }
            for (string? cursor = root; cursor is not null; cursor = Path.GetDirectoryName(cursor))
            {
                if (Directory.Exists(cursor) && (File.GetAttributes(cursor) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("MEDIATOOLS_TEST_ROOT 路径不能包含符号链接或目录联接。");
            }
            return root;
        }

        private static bool IsSameOrWithin(string path, string root)
        {
            if (path.Equals(root, StringComparison.OrdinalIgnoreCase)) return true;
            return path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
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
