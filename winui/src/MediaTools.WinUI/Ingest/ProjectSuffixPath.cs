#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Text;
using MediaTools.Services.Ingest;

namespace MediaTools.WinUI.Ingest
{
    internal readonly record struct IngestDestination(string FinalPath, string? ExplicitDestination);

    /// <summary>只组合页面已选路径；文件系统校验与复制仍由既有服务执行。</summary>
    internal static class ProjectSuffixPath
    {
        public static string Sanitize(string? suffix)
        {
            try
            {
                return IngestNativeBridge.Execute<IngestNativeBridge.SuffixSanitizeRequest, IngestNativeBridge.SuffixSanitizeResponse>(
                    "ingest.suffix.sanitize", new IngestNativeBridge.SuffixSanitizeRequest { Suffix = suffix }).Suffix;
            }
            catch (IngestNativeBridge.NativeIngestException error)
            {
                throw new ArgumentException(error.Message, nameof(suffix));
            }
        }

        public static IngestDestination Resolve(string automaticDestination, string? customDestination, string? suffix)
        {
            if (!Path.IsPathFullyQualified(automaticDestination)) throw new ArgumentException("自动目的地必须是完整路径。", nameof(automaticDestination));
            string automatic = Path.TrimEndingDirectorySeparator(Path.GetFullPath(automaticDestination));
            string? custom = null;
            if (customDestination is not null)
            {
                if (!Path.IsPathFullyQualified(customDestination)) throw new ArgumentException("目的地必须是完整路径。", nameof(customDestination));
                custom = Path.TrimEndingDirectorySeparator(Path.GetFullPath(customDestination));
            }
            try
            {
                var response = IngestNativeBridge.Execute<IngestNativeBridge.SuffixResolveRequest, IngestNativeBridge.SuffixResolveResponse>(
                    "ingest.suffix.resolve", new IngestNativeBridge.SuffixResolveRequest
                    {
                        Automatic = automatic,
                        Custom = custom,
                        Suffix = suffix
                    });
                return new IngestDestination(response.FinalPath, response.ExplicitDestination);
            }
            catch (IngestNativeBridge.NativeIngestException error)
            {
                throw new ArgumentException(error.Message, nameof(suffix));
            }
        }

        public static string ExtractPersistentRoot(string pickedPath, out string? oneOffDestination)
        {
            if (string.IsNullOrWhiteSpace(pickedPath) || !Path.IsPathFullyQualified(pickedPath))
                throw new ArgumentException("目的地必须是完整路径。", nameof(pickedPath));
            string full = Path.GetFullPath(pickedPath);
            try
            {
                var response = IngestNativeBridge.Execute<IngestNativeBridge.ExtractRootRequest, IngestNativeBridge.ExtractRootResponse>(
                    "ingest.suffix.extractroot", new IngestNativeBridge.ExtractRootRequest { Picked = full });
                oneOffDestination = response.OneOff;
                return response.Root;
            }
            catch (IngestNativeBridge.NativeIngestException error)
            {
                throw new ArgumentException(error.Message, nameof(pickedPath));
            }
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

        // 末件发布后的取消要保留在历史清单中。后续全批复验通过后，以最新的校验结果展示完成态。
        public static bool IsSuccessful(IngestSession session) => session.AllCopied && !session.SourceChanged
            && (!session.Cancelled || (session.VerifiedAfterCancellation && session.AllVerified))
            && !session.ReadOnly && session.ManifestError.Length == 0 && session.LocationError.Length == 0
            && session.SortProjectionError.Length == 0 && session.VerificationError.Length == 0
            && session.VerificationState is not (IngestVerificationState.Failed or IngestVerificationState.Incomplete or IngestVerificationState.Running)
            && !session.Files.Any(HasProblem) && !CanContinueSorting(session);

        public static string? ActualDestination(IngestSession session, string? selected) => session.Directories
            .FirstOrDefault(directory => string.Equals(directory, selected, StringComparison.OrdinalIgnoreCase))
            ?? session.Directories.LastOrDefault();
    }
}
