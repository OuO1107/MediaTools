#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MediaTools.Services.Ingest;

namespace MediaTools.Modules.Sorter
{
    /// <summary>按后缀整理的位置结果记录；同时作为可撤销记录（locations/results-*.json）。</summary>
    public sealed class ExtensionSortResult : SortResult
    {
        public string LocationRecordPath { get; internal set; } = string.Empty;
        internal string IntentId { get; set; } = string.Empty;
        public List<ExtensionSortOutcome> Outcomes { get; } = new();
        public List<string> EnumerationErrors { get; } = new();
    }

    public sealed class ExtensionSortOutcome
    {
        public ExtensionSortOutcome(string source, string target) { Source = source; Target = target; }
        public string Source { get; }
        public string Target { get; }
        public bool Copied { get; internal set; }
        public string MoveMethod { get; internal set; } = string.Empty;
        public bool RetainedCopy { get; internal set; }
        public bool Cancelled { get; internal set; }
        public string Archive { get; internal set; } = string.Empty;
        public string Error { get; internal set; } = string.Empty;
    }

    internal static class ExtensionSortRecord
    {
        // 先独立发布完整意图。旧读者只看 results-*.json，不会把 Pending 当作结果。
        internal static string Begin(string root, ExtensionSortResult result)
        {
            string directory = SortManifestStore.CheckStatePath(SorterStatePaths.Locations(root));
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, "pending-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)
                + "-" + Guid.NewGuid().ToString("N") + ".json");
            result.IntentId = Publish(path, new
            {
                SchemaVersion = 1, RecordType = "ExtensionSortIntent", UndoSupported = false,
                Root = root, CreatedAt = DateTimeOffset.Now, State = "Pending", Files = result.Outcomes
            });
            return path;
        }

        internal static string Save(string root, ExtensionSortResult result)
        {
            string pending = SortManifestStore.CheckStatePath(result.LocationRecordPath);
            string path = Path.Combine(SorterStatePaths.Locations(root), "results-" + Path.GetFileName(pending)["pending-".Length..]);
            // 复用既有位置结果结构：Entries 里已记录每次移动的源/目标，UndoSupported 声明可撤销。
            var entries = result.Outcomes.SelectMany(item =>
            {
                var actions = new List<object>();
                if (item.RetainedCopy) actions.Add(new { Kind = "Copy", item.Source, Target = item.Target, State = "Applied", UndoState = "None" });
                if (item.Archive.Length > 0) actions.Add(new { Kind = "Archive", item.Source, Target = item.Archive, State = "Applied", UndoState = "None" });
                return actions;
            }).ToArray();
            Publish(path, new
            {
                SchemaVersion = 1, RecordType = "ExtensionSortResult", UndoSupported = true,
                Root = root, CreatedAt = DateTimeOffset.Now, State = result.Success ? "Completed" : "Interrupted",
                result.Message, result.Cancelled, Entries = entries, Files = result.Outcomes, Errors = result.EnumerationErrors
            });
            // 正式结果优先。清理失败仍可按相同的批次后缀核对两份记录。
            try
            {
                using var intent = IngestFileIdentity.LockForMove(pending, result.IntentId);
                OrientationFileSafety.RemoveTemporary(intent.SafeFileHandle);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            { result.Message += " 已保存结果，移动意图暂未清理：" + pending; }
            return path;
        }

        private static string Publish(string path, object record)
        {
            string temporary = SortManifestStore.CheckStatePath(path + ".tmp-" + Guid.NewGuid().ToString("N"));
            using var output = OrientationFileSafety.CreateTemporary(temporary);
            bool published = false;
            try
            {
                string id = IngestFileIdentity.Read(output.SafeFileHandle);
                JsonSerializer.Serialize(output, record);
                output.Flush(true);
                IngestFileIdentity.Move(output, SortManifestStore.CheckStatePath(path));
                published = true;
                return id;
            }
            finally
            {
                // 只处置本次独占创建的句柄，绝不再按路径查找和删除。
                if (!published) OrientationFileSafety.RemoveTemporary(output.SafeFileHandle);
            }
        }
    }

    /// <summary>整理记录不能确认时必须中断，不能落入旧的逐文件忽略异常分支。</summary>
    public sealed class SortManifestException : IOException
    {
        public string ManifestPath { get; }

        public SortManifestException(string message, string? manifestPath, Exception? inner = null)
            : base(message, inner) { ManifestPath = manifestPath ?? string.Empty; }
    }

