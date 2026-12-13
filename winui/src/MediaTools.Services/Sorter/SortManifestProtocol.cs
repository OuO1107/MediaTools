#nullable enable

using System;
using System.Collections.Generic;
using System.IO;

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
                var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { source, target };
                foreach (SortManifestEntry entry in _manifest.Entries) { paths.Add(entry.Source); paths.Add(entry.Target); }
                foreach (string path in paths)
                    for (string? parent = Path.GetDirectoryName(path); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                        if (paths.Contains(parent)) throw new SortManifestException("清单中文件路径与父目录相互冲突。", ManifestPath);
                var pending = new SortManifestEntry
                {
                    Id = _manifest.Entries.Count + 1, Kind = kind, Source = source, Target = target,
                    Sha256 = sha256, RenameId = renameId, Length = length, State = "Pending", UndoState = "None"
                };
                _manifest.Entries.Add(pending);
                Save();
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
                Save();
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
}
