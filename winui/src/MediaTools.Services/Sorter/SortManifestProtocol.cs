#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace MediaTools.Modules.Sorter
{
    public sealed partial class SortManifestSession
    {
        public string Root { get { lock (_mutex) { ThrowIfClosed(); return _manifest.Root; } } }
        public bool HasPending { get { lock (_mutex) { RequireWriter(); return _manifest.Entries.Exists(entry => entry.State == "Pending"); } } }

        public void EnsureWritable()
        {
            lock (_mutex)
            {
                RequireWriter();
                if (_faulted || _manifest.State != "Running")
                    throw new SortManifestException("清单曾写入失败或不再处于 Running，停止后续文件动作。", ManifestPath);
            }
        }

        public void CheckPaths(string source, string target)
        {
            lock (_mutex)
            {
                ThrowIfClosed();
                source = SortManifestStore.CheckPath(_manifest.Root, source);
                target = SortManifestStore.CheckPath(_manifest.Root, target);
                if (SortManifestStore.SamePath(source, target))
                    throw new SortManifestException("记录的源与目标不能相同。", ManifestPath);
            }
        }

        public int Begin(string kind, string source, string target, string sha256, long length)
            => BeginCore(kind, source, target, sha256, length, null);

        internal int BeginRename(string source, string target, SortFileIdentity identity)
            => BeginCore("Archive", source, target, string.Empty, identity.Length, identity.Sha256);

        internal int BeginRotation(string source, int originalRotation, int targetRotation, byte[] originalMatrix,
            SortFileIdentity before, SortFileIdentity after)
        {
            lock (_mutex)
            {
                EnsureWritable();
                if (originalRotation is not (0 or 90 or 180 or 270)
                    || targetRotation is not (0 or 90 or 180 or 270)
                    || originalMatrix is not { Length: 36 }
                    || before.Length < 0 || after.Length != before.Length
                    || before.Sha256.Length != 64 || after.Sha256.Length != 64)
                    throw new ArgumentException("旋转修正记录参数无效。");
                source = SortManifestStore.CheckPath(_manifest.Root, source);
                var pending = new SortManifestEntry
                {
                    Id = _manifest.Entries.Count + 1, Kind = "Rotate", Source = source, Target = source,
                    Sha256 = after.Sha256, Length = after.Length, SourceSha256 = before.Sha256,
                    SourceLength = before.Length, OriginalRotation = originalRotation, TargetRotation = targetRotation,
                    OriginalMatrixHex = Convert.ToHexString(originalMatrix).ToLowerInvariant(),
                    State = "Pending", UndoState = "None"
                };
                CheckTopology(source, source);
                _manifest.Entries.Add(pending);
                Record(pending, "Begin");
                return pending.Id;
            }
        }

        private int BeginCore(string kind, string source, string target, string sha256, long length, string? renameId)
        {
            lock (_mutex)
            {
                EnsureWritable();
                if (kind != "Copy" && kind != "Archive" && kind != "Delete") throw new ArgumentException("无效的整理动作。", nameof(kind));
                if (length < 0 || (renameId is null && (sha256 == null || sha256.Length != 64
                    || !System.Text.RegularExpressions.Regex.IsMatch(sha256, "^[0-9a-f]{64}$"))))
                    throw new ArgumentException("SHA256 或长度无效。");
                CheckPaths(source, target);
                source = SortManifestStore.AbsolutePath(source);
                target = SortManifestStore.AbsolutePath(target);
                CheckTopology(source, target);
                var pending = new SortManifestEntry
                {
                    Id = _manifest.Entries.Count + 1, Kind = kind, Source = source, Target = target,
                    Sha256 = sha256, RenameId = renameId, Length = length, State = "Pending", UndoState = "None"
                };
                _manifest.Entries.Add(pending);
                Record(pending, "Begin");
                return pending.Id;
            }
        }

        public void Mark(int entryId, string state)
        {
            lock (_mutex)
            {
                EnsureWritable();
                if (state != "Applied" && state != "NotApplied") throw new ArgumentException("无效的整理动作结果。", nameof(state));
                if (entryId < 1 || entryId > _manifest.Entries.Count || _manifest.Entries[entryId - 1].State != "Pending")
                    throw new SortManifestException("只能确认当前 Pending 动作。", ManifestPath);
                _manifest.Entries[entryId - 1].State = state;
                Record(_manifest.Entries[entryId - 1], state);
            }
        }

        // 仅查新增两条路径，避免登记时遍历此前所有文件的父目录。
        private readonly HashSet<string> _files = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _parents = new(StringComparer.OrdinalIgnoreCase);

        private void CheckTopology(string source, string target)
        {
            foreach (string path in new[] { source, target })
            {
                if (_parents.Contains(path)) throw new SortManifestException("清单中文件路径与父目录相互冲突。", ManifestPath);
                for (string? parent = Path.GetDirectoryName(path); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                {
                    if (_files.Contains(parent) || StringComparer.OrdinalIgnoreCase.Equals(parent, source)
                        || StringComparer.OrdinalIgnoreCase.Equals(parent, target))
                        throw new SortManifestException("清单中文件路径与父目录相互冲突。", ManifestPath);
                    if (!_parents.Add(parent)) break;
                }
                _files.Add(path);
            }
        }

        internal void CommitRemoval(int entryId, Action remove)
        {
            lock (_mutex)
            {
                EnsureWritable();
                if (entryId < 1 || entryId > _manifest.Entries.Count)
                    throw new SortManifestException("移除动作不存在。", ManifestPath);
                SortManifestEntry entry = _manifest.Entries[entryId - 1];
                if (entry.State != "Pending" || entry.Kind is not ("Archive" or "Delete"))
                    throw new SortManifestException("只能提交已登记的 Pending 原件移除动作。", ManifestPath);
                remove();
                try { Mark(entryId, "Applied"); }
                catch (Exception saveError)
                {
                    try
                    {
                        OrientationFileSafety.RestoreOriginal(_manifest.Root, entry.Source, entry.Target,
                            new SortFileIdentity(entry.Length, entry.Sha256));
                    }
                    catch (Exception restoreError)
                    {
                        throw new SortManifestException("移除确认保存失败，恢复原路径也失败；保留 Interrupted/Pending 及备份供人工核对。",
                            ManifestPath, new AggregateException(saveError, restoreError));
                    }
                    throw new SortManifestException("移除确认保存失败，已从核验备份恢复原路径；保留 Interrupted/Pending 供核对：" + saveError.Message,
                        ManifestPath, saveError);
                }
            }
        }
    }

    /// <summary>
    /// 快照只引用同目录、随机编号的活动日志。先建日志，再原子切换快照，最后释放旧日志。
    /// 只有写者能追加。结束时折回旧格式，活动期旧版因不认识 JournalId 会拒绝撤销。
    /// </summary>
    internal sealed class SortActionJournal : IDisposable
    {
        private const int CheckpointInterval = 128;
        private const int MaxRecordBytes = 1024 * 1024;
        private readonly string _path;
        private readonly SortManifest _manifest;
        private FileStream? _file;
        private int _sequence;
        private sealed record Change(string JournalId, int Sequence, int Id, string State, SortManifestEntry? Entry);

        internal SortActionJournal(string path, SortManifest manifest)
        {
            _path = path;
            _manifest = manifest;
            Checkpoint();
        }

        private static string LogPath(string path, string id)
        {
            if (!Guid.TryParseExact(id, "N", out _)) throw new IOException("清单日志编号无效。");
            return SortManifestStore.CheckStatePath(path + "." + id + ".wal");
        }

        private void Checkpoint()
        {
            string? old = _manifest.JournalId;
            // 旧清单沿用原保存协议，不给旧版本加字段。
            if (_manifest.SchemaVersion < SortManifestStore.CurrentSchemaVersion)
            {
                SortManifestStore.Save(_path, _manifest);
                return;
            }
            string id = Guid.NewGuid().ToString("N");
            var next = new FileStream(LogPath(_path, id), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            try
            {
                next.Flush(true);
                _manifest.JournalId = id;
                var snapshot = new SortManifest
                {
                    SchemaVersion = _manifest.SchemaVersion, RunId = _manifest.RunId, Root = _manifest.Root,
                    RootKey = _manifest.RootKey, CreatedAt = _manifest.CreatedAt, JournalId = id,
                    State = _manifest.State == "Running" ? "Interrupted" : "UndoStopped", Entries = _manifest.Entries
                };
                SortManifestStore.Save(_path, snapshot);
            }
            catch { next.Dispose(); _manifest.JournalId = old; throw; }
            _file?.Dispose();
            _file = next;
            _sequence = 0;
            Retire(_path, old);
        }

        private static void Retire(string path, string? id)
        {
            if (id == null) return;
            try { File.Delete(LogPath(path, id)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* 快照已切换，旧日志不再参与重放。 */ }
        }

        internal static void Finish(string path, SortManifest persisted)
        {
            string? retired = persisted.JournalId;
            persisted.JournalId = null;
            SortManifestStore.Save(path, persisted);
            Retire(path, retired);
        }

        // 仅连续的同卷逆向改名可共用刷盘。两条记录仍各有序号和校验，下一项落盘前不得操作文件。
        internal bool ConfirmRenameAndPrepareNext(SortManifestEntry entry, SortManifestEntry? next)
        {
            if (_file == null || entry.RenameId == null || next?.RenameId == null || next.State != "Applied"
                || next.UndoState != "None" || _sequence >= CheckpointInterval - 2)
            {
                Append(entry, "Applied");
                return false;
            }
            AppendCore(entry, "Applied", flush: false);
            next.UndoState = "Pending";
            Append(next, "Pending");
            return true;
        }

        internal void Append(SortManifestEntry entry, string state) => AppendCore(entry, state, flush: true);

        private void AppendCore(SortManifestEntry entry, string state, bool flush)
        {
            if (_file == null) { SortManifestStore.Save(_path, _manifest); return; }
            // 调用者已更新内存，整本快照包含当前变更，不再重复追加。
            if (_sequence >= CheckpointInterval - 1) { Checkpoint(); return; }
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(new Change(_manifest.JournalId!, ++_sequence,
                entry.Id, state, state == "Begin" ? entry : null));
            if (data.Length > MaxRecordBytes) throw new IOException("整理日志单条记录过长。");
            _file.Write(BitConverter.GetBytes(data.Length));
            _file.Write(data);
            _file.Write(SHA256.HashData(data));
            if (flush) _file.Flush(true);
        }

        internal static void Replay(string path, SortManifest manifest)
        {
            if (manifest.JournalId == null) return;
            if (manifest.SchemaVersion != SortManifestStore.CurrentSchemaVersion || manifest.State is not ("Interrupted" or "UndoStopped"))
                throw new IOException("清单与活动日志状态矛盾。");
            using var file = new FileStream(LogPath(path, manifest.JournalId), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new BinaryReader(file);
            int sequence = 0;
            while (file.Position < file.Length)
            {
                int size = reader.ReadInt32();
                if (size <= 0 || size > MaxRecordBytes || ++sequence >= CheckpointInterval) throw new IOException("整理日志长度无效。");
                byte[] data = reader.ReadBytes(size);
                if (data.Length != size || !SHA256.HashData(data).AsSpan().SequenceEqual(reader.ReadBytes(32)))
                    throw new IOException("整理日志不完整或校验失败，不能自动撤销。");
                Change? delta = JsonSerializer.Deserialize<Change>(data);
                if (delta == null || delta.Sequence != sequence || delta.JournalId != manifest.JournalId
                    || !data.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(delta)))
                    throw new IOException("整理日志身份、序号或格式错误。");
                bool undo = manifest.State == "UndoStopped";
                if (delta.State == "Begin" && !undo && delta.Entry is { State: "Pending", UndoState: "None" } pending
                    && delta.Id == manifest.Entries.Count + 1 && pending.Id == delta.Id)
                {
                    manifest.Entries.Add(pending);
                    continue;
                }
                if (delta.Entry != null || delta.Id < 1 || delta.Id > manifest.Entries.Count)
                    throw new IOException("整理日志引用了未知动作。");
                SortManifestEntry entry = manifest.Entries[delta.Id - 1];
                if (!undo && entry.State == "Pending" && delta.State is "Applied" or "NotApplied") entry.State = delta.State;
                else if (undo && entry.State == "Applied" && ((entry.UndoState == "None" && delta.State == "Pending")
                    || (entry.UndoState == "Pending" && delta.State == "Applied"))) entry.UndoState = delta.State;
                else throw new IOException("整理日志动作顺序无效。");
            }
        }

        public void Dispose() => _file?.Dispose();
    }
}
