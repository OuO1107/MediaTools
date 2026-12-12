#nullable enable

using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace MediaTools.Modules.Sorter
{
    internal sealed class SortFileVerificationException : IOException
    {
        internal SortFileVerificationException(string message) : base(message) { }
    }

    internal static class OrientationFileSafety
    {
        internal static void CreateHardLink(string source, string target)
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("当前平台未实现受保护的原件归置。");
            if (!CreateHardLinkW(ToNativePath(target), ToNativePath(source), IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "原件硬链接归置失败。");
        }

        internal static void VerifiedRemove(string root, string source, string backup, SortFileIdentity expected, bool sameFile = false)
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("当前平台未实现等价句柄保护，拒绝移除原件。");
            SortManifestStore.CheckPath(root, source);
            SortManifestStore.CheckPath(root, backup);
            using SafeFileHandle originalHandle = Open(source, true, false);
            using SafeFileHandle backupHandle = Open(backup, false, sameFile);
            if (!GetFileInformationByHandle(originalHandle, out FileInformation originalInfo)
                || !GetFileInformationByHandle(backupHandle, out FileInformation backupInfo))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法确认文件句柄身份。");
            if ((originalInfo.Attributes & 0x410) != 0 || (backupInfo.Attributes & 0x410) != 0)
                throw new SortFileVerificationException("拒绝非普通文件或重解析点句柄。");
            if (sameFile && (originalInfo.Volume != backupInfo.Volume || originalInfo.IndexHigh != backupInfo.IndexHigh
                || originalInfo.IndexLow != backupInfo.IndexLow))
                throw new SortFileVerificationException("归置备份与原件不是同一硬链接文件。");
            using var original = new FileStream(originalHandle, FileAccess.Read);
            using var saved = new FileStream(backupHandle, FileAccess.Read);
            RequireIdentity(original, expected);
            RequireIdentity(saved, expected);
            SortManifestStore.CheckPath(root, source);
            SortManifestStore.CheckPath(root, backup);
            byte delete = 1;
            if (!SetFileInformationByHandle(originalHandle, 4, ref delete, 1))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "按句柄删除原件失败。");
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
            stream.Position = 0;
            long length = stream.Length;
            string digest = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            if (length != expected.Length || stream.Position != length || digest != expected.Sha256)
                throw new SortFileVerificationException("句柄内容核验失败，未移除原件。");
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileInformation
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
