#nullable enable

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using MediaTools.Core;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using MediaTools.Services.Ingest;

namespace MediaTools.Modules.Sorter
{
    internal sealed class SortFileVerificationException : IOException
    {
        internal SortFileVerificationException(string message) : base(message) { }
    }

    internal static class OrientationFileSafety
    {
        private sealed record HandleInfoPayload(string Path, uint Attributes, uint Links, uint Volume,
            uint SizeHigh, uint SizeLow, uint IndexHigh, uint IndexLow,
            uint CreationHigh, uint CreationLow, uint WriteHigh, uint WriteLow);
        private sealed record RenameIdentityResult(bool Ok, long Length, string Key, string? Error);
        private sealed record SafetyRuleResult(string? Error);
        private sealed record PrepareDecisionResult(bool Ok, string? ErrorKind, string? Error, bool HashSamefile);
        private sealed record IsolatedResourceResult(string Path, string? Error);

        private static HandleInfoPayload InfoPayload(FileInformation info, string path) => new(
            path, info.Attributes, info.Links, info.Volume, info.SizeHigh, info.SizeLow,
            info.IndexHigh, info.IndexLow, unchecked((uint)info.Creation.dwHighDateTime),
            unchecked((uint)info.Creation.dwLowDateTime), unchecked((uint)info.Write.dwHighDateTime),
            unchecked((uint)info.Write.dwLowDateTime));

        // 只核对隔离区内预先放入的文件，归档时由服务自己创建的临时硬链接仍走原核验流程。
        internal static void RequireIndependentFile(string path)
        {
            using SafeFileHandle handle = Open(path, false, false);
            if (!GetFileInformationByHandle(handle, out FileInformation info))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法核对隔离文件身份：" + path);
            SafetyRuleResult rule = OrientNative.Call<SafetyRuleResult>("orient.safety.validate_independent",
                new { path, attributes = info.Attributes, links = info.Links });
            if (!string.IsNullOrEmpty(rule.Error)) throw new IOException(rule.Error);
        }

        // 同卷重命名不扫描视频正文。只在移动原件时用文件标识、创建及写入时间，副本和删除仍逐字节校验。
        internal static SortFileIdentity RenameIdentity(string path)
        {
            using SafeFileHandle handle = Open(path, false, false);
            return RenameIdentity(handle, path);
        }

        private static SortFileIdentity RenameIdentity(SafeFileHandle handle, string path)
        {
            if (!GetFileInformationByHandle(handle, out FileInformation info)) throw new Win32Exception(Marshal.GetLastWin32Error());
            RenameIdentityResult result = OrientNative.Call<RenameIdentityResult>("orient.safety.rename_identity",
                InfoPayload(info, path));
            if (!result.Ok) throw new IOException(result.Error ?? ("无法确认独立文件标识，原件保留：" + path));
            return new SortFileIdentity(result.Length, result.Key);
        }

        internal static void RestoreArchive(string root, SortManifestEntry entry)
        {
            using var file = new FileStream(Open(entry.Target, true, false), FileAccess.Read);
            SortManifestStore.CheckPath(root, entry.Target);
            SortManifestStore.CheckPath(root, entry.Source);
            if (entry.RenameId != null)
            {
                if (RenameIdentity(file.SafeFileHandle, entry.Target) != new SortFileIdentity(entry.Length, entry.RenameId))
                    throw new IOException("分类件已被替换，拒绝恢复：" + entry.Target);
            }
            else RequireIdentity(file, new SortFileIdentity(entry.Length, entry.Sha256));
            IngestFileIdentity.Move(file, entry.Source);
        }

        internal static void CheckIsolatedTarget(string root, string path)
        {
            SortManifestStore.CheckPath(root, path);
            if (File.Exists(path)) RequireIndependentFile(path);
        }

        internal static string IsolatedResource(string configured, string name)
        {
            IsolatedResourceResult policy = OrientNative.Call<IsolatedResourceResult>("orient.safety.isolated_resource",
                new { configured = configured ?? string.Empty, name, testRoot = AppPaths.TestRoot });
            // 选项未配置时，原服务会填入不带路径的 ffprobe 或 ffmpeg，绝不能交给系统搜索。
            if (!string.IsNullOrEmpty(policy.Error)) throw new IOException(policy.Error);
            string path = SortManifestStore.CheckPath(AppPaths.TestRoot, policy.Path);
            if (!File.Exists(path)) throw new FileNotFoundException("隔离方向识别缺少 TestRoot/Tools/" + name + "。", path);
            RequireIndependentFile(path);
            return path;
        }

