#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Text;

namespace MediaTools.WinUI.Ingest
{
    internal readonly record struct IngestDestination(string FinalPath, string? ExplicitDestination);

    /// <summary>只组合页面已选路径；文件系统校验与复制仍由既有服务执行。</summary>
    internal static class ProjectSuffixPath
    {
        public static string Sanitize(string? suffix)
        {
            var result = new StringBuilder();
            foreach (char character in suffix ?? string.Empty)
            {
                bool invalid = char.IsControl(character) || "<>:\"/\\|?*".Contains(character);
                char safe = invalid ? '_' : character;
                if (safe != '_' || result.Length == 0 || result[^1] != '_') result.Append(safe);
            }
            return result.ToString().Trim().Trim('.', ' ', '_').Trim();
        }

        public static IngestDestination Resolve(string automaticDestination, string? customDestination, string? suffix)
        {
            if (!Path.IsPathFullyQualified(automaticDestination)) throw new ArgumentException("自动目的地必须是完整路径。", nameof(automaticDestination));
            string automatic = Path.TrimEndingDirectorySeparator(Path.GetFullPath(automaticDestination));
            string automaticMonth = Path.GetFileName(Path.GetDirectoryName(automatic) ?? string.Empty);
            string automaticDay = Path.GetFileName(automatic);
            bool automaticHasDate = IsDigits(automaticMonth, 4) && IsDigits(automaticDay, 6);
            string safe = Sanitize(suffix);
            if (customDestination is null)
            {
                string final = automatic;
                if (safe.Length > 0)
                {
                    // 盘根没有可追加的文件夹名；在该盘根下建立项目文件夹。
                    final = Path.GetFileName(automatic).Length == 0
                        ? Path.Combine(automatic, IsReservedName(safe) ? "_" + safe : safe) : automatic + "_" + safe;
                    if (Path.GetFileName(final).Length > 255) throw new ArgumentException("项目名称过长，请缩短后缀。", nameof(suffix));
                }
                return new(final, safe.Length > 0 ? final : null);
            }
            if (!Path.IsPathFullyQualified(customDestination)) throw new ArgumentException("目的地必须是完整路径。", nameof(customDestination));
            string selected = Path.TrimEndingDirectorySeparator(Path.GetFullPath(customDestination));
            if (IsResolvedDateDestination(selected))
            {
                string leaf = Path.GetFileName(selected);
                if (safe.Length > 0 && IsDigits(leaf, 6))
                {
                    string withSuffix = selected + "_" + safe;
                    if (Path.GetFileName(withSuffix).Length > 255) throw new ArgumentException("项目名称过长，请缩短后缀。", nameof(suffix));
                    return new(withSuffix, withSuffix);
                }
                // 已带日期与项目后缀的完整目的地原样复用，重拷或重复解析不叠加后缀。
                return new(selected, selected);
            }
            string finalPath = selected;
            if (automaticHasDate)
            {
                string dayName = automaticDay + (safe.Length > 0 ? "_" + safe : string.Empty);
                if (dayName.Length > 255) throw new ArgumentException("项目名称过长，请缩短后缀。", nameof(suffix));
                finalPath = Path.Combine(selected, automaticMonth, dayName);
            }
            else if (safe.Length > 0)
            {
                finalPath = Path.GetFileName(selected).Length == 0
                    ? Path.Combine(selected, IsReservedName(safe) ? "_" + safe : safe) : selected + "_" + safe;
                if (Path.GetFileName(finalPath).Length > 255) throw new ArgumentException("项目名称过长，请缩短后缀。", nameof(suffix));
            }
            return new(finalPath, finalPath);
        }

