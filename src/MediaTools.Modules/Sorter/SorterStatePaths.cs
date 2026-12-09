#nullable enable

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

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
    /// 而一键撤销 / CSV 报告 / 运行日志仍然照常工作（记录内容与校验逻辑一字未改）。</para>
    ///
    /// <para><b>rootKey</b>：对规范化后的素材根做 SHA-256，取前 16 位小写 hex。
    /// 同一根永远得到同一个目录；不同根互不覆盖。用哈希而不是路径名，是因为根名可能是中文、
    /// 可能超长、可能带非法字符，哈希天然安全且定长。</para>
    /// </summary>
    public static class SorterStatePaths
    {
        /// <summary>
        /// 应用数据根：默认 <c>%LOCALAPPDATA%\MediaTools\sorter-state</c>（主人定版路径）。
        /// 环境变量 <c>MEDIATOOLS_SORTER_STATE</c> 可整体覆盖，仅用于自动化自测与便携部署；
        /// 正常运行时不设该变量，走的永远是定版路径。
        /// </summary>
        public static string StateRoot
        {
            get
            {
                string? configured = Environment.GetEnvironmentVariable("MEDIATOOLS_SORTER_STATE");
                if (!string.IsNullOrWhiteSpace(configured)) return Path.GetFullPath(configured!);
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MediaTools", "sorter-state");
            }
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

        /// <summary>整理清单（可撤销批次）目录。</summary>
        public static string Batches(string root) => Path.Combine(ForRoot(root), "batches");

        /// <summary>逐文件 CSV 报告目录。</summary>
        public static string Reports(string root) => Path.Combine(ForRoot(root), "reports");

        /// <summary>快速模式位置记录目录。</summary>
        public static string Locations(string root) => Path.Combine(ForRoot(root), "locations");

        /// <summary>
        /// 旧版留在素材根里的三个内部目录名。仅用于“启动时优雅迁移”和“二次扫描跳过”，
        /// 绝不再新建。
        /// </summary>
        public static readonly string[] LegacyFolders =
        {
            "_orientation_sort_batches", "_orientation_sort_reports", "_extension_sort_results"
        };

        public static bool IsLegacyFolder(string name)
        {
            foreach (string folder in LegacyFolders)
                if (name.Equals(folder, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
    }
}