    /// <summary>全程持主锁；实际写者独占 writer，准确模式仅向真实子进程交棒。</summary>
    public sealed partial class SortManifestSession : IDisposable
    {
        private readonly object _mutex = new();
        private readonly FileStream _lock;
        private FileStream? _writerLock;
        private SortManifest _manifest;
        private bool _disposed;
        private bool _faulted;
        private SortActionJournal? _journal;
        public string ManifestPath { get; }

        private SortManifestSession(string path, SortManifest manifest, FileStream batchLock, FileStream writerLock)
        {
            ManifestPath = path;
            _manifest = manifest;
            _lock = batchLock;
            _writerLock = writerLock;
        }

        public static SortManifestSession Create(string? root)
        {
            string path = string.Empty;
            FileStream? batchLock = null;
            FileStream? writerLock = null;
            try
            {
                SorterService.RequireIsolatedInputRoot(root!);
                root = SortManifestStore.CanonicalRoot(root);
                string runId = Guid.NewGuid().ToString("N");
                // 批次清单改存 %LOCALAPPDATA%\MediaTools\sorter-state\<rootKey>\batches；
                // 素材根里绝不新建 _orientation_sort_batches。
                string batches = SorterStatePaths.Batches(root);
                Directory.CreateDirectory(batches);
                string batch = Path.Combine(batches,
                    DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + runId);
                Directory.CreateDirectory(batch);
                path = Path.Combine(batch, "manifest.json");
                batchLock = SortManifestStore.AcquireLock(path);
                writerLock = SortManifestStore.AcquireWriterLock(path);
                SortManifest manifest = new SortManifest
                {
                    SchemaVersion = SortManifestStore.CurrentSchemaVersion, RunId = runId, Root = root,
                    RootKey = SorterStatePaths.RootKey(root),
                    CreatedAt = DateTimeOffset.Now, State = "Running", Entries = new List<SortManifestEntry>()
                };
                SortManifestSession session = new SortManifestSession(path, manifest, batchLock, writerLock);
                session._journal = new SortActionJournal(path, manifest);
                return session;
            }
            catch (Exception ex)
            {
                try { writerLock?.Dispose(); }
                finally { batchLock?.Dispose(); }
                throw new SortManifestException("无法创建整理记录：" + ex.Message, path, ex);
            }
        }

        public void CopyFile(string source, string target) { Apply("Copy", source, target); }
        public void MoveOriginal(string source, string target) { Apply("Archive", source, target); }

