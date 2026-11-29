#nullable enable

using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace MediaTools.Windows.BossKey
{
    public sealed class BossKeyNative : IBossKeyTargetPlatform, IBossKeyWindowActions
    {
        private readonly nint _window;
        private readonly int _pid;
        private readonly string _sid;
        private readonly int _session;
        private readonly List<TraySnapshot> _tray = new();
        private readonly BossKeyAudio _audio = new();
        public BossKeyTargets Targets { get; }
        public bool HasEffects => _tray.Count != 0 || _audio.HasRecords;
        public BossKeyNative(nint window, int pid)
        {
            _window = window; _pid = pid; _sid = CurrentSid();
            using Process self = Process.GetCurrentProcess();
            _session = self.SessionId;
            Targets = new BossKeyTargets(this);
        }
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

        public bool Hide(out int error, out string detail) => Targets.Hide(out error, out detail);
        public bool Restore(out int error, out string detail) => Targets.Restore(out error, out detail);
        private sealed record SavedWindow(Placement Placement, bool Foreground);

        private BossKeyBinding? ReadWindow(nint window, bool includeOwn = false)
        {
            if (window == 0 || !IsWindow(window) || !IsWindowVisible(window)
                || window == GetShellWindow() || window == GetDesktopWindow()
                || GetAncestor(window, 2) != window || (!includeOwn && window == _window)) return null;
            var title = new StringBuilder(513);
            GetWindowText(window, title, title.Capacity);
            if (title.Length == 0) return null;
            var name = new StringBuilder(257);
            GetClassName(window, name, name.Capacity);
            GetWindowThreadProcessId(window, out uint pid);
            if (pid == 0 || pid == Environment.ProcessId || (!includeOwn && pid == _pid)) return null;
            try
            {
                using Process process = Process.GetProcessById((int)pid);
                if (process.SessionId != _session) return null;
                using SafeProcessHandle handle = OpenProcess(0x1000, false, (int)pid);
                if (handle.IsInvalid || !OpenProcessToken(handle, 8, out SafeAccessTokenHandle token)) return null;
                using (token)
                using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
                    if (identity.User?.Value != _sid) return null;
                var path = new StringBuilder(1025); uint length = 1024;
                if (!QueryFullProcessImageName(handle, 0, path, ref length)) return null;
                var binding = new BossKeyBinding {
                    Handle = window.ToInt64(), ProcessId = (int)pid, ProcessStartTicks = process.StartTime.ToUniversalTime().Ticks,
                    ProcessPath = path.ToString(), Title = title.ToString(), ClassName = name.ToString()
                };
                return binding.IsValid ? binding : null;
            }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException or ArgumentException)
            { return null; } // 不把无法核验的系统/已退进程列成可绑定窗口。
        }

        public BossKeyBinding[] Enumerate()
        {
            var result = new List<BossKeyBinding>();
            EnumWindows((window, _) => {
                if (result.Count >= 128) return false;
                BossKeyBinding? binding = ReadWindow(window);
                if (binding is not null) result.Add(binding);
                return true;
            }, 0);
            return result.ToArray();
        }
        public BossKeyBinding? GetForeground() => ReadWindow(GetForegroundWindow());
        public BossKeyBinding? GetOwnWindow() => ReadWindow(_window, true);

        // 0=原实例；1400=原窗口/进程已消失；其他错误保留恢复账本，不碰替身。
        private static int Identity(BossKeyBinding window)
        {
            if (!IsWindow((nint)window.Handle) || GetWindowThreadProcessId((nint)window.Handle, out uint pid) == 0
                || pid != window.ProcessId) return 1400;
            return ProcessIdentity(window);
        }
        private static int ProcessIdentity(BossKeyBinding window)
        {
            try
            {
                using Process process = Process.GetProcessById(window.ProcessId);
                if (process.StartTime.ToUniversalTime().Ticks != window.ProcessStartTicks) return 1400;
                using SafeProcessHandle handle = OpenProcess(0x1000, false, window.ProcessId);
                var path = new StringBuilder(1025); uint length = 1024;
                if (handle.IsInvalid || !QueryFullProcessImageName(handle, 0, path, ref length)) return 5;
                return StringComparer.OrdinalIgnoreCase.Equals(path.ToString(), window.ProcessPath) ? 0 : 1400;
            }
            catch (ArgumentException) { return 1400; }
            catch (InvalidOperationException) { return 1400; }
            catch (Win32Exception error) { return error.NativeErrorCode == 0 ? 5 : error.NativeErrorCode; }
        }
        public bool Capture(BossKeyBinding window, out BossKeyWindowSnapshot? snapshot, out int error)
        {
            snapshot = null; error = Identity(window);
            if (error != 0 || !IsWindowVisible((nint)window.Handle)) return false;
            Placement placement = new() { Length = (uint)Marshal.SizeOf<Placement>() };
            if (!GetWindowPlacement((nint)window.Handle, ref placement)) { error = Marshal.GetLastWin32Error(); return false; }
            snapshot = new(window, new SavedWindow(placement, GetForegroundWindow() == (nint)window.Handle));
            return true;
        }
        public bool Hide(BossKeyWindowSnapshot snapshot, out int error)
        {
            error = Identity(snapshot.Window);
            if (error != 0) return false;
            ShowWindowAsync((nint)snapshot.Window.Handle, 0);
            if (WaitVisibility(snapshot.Window, false)) return true;
            error = 1460; return false;
        }
        public bool Restore(BossKeyWindowSnapshot snapshot, out int error)
        {
            error = Identity(snapshot.Window);
            if (error == 1400) { error = 0; return true; }
            if (error != 0) return false;
            var saved = (SavedWindow)snapshot.State;
            Placement placement = saved.Placement;
            placement.Flags |= 4; // 异步恢复完整 WINDOWPLACEMENT，保留最大化/最小化和位置。
            if (!SetWindowPlacement((nint)snapshot.Window.Handle, ref placement)) { error = Marshal.GetLastWin32Error(); return false; }
            ShowWindowAsync((nint)snapshot.Window.Handle, (int)placement.ShowCommand);
            if (!WaitVisibility(snapshot.Window, true)) { error = 1460; return false; }
            if (saved.Foreground) SetForegroundWindow((nint)snapshot.Window.Handle); // 前台受系统策略限制。
            return true;
        }
        private static bool WaitVisibility(BossKeyBinding window, bool expected)
        {
            for (int i = 0; i < 20; i++)
            {
                if (Identity(window) != 0) return false;
                if (IsWindowVisible((nint)window.Handle) == expected) return true;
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
            for (int i = 0; i < 20 && native.OwnsWindow && !native.IsVisible; i++) Thread.Sleep(25);
            bool restored = native.OwnsWindow && native.IsVisible;
            if (native.OwnsWindow) hidden = !native.IsVisible;
            return restored ? "普通权限主进程已确认窗口恢复。" : "普通权限主进程已请求恢复，尚未确认可见。";
        }

        public string Prepare(BossKeyBinding[] windows, bool hideTray)
        {
            var warnings = new List<string>();
            var pids = windows.Where(w => Identity(w) == 0).Select(w => w.ProcessId).ToHashSet();
            var sent = new HashSet<nint>();
            int failed = 0;
            bool Pause(nint window, nint unused)
            {
                GetWindowThreadProcessId(window, out uint pid);
                if (pids.Contains((int)pid) && sent.Count < 4096 && sent.Add(window)
                    && !PostMessage(window, 0x0319, window, (nint)(47 << 16))) failed++;
                return sent.Count < 4096;
            }
            EnumWindows((window, _) => {
                Pause(window, 0);
                GetWindowThreadProcessId(window, out uint pid);
                if (pids.Contains((int)pid)) EnumChildWindows(window, Pause, 0);
                return sent.Count < 4096;
            }, 0);
            if (failed != 0) warnings.Add("部分暂停消息未投递。");
            // 47 是明确暂停，不发送播放/暂停切换；恢复仅还原静音，不自动续播。
            string audioWarning = _audio.Mute(windows);
            if (audioWarning.Length != 0) warnings.Add(audioWarning);
            if (hideTray)
            {
                List<TrayButton> buttons = ScanTray(out string trayWarning);
                if (trayWarning.Length != 0) warnings.Add(trayWarning);
                foreach (TrayButton button in buttons.Where(b => !b.Hidden))
                {
                    BossKeyBinding? target = windows.FirstOrDefault(w => w.ProcessId == button.OwnerPid && Identity(w) == 0);
                    if (target is null) continue;
                    using Process explorer = Process.GetProcessById(button.ExplorerPid);
                    var saved = new TraySnapshot(button, target, explorer.StartTime.ToUniversalTime().Ticks);
                    _tray.Add(saved); // 先保留恢复凭据，再请求隐藏。
                    if (!Toolbar(button.Toolbar, 0x0404, button.Command, 1, out nint result) || result == 0)
                        warnings.Add("部分托盘图标未确认隐藏。");
                }
            }
            return string.Concat(warnings.Distinct());
        }

        public bool RecoverEffects(out string warning)
        {
            bool audioOk = _audio.Restore(out string audioWarning);
            string trayWarning = "";
            if (_tray.Count != 0)
            {
                List<TrayButton> buttons = ScanTray(out trayWarning);
                foreach (TraySnapshot saved in _tray.ToArray())
                {
                    if (!IsWindow(saved.Button.Toolbar) || ProcessIdentity(saved.Target) == 1400)
                    { _tray.Remove(saved); continue; }
                    try
                    {
                        using Process explorer = Process.GetProcessById(saved.Button.ExplorerPid);
                        if (explorer.StartTime.ToUniversalTime().Ticks != saved.ExplorerStartTicks)
                        { _tray.Remove(saved); continue; }
                    }
                    catch (ArgumentException) { _tray.Remove(saved); continue; }
                    // 必须回到原 Explorer 实例的同一工具栏，防止 HWND 与按钮序号复用误恢复。
                    TrayButton? current = buttons.FirstOrDefault(b => b.ExplorerPid == saved.Button.ExplorerPid
                        && b.Toolbar == saved.Button.Toolbar && b.Command == saved.Button.Command
                        && b.Owner == saved.Button.Owner && b.OwnerPid == saved.Target.ProcessId);
                    if (current is null)
                    {
                        if (trayWarning.Length == 0) _tray.Remove(saved); // 图标已被原程序移除，不对其它按钮兜底显示。
                        continue;
                    }
                    if (!current.Hidden || (Toolbar(current.Toolbar, 0x0404, current.Command, 0, out nint result) && result != 0))
                        _tray.Remove(saved);
                }
            }
            warning = audioWarning + trayWarning + (_tray.Count == 0 ? "" : "部分托盘图标仍待恢复。");
            return audioOk && _tray.Count == 0;
        }

        private sealed record TrayButton(nint Toolbar, int ExplorerPid, int Command, nint Owner, int OwnerPid, bool Hidden);
        private sealed record TraySnapshot(TrayButton Button, BossKeyBinding Target, long ExplorerStartTicks);
        private static bool Toolbar(nint toolbar, uint message, nint wParam, nint lParam, out nint result) =>
            SendMessageTimeout(toolbar, message, wParam, lParam, 2, 200, out result) != 0;

        // 沿老版 Explorer 工具栏方案；仅处理同账号 Explorer、同位数及本次实际改变的按钮。
        private List<TrayButton> ScanTray(out string warning)
        {
            warning = "";
            var result = new List<TrayButton>();
            var toolbars = new HashSet<nint>();
            foreach (string rootName in new[] { "Shell_TrayWnd", "NotifyIconOverflowWindow" })
            {
                nint root = FindWindow(rootName, null);
                if (root == 0) continue;
                EnumChildWindows(root, (window, _) => {
                    var name = new StringBuilder(256); GetClassName(window, name, name.Capacity);
                    if (name.ToString() == "ToolbarWindow32")
                    {
                        bool allowed = rootName == "NotifyIconOverflowWindow";
                        for (nint parent = GetParent(window); !allowed && parent != 0; parent = GetParent(parent))
                        {
                            name.Clear(); GetClassName(parent, name, name.Capacity);
                            allowed = name.ToString() == "TrayNotifyWnd";
                        }
                        if (allowed) toolbars.Add(window);
                    }
                    return true;
                }, 0);
            }
            if (toolbars.Count == 0) { warning = "当前 Explorer 托盘结构不受支持（Win11 24H2 起可能失效），未操作图标。"; return result; }
            var elapsed = Stopwatch.StartNew();
            foreach (nint toolbar in toolbars)
            {
                GetWindowThreadProcessId(toolbar, out uint pid);
                using SafeProcessHandle process = OpenProcess(0x1038, false, (int)pid);
                if (process.IsInvalid) { warning = "没有权限访问部分 Explorer 托盘。"; continue; }
                try
                {
                    using Process owner = Process.GetProcessById((int)pid);
                    VerifyProcess(owner, owner.StartTime.ToUniversalTime().Ticks, _sid);
                    var path = new StringBuilder(1025); uint size = 1024;
                    if (!QueryFullProcessImageName(process, 0, path, ref size)
                        || !string.Equals(Path.GetFileName(path.ToString()), "explorer.exe", StringComparison.OrdinalIgnoreCase))
                    { warning = "托盘宿主身份不匹配，未操作。"; continue; }
                    if (!IsWow64Process(process, out bool wow64) || (Environment.Is64BitProcess && wow64) || !Environment.Is64BitProcess)
                    { warning = "托盘宿主位数不匹配，未操作。"; continue; }
                    nint remote = VirtualAllocEx(process, 0, (nuint)32, 0x3000, 4);
                    if (remote == 0) { warning = "无法读取托盘按钮。"; continue; }
                    try
                    {
                        if (!Toolbar(toolbar, 0x0418, 0, 0, out nint count) || count < 0 || count > 512)
                        { warning = "托盘按钮读取失败或数量超限。"; continue; }
                        for (int i = 0; i < (int)count; i++)
                        {
                            if (elapsed.Elapsed > TimeSpan.FromSeconds(3)) { warning = "托盘扫描超时，未扫描部分保持原样。"; break; }
                            if (!Toolbar(toolbar, 0x0417, i, remote, out nint ok) || ok == 0)
                            { warning = "部分托盘按钮不可读。"; break; }
                            byte[] bytes = new byte[32];
                            if (!ReadProcessMemory(process, remote, bytes, bytes.Length, out nint read) || read != bytes.Length)
                            { warning = "部分托盘按钮不可读。"; continue; }
                            nint data = (nint)BitConverter.ToInt64(bytes, 16);
                            byte[] ownerBytes = new byte[8];
                            if (data == 0 || !ReadProcessMemory(process, data, ownerBytes, 8, out read) || read != 8)
                            { warning = "部分托盘图标身份不可读。"; continue; }
                            nint iconOwner = (nint)BitConverter.ToInt64(ownerBytes);
                            GetWindowThreadProcessId(iconOwner, out uint ownerPid);
                            if (ownerPid != 0) result.Add(new(toolbar, (int)pid, BitConverter.ToInt32(bytes, 4), iconOwner, (int)ownerPid, (bytes[8] & 8) != 0));
                        }
                    }
                    finally { VirtualFreeEx(process, remote, 0, 0x8000); }
                }
                catch (Exception error) when (error is Win32Exception or InvalidOperationException or ArgumentException or BossKeyIdentityException)
                { warning = "托盘宿主已退出或身份核验失败，未操作其余图标。"; }
            }
            return result;
        }

        // 隐藏的顶层窗接收注销广播；消息专用窗收不到 WM_QUERYENDSESSION。
        public sealed class ExitGuard : IDisposable
        {
            private readonly WindowProcedure _procedure;
            private readonly string _className = "MediaTools.BossKey.Exit." + Guid.NewGuid().ToString("N");
            private readonly nint _instance = GetModuleHandle(null);
            private nint _handle;
            private bool _recovering;
            public bool Ending { get; private set; }
            public ExitGuard(Action restore)
            {
                _procedure = (window, message, wParam, lParam) => {
                    bool query = message == 0x0011;
                    bool ending = (message == 0x0016 && wParam != 0) || message == 0x0010;
                    if ((query || ending) && !_recovering)
                    {
                        _recovering = true;
                        try { restore(); }
                        catch (Exception error) { Debug.WriteLine($"老板键退出恢复失败：0x{error.HResult:X8}"); }
                        finally { _recovering = false; }
                    }
                    if (ending) Ending = true;
                    return query ? 1 : DefWindowProc(window, message, wParam, lParam);
                };
                var definition = new WindowClass { Size = (uint)Marshal.SizeOf<WindowClass>(),
                    Procedure = _procedure, Instance = _instance, ClassName = _className };
                if (RegisterClassEx(ref definition) == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
                _handle = CreateWindowEx(0, _className, "老板键退出保护", 0, 0, 0, 0, 0, 0, 0, _instance, 0);
                if (_handle == 0)
                {
                    int error = Marshal.GetLastWin32Error(); UnregisterClass(_className, _instance);
                    throw new Win32Exception(error);
                }
            }
            public void Dispose()
            {
                if (_handle == 0) return;
                DestroyWindow(_handle); _handle = 0;
                UnregisterClass(_className, _instance);
                GC.KeepAlive(_procedure);
            }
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


        // 沿用老版 Core Audio COM ABI；按原会话保留静音快照，不把同 PID 多窗重复采样。
        private sealed class BossKeyAudio
        {
            private sealed record AudioRecord(BossKeyBinding Process, object Control, ISimpleAudioVolume Volume, bool WasMuted);
            private readonly List<AudioRecord> _records = new();
            public bool HasRecords => _records.Count != 0;
            private static readonly Guid AudioContext = new("B055B055-B055-4000-9000-000000000001");
            private static void Check(int result) { if (result < 0) Marshal.ThrowExceptionForHR(result); }
            public string Mute(BossKeyBinding[] windows)
            {
                object? enumeratorObject = null;
                IMMDevice? device = null;
                IAudioSessionManager2? manager = null;
                IAudioSessionEnumerator? sessions = null;
                string warning = "";
                try
                {
                    enumeratorObject = new MMDeviceEnumerator();
                    var enumerator = (IMMDeviceEnumerator)enumeratorObject;
                    int hr = enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out device);
                    if (hr < 0 || device is null)
                        hr = enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eConsole, out device);
                    Check(hr);
                    if (device is null) return "没有默认播放设备，未执行静音兜底。";
                    Guid iid = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
                    Check(device.Activate(ref iid, 23, 0, out object managerObject));
                    manager = (IAudioSessionManager2)managerObject;
                    Check(manager.GetSessionEnumerator(out sessions));
                    Check(sessions.GetCount(out int count));
                    if (count > 512) return "音频会话数量超限，未执行静音兜底。";
                    for (int i = 0; i < count; i++)
                    {
                        IAudioSessionControl? control = null;
                        bool retained = false;
                        try
                        {
                            Check(sessions.GetSession(i, out control));
                            if (control is not IAudioSessionControl2 control2 || control is not ISimpleAudioVolume volume) continue;
                            Check(control2.GetProcessId(out uint pid));
                            BossKeyBinding? target = windows.FirstOrDefault(w => w.ProcessId == pid && ProcessIdentity(w) == 0);
                            if (target is null) continue;
                            Check(volume.GetMute(out bool muted));
                            _records.Add(new(target, control, volume, muted));
                            retained = true;
                            Guid context = AudioContext;
                            if (!muted) Check(volume.SetMute(true, ref context));
                        }
                        catch (COMException) { warning = "部分音频会话未确认静音；暂停消息已单独尝试。"; }
                        finally { if (control is not null && !retained) Marshal.ReleaseComObject(control); }
                    }
                }
                catch (Exception error) when (error is COMException or InvalidCastException)
                { warning = "媒体暂停已尝试；音频静音兜底不可用。"; }
                finally
                {
                    if (sessions is not null) Marshal.ReleaseComObject(sessions);
                    if (manager is not null) Marshal.ReleaseComObject(manager);
                    if (device is not null) Marshal.ReleaseComObject(device);
                    if (enumeratorObject is not null) Marshal.ReleaseComObject(enumeratorObject);
                }
                return warning;
            }
            public bool Restore(out string warning)
            {
                warning = "";
                foreach (AudioRecord record in _records.ToArray())
                {
                    try
                    {
                        int identity = ProcessIdentity(record.Process);
                        if (identity != 1400)
                        {
                            if (identity != 0) { warning = "部分音频会话身份暂不可核验，保留恢复记录。"; continue; }
                            Guid context = AudioContext;
                            Check(record.Volume.SetMute(record.WasMuted, ref context));
                        }
                        _records.Remove(record);
                        Marshal.ReleaseComObject(record.Control);
                    }
                    catch (COMException) { warning = "部分音频静音状态未恢复，可重试。"; }
                }
                return _records.Count == 0;
            }
            private enum EDataFlow
            {
                eRender = 0,
                eCapture = 1,
                eAll = 2
            }

            private enum ERole
            {
                eConsole = 0,
                eMultimedia = 1,
                eCommunications = 2
            }

            [ComImport]
            [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
            private class MMDeviceEnumerator
            {
            }

            [ComImport]
            [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
            private interface IMMDeviceEnumerator
            {
                [PreserveSig]
                int EnumAudioEndpoints(EDataFlow dataFlow, uint dwStateMask, out IntPtr ppDevices);

                [PreserveSig]
                int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice ppDevice);

                [PreserveSig]
                int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);

                [PreserveSig]
                int RegisterEndpointNotificationCallback(IntPtr pClient);

                [PreserveSig]
                int UnregisterEndpointNotificationCallback(IntPtr pClient);
            }

            [ComImport]
            [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
            private interface IMMDevice
            {
                [PreserveSig]
                int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);

                [PreserveSig]
                int OpenPropertyStore(int stgmAccess, out IntPtr ppProperties);

                [PreserveSig]
                int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);

                [PreserveSig]
                int GetState(out int pdwState);
            }

            [ComImport]
            [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            [Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
            private interface IAudioSessionManager2
            {
                [PreserveSig]
                int GetAudioSessionControl(IntPtr audioSessionGuid, uint streamFlags, out IAudioSessionControl sessionControl);

                [PreserveSig]
                int GetSimpleAudioVolume(IntPtr audioSessionGuid, uint streamFlags, out ISimpleAudioVolume audioVolume);

                [PreserveSig]
                int GetSessionEnumerator(out IAudioSessionEnumerator sessionEnum);

                [PreserveSig]
                int RegisterSessionNotification(IntPtr sessionNotification);

                [PreserveSig]
                int UnregisterSessionNotification(IntPtr sessionNotification);

                [PreserveSig]
                int RegisterDuckNotification(string sessionId, IntPtr duckNotification);

                [PreserveSig]
                int UnregisterDuckNotification(IntPtr duckNotification);
            }

            [ComImport]
            [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            [Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
            private interface IAudioSessionEnumerator
            {
                [PreserveSig]
                int GetCount(out int sessionCount);

                [PreserveSig]
                int GetSession(int sessionCount, out IAudioSessionControl session);
            }

            [ComImport]
            [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            [Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD")]
            private interface IAudioSessionControl
            {
                [PreserveSig]
                int GetState(out int state);

                [PreserveSig]
                int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string displayName);

                [PreserveSig]
                int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string displayName, ref Guid eventContext);

                [PreserveSig]
                int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string iconPath);

                [PreserveSig]
                int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string iconPath, ref Guid eventContext);

                [PreserveSig]
                int GetGroupingParam(out Guid groupingId);

                [PreserveSig]
                int SetGroupingParam(ref Guid groupingId, ref Guid eventContext);

                [PreserveSig]
                int RegisterAudioSessionNotification(IntPtr newNotifications);

                [PreserveSig]
                int UnregisterAudioSessionNotification(IntPtr newNotifications);
            }

            [ComImport]
            [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            [Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D")]
            private interface IAudioSessionControl2
            {
                [PreserveSig]
                int GetState(out int state);

                [PreserveSig]
                int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string displayName);

                [PreserveSig]
                int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string displayName, ref Guid eventContext);

                [PreserveSig]
                int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string iconPath);

                [PreserveSig]
                int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string iconPath, ref Guid eventContext);

                [PreserveSig]
                int GetGroupingParam(out Guid groupingId);

                [PreserveSig]
                int SetGroupingParam(ref Guid groupingId, ref Guid eventContext);

                [PreserveSig]
                int RegisterAudioSessionNotification(IntPtr newNotifications);

                [PreserveSig]
                int UnregisterAudioSessionNotification(IntPtr newNotifications);

                [PreserveSig]
                int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string retVal);

                [PreserveSig]
                int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string retVal);

                [PreserveSig]
                int GetProcessId(out uint retVal);

                [PreserveSig]
                int IsSystemSoundsSession();

                [PreserveSig]
                int SetDuckingPreference(bool optOut);
            }

            [ComImport]
            [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            [Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8")]
            private interface ISimpleAudioVolume
            {
                [PreserveSig]
                int SetMasterVolume(float level, ref Guid eventContext);

                [PreserveSig]
                int GetMasterVolume(out float level);

                [PreserveSig]
                int SetMute([MarshalAs(UnmanagedType.Bool)] bool isMuted, ref Guid eventContext);

                [PreserveSig]
                int GetMute([MarshalAs(UnmanagedType.Bool)] out bool isMuted);
            }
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
        private delegate nint WindowProcedure(nint window, uint message, nint wParam, nint lParam);
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct WindowClass
        {
            public uint Size, Style;
            public WindowProcedure Procedure;
            public int ClassExtra, WindowExtra;
            public nint Instance, Icon, Cursor, Background;
            public string? MenuName;
            public string ClassName;
            public nint SmallIcon;
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassEx(ref WindowClass definition);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint CreateWindowEx(uint extended, string name, string title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint DefWindowProc(nint window, uint message, nint wParam, nint lParam);
        [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool UnregisterClass(string name, nint instance);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern nint DispatchMessage(ref Message message);
        private delegate bool EnumWindowProc(nint window, nint parameter);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowProc callback, nint parameter);
        [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint parent, EnumWindowProc callback, nint parameter);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint window, StringBuilder value, int size);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, StringBuilder value, int size);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindow(string name, string? title);
        [DllImport("user32.dll")] private static extern nint GetParent(nint window);
        [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
        [DllImport("user32.dll")] private static extern nint GetShellWindow();
        [DllImport("user32.dll")] private static extern nint GetDesktopWindow();
        [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
        [DllImport("user32.dll", SetLastError = true)] private static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);
        [DllImport("user32.dll", SetLastError = true)] private static extern nint SendMessageTimeout(nint window, uint message, nint wParam, nint lParam, uint flags, uint timeout, out nint result);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder path, ref uint size);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool IsWow64Process(SafeProcessHandle process, out bool wow64);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern nint VirtualAllocEx(SafeProcessHandle process, nint address, nuint size, uint type, uint protect);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool VirtualFreeEx(SafeProcessHandle process, nint address, nuint size, uint type);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ReadProcessMemory(SafeProcessHandle process, nint address, [Out] byte[] bytes, int size, out nint read);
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