        /// <summary>
        /// 从用户在收卡台选择的路径提取应持久化的收卡默认根目录：
        /// 选常规根目录（如 F:\小梁素材\视频素材）时直接作为默认根目录持久化且不再挂临时覆盖；
        /// 选已展开的日期目录（如 ...\2612\261225 或 ...\261225_项目）时，保留本次一次性覆盖，并提取上两级作为默认根目录。
        /// </summary>
        public static string ExtractPersistentRoot(string pickedPath, out string? oneOffDestination)
        {
            if (string.IsNullOrWhiteSpace(pickedPath) || !Path.IsPathFullyQualified(pickedPath))
                throw new ArgumentException("目的地必须是完整路径。", nameof(pickedPath));
            string full = Path.GetFullPath(pickedPath);
            string normalized = Path.GetPathRoot(full) is string root && string.Equals(full, root, StringComparison.OrdinalIgnoreCase)
                ? full
                : Path.TrimEndingDirectorySeparator(full);
            if (IsResolvedDateDestination(normalized))
            {
                oneOffDestination = normalized;
                string? monthDir = Path.GetDirectoryName(normalized);
                string? baseRoot = monthDir is null ? null : Path.GetDirectoryName(monthDir);
                return string.IsNullOrWhiteSpace(baseRoot) ? normalized : baseRoot;
            }
            oneOffDestination = null;
            return normalized;
        }

        private static bool IsDigits(string value, int length)
        {
            if (value.Length != length) return false;
            foreach (char character in value)
                if (character < '0' || character > '9') return false;
            return true;
        }

        private static bool IsResolvedDateDestination(string path)
        {
            string leaf = Path.GetFileName(path);
            string parent = Path.GetFileName(Path.GetDirectoryName(path) ?? string.Empty);
            if (!IsDigits(parent, 4)) return false;
            if (IsDigits(leaf, 6)) return true;
            return leaf.Length > 7 && IsDigits(leaf[..6], 6) && leaf[6] == '_';
        }

        private static bool IsReservedName(string name)
        {
            string stem = name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
            return stem is "CON" or "PRN" or "AUX" or "NUL"
                || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                    && "123456789¹²³".Contains(stem[3]));
        }
    }

    /// <summary>页面的成功、异常与恢复入口共用同一套真实结果判定。</summary>
    internal static class IngestResultPresentation
    {
        public static bool HasProblem(IngestFile file) => file.State is IngestState.Failed or IngestState.Conflict or IngestState.Cancelled or IngestState.Unsupported or IngestState.Missing or IngestState.Corrupt
            || file.Error.Length > 0 || file.SortError.Length > 0;

        public static bool CanContinueSorting(IngestSession session) => session.Options.CopyAndSort && !session.ReadOnly
            && session.SortProjectionError.Length == 0 && session.LocationError.Length == 0 && session.ManifestError.Length == 0
            && !session.Files.Any(file => file.State == IngestState.Corrupt)
            && session.Files.Any(file => file.IsCopied && !file.SortHandled);

        public static double RetainedCopyPercent(IngestSession session)
        {
            long total = session.Files.Where(file => !file.IsDirectory).Sum(file => Math.Max(0, file.SourceSize));
            long copied = session.Files.Where(file => file.IsCopied).Sum(file => Math.Max(0, file.SourceSize));
            return total > 0 ? Math.Clamp(100.0 * copied / total, 0, 100) : session.AllCopied ? 100 : 0;
        }

        public static bool IsSuccessful(IngestSession session) => session.AllCopied && !session.Cancelled && !session.SourceChanged
            && !session.ReadOnly && session.ManifestError.Length == 0 && session.LocationError.Length == 0
            && session.SortProjectionError.Length == 0 && session.VerificationError.Length == 0
            && session.VerificationState is not (IngestVerificationState.Failed or IngestVerificationState.Incomplete or IngestVerificationState.Running)
            && !session.Files.Any(HasProblem) && !CanContinueSorting(session);

        public static string? ActualDestination(IngestSession session, string? selected) => session.Directories
            .FirstOrDefault(directory => string.Equals(directory, selected, StringComparison.OrdinalIgnoreCase))
            ?? session.Directories.LastOrDefault();
    }
}