        public void CopyTransformedFile(string source, string target, Action<string, string> transform)
        {
            RequireWriter();
            if (_faulted || _manifest.State != "Running")
                throw new SortManifestException("本批次已停止，不能继续文件动作。", ManifestPath);
            string stagedSource = Path.Combine(Path.GetDirectoryName(ManifestPath)!, "source-" + Guid.NewGuid().ToString("N") + ".mp4");
            string stagedTarget = Path.Combine(Path.GetDirectoryName(ManifestPath)!, "fixed-" + Guid.NewGuid().ToString("N") + ".mp4");
            try
            {
                source = SortManifestStore.CheckPath(_manifest.Root, source);
                target = SortManifestStore.CheckPath(_manifest.Root, target);
                SortManifestStore.RequireAbsent(target);
                using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
                var original = new SortFileIdentity(input.Length, Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant());
                input.Position = 0;
                using (var staging = new FileStream(stagedSource, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    input.CopyTo(staging);
                transform(stagedSource, stagedTarget);
                SortFileIdentity corrected = SortManifestStore.ReadIdentity(stagedTarget);
                _manifest.SchemaVersion = SortManifestStore.CurrentSchemaVersion;
                var entry = new SortManifestEntry
                {
                    Id = _manifest.Entries.Count + 1, Kind = "Copy", Source = source, Target = target,
                    Sha256 = corrected.Sha256, Length = corrected.Length,
                    SourceSha256 = original.Sha256, SourceLength = original.Length, State = "Pending", UndoState = "None"
                };
                CheckTopology(entry.Source, entry.Target);
                _manifest.Entries.Add(entry);
                Record(entry, "Begin");
                SortManifestStore.RequireSourceIdentity(source, entry);
                SortManifestStore.RequireAbsent(target);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                // 建父目录之后再校验一次：防止建目录过程中出现重解析点。
                SortManifestStore.CheckPath(_manifest.Root, target);
                // 暂存区在应用数据目录、目标在素材盘时是跨卷；File.Move 会直接失败，
                // 因此统一用“不覆盖复制 + finally 删暂存”，语义与 Move 相同且跨卷可用。
                File.Copy(stagedTarget, target, false);
                SortManifestStore.RequireIdentity(target, entry);
                SortManifestStore.RequireSourceIdentity(source, entry);
                entry.State = "Applied";
                Record(entry, "Applied");
            }
            catch (Exception error)
            {
                _faulted = true;
                throw new SortManifestException("修正副本或记录写入失败，已中断：" + error.Message, ManifestPath, error);
            }
            finally
            {
                if (File.Exists(stagedSource)) File.Delete(stagedSource);
                if (File.Exists(stagedTarget)) File.Delete(stagedTarget);
            }
        }

        private void Apply(string kind, string source, string target)
        {
            RequireWriter();
            if (_faulted || _manifest.State != "Running")
                throw new SortManifestException("本批次已停止，不能继续文件动作。", ManifestPath);
            try
            {
                source = SortManifestStore.CheckPath(_manifest.Root, source);
                target = SortManifestStore.CheckPath(_manifest.Root, target);
                if (SortManifestStore.SamePath(source, target)) throw new IOException("源与目标相同。");
                SortManifestStore.RequireAbsent(target);
                SortFileIdentity identity = SortManifestStore.ReadIdentity(source);
                SortManifestEntry entry = new SortManifestEntry
                {
                    Id = _manifest.Entries.Count + 1, Kind = kind, Source = source, Target = target,
                    Sha256 = identity.Sha256, Length = identity.Length, State = "Pending", UndoState = "None"
                };
                CheckTopology(entry.Source, entry.Target);
                _manifest.Entries.Add(entry);
                Record(entry, "Begin");
                // Pending 已落盘后再次检查。失败不猜测动作是否发生，保留 Pending 供人工处理。
                SortManifestStore.CheckPath(_manifest.Root, source);
                SortManifestStore.CheckPath(_manifest.Root, target);
                SortManifestStore.RequireIdentity(source, entry);
                SortManifestStore.RequireAbsent(target);
                Directory.CreateDirectory(Path.GetDirectoryName(target) ?? throw new IOException("目标路径缺少父目录：" + target));
                SortManifestStore.CheckPath(_manifest.Root, target);
                if (kind == "Copy") File.Copy(source, target, false);
                else File.Move(source, target, false);
                SortManifestStore.RequireIdentity(target, entry);
                if (kind == "Copy") SortManifestStore.RequireIdentity(source, entry);
                else SortManifestStore.RequireAbsent(source);
                entry.State = "Applied";
                Record(entry, "Applied");
            }
            catch (Exception ex)
            {
                _faulted = true;
                throw new SortManifestException("整理动作或记录写入失败，已中断：" + ex.Message, ManifestPath, ex);
            }
        }

        public void Reload()
        {
            RequireWriter();
            try
            {
                SortManifest loaded = SortManifestStore.Load(ManifestPath);
                if (loaded.RunId != _manifest.RunId || !SortManifestStore.SamePath(loaded.Root, _manifest.Root)
                    || loaded.CreatedAt != _manifest.CreatedAt)
                    throw new IOException("整理记录身份已改变。");
                _journal?.Dispose();
                _journal = null;
                _manifest = loaded;
            }
            catch (Exception ex)
            {
                _faulted = true;
                throw new SortManifestException("无法重读整理记录：" + ex.Message, ManifestPath, ex);
            }
        }

        public void Finish(bool success)
        {
            lock (_mutex) FinishLocked(success);
        }

        private void FinishLocked(bool success)
        {
            RequireWriter();
            // 必须从磁盘读取，不能把一次落盘失败后仅存在于内存的 Applied 写回去。
            Reload();
            if (_manifest.State != "Running" && _manifest.State != "Completed" && _manifest.State != "Interrupted")
                throw new SortManifestException("整理记录已经进入撤销流程。", ManifestPath);
            if (success && (_faulted || _manifest.Entries.Exists(e => e.State == "Pending")))
                throw new SortManifestException("存在未确认动作，不能标记整理成功。", ManifestPath);
            _manifest.State = success ? "Completed" : "Interrupted";
            SortActionJournal.Finish(ManifestPath, _manifest);
        }

        private void Record(SortManifestEntry entry, string state)
        {
            RequireWriter();
            try { (_journal ?? throw new IOException("整理日志已关闭。")).Append(entry, state); }
            catch (Exception error)
            {
                _faulted = true;
                throw new SortManifestException("整理日志保存失败：" + error.Message, ManifestPath, error);
            }
        }

        private FileStream RequireWriter()
        {
            ThrowIfClosed();
            if (_writerLock == null)
                throw new SortManifestException("写者锁不可用，已停止整理。", ManifestPath);
            return _writerLock;
        }

        private void ThrowIfClosed()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            // 不在 Dispose 中写盘；按 writer → 主锁的逆序释放，封闭会话也不补记。
            try { _journal?.Dispose(); }
            finally
            {
                try { _writerLock?.Dispose(); }
                finally { _lock.Dispose(); }
            }
        }
    }

