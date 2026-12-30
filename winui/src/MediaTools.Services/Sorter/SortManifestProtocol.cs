#nullable enable

using System;
using System.Collections.Generic;

namespace MediaTools.Modules.Sorter
{
    public sealed partial class SortManifestSession
    {
        public string Root { get { lock (_mutex) { ThrowIfClosed(); return _root; } } }

        public bool HasPending
        {
            get
            {
                lock (_mutex)
                {
                    RequireWriter();
                    var req = SessionRequest();
                    return SortStateNative.Execute<BoolResponse>("sortstate.manifest.has_pending", req).Value;
                }
            }
        }

        public void EnsureWritable()
        {
            lock (_mutex)
            {
                RequireWriter();
                SortStateNative.Execute<EmptyResponse>("sortstate.manifest.ensure_writable", SessionRequest());
            }
        }

        public void CheckPaths(string source, string target)
        {
            lock (_mutex)
            {
                ThrowIfClosed();
                var req = SessionRequest();
                req["source"] = source;
                req["target"] = target;
                SortStateNative.Execute<EmptyResponse>("sortstate.manifest.check_paths", req);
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
                ThrowIfClosed();
                var req = SessionRequest();
                req["source"] = source;
                req["originalRotation"] = originalRotation;
                req["targetRotation"] = targetRotation;
                req["originalMatrixHex"] = Convert.ToHexString(originalMatrix).ToLowerInvariant();
                req["beforeLength"] = before.Length;
                req["beforeSha256"] = before.Sha256;
                req["afterLength"] = after.Length;
                req["afterSha256"] = after.Sha256;
                return (int)SortStateNative.Execute<IntResponse>("sortstate.manifest.begin_rotation", req).Value;
            }
        }

        private int BeginCore(string kind, string source, string target, string sha256, long length, string? renameId)
        {
            lock (_mutex)
            {
                ThrowIfClosed();
                var req = SessionRequest();
                req["kind"] = kind;
                req["source"] = source;
                req["target"] = target;
                req["sha256"] = sha256;
                req["length"] = length;
                req["renameId"] = renameId;
                return (int)SortStateNative.Execute<IntResponse>("sortstate.manifest.begin", req).Value;
            }
        }

        public void Mark(int entryId, string state)
        {
            lock (_mutex)
            {
                ThrowIfClosed();
                var req = SessionRequest();
                req["entryId"] = entryId;
                req["state"] = state;
                SortStateNative.Execute<EmptyResponse>("sortstate.manifest.mark", req);
            }
        }

        internal void CommitRemoval(int entryId, Action remove)
        {
            lock (_mutex)
            {
                ThrowIfClosed();
                var req = SessionRequest();
                req["entryId"] = entryId;
                SortManifestEntry entry = SortStateNative.ToEntry(
                    SortStateNative.Execute<NativeCommitRemovalResponse>("sortstate.manifest.commit_removal_begin", req).Entry);
                remove();
                try
                {
                    Mark(entryId, "Applied");
                }
                catch (Exception saveError)
                {
                    try
                    {
                        OrientationFileSafety.RestoreOriginal(_root, entry.Source, entry.Target,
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

        private Dictionary<string, object?> SessionRequest()
            => new Dictionary<string, object?> { ["sessionId"] = _sessionId };
    }
}
