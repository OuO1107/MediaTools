#nullable enable

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MediaTools.Services.Ingest;
using MediaTools.Services.Native;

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
        private static List<Dictionary<string, object?>> Outcomes(ExtensionSortResult result)
        {
            var list = new List<Dictionary<string, object?>>();
            foreach (ExtensionSortOutcome item in result.Outcomes)
            {
                list.Add(new Dictionary<string, object?>
                {
                    ["source"] = item.Source,
                    ["target"] = item.Target,
                    ["copied"] = item.Copied,
                    ["moveMethod"] = item.MoveMethod,
                    ["retainedCopy"] = item.RetainedCopy,
                    ["cancelled"] = item.Cancelled,
                    ["archive"] = item.Archive,
                    ["error"] = item.Error
                });
            }
            return list;
        }

        internal static string Begin(string root, ExtensionSortResult result)
        {
            var req = new Dictionary<string, object?>
            {
                ["root"] = root,
                ["outcomes"] = Outcomes(result)
            };
            SortStateNative.WithContext(req);
            var res = SortStateNative.Execute<ExtensionPrepareResponse>("sortstate.extension.begin_prepare", req);
            result.IntentId = Publish(res.Path, res.TempPath, res.Json);
            return res.Path;
        }

        internal static string Save(string root, ExtensionSortResult result)
        {
            var req = new Dictionary<string, object?>
            {
                ["root"] = root,
                ["pending"] = result.LocationRecordPath,
                ["outcomes"] = Outcomes(result),
                ["success"] = result.Success,
                ["message"] = result.Message,
                ["cancelled"] = result.Cancelled,
                ["errors"] = result.EnumerationErrors
            };
            SortStateNative.WithContext(req);
            var res = SortStateNative.Execute<ExtensionPrepareResponse>("sortstate.extension.save_build", req);
            Publish(res.Path, res.TempPath, res.Json);
            try
            {
                using var intent = IngestFileIdentity.LockForMove(result.LocationRecordPath, result.IntentId);
                OrientationFileSafety.RemoveTemporary(intent.SafeFileHandle);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
            {
                result.Message += " 已保存结果，移动意图暂未清理：" + result.LocationRecordPath;
            }
            return res.Path;
        }

        private static string Publish(string path, string temporary, string json)
        {
            using var output = OrientationFileSafety.CreateTemporary(temporary);
            bool published = false;
            try
            {
                string id = IngestFileIdentity.Read(output.SafeFileHandle);
                byte[] bytes = Encoding.UTF8.GetBytes(json);
                output.Write(bytes, 0, bytes.Length);
                output.Flush(true);
                IngestFileIdentity.Move(output, SortManifestStore.CheckStatePath(path));
                published = true;
                return id;
            }
            finally
            {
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

    /// <summary>整理清单事务会话；状态机与清单/WAL 持久化在 Rust sortstate 模块。</summary>
    public sealed partial class SortManifestSession : IDisposable
    {
        private readonly object _mutex = new();
        private ulong _sessionId;
        private string _root = string.Empty;
        private bool _disposed;
        public string ManifestPath { get; }

        private SortManifestSession(string path, string root, ulong sessionId)
        {
            ManifestPath = path;
            _root = root;
            _sessionId = sessionId;
        }

        public static SortManifestSession Create(string? root)
        {
            try
            {
                SorterService.RequireIsolatedInputRoot(root!);
                var req = new Dictionary<string, object?> { ["root"] = root ?? string.Empty };
                SortStateNative.WithContext(req);
                var res = SortStateNative.Execute<NativeSessionCreateResponse>("sortstate.manifest.create", req);
                return new SortManifestSession(res.Path, res.Root, res.SessionId);
            }
            catch (SortManifestException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new SortManifestException("无法创建整理记录：" + ex.Message, string.Empty, ex);
            }
        }

        public void CopyFile(string source, string target) { ThrowIfClosed(); ExecuteApply("Copy", source, target); }
        public void MoveOriginal(string source, string target) { ThrowIfClosed(); ExecuteApply("Archive", source, target); }

        private void ExecuteApply(string kind, string source, string target)
        {
            var req = SessionRequest();
            req["kind"] = kind;
            req["source"] = source;
            req["target"] = target;
            SortStateNative.Execute<EmptyResponse>("sortstate.manifest.apply", req);
        }

        public void CopyTransformedFile(string source, string target, Action<string, string> transform)
        {
            ThrowIfClosed();
            var req = SessionRequest();
            req["source"] = source;
            req["target"] = target;
            var prep = SortStateNative.Execute<NativeTransformPrepareResponse>("sortstate.manifest.transformed_prepare", req);
            try
            {
                try
                {
                    transform(prep.StagedSource, prep.StagedTarget);
                }
                catch (Exception transformError)
                {
                    var failReq = SessionRequest();
                    failReq["message"] = transformError.Message;
                    var failed = SortStateNative.Execute<NativeMessageResponse>("sortstate.manifest.transformed_fail", failReq);
                    throw new SortManifestException(failed.Message, ManifestPath, transformError);
                }
                SortStateNative.Execute<EmptyResponse>("sortstate.manifest.transformed_commit", SessionRequest());
            }
            finally
            {
                var cleanup = new Dictionary<string, object?>
                {
                    ["stagedSource"] = prep.StagedSource,
                    ["stagedTarget"] = prep.StagedTarget
                };
                SortStateNative.Execute<EmptyResponse>("sortstate.manifest.transformed_cleanup", cleanup);
            }
        }

        public void Reload()
        {
            ThrowIfClosed();
            SortStateNative.Execute<EmptyResponse>("sortstate.manifest.reload", SessionRequest());
            var root = SortStateNative.Execute<ValueResponse>("sortstate.manifest.root", SessionRequest()).Value;
            _root = root;
        }

        public void Finish(bool success)
        {
            lock (_mutex)
            {
                ThrowIfClosed();
                var req = SessionRequest();
                req["success"] = success;
                SortStateNative.Execute<EmptyResponse>("sortstate.manifest.finish", req);
            }
        }

        private void ThrowIfClosed()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
        }

        private void RequireWriter()
        {
            ThrowIfClosed();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            var id = _sessionId;
            _sessionId = 0;
            if (id != 0)
            {
                SortStateNative.Execute<EmptyResponse>("sortstate.manifest.dispose",
                    new Dictionary<string, object?> { ["sessionId"] = id });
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
        internal const string BatchFolder = "_orientation_sort_batches";
        internal const int CurrentSchemaVersion = 3;

        internal enum LocationKind { StateRoot, LegacyInRoot }

        internal readonly struct Location
        {
            public Location(string manifestPath, LocationKind kind, string root, string rootKey)
            {
                ManifestPath = manifestPath; Kind = kind; Root = root; RootKey = rootKey;
            }
            public string ManifestPath { get; }
            public LocationKind Kind { get; }
            public string Root { get; }
            public string RootKey { get; }
        }

        private static Dictionary<string, object?> Ctx()
        {
            var req = new Dictionary<string, object?>();
            SortStateNative.WithContext(req);
            return req;
        }

        internal static bool SamePath(string left, string right)
        {
            var req = new Dictionary<string, object?> { ["left"] = left, ["right"] = right };
            return SortStateNative.Execute<BoolResponse>("sortstate.paths.same_path", req).Value;
        }

        internal static string AbsolutePath(string? path)
        {
            var req = new Dictionary<string, object?> { ["path"] = path };
            return SortStateNative.Execute<ValueResponse>("sortstate.paths.absolute_path", req).Value;
        }

        internal static string CanonicalRoot(string? root)
        {
            var req = new Dictionary<string, object?> { ["path"] = root };
            return SortStateNative.Execute<ValueResponse>("sortstate.paths.canonical_root", req).Value;
        }

        internal static string CheckPath(string root, string path, bool allowBatch = false)
        {
            var req = new Dictionary<string, object?> { ["root"] = root, ["path"] = path, ["allowBatch"] = allowBatch };
            return SortStateNative.Execute<ValueResponse>("sortstate.paths.check_path", req).Value;
        }

        internal static string CheckStatePath(string path)
        {
            var req = Ctx();
            req["path"] = path;
            return SortStateNative.Execute<ValueResponse>("sortstate.paths.check_state_path", req).Value;
        }

        internal static void RequireAbsent(string path)
        {
            SortStateNative.Execute<EmptyResponse>("sortstate.paths.require_absent",
                new Dictionary<string, object?> { ["path"] = path });
        }

        internal static SortFileIdentity ReadIdentity(string path)
        {
            long hashStart = SorterPerfTrace.Start();
            var res = SortStateNative.Execute<IdentityResponse>("sortstate.paths.read_identity",
                new Dictionary<string, object?> { ["path"] = path });
            var identity = new SortFileIdentity(res.Length, res.Sha256);
            SorterPerfTrace.Stop("hash_path", hashStart);
            return identity;
        }

        internal static SortFileIdentity? ReadIdentityOrAbsent(string path)
        {
            var res = SortStateNative.Execute<IdentityOrAbsentResponse>("sortstate.paths.read_identity_or_absent",
                new Dictionary<string, object?> { ["path"] = path });
            return res.Exists ? new SortFileIdentity(res.Length, res.Sha256) : null;
        }

        internal static void RequireIdentity(string path, SortManifestEntry entry)
        {
            var req = new Dictionary<string, object?>
            {
                ["path"] = path, ["renameId"] = entry.RenameId, ["length"] = entry.Length, ["sha256"] = entry.Sha256
            };
            SortStateNative.Execute<EmptyResponse>("sortstate.paths.require_identity", req);
        }

        internal static void RequireSourceIdentity(string path, SortManifestEntry entry)
        {
            var req = new Dictionary<string, object?>
            {
                ["path"] = path, ["sourceLength"] = entry.SourceLength, ["sourceSha256"] = entry.SourceSha256,
                ["length"] = entry.Length, ["sha256"] = entry.Sha256
            };
            SortStateNative.Execute<EmptyResponse>("sortstate.paths.require_source_identity", req);
        }

        internal static FileStream AcquireLock(string path) { return AcquireFileLock(path, ".lock"); }
        internal static FileStream AcquireWriterLock(string path) { return AcquireFileLock(path, ".writer.lock"); }

        private static FileStream AcquireFileLock(string path, string suffix)
        {
            var req = Ctx();
            req["path"] = path;
            req["suffix"] = suffix;
            string lockPath = SortStateNative.Execute<ValueResponse>("sortstate.paths.lock_target", req).Value;
            return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }

        internal static Location ResolveLocation(string path)
        {
            var req = Ctx();
            req["path"] = path;
            var res = SortStateNative.Execute<NativeLocationResponse>("sortstate.store.resolve_location", req);
            return new Location(res.Path, res.Kind == "state" ? LocationKind.StateRoot : LocationKind.LegacyInRoot,
                res.Root, res.RootKey);
        }

        internal static SortManifest Load(string path)
        {
            var req = Ctx();
            req["path"] = path;
            var res = SortStateNative.Execute<ManifestEnvelope>("sortstate.store.load", req);
            return SortStateNative.ToManifest(res.Manifest);
        }

        internal static void Save(string path, SortManifest manifest)
        {
            var req = Ctx();
            req["path"] = path;
            req["manifest"] = SortStateNative.FromManifest(manifest);
            SortStateNative.Execute<EmptyResponse>("sortstate.store.save", req);
        }

        internal static void SafeLog(Action<string>? log, string message)
        {
            try { log?.Invoke(message); }
            catch (Exception) { /* 日志回调不能掩盖文件或记录的原始失败。 */ }
        }
    }

    // ---------- native bridge ----------
    internal sealed class ValueResponse { public string Value { get; set; } = string.Empty; }
    internal sealed class IntResponse { public long Value { get; set; } }
    internal sealed class BoolResponse { public bool Value { get; set; } }
    internal sealed class StringWarningResponse { public string Value { get; set; } = string.Empty; public string? Warning { get; set; } }
    internal sealed class NormalizeOrientationResponse { public string Horizontal { get; set; } = string.Empty; public string Vertical { get; set; } = string.Empty; }
    internal sealed class TryNormalizeResponse { public bool Ok { get; set; } public string Normalized { get; set; } = string.Empty; public string Error { get; set; } = string.Empty; }
    internal sealed class MigrationResponse { public string Result { get; set; } = string.Empty; public List<string>? Logs { get; set; } }
    internal sealed class EmptyResponse { }
    internal sealed class IdentityResponse { public long Length { get; set; } public string Sha256 { get; set; } = string.Empty; }
    internal sealed class IdentityOrAbsentResponse { public bool Exists { get; set; } public long Length { get; set; } public string Sha256 { get; set; } = string.Empty; }
    internal sealed class NativeLocationResponse { public string Path { get; set; } = string.Empty; public string Kind { get; set; } = string.Empty; public string Root { get; set; } = string.Empty; public string RootKey { get; set; } = string.Empty; }
    internal sealed class NativeEntryDto
    {
        public int Id { get; set; }
        public string Kind { get; set; } = string.Empty;
        public string Source { get; set; } = string.Empty;
        public string Target { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
        public string? RenameId { get; set; }
        public long Length { get; set; }
        public string State { get; set; } = string.Empty;
        public string UndoState { get; set; } = string.Empty;
        public string? SourceSha256 { get; set; }
        public long? SourceLength { get; set; }
        public int? OriginalRotation { get; set; }
        public int? TargetRotation { get; set; }
        public string? OriginalMatrixHex { get; set; }
    }
    internal sealed class NativeManifestDto
    {
        public int SchemaVersion { get; set; }
        public string RunId { get; set; } = string.Empty;
        public string? JournalId { get; set; }
        public string Root { get; set; } = string.Empty;
        public string RootKey { get; set; } = string.Empty;
        public DateTimeOffset CreatedAt { get; set; }
        public string State { get; set; } = string.Empty;
        public List<NativeEntryDto> Entries { get; set; } = new();
    }
    internal sealed class ManifestEnvelope { public NativeManifestDto Manifest { get; set; } = new(); }
    internal sealed class NativeSessionCreateResponse { public ulong SessionId { get; set; } public string Path { get; set; } = string.Empty; public string Root { get; set; } = string.Empty; }
    internal sealed class NativeCommitRemovalResponse { public NativeEntryDto Entry { get; set; } = new(); }
    internal sealed class NativeTransformPrepareResponse { public string StagedSource { get; set; } = string.Empty; public string StagedTarget { get; set; } = string.Empty; public long OriginalLength { get; set; } public string OriginalSha256 { get; set; } = string.Empty; }
    internal sealed class NativeMessageResponse { public string Message { get; set; } = string.Empty; }
    internal sealed class ExtensionPrepareResponse { public string Path { get; set; } = string.Empty; public string Json { get; set; } = string.Empty; public string TempPath { get; set; } = string.Empty; }
    internal sealed class BoolReasonResponse { public bool Can { get; set; } public string Reason { get; set; } = string.Empty; }
    internal sealed class NativeUndoResultDto
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        public int RestoredCount { get; set; }
        public int SkippedCount { get; set; }
        public int RotationRestoredCount { get; set; }
        public List<string>? SkippedItems { get; set; }
        public string ManifestPath { get; set; } = string.Empty;
    }
    internal sealed class NativeUndoActionDto
    {
        public int EntryIndex { get; set; }
        public string Kind { get; set; } = string.Empty;
        public NativeEntryDto Entry { get; set; } = new();
    }
    internal sealed class UndoBeginResponse
    {
        public string Owner { get; set; } = string.Empty;
        public bool Done { get; set; }
        public ulong SessionId { get; set; }
        public string ManifestPath { get; set; } = string.Empty;
        public NativeUndoResultDto? Result { get; set; }
        public List<string>? Logs { get; set; }
        public string Root { get; set; } = string.Empty;
    }
    internal sealed class UndoAdvanceResponse
    {
        public bool Done { get; set; }
        public string Action { get; set; } = string.Empty;
        public NativeUndoActionDto? Waiting { get; set; }
        public NativeUndoResultDto? Result { get; set; }
        public List<string>? Logs { get; set; }
        public string Root { get; set; } = string.Empty;
    }
    internal sealed class ExtensionUndoResponse
    {
        public NativeUndoResultDto Result { get; set; } = new();
        public List<string>? Logs { get; set; }
    }

    internal static class SortStateNative
    {
        public static void WithContext(Dictionary<string, object?> payload)
        {
            bool isolated = MediaTools.Core.AppPaths.IsTestIsolationEnabled;
            payload["isolated"] = isolated;
            payload["testRoot"] = isolated ? MediaTools.Core.AppPaths.TestRoot : string.Empty;
            payload["appData"] = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            payload["localAppData"] = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        }

        public static T Execute<T>(string operation, Dictionary<string, object?> payload, Func<int>? cancellation = null)
            where T : class
        {
            var response = NativeBackendHost.Execute<Dictionary<string, object?>, T>(operation, payload, null, cancellation);
            if (response.Success && response.Payload != null) return response.Payload;
            throw MapError(response);
        }

        private static Exception MapError<T>(NativeResponse<T> response) where T : class
        {
            string raw = response.Error ?? "原生整理服务返回失败。";
            if (!raw.StartsWith("SS|", StringComparison.Ordinal))
            {
                if (response.Cancelled) return new OperationCanceledException(raw);
                return new IOException(raw);
            }
            string[] parts = raw.Split('|');
            if (parts.Length != 5) return new IOException(raw);
            string tag = parts[1];
            string arg = parts[2];
            string message;
            string path;
            try
            {
                message = Encoding.UTF8.GetString(Convert.FromBase64String(parts[3]));
                path = Encoding.UTF8.GetString(Convert.FromBase64String(parts[4]));
            }
            catch (FormatException)
            {
                return new IOException(raw);
            }
            return tag switch
            {
                "io" => new IOException(message),
                "manifest" => new SortManifestException(message, path),
                "arg" => (arg is "kind" or "state") ? new ArgumentException(message, arg) : new ArgumentException(message),
                "invalid" => new InvalidOperationException(message),
                "cancel" => new OperationCanceledException(message),
                "unauthorized" => new UnauthorizedAccessException(message),
                "win32" => new Win32Exception(int.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out int code) ? code : 0, message),
                "json" => new JsonException(message),
                "notsupported" => new NotSupportedException(message),
                _ => new IOException(message)
            };
        }

        public static SortManifestEntry ToEntry(NativeEntryDto dto) => new()
        {
            Id = dto.Id, Kind = dto.Kind, Source = dto.Source, Target = dto.Target, Sha256 = dto.Sha256,
            RenameId = dto.RenameId, Length = dto.Length, State = dto.State, UndoState = dto.UndoState,
            SourceSha256 = dto.SourceSha256, SourceLength = dto.SourceLength,
            OriginalRotation = dto.OriginalRotation, TargetRotation = dto.TargetRotation,
            OriginalMatrixHex = dto.OriginalMatrixHex
        };

        public static SortManifest ToManifest(NativeManifestDto dto) => new()
        {
            SchemaVersion = dto.SchemaVersion, RunId = dto.RunId, JournalId = dto.JournalId,
            Root = dto.Root, RootKey = dto.RootKey, CreatedAt = dto.CreatedAt, State = dto.State,
            Entries = dto.Entries.Select(ToEntry).ToList()
        };

        public static Dictionary<string, object?> FromManifest(SortManifest manifest)
        {
            var entries = new List<Dictionary<string, object?>>();
            foreach (SortManifestEntry entry in manifest.Entries)
            {
                entries.Add(new Dictionary<string, object?>
                {
                    ["id"] = entry.Id, ["kind"] = entry.Kind, ["source"] = entry.Source, ["target"] = entry.Target,
                    ["sha256"] = entry.Sha256, ["renameId"] = entry.RenameId, ["length"] = entry.Length,
                    ["state"] = entry.State, ["undoState"] = entry.UndoState, ["sourceSha256"] = entry.SourceSha256,
                    ["sourceLength"] = entry.SourceLength, ["originalRotation"] = entry.OriginalRotation,
                    ["targetRotation"] = entry.TargetRotation, ["originalMatrixHex"] = entry.OriginalMatrixHex
                });
            }
            return new Dictionary<string, object?>
            {
                ["schemaVersion"] = manifest.SchemaVersion, ["runId"] = manifest.RunId,
                ["journalId"] = manifest.JournalId, ["root"] = manifest.Root, ["rootKey"] = manifest.RootKey,
                ["createdAt"] = manifest.CreatedAt, ["state"] = manifest.State, ["entries"] = entries
            };
        }

        public static SortUndoResult ToUndoResult(NativeUndoResultDto dto) => new()
        {
            Success = dto.Success, Message = dto.Message, RestoredCount = dto.RestoredCount,
            SkippedCount = dto.SkippedCount, RotationRestoredCount = dto.RotationRestoredCount,
            SkippedItems = dto.SkippedItems ?? new List<string>(), ManifestPath = dto.ManifestPath
        };
    }
}
