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
            string basePath = customDestination ?? automaticDestination;
            if (!Path.IsPathFullyQualified(basePath)) throw new ArgumentException("目的地必须是完整路径。", nameof(customDestination));
            basePath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(basePath));
            string safe = Sanitize(suffix);
            string final = basePath;
            if (safe.Length > 0)
            {
                // 盘根没有可追加的文件夹名；在该盘根下建立项目文件夹。
                final = Path.GetFileName(basePath).Length == 0
                    ? Path.Combine(basePath, IsReservedName(safe) ? "_" + safe : safe) : basePath + "_" + safe;
                if (Path.GetFileName(final).Length > 255) throw new ArgumentException("项目名称过长，请缩短后缀。", nameof(suffix));
            }
            return new(final, customDestination is not null || safe.Length > 0 ? final : null);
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
