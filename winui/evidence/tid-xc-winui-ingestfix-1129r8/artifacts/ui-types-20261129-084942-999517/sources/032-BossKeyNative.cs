#nullable enable

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace MediaTools.Windows.BossKey
{
    public sealed class BossKeyNative : IBossKeyPlatform
    {
        private readonly nint _window;
        private readonly int _pid;
        private Placement _placement;
        private bool _hasPlacement;
        public BossKeyNative(nint window, int pid) { _window = window; _pid = pid; }
        private bool OwnsWindow => IsWindow(_window) && GetWindowThreadProcessId(_window, out uint pid) != 0 && pid == _pid;
        public bool IsVisible => OwnsWindow && IsWindowVisible(_window);
        public bool Register(int id, BossKeyChord chord, out int error)
        {
            bool ok = RegisterHotKey(0, id, chord.Modifiers | 0x4000, chord.Key); // MOD_NOREPEAT
            error = ok ? 0 : Marshal.GetLastWin32Error(); return ok;
        }
        public bool Unregister(int id, out int error)
        {
            bool ok = UnregisterHotKey(0, id); error = ok ? 0 : Marshal.GetLastWin32Error(); return ok;
        }

        public bool Hide(out int error, out string detail)
        {
            error = 0;
            if (!OwnsWindow) { error = 1400; detail = "主窗口句柄或所属进程失效，未操作任何替代窗口。"; return false; }
            if (!IsVisible) { detail = "本窗口已经隐藏。"; return true; }
            _placement = new Placement { Length = (uint)Marshal.SizeOf<Placement>() };
            if (!GetWindowPlacement(_window, ref _placement))
            { error = Marshal.GetLastWin32Error(); detail = "读取原窗口状态失败，未隐藏。"; return false; }
            _hasPlacement = true;
            if (!ShowWindowAsync(_window, 0) || !WaitVisibility(false))
            { error = 1460; detail = "已请求隐藏，但未确认本窗口隐藏。"; return false; }
            detail = "已确认本窗口隐藏（1）；主进程仍普通权限运行。";
            return true;
        }

        public bool Restore(out int error, out string detail)
        {
            error = 0;
            if (!OwnsWindow) { error = 1400; detail = "主窗口已关闭或句柄失效。"; return false; }
            if (IsVisible && !_hasPlacement) { detail = "本窗口当前可见（0）。"; return true; }
            if (_hasPlacement)
            {
                Placement saved = _placement;
                saved.Flags |= 4; // WPF_ASYNCWINDOWPLACEMENT：不等待另一线程响应。
                if (!SetWindowPlacement(_window, ref saved))
                { error = Marshal.GetLastWin32Error(); detail = "恢复原窗口状态失败。"; return false; }
                ShowWindowAsync(_window, (int)saved.ShowCommand);
            }
            else ShowWindowAsync(_window, 5);
            if (!WaitVisibility(true)) { error = 1460; detail = "已请求恢复，但未确认本窗口可见。"; return false; }
            _hasPlacement = false;
            bool foreground = SetForegroundWindow(_window);
            detail = foreground ? "本窗口已恢复（0）。" : "本窗口已恢复（0）；系统未授予前台焦点。";
            return true;
        }

        private bool WaitVisibility(bool expected)
        {
            for (int i = 0; i < 20; i++)
            {
                if (!OwnsWindow) return false;
                if (IsWindowVisible(_window) == expected) return true;
                Thread.Sleep(25);
            }
            return false;
        }

        // 主进程断联自救：不改其它进程、不抢取新 HWND，不代表原状态完整恢复。
        public static string RecoverOwnWindow(nint window, out bool? hidden)
        {
            hidden = null;
            var native = new BossKeyNative(window, Environment.ProcessId);
            if (!native.OwnsWindow) return "主窗口已关闭，未执行恢复。";
            if (native.IsVisible) { hidden = false; return "本窗口当前可见。"; }
            ShowWindowAsync(window, 5);
            bool restored = native.WaitVisibility(true);
            if (native.OwnsWindow) hidden = !native.IsVisible;
            return restored ? "普通权限主进程已确认窗口恢复。" : "普通权限主进程已请求恢复，尚未确认可见。";
        }

        public static string CurrentSid()
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return identity.User?.Value ?? throw new InvalidOperationException("无法读取当前用户SID。");
        }
        public static bool IsElevated()
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        public static void VerifyProcess(Process process, long startTicks, string expectedSid)
        {
            using Process self = Process.GetCurrentProcess();
            if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != startTicks || process.SessionId != self.SessionId)
                throw new BossKeyIdentityException("老板键对端进程身份、启动时间或会话不匹配。");
            using SafeProcessHandle handle = OpenProcess(0x1000, false, process.Id);
            if (handle.IsInvalid || !OpenProcessToken(handle, 8, out SafeAccessTokenHandle token))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "读取老板键对端身份失败。");
            using (token)
            using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
                if (identity.User?.Value != expectedSid) throw new BossKeyIdentityException("老板键只允许同一用户账号授权。");
        }
        public static void VerifyWindow(nint window, int pid)
        {
            if (!IsWindow(window) || GetWindowThreadProcessId(window, out uint owner) == 0 || owner != pid)
                throw new InvalidDataException("授权窗口不属于本次主进程。");
        }
        public static void VerifyPipePeer(PipeStream pipe, int expectedPid, bool server)
        {
            uint actual;
            bool ok = server ? GetNamedPipeClientProcessId(pipe.SafePipeHandle, out actual)
                : GetNamedPipeServerProcessId(pipe.SafePipeHandle, out actual);
            if (!ok || actual != expectedPid) throw new InvalidDataException("命名管道真实对端PID不匹配。");
        }
        public static NamedPipeServerStream CreateLocalPipe(string name)
        {
            // DACL仅当前SID；另拒绝远程管道客户端。没有CurrentUserOnly跨提权级别误拒。
            string sddl = "D:P(A;;GA;;;" + CurrentSid() + ")";
            if (!ConvertStringSecurityDescriptorToSecurityDescriptor(sddl, 1, out nint descriptor, out _))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var security = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor, Inherit = false };
                SafePipeHandle handle = CreateNamedPipe("\\\\.\\pipe\\" + name,
                    0x40000000 | 0x00080000 | 3, 0x00000008, 1, 4096, 4096, 0, ref security);
                if (handle.IsInvalid) { handle.Dispose(); throw new Win32Exception(Marshal.GetLastWin32Error()); }
                try { return new NamedPipeServerStream(PipeDirection.InOut, true, false, handle); }
                catch { handle.Dispose(); throw; }
            }
            finally { LocalFree(descriptor); }
        }

        [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] private struct Placement {
            public uint Length, Flags, ShowCommand; public Point MinPosition, MaxPosition; public Rect NormalPosition;
        }
        [StructLayout(LayoutKind.Sequential)] private struct SecurityAttributes {
            public int Length; public nint Descriptor; [MarshalAs(UnmanagedType.Bool)] public bool Inherit;
        }
        [StructLayout(LayoutKind.Sequential)] public struct Message {
            public nint Window; public uint Id; public nuint WParam; public nint LParam;
            public uint Time; public int X, Y; public uint Private;
        }
        [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool UnregisterHotKey(nint hwnd, int id);
        [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool GetWindowPlacement(nint hwnd, ref Placement placement);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPlacement(nint hwnd, ref Placement placement);
        [DllImport("user32.dll")] private static extern bool ShowWindowAsync(nint hwnd, int command);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
        [DllImport("user32.dll")] public static extern bool PeekMessage(out Message message, nint hwnd, uint minimum, uint maximum, uint remove);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
        [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string sddl, uint revision, out nint descriptor, out uint size);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafePipeHandle CreateNamedPipe(string name, uint mode, uint pipeMode, uint instances, uint outSize, uint inSize, uint timeout, ref SecurityAttributes security);
        [DllImport("kernel32.dll")] private static extern nint LocalFree(nint memory);
    }
}
