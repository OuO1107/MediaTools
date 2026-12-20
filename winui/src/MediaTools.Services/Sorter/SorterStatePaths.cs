#nullable enable

using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using MediaTools.Core.Logging;

namespace MediaTools.Modules.Sorter
{
    /// <summary>
    /// 整理状态（批次清单 / 逐文件报告 / 位置记录）的落盘位置：
    /// <c>%LOCALAPPDATA%\MediaTools\sorter-state\&lt;rootKey&gt;\{batches,reports,locations}</c>。
    ///
    /// <para><b>为什么必须搬出素材根</b>：改造前这三类记录分别写进用户素材目录里的
    /// <c>_orientation_sort_batches</c>、<c>_orientation_sort_reports</c>、
    /// <c>_extension_sort_results</c>，用户一打开素材盘就看到三个下划线垃圾夹。
    /// 现在统一按“根路径哈希”索引到本机应用数据目录，素材目录里只剩原件与定版归类夹，
    /// 而一键撤销 / MD 与 JSON 报告 / 运行日志仍然照常工作（记录内容与校验逻辑一字未改）。</para>
    ///
    /// <para><b>rootKey</b>：对规范化后的素材根做 SHA-256，取前 16 位小写 hex。
    /// 同一根永远得到同一个目录；不同根互不覆盖。用哈希而不是路径名，是因为根名可能是中文、
    /// 可能超长、可能带非法字符，哈希天然安全且定长。</para>
    /// </summary>
    public static class SorterStatePaths
    {
        private const string OverrideEnvironment = "MEDIATOOLS_SORTER_STATE";
        private const string StateLeafName = "sorter-state";

        // 旧版留在素材根里的三个内部目录名：这里是唯一权威定义，
        // 迁移（SorterStateMigration）与收卡台投影（CardIngestService）都从这里取，不许再抄字面量。
        private const string LegacyBatchesFolder = "_orientation_sort_batches";
        private const string LegacyReportsFolder = "_orientation_sort_reports";
        private const string LegacyLocationsFolderName = "_extension_sort_results";

        /// <summary>旧版“后缀整理结果”夹名（收卡台只读投影用它找老记录）。</summary>
        public const string LegacyLocationsFolder = LegacyLocationsFolderName;

        /// <summary>旧版内部夹名；仅用于“启动时优雅迁移”与二次扫描跳过，绝不再新建。</summary>
        public static readonly string[] LegacyFolders =
        {
            LegacyBatchesFolder, LegacyReportsFolder, LegacyLocationsFolderName
        };

        /// <summary>旧内部夹 → 现状态子目录。迁移动与收卡投影共用这一份，改名字只需改一处。</summary>
        public static readonly (string Legacy, Func<string, string> Target)[] LegacyMappings =
        {
            (LegacyBatchesFolder, Batches),
            (LegacyReportsFolder, Reports),
            (LegacyLocationsFolderName, Locations)
        };

        private static readonly object OverrideWarningGate = new();
        private static bool _overrideWarningLogged;

        /// <summary>
        /// 应用数据根：默认 <c>%LOCALAPPDATA%\MediaTools\sorter-state</c>（主人定版路径）。
        /// 环境变量 <c>MEDIATOOLS_SORTER_STATE</c> 可整体覆盖，仅用于自动化自测与便携部署；
        /// 正常运行时不设该变量，走的永远是定版路径。
        /// </summary>
        public static string StateRoot
        {
            get
            {
                string? configured = Environment.GetEnvironmentVariable(OverrideEnvironment);
                if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
                {
                    string path = (configured ?? string.Empty).Trim().Trim('"');
                    if (!IsValidOverride(path) || !global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(path))
                        throw new InvalidOperationException("隔离模式需要 TestRoot 内有效的 sorter-state 目录，不回退到正式状态目录。");
                    return SortManifestStore.CheckPath(global::MediaTools.Core.AppPaths.TestRoot, path, allowBatch: true);
                }
                if (!string.IsNullOrWhiteSpace(configured)) return ResolveOverride(configured!);
                return DefaultRoot;
            }
        }

        private static string DefaultRoot => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MediaTools", StateLeafName);

