#nullable enable

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace MediaTools.Modules.Sorter
{
    public sealed class SortUndoResult
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        /// <summary>本次实际恢复的原件数；不把清理分类副本计为恢复原件。</summary>
        public int RestoredCount { get; set; }
        /// <summary>因原位置冲突、目标缺失等逐项跳过的数量（不覆盖、不删除）。</summary>
        public int SkippedCount { get; set; }
        /// <summary>本次撤销同步还原的容器旋转标记数。</summary>
        public int RotationRestoredCount { get; set; }
        public List<string> SkippedItems { get; set; } = new List<string>();
        public string ManifestPath { get; set; } = string.Empty;
    }

    /// <summary>先模拟全部逆操作，再逐步重新核对、无覆盖执行；不递归清理任何目录。</summary>
    public sealed class SortUndoService
    {
        public bool CanUndo(string manifestPath, out string reason)
        {
            if (IsExtensionRecordPath(manifestPath))
                return ExtensionSortUndo.CanUndo(manifestPath, out reason);
            try
            {
                SortManifest manifest = SortManifestStore.Load(SortManifestStore.AbsolutePath(manifestPath));
                if (manifest.Entries.Exists(entry => entry.State == "Pending" || entry.UndoState == "Pending"))
                    reason = "存在未确认的动作，请保留记录人工核对。";
                else if (manifest.State is not ("Completed" or "Interrupted" or "UndoStopped"))
                    reason = manifest.State == "Undone" ? "本批次已经撤销。" : "本批次尚未结束。";
                else if (!manifest.Entries.Exists(entry => entry.State == "Applied" && entry.UndoState != "Applied"))
                    reason = "本批次没有可撤销的动作。";
                else reason = string.Empty;
                return reason.Length == 0;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or Win32Exception
                or ArgumentException or InvalidOperationException or FormatException or OverflowException)
            {
                reason = "整理记录不可撤销：" + error.Message;
                return false;
            }
        }

        public SortUndoResult Undo(string? manifestPath, Action<string>? log, Func<bool>? isCancelled)
        {
            if (IsExtensionRecordPath(manifestPath))
                return ExtensionSortUndo.Undo(manifestPath, log, isCancelled);
            SortUndoResult result = new SortUndoResult { ManifestPath = manifestPath ?? string.Empty };
            SortManifest? manifest = null;
            FileStream? batchLock = null;
            FileStream? writerLock = null;
            SortActionJournal? journal = null;
            int retryCandidate = 0;
            bool started = false;
            int confirmed = 0;
            try
            {
                manifestPath = SortManifestStore.AbsolutePath(manifestPath);
                result.ManifestPath = manifestPath;
                batchLock = SortManifestStore.AcquireLock(manifestPath);
                // 固定主锁 → writer；读记录、全量预检和全部逆动作都在两锁之内。
                writerLock = SortManifestStore.AcquireWriterLock(manifestPath);
                manifest = SortManifestStore.Load(manifestPath);
                if (manifest.Entries.Exists(e => e.State == "Pending" || e.UndoState == "Pending"))
                    throw new IOException("存在未确认的 Pending 动作，不能自动撤销；请保留记录人工核对。");
                if (manifest.State == "Undone")
                {
                    result.Success = true;
                    result.Message = "本批次已经撤销，未修改任何文件。";
                    SortManifestStore.SafeLog(log, result.Message);
                    return result;
                }
                CheckCancelled(isCancelled);
                Preflight(manifest, isCancelled);
                CheckCancelled(isCancelled);
                manifest.State = "Undoing";
                journal = new SortActionJournal(manifestPath, manifest);
                started = true;
                for (int index = manifest.Entries.Count - 1; index >= 0; index--)
                {
                    SortManifestEntry entry = manifest.Entries[index];
                    if (entry.State != "Applied" || entry.UndoState == "Applied") continue;
                    CheckCancelled(isCancelled);
                    CheckStep(manifest, entry);
                    if (retryCandidate != entry.Id)
                    {
                        entry.UndoState = "Pending";
                        journal.Append(entry, "Pending");
                        retryCandidate = entry.Id;
                    }
                    // 写 Pending 也有时间窗口，文件动作前再核对一次。
                    CheckStep(manifest, entry);
                    if (entry.Kind == "Rotate")
                    {
                        IsoBmffRotationEdit edit = RequireRotationUndo(entry);
                        IsoBmffRotationWriter.Apply(entry.Source, edit);
                        retryCandidate = 0;
                        result.RotationRestoredCount++;
                        SortManifestStore.RequireSourceIdentity(entry.Source, entry);
                    }
                    else if (entry.Kind == "Archive")
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(entry.Source)
                            ?? throw new IOException("原件路径缺少父目录：" + entry.Source));
                        CheckStep(manifest, entry);
                        OrientationFileSafety.RestoreArchive(manifest.Root, entry);
                        retryCandidate = 0;
                        result.RestoredCount++;
                        SortManifestStore.RequireIdentity(entry.Source, entry);
                        SortManifestStore.RequireAbsent(entry.Target);
                    }
                    else if (entry.Kind == "Delete")
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(entry.Source)
                            ?? throw new IOException("原件路径缺少父目录：" + entry.Source));
                        CheckStep(manifest, entry);
                        File.Copy(entry.Target, entry.Source, false);
                        retryCandidate = 0;
                        result.RestoredCount++;
                        SortManifestStore.RequireIdentity(entry.Source, entry);
                        SortManifestStore.RequireIdentity(entry.Target, entry);
                    }
                    else
                    {
                        // Copy 记录只会在新建副本时产生；原件已安全恢复或从未移走才允许删除。
                        DeleteVerifiedCopy(manifest, entry);
                        retryCandidate = 0;
                        SortManifestStore.RequireAbsent(entry.Target);
                        SortManifestStore.RequireSourceIdentity(entry.Source, entry);
                    }
                    entry.UndoState = "Applied";
                    var next = index > 0 ? manifest.Entries[index - 1] : null;
                    if (journal.ConfirmRenameAndPrepareNext(entry, next)) retryCandidate = entry.Id - 1;
                    confirmed++;
                    SortManifestStore.SafeLog(log, "已确认撤销第 " + entry.Id + " 项（" + entry.Kind + "）。");
                }
                journal.Dispose();
                manifest = SortManifestStore.Load(manifestPath);
                if (manifest.Entries.Exists(e => e.State == "Pending" || (e.State == "Applied" && e.UndoState != "Applied")))
                    throw new IOException("撤销日志未完整确认，保留清单供核对。");
                manifest.State = "Undone";
                SortActionJournal.Finish(manifestPath, manifest);
                result.Success = true;
                result.Message = "撤销完成：本次恢复 " + result.RestoredCount + " 个原件，确认 " + confirmed + " 项逆操作。";
                if (result.RotationRestoredCount > 0)
                    result.Message += "已还原 " + result.RotationRestoredCount + " 个文件的原始旋转标记。";
                if (manifest.Entries.Exists(e => e.RenameId != null && e.State == "Applied"))
                    result.Message += "快速同卷移动只恢复位置，不校验文件内容。";
            }
            catch (Exception ex)
            {
                string stopFailure = string.Empty;
                if (started && manifest != null && manifestPath != null)
                {
                    try
                    {
                        // 不写回内存状态：文件成功但 Applied 落盘失败时，磁盘 Pending 必须保留。
                        journal?.Dispose();
                        SortManifest persisted = SortManifestStore.Load(manifestPath);
                        if (persisted.RunId != manifest.RunId || !SortManifestStore.SamePath(persisted.Root, manifest.Root))
                            throw new IOException("记录身份已变化，未覆盖。");
                        // 只有系统调用未返回成功，且两端仍满足原动作的完整前置条件时才解除 Pending。
                        // 存档/删源恢复要求原位仍空，副本删除要求原件和分类件的 SHA 全部匹配。
                        if (retryCandidate > 0 && retryCandidate <= persisted.Entries.Count)
                        {
                            SortManifestEntry pending = persisted.Entries[retryCandidate - 1];
                            if (pending.UndoState == "Pending")
                            {
                                try { CheckStep(persisted, pending); pending.UndoState = "None"; }
                                catch (Exception checkError) { stopFailure = "；未能证明动作未执行：" + checkError.Message; }
                            }
                        }
                        persisted.State = "UndoStopped";
                        SortActionJournal.Finish(manifestPath, persisted);
                    }
                    catch (Exception recordError)
                    {
                        stopFailure = "；停止状态也未能保存：" + recordError.Message;
                    }
                }
                result.Message = "撤销已停止：" + ex.Message + "；本次已恢复 " + result.RestoredCount
                    + " 个原件，已确认 " + confirmed + " 项。未确认动作不会自动重试。" + stopFailure;
            }
            finally
            {
                try { journal?.Dispose(); }
                finally
                {
                    try { writerLock?.Dispose(); }
                    finally { batchLock?.Dispose(); }
                }
            }
            SortManifestStore.SafeLog(log, result.Message);
            return result;
        }

        // 删除必须针对刚校验过的同一文件句柄；单纯 Hash(path) 后 File.Delete(path)
        // 会留下“校验后被替换”的窗口。源句柄同时禁止写入/重命名，直至副本删除结束。
        private static void DeleteVerifiedCopy(SortManifest manifest, SortManifestEntry entry)
        {
            using (FileStream source = new FileStream(entry.Source, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (SafeFileHandle targetHandle = CreateFileW(OrientationFileSafety.ToNativePath(entry.Target), 0x80000000u | 0x00010000u,
                0x00000001u, IntPtr.Zero, 3, 0x00200000u, IntPtr.Zero))
            {
                if (targetHandle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "无法独占校验并删除分类副本：" + entry.Target);
                using (FileStream target = new FileStream(targetHandle, FileAccess.Read))
                {
                    SortManifestStore.CheckPath(manifest.Root, entry.Source);
                    SortManifestStore.CheckPath(manifest.Root, entry.Target);
                    RequireOpenIdentity(source, entry.SourceLength ?? entry.Length, entry.SourceSha256 ?? entry.Sha256);
                    RequireOpenIdentity(target, entry);
                    byte delete = 1;
                    // FILE_DISPOSITION_INFO.DeleteFile 为 BOOLEAN；FileDispositionInfo 的值为 4。
                    if (!SetFileInformationByHandle(targetHandle, 4, ref delete, 1))
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "分类副本未能按句柄删除：" + entry.Target);
                }
            }
        }

        private static void RequireOpenIdentity(FileStream file, SortManifestEntry entry)
            => RequireOpenIdentity(file, entry.Length, entry.Sha256);

        private static void RequireOpenIdentity(FileStream file, long length, string sha256)
        {
            if (file.Length != length || !string.Equals(Convert.ToHexString(SHA256.HashData(file)),
                sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("已打开的文件内容变化，拒绝删除分类副本。");
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode,
            IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass,
            ref byte information, uint bufferSize);

        private static void CheckCancelled(Func<bool>? isCancelled)
        {
            if (isCancelled != null && isCancelled()) throw new OperationCanceledException("用户已取消。");
        }

        private static void CheckStep(SortManifest manifest, SortManifestEntry entry)
        {
            SortManifestStore.CheckPath(manifest.Root, entry.Source);
            SortManifestStore.CheckPath(manifest.Root, entry.Target);
            if (entry.Kind == "Rotate")
            {
                SortManifestStore.RequireIdentity(entry.Source, entry);
                _ = RequireRotationUndo(entry);
                return;
            }
            SortManifestStore.RequireIdentity(entry.Target, entry);
            if (entry.Kind == "Copy") SortManifestStore.RequireSourceIdentity(entry.Source, entry);
            else SortManifestStore.RequireAbsent(entry.Source);
        }

        private static void Preflight(SortManifest manifest, Func<bool>? isCancelled)
        {
            Dictionary<string, SortFileIdentity?> state = new Dictionary<string, SortFileIdentity?>(StringComparer.OrdinalIgnoreCase);
            // 虚拟状态从真实磁盘开始；Archive/Delete 先恢复源，前面的 Copy 才能安全删除分类件。
            for (int index = manifest.Entries.Count - 1; index >= 0; index--)
            {
                CheckCancelled(isCancelled);
                SortManifestEntry entry = manifest.Entries[index];
                if (entry.State != "Applied" || entry.UndoState == "Applied") continue;
                string source = SortManifestStore.CheckPath(manifest.Root, entry.Source);
                string target = SortManifestStore.CheckPath(manifest.Root, entry.Target);
                if (MediaTools.Core.AppPaths.IsTestIsolationEnabled && File.Exists(target))
                    OrientationFileSafety.RequireIndependentFile(target);
                if (entry.Kind == "Rotate")
                {
                    RequireVirtualIdentity(ReadVirtual(state, source), source, entry);
                    if (entry.SourceLength is null || entry.SourceSha256 is null
                        || entry.OriginalRotation is not (0 or 90 or 180 or 270)
                        || entry.TargetRotation is not (0 or 90 or 180 or 270)
                        || entry.OriginalMatrixHex is not { Length: 72 })
                        throw new IOException("旋转修正记录不完整：" + source);
                    state[source] = new SortFileIdentity(entry.SourceLength!.Value, entry.SourceSha256!);
                    continue;
                }
                if (entry.Kind != "Delete" && (!state.ContainsKey(target) || File.Exists(target)))
                    OrientationFileSafety.CheckRemovalAccess(target, deleting: entry.Kind == "Copy");
                if (entry.RenameId != null)
                {
                    if (state.ContainsKey(target) || state.ContainsKey(source)) throw new IOException("重命名记录包含重复路径。");
                    SortManifestStore.RequireIdentity(target, entry);
                    SortManifestStore.RequireAbsent(source);
                    state[target] = null;
                    state[source] = new SortFileIdentity(entry.Length, entry.RenameId);
                    continue;
                }
                RequireVirtualIdentity(ReadVirtual(state, target), target, entry);
                SortFileIdentity? sourceState = ReadVirtual(state, source);
                if (entry.Kind == "Copy")
                {
                    RequireVirtualIdentity(sourceState, source, entry.SourceLength ?? entry.Length, entry.SourceSha256 ?? entry.Sha256);
                    state[target] = null;
                }
                else
                {
                    if (sourceState != null) throw new IOException("原位置同名冲突，拒绝覆盖：" + source);
                    state[source] = new SortFileIdentity(entry.Length, entry.Sha256);
                    if (entry.Kind == "Archive") state[target] = null;
                }
            }
        }

        private static SortFileIdentity? ReadVirtual(Dictionary<string, SortFileIdentity?> state, string path)
        {
            if (!state.TryGetValue(path, out SortFileIdentity? identity))
            {
                identity = SortManifestStore.ReadIdentityOrAbsent(path);
                state.Add(path, identity);
            }
            return identity;
        }

        private static void RequireVirtualIdentity(SortFileIdentity? actual, string path, SortManifestEntry entry)
            => RequireVirtualIdentity(actual, path, entry.Length, entry.Sha256);

        private static IsoBmffRotationEdit RequireRotationUndo(SortManifestEntry entry)
        {
            if (entry.SourceLength is null || entry.SourceSha256 is null
                || entry.OriginalRotation is not (0 or 90 or 180 or 270)
                || entry.TargetRotation is not (0 or 90 or 180 or 270)
                || entry.OriginalMatrixHex is not { Length: 72 })
                throw new IOException("旋转修正记录不完整：" + entry.Source);
            byte[] originalMatrix;
            try { originalMatrix = Convert.FromHexString(entry.OriginalMatrixHex); }
            catch (FormatException) { throw new IOException("旋转矩阵记录损坏：" + entry.Source); }
            if (originalMatrix.Length != 36
                || !IsoBmffRotationWriter.TryPrepareExact(entry.Source, originalMatrix, out IsoBmffRotationEdit? edit)
                || edit is null || edit.OriginalRotation != entry.TargetRotation.Value
                || edit.TargetRotation != entry.OriginalRotation.Value)
                throw new IOException("当前旋转标记与待还原记录不一致：" + entry.Source);
            var (before, after) = IsoBmffRotationWriter.ComputeIdentities(entry.Source, edit);
            if (before.Length != entry.Length
                || !string.Equals(before.Sha256, entry.Sha256, StringComparison.OrdinalIgnoreCase)
                || after.Length != entry.SourceLength.Value
                || !string.Equals(after.Sha256, entry.SourceSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("旋转还原前后文件指纹与记录不一致：" + entry.Source);
            return edit;
        }

        private static void RequireVirtualIdentity(SortFileIdentity? actual, string path, long length, string sha256)
        {
            if (actual == null) throw new IOException("预检文件缺失：" + path);
            if (actual.Length != length || actual.Sha256 != sha256)
                throw new IOException("预检文件内容已变化：" + path);
        }

        /// <summary>只返回最新创建的批次路径，哪怕文件缺失、损坏、已撤销；从不回退更早批次。</summary>
        public static string FindLatestManifest(string root)
        {
            SorterService.RequireIsolatedInputRoot(root);
            root = SortManifestStore.CanonicalRoot(root);
            // 新批次在 %LOCALAPPDATA%\MediaTools\sorter-state\<rootKey>\batches；
            // 迁移前的旧批次仍在素材根的 _orientation_sort_batches，两者都要能找到。
            string current = SortManifestStore.CheckStatePath(SorterStatePaths.Batches(root));
            string legacy = SortManifestStore.CheckPath(root,
                Path.Combine(root, SortManifestStore.BatchFolder), true);
            string newest = string.Empty;
            DateTime newestTime = DateTime.MinValue;
            foreach (string batches in MediaTools.Core.AppPaths.IsTestIsolationEnabled ? new[] { current } : new[] { current, legacy })
            {
                if (!Directory.Exists(batches)) continue;
                foreach (string directory in Directory.GetDirectories(batches))
                {
                    // 同一秒内的 RunId 是随机数，不能把 GUID 的字典序当作运行先后。
                    DateTime created = Directory.GetCreationTimeUtc(directory);
                    if (created <= newestTime) continue;
                    newestTime = created;
                    newest = directory;
                }
            }
            if (newest.Length == 0) return string.Empty;
            return Path.Combine(newest, "manifest.json");
        }

        private static bool IsExtensionRecordPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            string name = Path.GetFileName(path.Trim());
            return name.StartsWith("results-", StringComparison.OrdinalIgnoreCase)
                && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
        }
    }
}
