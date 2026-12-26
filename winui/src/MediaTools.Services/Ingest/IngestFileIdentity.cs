#nullable enable
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MediaTools.Services.Ingest;

/// <summary>从打开的文件读取身份。重命名不改变身份，同名替换不会继承原件的补拷资格。</summary>
public static class IngestFileIdentity
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Information
    {
        internal uint Attributes, CreatedLow, CreatedHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out Information info);
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle Open(string name, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, byte[] data, uint length);

    private static string NativePath(string path)
    {
        string full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal)) return full;
        if (full.StartsWith(@"\\", StringComparison.Ordinal))
            return @"\\?\UNC\" + full.Substring(2);
        return @"\\?\" + full;
    }

    public static string Read(SafeFileHandle file)
    {
        if (!GetFileInformationByHandle(file, out var info)) throw Failure("读取文件身份失败");
        if ((info.Attributes & 0x410) != 0 || (info.IndexHigh | info.IndexLow) == 0)
            throw new IOException("无法确认普通文件的唯一身份。");
        return $"{info.Volume:X8}-{info.IndexHigh:X8}{info.IndexLow:X8}-{info.CreatedHigh:X8}{info.CreatedLow:X8}";
    }

    public static string Read(string path)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Read(handle);
    }

    public static void Require(string path, string expected)
    {
        if (expected.Length == 0 || Read(path) != expected) throw new IOException("文件已被替换或不属于本批，拒绝操作：" + path);
    }

    // 以同一个句柄完成归属检查、必要的摘要复核和重命名，禁止路径在检查后被替换。
    public static FileStream LockForMove(string path, string expected)
    {
        const uint readAndDelete = 0x80010000, shareRead = 1, openExisting = 3, openReparsePoint = 0x00200000;
        var handle = Open(NativePath(path), readAndDelete, shareRead, IntPtr.Zero, openExisting, openReparsePoint, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid) throw Failure("无法锁定要移动的文件：" + path);
            if (Read(handle) != expected) throw new IOException("文件身份变化，拒绝移动：" + path);
            return new FileStream(handle, FileAccess.Read, 65536, false);
        }
        catch { handle.Dispose(); throw; }
    }

    public static void DeleteTemporary(string path, string expected)
    {
        using var locked = LockForMove(path, expected);
        if (!SetFileInformationByHandle(locked.SafeFileHandle, 4, new byte[] { 1 }, 1))
            throw Failure("无法清理暂存文件：" + path);
    }

    public static void Move(FileStream locked, string destination, bool replaceLedger = false)
    {
        // FILE_RENAME_INFO。只有更新自有账本时才允许替换，素材发布一律拒绝覆盖。
        byte[] name = System.Text.Encoding.Unicode.GetBytes(NativePath(destination));
        int lengthOffset = 2 * IntPtr.Size;
        byte[] data = new byte[lengthOffset + sizeof(uint) + name.Length + 2];
        if (replaceLedger) data[0] = 1;
        BitConverter.TryWriteBytes(data.AsSpan(lengthOffset), name.Length);
        name.CopyTo(data, lengthOffset + sizeof(uint));
        if (!SetFileInformationByHandle(locked.SafeFileHandle, 3, data, (uint)data.Length))
            throw Failure("无法安全发布，目标已存在、被占用或不可写：" + destination);
    }

    private static IOException Failure(string text) => new(text + " " + new Win32Exception(Marshal.GetLastWin32Error()).Message);
}
