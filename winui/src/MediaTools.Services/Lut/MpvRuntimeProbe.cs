#nullable enable
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace MediaTools.Services.Lut;

/// <summary>Loads only the user-installed libmpv DLL and never starts mpv.exe.</summary>
public static class MpvRuntimeProbe
{
    public static bool TryLoad(string? path, out string reason)
    {
        reason = string.Empty;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) { reason = "未安装 MPV（libmpv）"; return false; }
        IntPtr handle = IntPtr.Zero;
        try
        {
            handle = NativeLibrary.Load(Path.GetFullPath(path));
            if (!NativeLibrary.TryGetExport(handle, "mpv_create", out _)
                || !NativeLibrary.TryGetExport(handle, "mpv_initialize", out _)
                || !NativeLibrary.TryGetExport(handle, "mpv_command", out _))
            { reason = "MPV 文件缺少 libmpv 核心接口"; return false; }
            reason = "MPV libmpv 已加载（同进程）";
            return true;
        }
        catch (Exception error) when (error is DllNotFoundException or BadImageFormatException or IOException)
        { reason = "MPV 加载失败：" + error.Message; return false; }
        finally { if (handle != IntPtr.Zero) NativeLibrary.Free(handle); }
    }
}
