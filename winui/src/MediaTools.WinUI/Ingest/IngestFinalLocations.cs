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
            var paths = copied.ToDictionary(file => file, file => new HashSet<string>(new[] { file.PublishedPath }, Comparer));
            foreach (var file in copied) file.RepairablePaths.Clear();
            try
            {
                foreach (string manifest in session.SortManifestPaths.Distinct(Comparer))
                {
                    CardIngestService.RequireIsolatedPath(manifest);
                    CardIngestService.EnsureNoLinks(manifest);
                    using var stream = new FileStream(manifest, FileMode.Open, FileAccess.Read, FileShare.Read);
                    using var json = JsonDocument.Parse(stream);
                    JsonElement root = json.RootElement;
                    string sortRoot = root.GetProperty("Root").GetString() ?? string.Empty;
                    // 1 = 旧位置记录/旧清单，2 = 含修正副本指纹，3 = 清单移入 sorter-state。
                    int schema = root.GetProperty("SchemaVersion").GetInt32();
                    // 先算归属（顺带拿到路径异常的具体原因），再给出与原来一致的那句结论。
                    bool belongsToRound = BelongsToRound(sortRoot, manifest, out string pathFailure);
                    if (schema is not (1 or 2 or 3) || !Path.IsPathFullyQualified(sortRoot)
                        || !session.Directories.Any(directory => Comparer.Equals(directory, sortRoot) || Within(sortRoot, directory))
                        || !belongsToRound)
                        throw new IOException("整理记录根目录与本轮不符。"
                            + (pathFailure.Length > 0 ? "（" + pathFailure + "）" : string.Empty));
                    // 后缀移动已经按文件 ID 在收卡账本中绑定。历史同名记录无权重写本批落点。
                    if (root.TryGetProperty("RecordType", out var type) && type.GetString() == "ExtensionSortResult") continue;
                    if (root.TryGetProperty("JournalId", out var journal) && journal.ValueKind != JsonValueKind.Null)
                        throw new IOException("整理或撤销尚未完成记账，请先恢复该批次再核对位置。");
                    var owners = new Dictionary<string, IngestFile>(Comparer);
                    foreach (var item in copied.Where(item => item.BoundManifests.Contains(manifest, Comparer)))
                        foreach (var path in paths[item])
                            if (!owners.TryAdd(path, item)) throw new IOException("同一整理记录的文件归属重复。");
                    string state = root.GetProperty("State").GetString() ?? string.Empty;
                    var entries = root.GetProperty("Entries").EnumerateArray().Select(value => new Entry(
                        value.GetProperty("Kind").GetString() ?? string.Empty,
                        value.GetProperty("Source").GetString() ?? string.Empty,
                        value.GetProperty("Target").GetString() ?? string.Empty,
                        value.GetProperty("State").GetString() ?? string.Empty,
                        value.GetProperty("UndoState").GetString() ?? string.Empty)).ToArray();
                    foreach (IngestFile file in copied)
                        foreach (IngestSortCandidate candidate in file.SortCandidates.Where(value => Comparer.Equals(value.Manifest, manifest)))
                        {
                            if (!Within(sortRoot, candidate.Path)) throw new IOException("整理候选路径越界。");
                            if (state != "Undone") paths[file].Add(candidate.Path);
                        }
                    foreach (Entry entry in entries)
                    {
                        if (!Within(sortRoot, entry.Source) || !Within(sortRoot, entry.Target)) throw new IOException("整理动作路径越界。");
                        if (!owners.TryGetValue(entry.Source, out IngestFile? file)) continue;
                        if (entry.State == "Pending" || entry.UndoState == "Pending") throw new IOException("整理/撤销存在未确认动作，请保留清单人工核对。");
                        if (entry.State != "Applied") continue;
                        if (owners.TryGetValue(entry.Target, out var owner) && owner != file) throw new IOException("整理目标已属于另一项。");
                        owners[entry.Target] = file;
                        paths[file].Add(entry.Target);

                        if (entry.Kind is "Archive" or "Delete") paths[file].Remove(entry.Source);
                        else if (entry.Kind != "Copy") throw new IOException("未知整理动作。");
                    }
                    foreach (Entry entry in entries.Reverse())
                    {
                        if (entry.State != "Applied" || entry.UndoState != "Applied"
                            || !owners.TryGetValue(entry.Source, out IngestFile? file)) continue;
                        if (entry.Kind == "Copy") paths[file].Remove(entry.Target);
                        else
                        {
                            paths[file].Add(entry.Source);
                            if (entry.Kind == "Archive" || (entry.Kind == "Delete"
                                && !file.RepairablePaths.Contains(entry.Target))) paths[file].Remove(entry.Target);
                        }
                    }
                }
                foreach (IngestFile file in copied)
                {
                    string[] final = paths[file].OrderBy(path => path, Comparer).ToArray();
                    if (final.Length == 0 || final.Any(path => !session.Directories.Any(directory => Within(directory, path))))
                        throw new IOException("整理后没有可确认的保留位置，或落点越出本批目录。");
                    // 只给原发布文件（含同卷移动）补拷权限。分类派生件及其它批次一律只读。
                    if (file.PublishedIdentity.Length > 0)
                        foreach (string path in final)
                        {
                            if (Comparer.Equals(path, file.PublishedPath)) file.RepairablePaths.Add(path);
                            else if (File.Exists(path) && IngestFileIdentity.Read(path) == file.PublishedIdentity) file.RepairablePaths.Add(path);
                        }
                    bool changed = file.FinalPaths.Count > 0
                        && !file.FinalPaths.OrderBy(path => path, Comparer).SequenceEqual(final, Comparer);
                    file.FinalPaths.Clear();
                    file.FinalPaths.AddRange(final);
                    if (changed)
                    {
                        file.Destination = final[0];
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