        /// <summary>
        /// 环境变量覆盖的护栏：撤销/清单数据被指到别处等于“用户以为能撤销却找不到记录”，
        /// 所以只接受「绝对路径 + 末段必须是 sorter-state + 不是驱动器根」的目录；
        /// 不满足就忽略并只告警一次，退回定版路径。
        /// 注：这里无法判断“是否位于某个素材根之下”（本层没有素材根清单），
        /// 但末段 `sorter-state` 与“不得是驱动器根”已经排除了“把用户素材目录直接当状态根”的误设。
        /// </summary>
        public static bool IsValidOverride(string fullPath)
        {
            string trimmed = Path.TrimEndingDirectorySeparator(fullPath);
            if (trimmed.Length == 0 || !Path.IsPathFullyQualified(trimmed)) return false;
            string? root = Path.GetPathRoot(trimmed);
            if (string.IsNullOrEmpty(root)) return false;
            // 驱动器根（D:\）或 UNC 共享根不接受。
            if (trimmed.Equals(Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase)) return false;
            return string.Equals(Path.GetFileName(trimmed), StateLeafName, StringComparison.OrdinalIgnoreCase);
        }

        private static string ResolveOverride(string configured)
        {
            string candidate;
            try { candidate = Path.GetFullPath(configured.Trim().Trim('"')); }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                WarnIgnored(configured, error.Message);
                return DefaultRoot;
            }
            if (IsValidOverride(candidate)) return candidate;
            WarnIgnored(configured, "必须是绝对路径、末段名为 sorter-state，且不能是驱动器根");
            return DefaultRoot;
        }

        private static void WarnIgnored(string configured, string reason)
        {
            lock (OverrideWarningGate)
            {
                if (_overrideWarningLogged) return;
                _overrideWarningLogged = true;
            }
            AppLog.Warn("Sorter", "忽略 " + OverrideEnvironment + "=" + configured + "：" + reason + "；已退回定版状态目录。");
        }

        /// <summary>把素材根规范化成稳定的比较键；只用于算哈希，绝不写盘。</summary>
        public static string NormalizeRoot(string root)
        {
            string full = Path.GetFullPath(root);
            string trimmed = Path.TrimEndingDirectorySeparator(full);
            return trimmed.ToLowerInvariant();
        }

        /// <summary>素材根 → 16 位十六进制索引。</summary>
        public static string RootKey(string root)
        {
            byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(NormalizeRoot(root)));
            return Convert.ToHexString(digest).ToLowerInvariant()[..16];
        }

        /// <summary>某一素材根的状态根。</summary>
        public static string ForRoot(string root) => Path.Combine(StateRoot, RootKey(root));

        private static string StateDirectory(string root, string name)
        {
            string path = Path.Combine(ForRoot(root), name);
            return global::MediaTools.Core.AppPaths.IsTestIsolationEnabled ? SortManifestStore.CheckStatePath(path) : path;
        }

        /// <summary>整理清单（可撤销批次）目录。</summary>
        public static string Batches(string root) => StateDirectory(root, "batches");

        /// <summary>逐文件报告目录。</summary>
        public static string Reports(string root) => StateDirectory(root, "reports");

        /// <summary>快速模式位置记录目录。</summary>
        public static string Locations(string root) => StateDirectory(root, "locations");
    }

    /// <summary>
    /// 整理报告统一落盘位置：<c>%APPDATA%\MediaTools\reports\yyyyMMdd\</c>。
    /// 隔离自测映射到 <c>TestRoot\Roaming\MediaTools\reports</c>，不会污染真实 AppData，也不写入素材目录。
    /// </summary>
    public static class SorterReportPaths
    {
        public const string FolderName = "reports";

        public static string ReportsRoot
        {
            get
            {
                string appData = global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
                    ? Path.Combine(global::MediaTools.Core.AppPaths.TestRoot, "Roaming")
                    : Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                if (string.IsNullOrWhiteSpace(appData))
                    throw new IOException("无法定位 AppData 目录，整理报告未生成。");
                return Check(Path.Combine(appData, "MediaTools", FolderName));
            }
        }

        public static string ForDate(DateTimeOffset date) =>
            Check(Path.Combine(ReportsRoot, date.ToString("yyyyMMdd", CultureInfo.InvariantCulture)));

        public static string Today => ForDate(DateTimeOffset.Now);

        public static string EnsureToday() => EnsureDirectory(Today);

        public static string EnsureDirectory(string directory)
        {
            directory = Check(directory);
            Directory.CreateDirectory(directory);
            return Check(directory);
        }

        public static string NewPath(string directory, string prefix, string extension)
        {
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)
                + "_" + Guid.NewGuid().ToString("N");
            return Check(Path.Combine(directory, prefix + "_" + stamp + extension));
        }

        internal static string Check(string path)
        {
            string full = SortManifestStore.AbsolutePath(path);
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
                return SortManifestStore.CheckPath(global::MediaTools.Core.AppPaths.TestRoot, full, allowBatch: true);
            for (string? current = full; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            {
                try
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("报告路径经过重解析点：" + current);
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
            return full;
        }
    }
}
