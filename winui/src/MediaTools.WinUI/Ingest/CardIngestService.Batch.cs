#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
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
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_ROOT"))) return null;
            if (!Directory.Exists(_dataDirectory)) return null;
            EnsureNoLinks(_dataDirectory);
            var latest = Directory.EnumerateFiles(_dataDirectory, "收卡记录-*.json")
                .Select(path =>
                {
                    EnsureNoLinks(path);
                    using var input = File.OpenRead(path);
                    using var record = JsonDocument.Parse(input);
                    return new { Path = path, StartedAt = record.RootElement.GetProperty("StartedAt").GetDateTimeOffset() };
                }).OrderByDescending(record => record.StartedAt).FirstOrDefault();
            // 写任务会重存旧批次，不能把修改时间当批次时间；任一时间记录损坏均显式报错，不猜成功。
            return latest is null ? null : await LoadManifestAsync(latest.Path).ConfigureAwait(false);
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
                && parts.Length >= 4
                && parts[0].Equals("PRIVATE", StringComparison.OrdinalIgnoreCase)
                && parts[1].Equals("M4ROOT", StringComparison.OrdinalIgnoreCase)
                && parts[2].Equals("THMBNL", StringComparison.OrdinalIgnoreCase))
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
