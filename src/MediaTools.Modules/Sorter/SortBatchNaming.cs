#nullable enable

using System;
using System.IO;
using System.Text.RegularExpressions;

namespace MediaTools.Modules.Sorter
{
    /// <summary>
    /// 主人定版的归类文件夹命名：<c>批次文件夹名 + 归类名</c>，直接相连，中间不加空格，
    /// 也绝不带 <c> - 副本 </c>。
    ///
    /// <para><b>为什么要剥掉脏尾巴</b>：资源管理器把同名文件夹复制到同一父目录时会自动改名成
    /// <c>261207 - 副本</c>。改造前 <c>BuildDestination</c> 直接拿 <see cref="DirectoryInfo.Name"/>
    /// 去拼目标目录，于是脏名被原样带进 <c>261207 - 副本arw</c>；同时日期分组正则
    /// <c>^\d{4,6}$</c> 对脏名不成立，自动日期分组整体失效。</para>
    ///
    /// <para>本类只做字符串运算，不读文件系统，便于自测与收卡台投影复用。</para>
    /// </summary>
    public static class SortBatchNaming
    {
        /// <summary>前导批次号：日期型批次名（261207 / 2612 / 20261207 之类）取前 4–6 位数字。</summary>
        private static readonly Regex LeadingBatchNumber = new(@"^(\d{4,6})(?!\d)", RegexOptions.CultureInvariant);

        /// <summary>资源管理器重名尾巴：<c> - 副本</c>、<c> - 副本 (2)</c>、<c> - Copy</c>、<c> (3)</c>。</summary>
        private static readonly Regex DuplicateTail = new(
            @"(\s*-\s*副本(\s*\(\d+\))?|\s*-\s*Copy(\s*\(\d+\))?|\s*\(\d+\)|\s*（\d+）)+\s*$",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        /// <summary>
        /// 取批次基名。传入的应是批次文件夹本身的名字或完整路径。
        /// 例：<c>261207 - 副本</c> → <c>261207</c>；<c>261207</c> → <c>261207</c>；
        /// <c>花絮 - 副本</c> → <c>花絮</c>。
        /// </summary>
        public static string BaseName(string? batchNameOrPath)
        {
            if (string.IsNullOrWhiteSpace(batchNameOrPath)) return string.Empty;
            string name = batchNameOrPath!;
            // 允许直接传路径：取最后一段目录名。
            if (name.IndexOf('\\') >= 0 || name.IndexOf('/') >= 0)
                name = new DirectoryInfo(Path.TrimEndingDirectorySeparator(name)).Name;
            name = name.Trim();
            if (name.Length == 0) return string.Empty;

            Match leading = LeadingBatchNumber.Match(name);
            if (leading.Success) return leading.Groups[1].Value;

            string stripped = DuplicateTail.Replace(name, string.Empty).Trim();
            return stripped.Length > 0 ? stripped : name;
        }

        /// <summary>视频归类夹名：基名 + 横/竖/方版素材（<c>261207横版素材</c>）。</summary>
        public static string CategoryFolderName(string batchNameOrPath, MediaOrientation category)
            => BaseName(batchNameOrPath) + MediaOrientationText.FolderName(category);

        /// <summary>图片归类夹名：基名 + 小写后缀（<c>261207arw</c>）；一个后缀一个夹，不分方向。</summary>
        public static string ExtensionFolderName(string batchNameOrPath, string filePath)
            => BaseName(batchNameOrPath) + Path.GetExtension(filePath).TrimStart('.').ToLowerInvariant();

        /// <summary>
        /// 归类夹名（不含基名）是否等于某个视频桶名。用于二次扫描跳过已归类的目录。
        /// </summary>
        public static bool IsVideoBucketSuffix(string folderName)
        {
            if (string.IsNullOrEmpty(folderName)) return false;
            foreach (MediaOrientation value in new[]
            {
                MediaOrientation.Horizontal, MediaOrientation.Vertical, MediaOrientation.Square
            })
            {
                if (folderName.EndsWith(MediaOrientationText.FolderName(value), StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
    }
}
