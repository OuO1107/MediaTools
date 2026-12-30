#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using MediaTools.Modules.Sorter;
using MediaTools.Services.Ingest;

namespace MediaTools.WinUI.Ingest
{
    internal sealed record IngestSortCandidate(string Manifest, string Path);

    // 对既有整理记录只读投影；不修改其格式、动作状态、指纹或撤销记录。
    internal static class IngestFinalLocations
    {
        internal static StringComparer Comparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        internal static bool Within(string root, string path) => Path.IsPathFullyQualified(path)
            && Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path)) is string relative
            && relative != "." && relative != ".." && !Path.IsPathRooted(relative)
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);

        /// <summary>
        /// 记录是否属于本轮的“应用数据状态目录”：
        /// <c>%LOCALAPPDATA%\MediaTools\sorter-state\&lt;rootKey&gt;\{batches,locations}\...</c>。
        /// 整理记录搬出素材根后，不能再只靠“在素材根内”来判断归属。
        /// 路径异常时返回 false，并通过 <paramref name="failure"/> 把真实原因带出去——
        /// 静默判成“不属于本轮”会让收卡台少认一批记录却照样报成功。
        /// </summary>
        internal static bool InStateRoot(string root, string path, out string failure)
        {
            failure = string.Empty;
            try
            {
                string expected = Path.GetFullPath(SorterStatePaths.ForRoot(root));
                // 两种布局都要认：<key>\batches\<批次>\manifest.json 与 <key>\locations\results-*.json。
                string? current = Path.GetDirectoryName(Path.GetFullPath(path));
                for (int depth = 0; depth < 4 && !string.IsNullOrEmpty(current); depth++)
                {
                    if (Comparer.Equals(expected, current)) return true;
                    current = Path.GetDirectoryName(current);
                }
                return false;
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException
                or PathTooLongException or IOException or UnauthorizedAccessException)
            {
                failure = "状态目录归属判定失败：" + error.Message;
                return false;
            }
        }

        /// <summary>记录属于本轮（素材根内，或本根的 sorter-state 下）。</summary>
        internal static bool BelongsToRound(string root, string path, out string failure)
        {
            failure = string.Empty;
            return Within(root, path) || InStateRoot(root, path, out failure);
        }

        private sealed record Entry(string Kind, string Source, string Target, string State, string UndoState);

        internal static void Bind(IngestSession session, IngestFile file, string manifest)
        {
            if (!session.SortManifestPaths.Contains(manifest, Comparer)) session.SortManifestPaths.Add(manifest);
            if (!file.BoundManifests.Contains(manifest, Comparer)) file.BoundManifests.Add(manifest);
        }

        internal static void RememberCandidates(IngestSession session, SortResult result)
        {
            foreach (MediaFile media in result.Files)
            {
                IngestFile? file = session.Files.FirstOrDefault(item => item.BoundManifests.Contains(result.ManifestPath, Comparer)
                    && (Comparer.Equals(item.PublishedPath, media.Path) || item.FinalPaths.Contains(media.Path, Comparer)));
                if (file is null || media.Review || media.Category is MediaOrientation.Unknown or MediaOrientation.Review
                    || string.IsNullOrWhiteSpace(media.GroupFolder) || media.Error.Length > 0) continue;
                // 优先用服务算好的定版目标；退回时也走同一套命名（批次名 + 归类名）。
                string target = media.TargetPath.Length > 0 ? media.TargetPath
                    : Path.Combine(media.GroupFolder, media.IsVideo
                            ? SortBatchNaming.CategoryFolderName(media.GroupFolder, media.Category)
                            : SortBatchNaming.ExtensionFolderName(media.GroupFolder, media.Path),
                        string.IsNullOrEmpty(media.RelativePath) ? Path.GetFileName(media.Path) : media.RelativePath);
                if (File.Exists(target)) file.SortCandidates.Add(new(result.ManifestPath, target));
            }
        }

        internal static void Refresh(IngestSession session)
        {
            if (session.ReadOnly) return;
            session.SortProjectionError = string.Empty;
            var copied = session.Files.Where(file => file.IsCopied).ToArray();
            foreach (var file in copied) file.RepairablePaths.Clear();
            try
            {
                var request = new IngestNativeBridge.LocationsRefreshRequest
                {
                    ManifestPaths = session.SortManifestPaths.Distinct(Comparer).ToArray(),
                    Directories = session.Directories.ToArray(),
                    StateRoot = session.SortManifestPaths.Count > 0 ? SorterStatePaths.StateRoot : string.Empty,
                    Files = copied.Select(file => new IngestNativeBridge.LocationFileRequest
                    {
                        PublishedPath = file.PublishedPath,
                        PublishedIdentity = file.PublishedIdentity,
                        FinalPaths = file.FinalPaths.ToArray(),
                        BoundManifests = file.BoundManifests.ToArray(),
                        Candidates = file.SortCandidates
                            .Select(candidate => new IngestNativeBridge.LocationCandidateRequest { Manifest = candidate.Manifest, Path = candidate.Path })
                            .ToArray()
                    }).ToArray()
                };
                IngestNativeBridge.LocationsRefreshResponse response;
                try
                {
                    response = IngestNativeBridge.Execute<IngestNativeBridge.LocationsRefreshRequest, IngestNativeBridge.LocationsRefreshResponse>(
                        "ingest.locations.refresh", request);
                }
                catch (IngestNativeBridge.NativeIngestException error)
                {
                    throw new IOException(error.Message, error);
                }
                if (!response.Ok) throw new IOException(response.Error);
                for (int index = 0; index < copied.Length; index++)
                {
                    var file = copied[index];
                    var projection = response.Files[index];
                    file.FinalPaths.Clear();
                    file.FinalPaths.AddRange(projection.FinalPaths);
                    file.RepairablePaths.Clear();
                    foreach (string path in projection.RepairablePaths) file.RepairablePaths.Add(path);
                    if (!projection.Changed) continue;
                    file.Destination = projection.FinalPaths[0];
                    file.State = IngestState.Copied;
                    file.SourceSha256 = file.DestinationSha256 = string.Empty;
                    file.DestinationCreationTimeUtcTicks = file.DestinationLastWriteTimeUtcTicks = 0;
                    file.DestinationAttributes = 0;
                    if (session.VerificationState != IngestVerificationState.Skipped)
                    {
                        session.VerificationState = IngestVerificationState.Incomplete;
                        session.VerificationError = "历史批次的最终位置已更新，请核对原记录。";
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException)
            {
                foreach (var file in copied) file.RepairablePaths.Clear();
                session.SortProjectionError = error.Message;
                session.VerificationState = IngestVerificationState.Incomplete;
                session.VerificationError = "校验未完成：" + error.Message;
            }
        }
    }
}
