#nullable enable

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MediaTools.Modules.Sorter
{
    /// <summary>
    /// 撤销“按后缀整理”批次。直接复用 locations/results-*.json：
    /// 逐项核对后把本批移动的文件移回原位；原位已有文件、目标已不存在等冲突逐项跳过并报告，
    /// 绝不覆盖、不删除任何已有文件。每处理一项立即落盘，重启后仍可重试剩余项。
    /// </summary>
    internal static class ExtensionSortUndo
    {
        private static readonly JsonSerializerOptions WriteOptions = new JsonSerializerOptions { WriteIndented = true };

        private sealed class Record
        {
            public string Path = string.Empty;
            public string Root = string.Empty;
            public bool InStateRoot;
            public bool UndoSupported;
            public string State = string.Empty;
            public JsonObject Node = null!;
            public JsonArray Entries = null!;
        }

        internal static bool CanUndo(string path, out string reason)
        {
            try
            {
                Record record = Load(path);
                return CanUndo(record, out reason);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
                or Win32Exception or ArgumentException or InvalidOperationException or FormatException or OverflowException)
            {
                reason = "整理记录不可撤销：" + error.Message;
                return false;
            }
        }

        internal static SortUndoResult Undo(string? recordPath, Action<string>? log, Func<bool>? isCancelled)
        {
            SortUndoResult result = new SortUndoResult { ManifestPath = recordPath ?? string.Empty };
            Record? record = null;
            FileStream? recordLock = null;
            try
            {
                if (string.IsNullOrWhiteSpace(recordPath)) throw new IOException("缺少整理记录路径。");
                record = Load(recordPath!);
                result.ManifestPath = record.Path;
                recordLock = AcquireLock(record);
                // 锁内重读，避免与另一撤销/修改交错。
                record = Load(record.Path);
                if (!record.UndoSupported) throw new IOException("旧版本位置记录不支持撤销，未修改任何文件。");
                if (record.State == "Undone")
                {
                    result.Success = true;
                    result.Message = "本批次已经撤销，未修改任何文件。";
                    return result;
                }
                if (record.State is not ("Completed" or "Interrupted" or "Undoing" or "UndoStopped"))
                    throw new IOException("本批次尚未结束，不能撤销。");
                if (HasPending(record))
                    throw new IOException("存在未确认的动作，不能自动撤销；请保留记录人工核对。");
                CheckCancelled(isCancelled);
                if (!UndoableEntries(record).Any())
                {
                    result.Success = true;
                    result.Message = "本批次没有可撤销的动作，未修改任何文件。";
                    return result;
                }

                record.State = "Undoing";
                record.Node["State"] = record.State;
                Save(record);

                var skipped = new List<string>();
                for (int index = record.Entries.Count - 1; index >= 0; index--)
                {
                    CheckCancelled(isCancelled);
                    if (record.Entries[index] is not JsonObject entry) throw new IOException("整理记录动作格式无效。");
                    if (!TryString(entry, "Kind", out string kind) || kind != "Archive") continue;
                    if (!TryString(entry, "State", out string entryState) || entryState != "Applied") continue;
                    if (!TryString(entry, "UndoState", out string undoState) || undoState == "Applied") continue;
                    if (!TryString(entry, "Source", out string source) || !TryString(entry, "Target", out string target))
                        throw new IOException("整理记录动作缺少路径。");

                    string? skipReason = null;
                    try
                    {
                        string sourcePath = SortManifestStore.CheckPath(record.Root, source);
                        string targetPath = SortManifestStore.CheckPath(record.Root, target);
                        if (!PathExists(targetPath))
                            skipReason = "分类后的目标文件已不存在，无法移回：" + targetPath;
                        else if (!IsRegularFile(targetPath))
                            skipReason = "分类后的目标不是普通文件，跳过：" + targetPath;
                        else if (PathExists(sourcePath))
                            skipReason = "原位置已有文件，未覆盖：" + sourcePath;
                        else
                        {
                            string parent = Path.GetDirectoryName(sourcePath) ?? throw new IOException("原件路径缺少父目录：" + sourcePath);
                            Directory.CreateDirectory(parent);
                            SortManifestStore.CheckPath(record.Root, sourcePath);
                            // 建目录后再次核对，缩小与并发落盘交错的窗口。
                            if (PathExists(sourcePath)) skipReason = "原位置已有文件，未覆盖：" + sourcePath;
                            else MoveBack(record.Root, sourcePath, targetPath);
                        }
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception
                        or ArgumentException or NotSupportedException)
                    {
                        skipReason = "未能移回原位：" + source + "：" + error.Message;
                    }

                    if (skipReason == null)
                    {
                        entry["UndoState"] = "Applied";
                        entry.Remove("UndoError");
                        result.RestoredCount++;
                        SortManifestStore.SafeLog(log, "已移回原位：" + source);
                    }
                    else
                    {
                        entry["UndoState"] = "Skipped";
                        entry["UndoError"] = skipReason;
                        result.SkippedCount++;
                        result.SkippedItems.Add(skipReason);
                        skipped.Add(skipReason);
                        SortManifestStore.SafeLog(log, "已跳过：" + skipReason);
                    }
                    Save(record);
                }

                bool remaining = UndoableEntries(record).Any();
                record.State = remaining ? "UndoStopped" : "Undone";
                record.Node["State"] = record.State;
                result.Message = BuildMessage(result.RestoredCount, skipped);
                record.Node["UndoMessage"] = result.Message;
                if (!remaining) record.Node["UndoCompletedAt"] = DateTimeOffset.Now.ToString("o");
                Save(record);
                result.Success = true;
            }
            catch (Exception error)
            {
                result.Success = false;
                result.Message = "撤销已停止：" + error.Message + "；本次已移回 " + result.RestoredCount
                    + " 个文件，跳过 " + result.SkippedCount + " 项。";
                if (record != null)
                {
                    try
                    {
                        record.State = "UndoStopped";
                        record.Node["State"] = record.State;
                        Save(record);
                    }
                    catch (Exception recordError)
                    {
                        result.Message += " 停止状态也未能保存：" + recordError.Message;
                    }
                }
            }
            finally
            {
                recordLock?.Dispose();
            }
            SortManifestStore.SafeLog(log, result.Message);
            return result;
        }

        private static bool CanUndo(Record record, out string reason)
        {
            if (!record.UndoSupported) { reason = "旧版本位置记录不支持撤销。"; return false; }
            if (record.State == "Undone") { reason = "本批次已经撤销。"; return false; }
            if (record.State is not ("Completed" or "Interrupted" or "Undoing" or "UndoStopped"))
            { reason = "本批次尚未结束。"; return false; }
            if (HasPending(record)) { reason = "存在未确认的动作，请保留记录人工核对。"; return false; }
            if (!UndoableEntries(record).Any()) { reason = "本批次没有可撤销的动作。"; return false; }
            reason = string.Empty;
            return true;
        }

        private static IEnumerable<JsonObject> UndoableEntries(Record record)
        {
            foreach (JsonNode? item in record.Entries)
            {
                if (item is not JsonObject entry) continue;
                if (!TryString(entry, "Kind", out string kind) || kind != "Archive") continue;
                if (!TryString(entry, "State", out string state) || state != "Applied") continue;
                if (!TryString(entry, "UndoState", out string undoState) || undoState == "Applied") continue;
                yield return entry;
            }
        }

        private static bool HasPending(Record record)
        {
            foreach (JsonNode? item in record.Entries)
            {
                if (item is not JsonObject entry) continue;
                if (TryString(entry, "State", out string state) && state == "Pending") return true;
                if (TryString(entry, "UndoState", out string undoState) && undoState == "Pending") return true;
            }
            return false;
        }

        private static string BuildMessage(int restored, IReadOnlyList<string> skipped)
        {
            string text = restored > 0
                ? (skipped.Count > 0
                    ? "撤销完成：已移回 " + restored + " 个文件，跳过 " + skipped.Count + " 项（不覆盖、不删除）。"
                    : "撤销完成：已把 " + restored + " 个文件移回原位。")
                : (skipped.Count > 0
                    ? "撤销完成：没有文件被移回，跳过 " + skipped.Count + " 项（不覆盖、不删除）。"
                    : "本批次没有可撤销的动作，未修改任何文件。");
            if (skipped.Count > 0)
            {
                text += "\n" + string.Join("\n", skipped.Select(item => "· " + item));
                text += "\n处理冲突后可再次点击「一键撤销」重试剩余项。";
            }
            return text;
        }

        private static Record Load(string path)
        {
            path = SortManifestStore.AbsolutePath(path);
            string fileName = Path.GetFileName(path);
            if (!fileName.StartsWith("results-", StringComparison.OrdinalIgnoreCase)
                || !fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                throw new IOException("位置记录文件名无效：" + path);
            if (!File.Exists(path)) throw new IOException("整理记录不存在：" + path);
            JsonObject node;
            using (FileStream input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                node = JsonNode.Parse(input) as JsonObject ?? throw new IOException("整理记录必须是 JSON 对象。");
            }
            if (!TryString(node, "RecordType", out string recordType) || recordType != "ExtensionSortResult")
                throw new IOException("整理记录类型无效。");
            if (!TryInt(node, "SchemaVersion", out int schema) || schema != 1)
                throw new IOException("未知整理记录版本。");
            if (!TryBool(node, "UndoSupported", out bool undoSupported))
                throw new IOException("整理记录缺少撤销支持标记。");
            if (!TryString(node, "Root", out string declaredRoot) || string.IsNullOrWhiteSpace(declaredRoot))
                throw new IOException("整理记录缺少素材根目录。");
            string root = SortManifestStore.CanonicalRoot(declaredRoot);
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled && !global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(root))
                throw new IOException("隔离模式只允许撤销测试目录内的整理记录。");
            string directory = Path.GetDirectoryName(path) ?? throw new IOException("整理记录缺少目录。");
            bool inStateRoot = SortManifestStore.SamePath(directory, SorterStatePaths.Locations(root))
                && string.Equals(Path.GetFileName(Path.GetDirectoryName(directory)), SorterStatePaths.RootKey(root), StringComparison.OrdinalIgnoreCase);
            if (inStateRoot)
            {
                SortManifestStore.CheckStatePath(path);
            }
            else
            {
                if (!SortManifestStore.SamePath(directory, Path.Combine(root, SorterStatePaths.LegacyLocationsFolder)))
                    throw new IOException("整理记录不在该素材根的位置记录目录中：" + path);
                SortManifestStore.CheckPath(root, path, allowBatch: true);
            }
            if (!TryString(node, "State", out string state)) throw new IOException("整理记录缺少状态。");
            if (!node.TryGetPropertyValue("Entries", out JsonNode? entriesNode) || entriesNode is not JsonArray entries)
                throw new IOException("整理记录缺少动作列表。");
            if (!node.TryGetPropertyValue("Files", out JsonNode? filesNode) || filesNode is not JsonArray)
                throw new IOException("整理记录缺少文件列表。");
            foreach (JsonNode? item in entries)
            {
                if (item is not JsonObject entry) throw new IOException("整理记录动作格式无效。");
                if (!TryString(entry, "Kind", out string kind)
                    || !TryString(entry, "Source", out string source)
                    || !TryString(entry, "Target", out string target)
                    || !TryString(entry, "State", out string entryState)
                    || !TryString(entry, "UndoState", out string undoState))
                    throw new IOException("整理记录动作字段缺失。");
                if (kind is not ("Archive" or "Copy")) throw new IOException("未知整理动作：" + kind);
                if (entryState is not ("Applied" or "NotApplied" or "Pending")) throw new IOException("整理动作状态无效。");
                if (undoState is not ("None" or "Pending" or "Applied" or "Skipped")) throw new IOException("撤销动作状态无效。");
                SortManifestStore.CheckPath(root, source);
                SortManifestStore.CheckPath(root, target);
                if (SortManifestStore.SamePath(source, target)) throw new IOException("记录的源与目标相同。");
            }
            return new Record
            {
                Path = path, Root = root, InStateRoot = inStateRoot, UndoSupported = undoSupported,
                State = state, Node = node, Entries = entries
            };
        }

        private static FileStream AcquireLock(Record record)
        {
            string lockPath = record.Path + ".lock";
            if (record.InStateRoot) SortManifestStore.CheckStatePath(lockPath);
            else SortManifestStore.CheckPath(record.Root, lockPath, allowBatch: true);
            return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }

        private static void Save(Record record)
        {
            string temporary = record.Path + ".tmp-" + Guid.NewGuid().ToString("N");
            if (record.InStateRoot) SortManifestStore.CheckStatePath(temporary);
            else SortManifestStore.CheckPath(record.Root, temporary, allowBatch: true);
            bool published = false;
            try
            {
                using (FileStream output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(output, record.Node, WriteOptions);
                    output.Flush(true);
                }
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        if (PathExists(record.Path)) File.Replace(temporary, record.Path, null);
                        else File.Move(temporary, record.Path, false);
                        published = true;
                        break;
                    }
                    catch (IOException error) when (attempt < 5 && (error.HResult & 0xffff) is 32 or 33 or 1175)
                    {
                        System.Threading.Thread.Sleep(50);
                    }
                }
            }
            finally
            {
                if (!published)
                {
                    try { if (File.Exists(temporary)) File.Delete(temporary); }
                    catch (Exception) { /* 保留临时证据，不掩盖原始失败。 */ }
                }
            }
        }

        private static void MoveBack(string root, string source, string target)
        {
            SortManifestStore.CheckPath(root, source);
            SortManifestStore.CheckPath(root, target);
            // MoveFileExW 不带 REPLACE_EXISTING：目标已存在时系统拒绝，绝不覆盖。
            if (!MoveFileExW(ToNativePath(target), ToNativePath(source), 0))
            {
                int code = Marshal.GetLastWin32Error();
                if (code == 17) throw new IOException("原位置与目标不在同一卷，未自动跨卷移回，文件保留在目标位置");
                throw new IOException(new Win32Exception(code).Message);
            }
            if (!File.Exists(source) || PathExists(target))
                throw new IOException("移回后复核失败，请人工核对：" + source);
        }

        private static string ToNativePath(string path)
        {
            string full = Path.GetFullPath(path);
            if (full.StartsWith(@"\\?\", StringComparison.Ordinal)) return full;
            return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full.Substring(2) : @"\\?\" + full;
        }

        private static bool PathExists(string path)
        {
            try { File.GetAttributes(path); return true; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        private static bool IsRegularFile(string path)
        {
            try
            {
                FileAttributes attributes = File.GetAttributes(path);
                return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        private static void CheckCancelled(Func<bool>? isCancelled)
        {
            if (isCancelled != null && isCancelled()) throw new OperationCanceledException("用户已取消。");
        }

        private static bool TryString(JsonObject node, string name, out string value)
        {
            value = string.Empty;
            if (!node.TryGetPropertyValue(name, out JsonNode? item) || item is not JsonValue json
                || !json.TryGetValue(out string? text) || text == null) return false;
            value = text;
            return true;
        }

        private static bool TryInt(JsonObject node, string name, out int value)
        {
            value = 0;
            return node.TryGetPropertyValue(name, out JsonNode? item) && item is JsonValue json
                && json.TryGetValue(out value);
        }

        private static bool TryBool(JsonObject node, string name, out bool value)
        {
            value = false;
            return node.TryGetPropertyValue(name, out JsonNode? item) && item is JsonValue json
                && json.TryGetValue(out value);
        }

        [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool MoveFileExW(string existingFileName, string newFileName, uint flags);
    }
}