        internal static void RestrictIsolatedProcess(ProcessStartInfo start)
        {
            if (!AppPaths.IsTestIsolationEnabled) return;
            start.WorkingDirectory = Path.GetDirectoryName(start.FileName)!;
            start.Environment.Remove("FFREPORT");
            start.Environment["TEMP"] = start.Environment["TMP"] = AppPaths.TestRoot;
            // 仅解封装实际媒体文件，拒绝通过播放列表或网络协议再打开其他来源。
            start.ArgumentList.Add("-protocol_whitelist");
            start.ArgumentList.Add("file");
            start.ArgumentList.Add("-format_whitelist");
            start.ArgumentList.Add("mov,mp4,m4a,3gp,3g2,mj2,matroska,webm,avi,asf,mpeg,mpegts,flv,rm");
        }

        internal static void CreateHardLink(string source, string target)
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("当前平台未实现受保护的原件归置。");
            if (!CreateHardLinkW(ToNativePath(target), ToNativePath(source), IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "原件硬链接归置失败。");
        }

        // 预检要取得 DELETE 访问权，单纯可读不能证明允许改名或删除。
        internal static void CheckRemovalAccess(string path, bool deleting)
        {
            using SafeFileHandle handle = Open(path, true, false);
            if (!GetFileInformationByHandle(handle, out FileInformation info)) throw new Win32Exception(Marshal.GetLastWin32Error());
            SafetyRuleResult rule = OrientNative.Call<SafetyRuleResult>("orient.safety.validate_removal",
                new { path, attributes = info.Attributes, deleting });
            if (!string.IsNullOrEmpty(rule.Error)) throw new IOException(rule.Error);
        }

        internal static FileStream CreateTemporary(string path)
        {
            const uint readWriteDelete = 0xc0010000, createNew = 1;
            var handle = CreateFileW(ToNativePath(path), readWriteDelete, 0, IntPtr.Zero, createNew, 0x00200000, IntPtr.Zero);
            if (!handle.IsInvalid) return new FileStream(handle, FileAccess.ReadWrite);
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException("无法独占创建临时文件：" + path, new Win32Exception(error));
        }

        internal static void RemoveTemporary(SafeFileHandle handle)
        {
            byte delete = 1;
            if (!SetFileInformationByHandle(handle, 4, ref delete, 1))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "按句柄清理临时文件失败。");
        }

        private delegate uint CopyProgress(long total, long copied, long streamSize, long streamCopied,
            uint stream, uint reason, IntPtr source, IntPtr target, IntPtr data);

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CopyFileExW(string source, string target, CopyProgress progress, IntPtr data,
            IntPtr cancel, uint flags);

        // 从系统实际写入的目标句柄记录归属。复制结束后才按路径读取，可能认领同名替换件。
        internal static string CopyTemporary(string source, string temporary)
        {
            string? id = null;
            Exception? error = null;
            uint Capture(long total, long copied, long size, long done, uint stream, uint reason,
                IntPtr input, IntPtr output, IntPtr data)
            {
                try
                {
                    using var handle = new SafeFileHandle(output, ownsHandle: false);
                    id = IngestFileIdentity.Read(handle);
                    return 3; // PROGRESS_QUIET，已取得身份，后续流继续复制。
                }
                catch (Exception failure) { error = failure; return 2; } // PROGRESS_STOP，保留未确认文件。
            }
            if (!CopyFileExW(ToNativePath(source), ToNativePath(temporary), Capture, IntPtr.Zero, IntPtr.Zero, 1))
                throw new IOException("不能创建跨卷副本。", error ?? new Win32Exception(Marshal.GetLastWin32Error()));
            return id ?? throw new IOException("未取得临时副本身份，已保留源文件。");
        }

        internal static SortFileIdentity PublishCopy(string temporary, string id, string target, SortFileIdentity expected)
        {
            using var locked = IngestFileIdentity.LockForMove(temporary, id);
            SortFileIdentity actual = RenameIdentity(locked.SafeFileHandle, temporary);
            RequireIdentity(locked, expected);
            IngestFileIdentity.Move(locked, target);
            return actual;
        }

        internal static void VerifiedRemove(string root, string source, string backup, SortFileIdentity expected,
            bool sameFile = false, SortFileIdentity? sourceId = null, SortFileIdentity? backupId = null)
        {
            using PreparedRemoval removal = PrepareRemoval(root, source, backup, expected, sameFile, sourceId, backupId);
            removal.Commit();
        }