    internal sealed class SortManifest
    {
        public SortManifest() { }
        public int SchemaVersion { get; set; }
        public string RunId { get; set; } = string.Empty;
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? JournalId { get; set; }
        public string Root { get; set; } = string.Empty;
        /// <summary>素材根的 16 位哈希索引（SchemaVersion 3 起）；用于校验清单确实属于该根。</summary>
        public string RootKey { get; set; } = string.Empty;
        public DateTimeOffset CreatedAt { get; set; }
        public string State { get; set; } = string.Empty;
        public List<SortManifestEntry> Entries { get; set; } = new List<SortManifestEntry>();
    }

    internal sealed class SortManifestEntry
    {
        public SortManifestEntry() { }
        public int Id { get; set; }
        public string Kind { get; set; } = string.Empty;
        public string Source { get; set; } = string.Empty;
        public string Target { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? RenameId { get; set; }
        public long Length { get; set; }
        public string State { get; set; } = string.Empty;
        public string UndoState { get; set; } = string.Empty;
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? SourceSha256 { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public long? SourceLength { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? OriginalRotation { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? TargetRotation { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? OriginalMatrixHex { get; set; }
    }

    internal sealed record SortFileIdentity(long Length, string Sha256);

    internal static class SortManifestStore
    {
        /// <summary>旧版留在素材根里的批次夹名；仅用于识别/迁移旧数据，新清单不再写这里。</summary>
        internal const string BatchFolder = "_orientation_sort_batches";

        /// <summary>当前清单版本：3 = 清单移出素材根并带 RootKey。</summary>
        internal const int CurrentSchemaVersion = 3;

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions { WriteIndented = true };

        /// <summary>清单位置种类：新（应用数据目录）或旧（素材根内下划线夹）。</summary>
        internal enum LocationKind { StateRoot, LegacyInRoot }

        /// <summary>清单位置解析结果。新位置无法从路径反推素材根，因此 Root 可能为空，需读清单后再核。</summary>
        internal readonly struct Location
        {
            public Location(string manifestPath, LocationKind kind, string root, string rootKey)
            {
                ManifestPath = manifestPath; Kind = kind; Root = root; RootKey = rootKey;
            }
            public string ManifestPath { get; }
            public LocationKind Kind { get; }
            /// <summary>仅 LegacyInRoot 时有值。</summary>
            public string Root { get; }
            /// <summary>仅 StateRoot 时有值。</summary>
            public string RootKey { get; }
        }

        internal static bool SamePath(string left, string right)
        {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
        }

        internal static string AbsolutePath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)
                || path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
                throw new IOException("路径必须是普通绝对路径：" + path);
            string full = Path.GetFullPath(path);
            string volume = Path.GetPathRoot(full) ?? throw new IOException("路径缺少卷根目录：" + path);
            foreach (string component in full.Substring(volume.Length).Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
                if (component.EndsWith(' ') || component.EndsWith('.') || component.Contains(':'))
                    throw new IOException("拒绝存在路径别名或备用数据流的路径：" + path);
            return Path.TrimEndingDirectorySeparator(full);
        }

        internal static string CanonicalRoot(string? root)
        {
            root = AbsolutePath(root);
            CheckNoReparse(root);
            FileAttributes? attributes = Attributes(root);
            if (attributes == null || (attributes.Value & FileAttributes.Directory) == 0)
                throw new IOException("整理根目录不存在：" + root);
            return root;
        }

        internal static string CheckPath(string root, string path, bool allowBatch = false)
        {
            root = AbsolutePath(root);
            string full = AbsolutePath(path);
            string relative = Path.GetRelativePath(root, full);
            if (relative == "." || relative == ".." || Path.IsPathRooted(relative)
                || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new IOException("路径越出整理根目录或指向根目录：" + path);
            // 仅保留已知状态目录。相机文件 _DSC*.ARW 和用户目录 _外景 均为合法素材。
            if (!allowBatch && relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(part => SorterStatePaths.LegacyFolders.Contains(part, StringComparer.OrdinalIgnoreCase)))
                throw new IOException("文件动作不能指向素材根内的内部/批次目录：" + path);
            CheckNoReparse(full);
            return full;
        }

        /// <summary>校验应用数据目录下的状态路径（不要求在素材根内，但仍拒绝重解析点与路径别名）。</summary>
        internal static string CheckStatePath(string path)
        {
            string full = AbsolutePath(path);
            string stateRoot = AbsolutePath(SorterStatePaths.StateRoot);
            string relative = Path.GetRelativePath(stateRoot, full);
            if (relative == "." || Path.IsPathRooted(relative)
                || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || relative == "..")
                throw new IOException("状态路径越出应用数据目录：" + path);
            CheckNoReparse(full);
            return full;
        }

        private static void CheckNoReparse(string path)
        {
            bool leaf = true;
            for (string? current = path; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            {
                FileAttributes? attributes = Attributes(current);
                if (attributes != null)
                {
                    if ((attributes.Value & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("路径经过重解析点：" + current);
                    if (!leaf && (attributes.Value & FileAttributes.Directory) == 0)
                        throw new IOException("父路径不是目录：" + current);
                }
                leaf = false;
            }
        }

        private static FileAttributes? Attributes(string path)
        {
            try { return File.GetAttributes(path); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        internal static void RequireAbsent(string path)
        {
            if (Attributes(path) != null) throw new IOException("同名路径已存在，拒绝覆盖：" + path);
        }

        internal static SortFileIdentity ReadIdentity(string path)
        {
            FileAttributes? attributes = Attributes(path);
            if (attributes == null || (attributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("文件缺失或不是普通文件：" + path);
            long hashStart = SorterPerfTrace.Start();
            using (FileStream file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan))
            {
                long length = file.Length;
                var identity = new SortFileIdentity(length, SorterHash.Sha256(file.SafeFileHandle, out _));
                SorterPerfTrace.Stop("hash_path", hashStart);
                return identity;
            }
        }

        internal static SortFileIdentity? ReadIdentityOrAbsent(string path)
        {
            return Attributes(path) == null ? null : ReadIdentity(path);
        }

        internal static void RequireIdentity(string path, SortManifestEntry entry)
        {
            SortFileIdentity actual = entry.RenameId is null ? ReadIdentity(path) : OrientationFileSafety.RenameIdentity(path);
            if (actual.Length != entry.Length || actual.Sha256 != (entry.RenameId ?? entry.Sha256))
                throw new IOException("文件内容已变化，拒绝操作：" + path);
        }

        internal static void RequireSourceIdentity(string path, SortManifestEntry entry)
        {
            SortFileIdentity actual = ReadIdentity(path);
            if (actual.Length != (entry.SourceLength ?? entry.Length) || actual.Sha256 != (entry.SourceSha256 ?? entry.Sha256))
                throw new IOException("原件内容已变化，拒绝操作：" + path);
        }

        internal static FileStream AcquireLock(string path) { return AcquireFileLock(path, ".lock"); }
        internal static FileStream AcquireWriterLock(string path) { return AcquireFileLock(path, ".writer.lock"); }

        private static FileStream AcquireFileLock(string path, string suffix)
        {
            Location location = ResolveLocation(path);
            string lockPath = location.Kind == LocationKind.StateRoot
                ? CheckStatePath(path + suffix)
                : CheckPath(location.Root, path + suffix, true);
            return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }

        /// <summary>
        /// 解析清单位置。新位置 <c>...\sorter-state\&lt;rootKey&gt;\batches\&lt;批次&gt;\manifest.json</c>
        /// 无法从路径反推素材根，因此只校验形状与索引；素材根在读清单后按 RootKey 交叉核对。
        /// 旧位置 <c>&lt;素材根&gt;\_orientation_sort_batches\&lt;批次&gt;\manifest.json</c>
        /// 继续支持，用于历史批次与迁移前后的撤销。
        /// </summary>
        internal static Location ResolveLocation(string path)
        {
            path = AbsolutePath(path);
            if (MediaTools.Core.AppPaths.IsTestIsolationEnabled)
            {
                string input = Path.Combine(MediaTools.Core.AppPaths.TestRoot, "SorterInput");
                string expected = SorterStatePaths.Batches(input);
                if (!MediaTools.Core.AppPaths.IsPathWithinTestRoot(path)
                    || !string.Equals(Path.GetDirectoryName(Path.GetDirectoryName(path)), expected, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("隔离撤销只允许 SorterInput 的状态清单。");
            }
            if (Path.GetFileName(path) != "manifest.json") throw new IOException("记录文件名必须是 manifest.json。");
            string? batch = Path.GetDirectoryName(path);
            string? container = batch == null ? null : Path.GetDirectoryName(batch);
            if (batch == null || container == null) throw new IOException("记录不在批次目录中。");
            string name = Path.GetFileName(batch);
            if (name.Length != 48 || name[15] != '-'
                || !DateTime.TryParseExact(name.Substring(0, 15), "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out _) || !IsRunId(name.Substring(16)))
                throw new IOException("批次目录名无效。");

            string containerName = Path.GetFileName(container);
            if (string.Equals(containerName, "batches", StringComparison.OrdinalIgnoreCase))
            {
                string? keyDirectory = Path.GetDirectoryName(container);
                string? stateRoot = keyDirectory == null ? null : Path.GetDirectoryName(keyDirectory);
                if (keyDirectory == null || stateRoot == null
                    || !string.Equals(Path.GetFileName(stateRoot), "sorter-state", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("记录不在 sorter-state 批次目录中。");
                string key = Path.GetFileName(keyDirectory);
                if (key.Length != 16 || !IsLowerHex(key)) throw new IOException("状态目录索引无效。");
                CheckStatePath(path);
                return new Location(path, LocationKind.StateRoot, string.Empty, key);
            }
            if (string.Equals(containerName, BatchFolder, StringComparison.OrdinalIgnoreCase))
            {
                string? root = Path.GetDirectoryName(container);
                if (root == null) throw new IOException("记录不在批次目录中。");
                root = CanonicalRoot(root);
                CheckPath(root, path, true);
                return new Location(path, LocationKind.LegacyInRoot, root, string.Empty);
            }
            throw new IOException("记录不在批次目录中。");
        }

        internal static SortManifest Load(string path)
        {
            Location location = ResolveLocation(path);
            using (FileStream file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (JsonDocument json = JsonDocument.Parse(file))
            {
                JsonElement value = json.RootElement;
                if (value.ValueKind != JsonValueKind.Object) throw new IOException("记录必须是 JSON 对象。");
                if (!value.TryGetProperty("SchemaVersion", out JsonElement schemaElement)
                    || schemaElement.ValueKind != JsonValueKind.Number || !schemaElement.TryGetInt32(out int schema)
                    || (schema != 1 && schema != 2 && schema != CurrentSchemaVersion))
                    throw new IOException("未知整理记录版本。");
                if (schema == CurrentSchemaVersion && value.TryGetProperty("JournalId", out var journal))
                {
                    if (journal.ValueKind != JsonValueKind.String) throw new IOException("清单日志字段无效。");
                    RequireProperties(value, "SchemaVersion", "RunId", "Root", "RootKey", "CreatedAt", "State", "Entries", "JournalId");
                }
                else if (schema >= CurrentSchemaVersion)
                    RequireProperties(value, "SchemaVersion", "RunId", "Root", "RootKey", "CreatedAt", "State", "Entries");
                else RequireProperties(value, "SchemaVersion", "RunId", "Root", "CreatedAt", "State", "Entries");
                SortManifest? manifest = JsonSerializer.Deserialize<SortManifest>(value.GetRawText(), JsonOptions);
                if (manifest == null) throw new IOException("未知整理记录版本。");
                string? batchName = Path.GetFileName(Path.GetDirectoryName(path));
                if (!IsRunId(manifest.RunId) || batchName == null || !batchName.EndsWith("-" + manifest.RunId, StringComparison.Ordinal))
                    throw new IOException("RunId 与批次目录不匹配。");
                SorterService.RequireIsolatedInputRoot(manifest.Root);
                string canonical = CanonicalRoot(manifest.Root);
                if (location.Kind == LocationKind.LegacyInRoot)
                {
                    // 旧位置：素材根就是批次夹的父目录。
                    if (!SamePath(canonical, location.Root)) throw new IOException("Root 与批次位置不匹配。");
                }
                else
                {
                    // 新位置：清单必须确实属于该素材根，且声明的 RootKey 与路径索引一致。
                    // 旧版（1/2）清单被一次性迁移到状态根后必须继续可撤销，因此这里不按版本拒绝。
                    string expectedKey = SorterStatePaths.RootKey(canonical);
                    if (!string.Equals(expectedKey, location.RootKey, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("清单 RootKey 与状态目录不匹配。");
                    if (manifest.RootKey.Length > 0
                        && (!IsLowerHex(manifest.RootKey) || manifest.RootKey.Length != 16
                            || !string.Equals(manifest.RootKey, expectedKey, StringComparison.OrdinalIgnoreCase)))
                        throw new IOException("清单 RootKey 与 Root 不匹配。");
                }
                string? createdAt = value.GetProperty("CreatedAt").GetString();
                bool hasOffset = createdAt != null && (createdAt.EndsWith("Z", StringComparison.Ordinal)
                    || (createdAt.Length >= 6 && (createdAt[createdAt.Length - 6] == '+' || createdAt[createdAt.Length - 6] == '-')
                        && createdAt[createdAt.Length - 3] == ':'));
                if (!hasOffset || !value.GetProperty("CreatedAt").TryGetDateTimeOffset(out _))
                    throw new IOException("CreatedAt 必须是明确带 Z 或时区偏移的 ISO 时间。");
                if (!IsOneOf(manifest.State, "Running", "Completed", "Interrupted", "Undoing", "Undone", "UndoStopped")
                    || manifest.Entries == null || value.GetProperty("Entries").ValueKind != JsonValueKind.Array)
                    throw new IOException("批次状态或 Entries 无效。");
                // 先核对原始 JSON 的字段，再对重放后的完整动作序列执行同一套校验。
                JsonElement snapshot = value.GetProperty("Entries");
                int snapshotCount = manifest.Entries.Count;
                SortActionJournal.Replay(path, manifest);
                int index = 0;
                bool seenUndone = false;
                HashSet<string> filePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                while (index < manifest.Entries.Count)
                {
                    JsonElement item = index < snapshotCount ? snapshot[index] : JsonSerializer.SerializeToElement(manifest.Entries[index]);
                    bool transformed = schema >= 2 && item.TryGetProperty("SourceSha256", out _);
                    bool renamed = schema >= 3 && item.TryGetProperty("RenameId", out _);
                    bool rotated = item.TryGetProperty("OriginalRotation", out _);
                    if (rotated)
                        RequireProperties(item, "Id", "Kind", "Source", "Target", "Sha256", "Length", "State", "UndoState",
                            "SourceSha256", "SourceLength", "OriginalRotation", "TargetRotation", "OriginalMatrixHex");
                    else if (renamed)
                        RequireProperties(item, "Id", "Kind", "Source", "Target", "Sha256", "Length", "State", "UndoState", "RenameId");
                    else if (transformed && item.GetProperty("Kind").GetString() == "Copy")
                        RequireProperties(item, "Id", "Kind", "Source", "Target", "Sha256", "Length", "State", "UndoState", "SourceSha256", "SourceLength");
                    else RequireProperties(item, "Id", "Kind", "Source", "Target", "Sha256", "Length", "State", "UndoState");
                    SortManifestEntry entry = manifest.Entries[index++];
                    if (entry == null || entry.Id != index || !IsOneOf(entry.Kind, "Copy", "Archive", "Delete", "Rotate")
                        || entry.Length < 0 || (renamed
                            ? entry.Kind != "Archive" || entry.Sha256 != "" || entry.RenameId?.Length != 56 || !IsLowerHex(entry.RenameId)
                            : entry.Sha256 == null || entry.Sha256.Length != 64 || !IsLowerHex(entry.Sha256))
                        || !IsOneOf(entry.State, "Pending", "Applied", "NotApplied")
                        || !IsOneOf(entry.UndoState, "None", "Pending", "Applied"))
                        throw new IOException("操作记录损坏，第 " + index + " 项。");
                    if (rotated && (entry.Kind != "Rotate" || entry.SourceLength is null or < 0
                        || entry.SourceSha256 == null || entry.SourceSha256.Length != 64 || !IsLowerHex(entry.SourceSha256)))
                        throw new IOException("旋转修正的原件指纹损坏。");
                    if (entry.Kind == "Rotate" && (!rotated || entry.OriginalRotation is not (0 or 90 or 180 or 270)
                        || entry.TargetRotation is not (0 or 90 or 180 or 270)
                        || entry.OriginalMatrixHex is not { Length: 72 } || !IsLowerHex(entry.OriginalMatrixHex)))
                        throw new IOException("旋转修正角度损坏。");
                    if (transformed && !rotated && (entry.Kind != "Copy" || entry.SourceLength is null or < 0
                        || entry.SourceSha256 == null || entry.SourceSha256.Length != 64 || !IsLowerHex(entry.SourceSha256)))
                        throw new IOException("修正副本的原件指纹损坏。");
                    entry.Source = CheckPath(manifest.Root, entry.Source);
                    entry.Target = CheckPath(manifest.Root, entry.Target);
                    filePaths.Add(entry.Source);
                    filePaths.Add(entry.Target);
                    if (SamePath(entry.Source, entry.Target) && entry.Kind != "Rotate") throw new IOException("记录的源与目标相同。");
                    if (entry.Kind == "Rotate" && !SamePath(entry.Source, entry.Target)) throw new IOException("旋转修正的源与目标必须相同。");
                    if (entry.State != "Applied" && entry.UndoState != "None") throw new IOException("未执行动作不能已撤销。");
                    if (entry.UndoState != "None" && !IsOneOf(manifest.State, "Undoing", "Undone", "UndoStopped"))
                        throw new IOException("批次与撤销状态矛盾。");
                    if (manifest.State == "Undone" && (entry.State == "Pending" || (entry.State == "Applied" && entry.UndoState != "Applied")))
                        throw new IOException("Undone 仍有未确认动作。");
                    if (entry.State == "Applied")
                    {
                        if (seenUndone && entry.UndoState != "Applied") throw new IOException("撤销进度不是已确认的逆序后缀。");
                        seenUndone |= entry.UndoState == "Applied";
                    }
                }
                // 整理仅操作文件；记录不能把一个文件同时当成另一个文件的父目录。
                // 否则单纯模拟叶节点会漏掉损坏记录中的目录拓扑冲突。
                foreach (string filePath in filePaths)
                    for (string? parent = Path.GetDirectoryName(filePath); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                        if (filePaths.Contains(parent)) throw new IOException("文件路径与父目录相互冲突：" + filePath);
                return manifest;
            }
        }

        private static void RequireProperties(JsonElement element, params string[] names)
        {
            if (element.ValueKind != JsonValueKind.Object) throw new IOException("记录必须是 JSON 对象。");
            HashSet<string> expected = new HashSet<string>(names, StringComparer.Ordinal);
            foreach (JsonProperty property in element.EnumerateObject())
                if (!expected.Remove(property.Name)) throw new IOException("重复或未知 JSON 属性：" + property.Name);
            if (expected.Count != 0) throw new IOException("JSON 缺少必要属性。");
        }

        private static bool IsOneOf(string? value, params string[] choices) { return Array.IndexOf(choices, value) >= 0; }
        private static bool IsRunId(string? value) { return value != null && value.Length == 32 && IsLowerHex(value); }
        private static bool IsLowerHex(string value)
        {
            foreach (char ch in value) if (!((ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f'))) return false;
            return true;
        }

        internal static void Save(string path, SortManifest manifest)
        {
            try
            {
                Location location = ResolveLocation(path);
                if (manifest.SchemaVersion >= CurrentSchemaVersion)
                {
                    string expectedKey = SorterStatePaths.RootKey(manifest.Root);
                    if (location.Kind != LocationKind.StateRoot
                        || !string.Equals(manifest.RootKey, expectedKey, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(location.RootKey, expectedKey, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("清单 RootKey 与状态目录或素材根不一致。");
                }
                string temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
                // 临时文件必须与清单同目录；旧位置在素材根内，新位置在应用数据目录。
                if (location.Kind == LocationKind.StateRoot) CheckStatePath(temporary);
                else CheckPath(manifest.Root, temporary, true);
                using (FileStream file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(file, manifest, JsonOptions);
                    file.Flush(true);
                }
                // 同目录替换，不退化为先删旧文件再写新文件；失败留下旧记录和临时证据。
                for (int attempt = 0; ; attempt++)
                {
                    if (location.Kind == LocationKind.StateRoot) { CheckStatePath(temporary); CheckStatePath(path); }
                    else { CheckPath(manifest.Root, temporary, true); CheckPath(manifest.Root, path, true); }
                    try
                    {
                        if (Attributes(path) != null) File.Replace(temporary, path, null);
                        else File.Move(temporary, path, false);
                        break;
                    }
                    catch (IOException error) when (attempt < 5 && (error.HResult & 0xffff) is 32 or 33 or 1175)
                    {
                        System.Threading.Thread.Sleep(50);
                    }
                }
            }
            catch (Exception ex)
            {
                throw new SortManifestException("整理记录原子保存失败：" + ex.Message, path, ex);
            }
        }

        internal static void SafeLog(Action<string>? log, string message)
        {
            try { log?.Invoke(message); }
            catch (Exception) { /* 日志回调不能掩盖文件或记录的原始失败。 */ }
        }
    }
}
