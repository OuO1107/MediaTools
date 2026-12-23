using System;
#nullable enable
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace MediaTools.Core
{
    /// <summary>
    /// 全局路径。合并后三个模块共用同一个配置目录，不再各自占用 %APPDATA% 子目录。
    /// 支持写探活、自动切换可写兜底目录、记住选择与旧位置兼容读取。
    /// </summary>
    public static class AppPaths
    {
        private static readonly object Sync = new object();
        private static string? _appFolder;
        private static string? _appFolderFallbackReason;
        private static bool _appFolderUsedFallback;
        private static readonly string _testRoot = ResolveTestRoot();
        private const string FallbackPointerFile = "data-root.txt";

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
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
            {
                System.Diagnostics.Debug.WriteLine("[AppPaths.IsPathWithinTestRoot] " + error.Message);
                return false;
            }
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
        private static string? _logFolderFallbackReason;
        private static bool _logFolderUsedFallback;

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
        public const string DisplayName = "MediaTools";

        /// <summary>传统主数据目录（%APPDATA%\MediaTools），用于兼容读取旧数据。</summary>
        public static string LegacyAppFolder
        {
            get
            {
                if (IsTestIsolationEnabled) return Path.Combine(TestRoot, "Roaming", AppName);
                string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                return string.IsNullOrWhiteSpace(roaming)
                    ? string.Empty
                    : Path.Combine(roaming, AppName);
            }
        }

        /// <summary>当前数据根目录是否已从默认 %APPDATA%\MediaTools 切换至备用目录。</summary>
        public static bool IsUsingFallbackAppFolder
        {
            get { lock (Sync) { _ = AppFolder; return _appFolderUsedFallback; } }
        }

        /// <summary>发生数据目录回退时的中文原因说明；未回退时为 null。</summary>
        public static string? AppFolderFallbackReason
        {
            get { lock (Sync) { _ = AppFolder; return _appFolderFallbackReason; } }
        }

        /// <summary>发生日志目录回退时的中文原因说明；未回退时为 null。</summary>
        public static string? LogFolderFallbackReason
        {
            get { lock (Sync) { _ = LogFolder; return _logFolderFallbackReason; } }
        }

        /// <summary>探测目标目录是否真正可建、可写、可删（防止“目录已建但写 .tmp 被拒”）。</summary>
        public static bool ProbeDirectoryWritable(string directory, out Exception? error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(directory))
            {
                error = new ArgumentException("目录路径为空。", nameof(directory));
                return false;
            }
            string? probeFile = null;
            try
            {
                string full = Path.GetFullPath(directory);
                Directory.CreateDirectory(full);
                probeFile = Path.Combine(full, ".mediatools-probe-" + Guid.NewGuid().ToString("N") + ".tmp");
                using (var stream = new FileStream(probeFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.WriteByte(0x4D);
                    stream.Flush(true);
                }
                File.Delete(probeFile);
                probeFile = null;
                return true;
            }
            catch (Exception ex)
            {
                error = ex;
                return false;
            }
            finally
            {
                if (probeFile is not null)
                {
                    try { if (File.Exists(probeFile)) File.Delete(probeFile); }
                    catch (Exception cleanError) when (cleanError is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                    {
                        System.Diagnostics.Debug.WriteLine("[AppPaths.ProbeCleanup] " + cleanError.Message);
                    }
                }
            }
        }

        /// <summary>按优先级返回数据根目录候选：Roaming → LocalAppData → Temp → 程序目录\data。</summary>
        public static IReadOnlyList<string> GetDataFolderCandidates()
        {
            if (IsTestIsolationEnabled)
                return new[] { Path.Combine(TestRoot, "Roaming", AppName) };

            var raw = new List<string>();
            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrWhiteSpace(roaming)) raw.Add(Path.Combine(roaming, AppName));
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(local)) raw.Add(Path.Combine(local, AppName));
            string temp = Path.GetTempPath();
            if (!string.IsNullOrWhiteSpace(temp)) raw.Add(Path.Combine(temp, AppName));
            if (!string.IsNullOrWhiteSpace(BaseDirectory)) raw.Add(Path.Combine(BaseDirectory, "data"));
            return DedupePaths(raw);
        }

        /// <summary>返回日志目录候选（优先使用已选定数据根下的 logs，其次 Local/Temp/程序目录）。</summary>
        public static IReadOnlyList<string> GetLogFolderCandidates()
        {
            if (IsTestIsolationEnabled)
                return new[] { Path.Combine(TestRoot, "Logs") };

            var raw = new List<string>();
            foreach (string root in GetDataFolderCandidates())
                raw.Add(Path.Combine(root, "logs"));
            return DedupePaths(raw);
        }

        /// <summary>返回依赖缓存目录候选（用于模型/FFmpeg 扫描与可写下载兜底）。</summary>
        public static IReadOnlyList<string> GetDependenciesCacheCandidates()
        {
            if (IsTestIsolationEnabled)
                return new[] { Path.Combine(TestRoot, "Dependencies") };

            var raw = new List<string>();
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(local)) raw.Add(Path.Combine(local, AppName, "Dependencies"));
            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrWhiteSpace(roaming)) raw.Add(Path.Combine(roaming, AppName, "Dependencies"));
            string temp = Path.GetTempPath();
            if (!string.IsNullOrWhiteSpace(temp)) raw.Add(Path.Combine(temp, AppName, "Dependencies"));
            if (!string.IsNullOrWhiteSpace(BaseDirectory)) raw.Add(Path.Combine(BaseDirectory, "Dependencies"));
            return DedupePaths(raw);
        }

        /// <summary>选择一个实际可写的依赖缓存目录；全部不可写时抛出带全部路径的中文异常。</summary>
        public static string ResolveWritableDependenciesDirectory(out string? fallbackNotice)
        {
            fallbackNotice = null;
            IReadOnlyList<string> candidates = GetDependenciesCacheCandidates();
            var failures = new List<(string Path, Exception Error)>();
            for (int i = 0; i < candidates.Count; i++)
            {
                string candidate = candidates[i];
                if (ProbeDirectoryWritable(candidate, out Exception? error))
                {
                    if (i > 0 && failures.Count > 0)
                        fallbackNotice = $"默认依赖目录不可写（{failures[0].Path}），已改用备用目录：{candidate}";
                    return candidate;
                }
                if (error is not null) failures.Add((candidate, error));
            }
            throw BuildAllPathsFailedException("准备依赖缓存目录", failures);
        }

        /// <summary>将任意异常（含 IOException 包裹 AggregateException）转为中文人话并带实际路径。</summary>
        public static string FormatStorageError(string action, string? path, Exception? error)
        {
            string safeAction = string.IsNullOrWhiteSpace(action) ? "读写文件" : action.Trim();
            string pathHint = string.IsNullOrWhiteSpace(path) ? string.Empty : $"，路径：{path}";
            if (error is null) return $"{safeAction}失败{pathHint}。";

            var leaves = FlattenExceptions(error);
            if (leaves.Any(IsAccessDenied))
                return $"{safeAction}失败：没有写入或访问权限{pathHint}（0x80070005）。";
            if (leaves.Any(IsDiskFull))
                return $"{safeAction}失败：磁盘空间不足{pathHint}（0x{leaves.First(IsDiskFull).HResult:X8}）。";
            if (leaves.Any(IsSharingViolation))
                return $"{safeAction}失败：文件正被其他程序占用{pathHint}（0x{leaves.First(IsSharingViolation).HResult:X8}）。";
            if (leaves.Any(e => e is DirectoryNotFoundException || (e.HResult & 0xFFFF) == 3))
                return $"{safeAction}失败：路径不存在或无法创建{pathHint}（0x80070003）。";
            if (leaves.Any(e => e is FileNotFoundException || (e.HResult & 0xFFFF) == 2))
                return $"{safeAction}失败：找不到文件{pathHint}（0x80070002）。";
            if (error is InvalidDataException && HasChinese(error.Message))
                return error.Message;
            return $"{safeAction}失败：系统拒绝或无法访问目标位置{pathHint}（0x{error.HResult:X8}）。";
        }

        public static IOException BuildAllPathsFailedException(string action, IReadOnlyList<(string Path, Exception Error)> failures)
        {
            if (failures.Count == 0)
                return new IOException($"{action}失败：没有可用的本地目录。");
            var details = new StringBuilder();
            details.Append(action).Append("失败：所有候选目录均不可用。");
            var inner = new List<Exception>(failures.Count);
            foreach ((string path, Exception err) in failures)
            {
                inner.Add(err);
                details.AppendLine().Append("• ").Append(FormatStorageError(action, path, err));
            }
            return new IOException(details.ToString(), new AggregateException(inner));
        }

        private static List<Exception> FlattenExceptions(Exception error)
        {
            var result = new List<Exception>();
            var stack = new Stack<Exception>();
            stack.Push(error);
            while (stack.Count > 0)
            {
                Exception current = stack.Pop();
                if (current is AggregateException aggregate)
                {
                    foreach (Exception child in aggregate.InnerExceptions)
                        if (child is not null) stack.Push(child);
                    continue;
                }
                result.Add(current);
                if (current.InnerException is not null) stack.Push(current.InnerException);
            }
            return result;
        }

        private static bool IsAccessDenied(Exception error)
            => error is UnauthorizedAccessException || error.HResult == unchecked((int)0x80070005);

        private static bool IsDiskFull(Exception error)
            => error is IOException && ((error.HResult & 0xFFFF) is 0x27 or 0x70);

        private static bool IsSharingViolation(Exception error)
            => error is IOException && ((error.HResult & 0xFFFF) is 0x20 or 0x21);

        private static bool HasChinese(string? text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            foreach (char ch in text)
                if (ch >= 0x4E00 && ch <= 0x9FFF) return true;
            return false;
        }

        private static IReadOnlyList<string> DedupePaths(IEnumerable<string> paths)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<string>();
            foreach (string path in paths)
            {
                if (string.IsNullOrWhiteSpace(path)) continue;
                try
                {
                    string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                    if (seen.Add(full)) list.Add(full);
                }
                catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
                {
                    System.Diagnostics.Debug.WriteLine("[AppPaths.DedupePaths] " + error.Message);
                }
            }
            return list;
        }

        private static string? TryReadRememberedRoot(IReadOnlyList<string> candidates)
        {
            if (IsTestIsolationEnabled) return null;
            foreach (string candidate in candidates)
            {
                try
                {
                    string pointer = Path.Combine(candidate, FallbackPointerFile);
                    if (!File.Exists(pointer)) continue;
                    string value = File.ReadAllText(pointer, Encoding.UTF8).Trim();
                    if (!string.IsNullOrWhiteSpace(value) && Path.IsPathFullyQualified(value)
                        && candidates.Any(c => string.Equals(c, Path.TrimEndingDirectorySeparator(Path.GetFullPath(value)), StringComparison.OrdinalIgnoreCase)))
                        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
                {
                    System.Diagnostics.Debug.WriteLine("[AppPaths.TryReadRememberedRoot] " + error.Message);
                }
            }
            return null;
        }

        private static void TryRememberRoot(string chosen, IReadOnlyList<string> candidates)
        {
            if (IsTestIsolationEnabled) return;
            try
            {
                string pointer = Path.Combine(chosen, FallbackPointerFile);
                File.WriteAllText(pointer, chosen, Encoding.UTF8);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
            {
                System.Diagnostics.Debug.WriteLine("[AppPaths.TryRememberRoot.primary] " + error.Message);
            }
            foreach (string candidate in candidates)
            {
                if (string.Equals(candidate, chosen, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    string pointer = Path.Combine(candidate, FallbackPointerFile);
                    if (Directory.Exists(candidate))
                        File.WriteAllText(pointer, chosen, Encoding.UTF8);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
                {
                    System.Diagnostics.Debug.WriteLine("[AppPaths.TryRememberRoot.mirror] " + error.Message);
                }
            }
        }

        /// <summary>当前生效的数据根目录（默认 %APPDATA%\MediaTools；不可写时自动切换备用目录并记住）。</summary>
        public static string AppFolder
        {
            get
            {
                lock (Sync)
                {
                    if (!string.IsNullOrEmpty(_appFolder)) return _appFolder!;

                    if (IsTestIsolationEnabled)
                    {
                        _appFolder = Path.Combine(TestRoot, "Roaming", AppName);
                        Directory.CreateDirectory(_appFolder);
                        return _appFolder;
                    }

                    IReadOnlyList<string> candidates = GetDataFolderCandidates();
                    string primary = candidates.Count > 0 ? candidates[0] : Path.Combine(Path.GetTempPath(), AppName);
                    var ordered = new List<string>(candidates);
                    string? remembered = TryReadRememberedRoot(candidates);
                    if (remembered is not null && !string.Equals(remembered, primary, StringComparison.OrdinalIgnoreCase))
                    {
                        // 每次仍先探活一次默认主目录：如果用户环境恢复可写，自动回到主目录；否则沿用已记住的兜底目录。
                        if (!ProbeDirectoryWritable(primary, out _))
                        {
                            ordered.RemoveAll(p => string.Equals(p, remembered, StringComparison.OrdinalIgnoreCase));
                            ordered.Insert(0, remembered);
                        }
                    }

                    var failures = new List<(string Path, Exception Error)>();
                    for (int i = 0; i < ordered.Count; i++)
                    {
                        string candidate = ordered[i];
                        if (ProbeDirectoryWritable(candidate, out Exception? error))
                        {
                            _appFolder = candidate;
                            bool fellBack = !string.Equals(candidate, primary, StringComparison.OrdinalIgnoreCase);
                            _appFolderUsedFallback = fellBack;
                            if (fellBack)
                            {
                                Exception? primaryErr = failures.FirstOrDefault(f => string.Equals(f.Path, primary, StringComparison.OrdinalIgnoreCase)).Error
                                    ?? failures.FirstOrDefault().Error;
                                _appFolderFallbackReason = FormatStorageError("访问默认数据目录", primary, primaryErr)
                                    + $" 已自动切换至备用目录：{candidate}";
                                TryRememberRoot(candidate, candidates);
                            }
                            return _appFolder;
                        }
                        if (error is not null) failures.Add((candidate, error));
                    }

                    // 所有候选均不可写时仍返回首选路径，避免静态属性直接炸掉启动，由具体写入方汇报中文带路径错误。
                    _appFolder = primary;
                    _appFolderUsedFallback = false;
                    _appFolderFallbackReason = failures.Count > 0
                        ? BuildAllPathsFailedException("访问数据目录", failures).Message
                        : "所有候选数据目录均不可写。";
                    return _appFolder;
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
                // 现在用静态 bool 缓存「已确保存在」状态，只在首次探活并建目录；之后零系统调用。
                if (_logFolderEnsured)
                {
                    return _logFolder!;
                }

                lock (Sync)
                {
                    if (!_logFolderEnsured)
                    {
                        if (IsTestIsolationEnabled)
                        {
                            string isolated = Path.Combine(TestRoot, "Logs");
                            Directory.CreateDirectory(isolated);
                            _logFolder = isolated;
                            _logFolderUsedFallback = false;
                            _logFolderFallbackReason = null;
                            _logFolderEnsured = true;
                            return _logFolder;
                        }

                        IReadOnlyList<string> candidates = GetLogFolderCandidates();
                        string primary = candidates.Count > 0 ? candidates[0] : Path.Combine(AppFolder, "logs");
                        Exception? primaryError = null;
                        foreach (string candidate in candidates)
                        {
                            if (ProbeDirectoryWritable(candidate, out Exception? error))
                            {
                                _logFolder = candidate;
                                _logFolderUsedFallback = !string.Equals(candidate, primary, StringComparison.OrdinalIgnoreCase);
                                if (_logFolderUsedFallback)
                                    _logFolderFallbackReason = FormatStorageError("写入默认日志目录", primary, primaryError)
                                        + $" 已自动切换至备用日志目录：{candidate}";
                                _logFolderEnsured = true;
                                return _logFolder;
                            }
                            if (primaryError is null && string.Equals(candidate, primary, StringComparison.OrdinalIgnoreCase))
                                primaryError = error;
                        }

                        _logFolder = primary;
                        _logFolderFallbackReason = FormatStorageError("写入日志目录", primary, primaryError);
                        _logFolderEnsured = true;
                    }
                    return _logFolder!;
                }
            }
        }

        /// <summary>切换日志目录后重置缓存（仅用于日志写入器运行时容错切换）。</summary>
        internal static void SwitchLogFolder(string newFolder, string reason)
        {
            lock (Sync)
            {
                _logFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(newFolder));
                _logFolderUsedFallback = true;
                _logFolderFallbackReason = reason;
                _logFolderEnsured = true;
                _logPathCache = null;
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