        /// <summary>
        /// 在清单锁外打开并核验受保护句柄。句柄持续拒绝写入，直到 <see cref="PreparedRemoval.Commit"/> 在锁内完成删除。
        /// </summary>
        internal static PreparedRemoval PrepareRemoval(string root, string source, string backup, SortFileIdentity expected,
            bool sameFile = false, SortFileIdentity? sourceId = null, SortFileIdentity? backupId = null, SourcePin? pin = null)
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("当前平台未实现等价句柄保护，拒绝移除原件。");
            SortManifestStore.CheckPath(root, source);
            SortManifestStore.CheckPath(root, backup);
            SafeFileHandle originalHandle = Open(source, true, false);
            SafeFileHandle? backupHandle = null;
            try
            {
                backupHandle = Open(backup, false, sameFile);
                if (!GetFileInformationByHandle(originalHandle, out FileInformation originalInfo)
                    || !GetFileInformationByHandle(backupHandle, out FileInformation backupInfo))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "无法确认文件句柄身份。");
                PrepareDecisionResult decision = OrientNative.Call<PrepareDecisionResult>("orient.safety.prepare_decision", new
                {
                    source = InfoPayload(originalInfo, source),
                    backup = InfoPayload(backupInfo, backup),
                    sourceId = sourceId?.Sha256,
                    backupId = backupId?.Sha256,
                    sameFile
                });
                if (!decision.Ok)
                {
                    if (decision.ErrorKind == "verification")
                        throw new SortFileVerificationException(decision.Error ?? "文件句柄核验失败。");
                    throw new IOException(decision.Error ?? "无法确认文件句柄身份。");
                }
                var original = new FileStream(originalHandle, FileAccess.Read, 1);
                var saved = new FileStream(backupHandle, FileAccess.Read, 1);
                var removal = new PreparedRemoval(root, source, backup, original, saved, pin);
                try
                {
                    if (pin != null && pin.Proves(originalInfo, expected)) SorterPerfTrace.Count("hash_pinned");
                    else RequireIdentity(original, expected);
                    // 同一硬链接文件的两个句柄指向同一份内容，且都不允许写入，只需核验一次。
                    if (decision.HashSamefile) SorterPerfTrace.Count("hash_samefile");
                    else RequireIdentity(saved, expected);
                    return removal;
                }
                catch
                {
                    removal.Dispose();
                    throw;
                }
            }
            catch
            {
                originalHandle.Dispose();
                backupHandle?.Dispose();
                throw;
            }
        }

        private static bool HasStableIndex(FileInformation info) => (info.IndexHigh | info.IndexLow) != 0;

        internal sealed class PreparedRemoval : IDisposable
        {
            private readonly string _root, _source, _backup;
            private readonly FileStream _original, _saved;
            private readonly SourcePin? _pin;

            internal PreparedRemoval(string root, string source, string backup, FileStream original, FileStream saved, SourcePin? pin)
            {
                _root = root; _source = source; _backup = backup;
                _original = original; _saved = saved; _pin = pin;
            }

            internal void Commit()
            {
                try
                {
                    SortManifestStore.CheckPath(_root, _source);
                    SortManifestStore.CheckPath(_root, _backup);
                    byte delete = 1;
                    if (!SetFileInformationByHandle(_original.SafeFileHandle, 4, ref delete, 1))
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "按句柄删除原件失败。");
                }
                finally
                {
                    // 释放全部句柄后删除才生效，清单保存失败时的恢复流程需要原路径已空出。
                    Dispose();
                    _pin?.Dispose();
                }
            }

            public void Dispose()
            {
                _original.Dispose();
                _saved.Dispose();
            }
        }

        /// <summary>从首次计算 SHA-256 起持续持有源文件的只读句柄并拒绝写入，供后续复制与归置复用同一份核验结果。</summary>
        internal sealed class SourcePin : IDisposable
        {
            private readonly FileStream _stream;
            private readonly FileInformation _info;

            private SourcePin(FileStream stream, FileInformation info, SortFileIdentity identity)
            {
                _stream = stream; _info = info; Identity = identity;
            }

            internal SortFileIdentity Identity { get; }

            internal static SourcePin? TryOpen(string path)
            {
                if (!OperatingSystem.IsWindows() || !SorterStorage.IsLocalFixed(path)) return null;
                SafeFileHandle handle = CreateFileW(ToNativePath(path), 0x80000000u, 1u | 4u, IntPtr.Zero, 3,
                    0x00200000 | 0x08000000, IntPtr.Zero);
                if (handle.IsInvalid) { handle.Dispose(); return null; }
                if (!GetFileInformationByHandle(handle, out FileInformation info) || (info.Attributes & 0x410) != 0
                    || !HasStableIndex(info) || info.Links != 1)
                {
                    handle.Dispose();
                    return null;
                }
                var stream = new FileStream(handle, FileAccess.Read, 1);
                try
                {
                    long hashStart = SorterPerfTrace.Start();
                    long length = stream.Length;
                    string digest = SorterHash.Sha256(handle, out long read);
                    SorterPerfTrace.Stop("hash_path", hashStart);
                    if (read != length) { stream.Dispose(); return null; }
                    return new SourcePin(stream, info, new SortFileIdentity(length, digest));
                }
                catch
                {
                    stream.Dispose();
                    throw;
                }
            }

            private bool _disposed;

            internal bool Proves(FileInformation other, SortFileIdentity expected) =>
                !_disposed && Identity == expected
                && other.Volume == _info.Volume && other.IndexHigh == _info.IndexHigh && other.IndexLow == _info.IndexLow
                && other.SizeHigh == _info.SizeHigh && other.SizeLow == _info.SizeLow
                && other.Write.dwHighDateTime == _info.Write.dwHighDateTime && other.Write.dwLowDateTime == _info.Write.dwLowDateTime;

            internal void CopyTo(Stream target)
            {
                _stream.Position = 0;
                _stream.CopyTo(target, 1024 * 1024);
            }

            public void Dispose()
            {
                _disposed = true;
                _stream.Dispose();
            }
        }

        internal static void RestoreOriginal(string root, string source, string backup, SortFileIdentity expected)
        {
            SortManifestStore.CheckPath(root, source);
            SortManifestStore.CheckPath(root, backup);
            using SafeFileHandle backupHandle = Open(backup, false, false);
            if (!GetFileInformationByHandle(backupHandle, out FileInformation information) || (information.Attributes & 0x410) != 0)
                throw new IOException("无法确认恢复备份的普通文件句柄。");
            using var saved = new FileStream(backupHandle, FileAccess.Read);
            RequireIdentity(saved, expected);
            SortManifestStore.CheckPath(root, source);
            SortManifestStore.RequireAbsent(source);
            CreateHardLink(backup, source);
            if (SortManifestStore.ReadIdentity(source) != expected)
                throw new IOException("恢复原路径后的 SHA256 不匹配，保留备份和记录供核对。");
        }

        // 清单及安全检查仍使用普通绝对路径；仅在 Win32 边界消除 MAX_PATH 限制。
        internal static string ToNativePath(string path)
        {
            string full = SortManifestStore.AbsolutePath(path);
            return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full.Substring(2) : @"\\?\" + full;
        }

        private static SafeFileHandle Open(string path, bool delete, bool shareDelete)
        {
            SafeFileHandle handle = CreateFileW(ToNativePath(path), 0x80000000u | (delete ? 0x10000u : 0),
                1u | (shareDelete ? 4u : 0), IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
            if (!handle.IsInvalid) return handle;
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error, "无法保护文件句柄：" + path);
        }

        private static void RequireIdentity(FileStream stream, SortFileIdentity expected)
        {
            long hashStart = SorterPerfTrace.Start();
            stream.Position = 0;
            long length = stream.Length;
            string digest = SorterHash.Sha256(stream.SafeFileHandle, out long read);
            SorterPerfTrace.Stop("hash_handle", hashStart);
            if (length != expected.Length || read != length || digest != expected.Sha256)
                throw new SortFileVerificationException("句柄内容核验失败，未移除原件。");
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct FileInformation
        {
            internal uint Attributes;
            internal System.Runtime.InteropServices.ComTypes.FILETIME Creation;
            internal System.Runtime.InteropServices.ComTypes.FILETIME Access;
            internal System.Runtime.InteropServices.ComTypes.FILETIME Write;
            internal uint Volume;
            internal uint SizeHigh;
            internal uint SizeLow;
            internal uint Links;
            internal uint IndexHigh;
            internal uint IndexLow;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateHardLinkW(string target, string source, IntPtr security);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string fileName, uint access, uint share, IntPtr security,
            uint creation, uint flags, IntPtr template);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, ref byte information, uint size);
    }
}
