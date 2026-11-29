#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MediaTools.WinUI.Ingest
{
    internal sealed record IngestOptions(bool CopyXml = false, bool CopyAndSort = true);

    internal sealed partial class CardIngestService
    {
        private readonly string _dataDirectory;

        internal Task PersistAsync(IngestSession session) => SaveManifestsAsync(session);

        public Task<IngestSession?> LoadLatestAsync() => Task.Run(async () =>
        {
            if (!Directory.Exists(_dataDirectory)) return null;
            EnsureNoLinks(_dataDirectory);
            string? latest = Directory.EnumerateFiles(_dataDirectory, "收卡记录-*.json")
                .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
            // 最新记录损坏时显式报错，不悄悄展示更老批次的成功结果。
            return latest is null ? null : await LoadManifestAsync(latest).ConfigureAwait(false);
        });

        private static string[] Parts(string relative) => relative.Replace('\\', '/').Split('/');

        private static bool IsSystemPath(string relative)
        {
            string[] parts = Parts(relative);
            bool Is(int index, string value) => parts.Length > index
                && parts[index].Equals(value, StringComparison.OrdinalIgnoreCase);
            return Is(0, "AVF_INFO") || Is(0, "System Volume Information")
                || (Is(0, "PRIVATE") && Is(1, "DATABASE"))
                || (parts.Length == 3 && Is(0, "PRIVATE") && Is(1, "SONY") && Is(2, "SONYCARD.IND"));
        }

        private static bool SkipAttachment(IngestSession session, string relative)
        {
            string[] parts = Parts(relative);
            if (Path.GetExtension(relative).Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                && parts.Take(parts.Length - 1).Any(part => part.Equals("THMBNL", StringComparison.OrdinalIgnoreCase)))
            {
                session.SkippedThumbnails++;
                return true;
            }
            if (!session.Options.CopyXml && Path.GetExtension(relative).Equals(".xml", StringComparison.OrdinalIgnoreCase))
            {
                session.SkippedXml++;
                return true;
            }
            return false;
        }

        private static void CountSkippedSystemFiles(IngestSession session, string directory, CancellationToken cancellation)
        {
            try
            {
                foreach (string path in Directory.EnumerateFileSystemEntries(directory))
                {
                    cancellation.ThrowIfCancellationRequested();
                    var attributes = File.GetAttributes(path);
                    if ((attributes & FileAttributes.Directory) != 0 && (attributes & FileAttributes.ReparsePoint) == 0)
                        CountSkippedSystemFiles(session, path, cancellation);
                    else session.SkippedSystem++;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Windows 受保护系统目录可能拒绝枚举；不读内容，不伪造其中的文件个数。
                session.SkippedSystemUncountedDirectories++;
            }
        }
    }
}
