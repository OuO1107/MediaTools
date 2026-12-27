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
    /// <para><b>放置说明（终验审查 2.4 复核结论）</b>：曾评估下沉到 <c>MediaTools.Core</c>，
    /// 但本类签名依赖 <see cref="MediaOrientation"/> / <see cref="MediaOrientationText"/>，
    /// 而 Core 是被 Modules 引用的下层——下沉会形成 Core→Modules 的反向依赖、旧 WPF 工程直接编译失败。
    /// 因此保留在 Modules：<b>本文件被 Modules 自动包含、又被 MediaTools.Services 以 Link 双重编译，
    /// 任何改动都要两边一起验证</b>（命名规则本身仍只有这一份实现）。</para>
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
        public const string DefaultHorizontalFolderName = "横版素材";
        public const string DefaultVerticalFolderName = "竖版素材";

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
        public static string CategoryFolderName(string batchNameOrPath, MediaOrientation category,
            string? horizontalFolderName = null, string? verticalFolderName = null)
            => BaseName(batchNameOrPath) + CategoryFolderSuffix(category, horizontalFolderName, verticalFolderName);

        /// <summary>图片归类夹名：基名 + 小写后缀（<c>261207arw</c>）；一个后缀一个夹，不分方向。</summary>
        public static string ExtensionFolderName(string batchNameOrPath, string filePath)
            => BaseName(batchNameOrPath) + Path.GetExtension(filePath).TrimStart('.').ToLowerInvariant();

        /// <summary>
        /// 归类夹名（不含基名）是否等于某个视频桶名。用于二次扫描跳过已归类的目录。
        /// </summary>
        public static bool IsVideoBucketSuffix(string folderName, string? horizontalFolderName = null,
            string? verticalFolderName = null)
        {
            if (string.IsNullOrEmpty(folderName)) return false;
            foreach (MediaOrientation value in new[]
            {
                MediaOrientation.Horizontal, MediaOrientation.Vertical, MediaOrientation.Square
            })
            {
                if (folderName.EndsWith(CategoryFolderSuffix(value, horizontalFolderName, verticalFolderName),
                    StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        public static string CategoryFolderSuffix(MediaOrientation category, string? horizontalFolderName = null,
            string? verticalFolderName = null)
            => category switch
            {
                MediaOrientation.Horizontal => NormalizeFolderName(horizontalFolderName, DefaultHorizontalFolderName),
                MediaOrientation.Vertical => NormalizeFolderName(verticalFolderName, DefaultVerticalFolderName),
                _ => MediaOrientationText.FolderName(category)
            };

        public static string NormalizeFolderName(string? value, string fallback)
            => TryNormalizeFolderName(value, out string normalized, out _) ? normalized : fallback;

        /// <summary>横竖版目标夹名一次规范化，供扫描签名与整理执行共用。</summary>
        public static (string Horizontal, string Vertical) NormalizeOrientationFolderNames(
            string? horizontalFolderName, string? verticalFolderName)
            => (NormalizeFolderName(horizontalFolderName, DefaultHorizontalFolderName),
                NormalizeFolderName(verticalFolderName, DefaultVerticalFolderName));

        /// <summary>
        /// 设置文件加载口径：非法名回落默认值。不含 Windows 保留名检查，与历史加载规则一致；
        /// 保存与整理执行仍走 <see cref="TryNormalizeFolderName"/>。
        /// </summary>
        public static string CoerceFolderName(string? value, string fallback)
        {
            string name = (value ?? string.Empty).Trim();
            if (name.Length == 0 || name.Length > 255 || name is "." or ".."
                || name.EndsWith(" ", StringComparison.Ordinal) || name.EndsWith(".", StringComparison.Ordinal))
                return fallback;
            foreach (char character in name)
                if (char.IsControl(character) || "<>:\"/\\|?*".Contains(character)) return fallback;
            return name;
        }

        public static bool TryNormalizeFolderName(string? value, out string normalized, out string error)
        {
            normalized = (value ?? string.Empty).Trim();
            error = string.Empty;
            if (normalized.Length == 0)
            {
                error = "子文件夹名不能为空。";
                return false;
            }
            if (normalized.Length > 255)
            {
                error = "子文件夹名不能超过 255 个字符。";
                return false;
            }
            if (normalized is "." or ".." || normalized.EndsWith(" ", StringComparison.Ordinal)
                || normalized.EndsWith(".", StringComparison.Ordinal))
            {
                error = "子文件夹名不能使用 . / ..，也不能以空格或句点结尾。";
                return false;
            }
            foreach (char character in normalized)
            {
                if (char.IsControl(character) || "<>:\"/\\|?*".Contains(character))
                {
                    error = "子文件夹名不能包含 \\ / : * ? \" < > | 或控制字符。";
                    return false;
                }
            }
            if (IsReservedName(normalized))
            {
                error = "子文件夹名不能使用 Windows 保留名称。";
                return false;
            }
            return true;
        }

        private static bool IsReservedName(string name)
        {
            string stem = name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
            return stem is "CON" or "PRN" or "AUX" or "NUL"
                || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                    && "123456789¹²³".Contains(stem[3]));
        }
    }
}
