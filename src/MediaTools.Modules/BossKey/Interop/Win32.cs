using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using WinForms = System.Windows.Forms;
using WpfApplication = System.Windows.Application;
using WpfMessageBox = System.Windows.MessageBox;
using Drawing = System.Drawing;

using MediaTools.Core.Logging;

namespace MediaTools.Modules.BossKey
{
    public static class Win32
    {
        public const int WM_HOTKEY = 0x0312;
        public const int SW_HIDE = 0;
        public const int SW_SHOWNORMAL = 1;
        public const int SW_SHOWNOACTIVATE = 4;
        public const int SW_SHOW = 5;
        public const int SW_SHOWMINNOACTIVE = 7;
        public const int SW_SHOWNA = 8;
        public const int SW_RESTORE = 9;
        public const int SW_SHOWDEFAULT = 10;
        private const uint WM_GETTEXT = 0x000D;
        private const uint WM_GETTEXTLENGTH = 0x000E;
        private const uint WM_KEYDOWN = 0x0100;
        private const uint WM_KEYUP = 0x0101;
        private const uint WM_APPCOMMAND = 0x0319;
        private const uint SMTO_ABORTIFHUNG = 0x0002;
        private const int APPCOMMAND_MEDIA_PAUSE = 47;
        private const int VK_MEDIA_PLAY_PAUSE = 0xB3;

        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_SHOWWINDOW = 0x0040;
        private const uint SWP_HIDEWINDOW = 0x0080;
        private const uint SWP_ASYNCWINDOWPOS = 0x4000;
        private const uint INPUT_KEYBOARD = 1;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const int GWL_EXSTYLE = -20;
        private const long WS_EX_TOOLWINDOW = 0x00000080L;
        private const long WS_EX_APPWINDOW = 0x00040000L;
        private const long WS_EX_NOACTIVATE = 0x08000000L;
        private const uint GA_ROOTOWNER = 3;
        private const int DWMWA_CLOAKED = 14;

        public const uint MOD_ALT = 0x0001;
        public const uint MOD_CONTROL = 0x0002;
        public const uint MOD_SHIFT = 0x0004;
        public const uint MOD_WIN = 0x0008;
        public const uint MOD_NOREPEAT = 0x4000;

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc enumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc enumFunc, IntPtr lParam);

        // 进程路径读取。用 QueryFullProcessImageName 而不是 Process.MainModule：
        // MainModule 在跨位数（32 位读 64 位）或权限不足时会抛 Win32Exception，
        // 以前被 catch 吞掉返回空串，导致绑定记录的 ProcessPath 一直是 ""、
        // 三元组里权重最高的判据缺失。QueryFullProcessImageName 只需要
        // PROCESS_QUERY_LIMITED_INFORMATION，对提权进程基本不会失败。
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint flags, StringBuilder buffer, ref uint size);

        [DllImport("user32.dll")]
        public static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool ShowOwnedPopups(IntPtr hWnd, bool show);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        public static extern int RegisterWindowMessage(string message);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, StringBuilder lParam, uint flags, uint timeout, out IntPtr result);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern IntPtr GetShellWindow();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
        private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

        [DllImport("user32.dll")]
        private static extern IntPtr GetLastActivePopup(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hWnd, int attribute, out int value, int valueSize);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        public static uint GetProcessId(IntPtr hWnd)
        {
            uint pid;
            GetWindowThreadProcessId(hWnd, out pid);
            return pid;
        }

        public static long GetProcessStartTimeUtcTicks(int processId)
        {
            if (processId <= 0)
            {
                return 0;
            }
            try
            {
                using (Process process = Process.GetProcessById(processId))
                {
                    if (process.HasExited)
                    {
                        return 0;
                    }
                    return process.StartTime.ToUniversalTime().Ticks;
                }
            }
            catch
            {
                return 0;
            }
        }

        public static bool IsSameProcessInstance(WindowRecord record)
        {
            if (record == null || record.ProcessId <= 0)
            {
                return false;
            }

            try
            {
                using (Process process = Process.GetProcessById(record.ProcessId))
                {
                    if (process.HasExited)
                    {
                        return false;
                    }

                    string expectedName = NormalizeProcessName(record.ProcessName);
                    string currentName = NormalizeProcessName(process.ProcessName);
                    if (!string.IsNullOrEmpty(expectedName) &&
                        !string.Equals(expectedName, currentName, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }

                    if (record.ProcessStartTimeUtcTicks > 0)
                    {
                        long currentStart = GetProcessStartTimeUtcTicks(record.ProcessId);
                        if (currentStart == 0 || currentStart != record.ProcessStartTimeUtcTicks)
                        {
                            return false;
                        }
                    }

                    if (!string.IsNullOrEmpty(record.ProcessPath))
                    {
                        string currentPath = ReadProcessPath(record.ProcessId);
                        if (string.IsNullOrEmpty(currentPath) ||
                            !string.Equals(record.ProcessPath, currentPath, StringComparison.OrdinalIgnoreCase))
                        {
                            return false;
                        }
                    }
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        public static bool IsSameWindowInstance(WindowRecord record, IntPtr hWnd)
        {
            if (record == null || hWnd == IntPtr.Zero || !IsWindow(hWnd) || !IsSameProcessInstance(record))
            {
                return false;
            }
            if ((int)GetProcessId(hWnd) != record.ProcessId)
            {
                return false;
            }

            string currentClass = ReadClassName(hWnd);
            if (!string.IsNullOrEmpty(record.ClassName) &&
                !string.Equals(record.ClassName, currentClass, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (record.ProcessStartTimeUtcTicks <= 0)
            {
                string currentTitle = ReadWindowText(hWnd);
                if (string.IsNullOrEmpty(record.Title) ||
                    string.IsNullOrEmpty(currentTitle) ||
                    !string.Equals(record.Title.Trim(), currentTitle.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
            return true;
        }

        public static bool IsLikelyUserFacingWindow(IntPtr hWnd, string knownTitle)
        {
            return IsSafeWindowCandidate(hWnd, knownTitle, true);
        }

        public static bool IsSafeSessionRestoreWindow(IntPtr hWnd)
        {
            return IsSafeWindowCandidate(hWnd, null, false);
        }

        private static bool IsSafeWindowCandidate(IntPtr hWnd, string knownTitle, bool requireLastActivePopup)
        {
            if (hWnd == IntPtr.Zero || !IsWindow(hWnd))
            {
                return false;
            }

            string currentTitle = ReadWindowText(hWnd);
            string title = string.IsNullOrWhiteSpace(currentTitle)
                ? (knownTitle == null ? "" : knownTitle.Trim())
                : currentTitle.Trim();
            if (string.IsNullOrWhiteSpace(title))
            {
                return false;
            }

            Guid internalId;
            if (Guid.TryParse(title.Trim().Trim('{', '}'), out internalId))
            {
                return false;
            }

            string className = ReadClassName(hWnd);
            if (string.Equals(title, "Default IME", StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(className) &&
                 (className.IndexOf("IME", StringComparison.OrdinalIgnoreCase) >= 0 ||
                  className.IndexOf("InputSink", StringComparison.OrdinalIgnoreCase) >= 0)))
            {
                return false;
            }

            long exStyle = GetWindowLongPtr(hWnd, GWL_EXSTYLE).ToInt64();
            bool appWindow = (exStyle & WS_EX_APPWINDOW) != 0;
            if (!appWindow && ((exStyle & WS_EX_TOOLWINDOW) != 0 || (exStyle & WS_EX_NOACTIVATE) != 0))
            {
                return false;
            }

            try
            {
                int cloaked;
                if (DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, out cloaked, Marshal.SizeOf(typeof(int))) == 0 && cloaked != 0)
                {
                    return false;
                }
            }
            catch
            {
            }

            RECT rect;
            if (GetWindowRect(hWnd, out rect) && (rect.Right - rect.Left < 32 || rect.Bottom - rect.Top < 32))
            {
                return false;
            }

            if (requireLastActivePopup && !appWindow)
            {
                IntPtr rootOwner = GetAncestor(hWnd, GA_ROOTOWNER);
                if (rootOwner != IntPtr.Zero)
                {
                    IntPtr lastPopup = GetLastActivePopup(rootOwner);
                    if (lastPopup != IntPtr.Zero && lastPopup != hWnd)
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        public static MediaPauseResult SendMediaPauseToWindowTree(IntPtr hWnd)
        {
            MediaPauseResult result = new MediaPauseResult();
            if (hWnd == IntPtr.Zero || !IsWindow(hWnd))
            {
                return result;
            }

            HashSet<long> handled = new HashSet<long>();
            SendMediaPauseOne(hWnd, handled, result);
            EnumChildWindows(hWnd, delegate(IntPtr child, IntPtr lParam)
            {
                SendMediaPauseOne(child, handled, result);
                return true;
            }, IntPtr.Zero);
            return result;
        }

        public static MediaPauseResult SendMediaPauseToProcessWindows(int processId, IntPtr ownHandle)
        {
            MediaPauseResult result = new MediaPauseResult();
            if (processId <= 0)
            {
                return result;
            }

            HashSet<long> handled = new HashSet<long>();
            IntPtr shell = GetShellWindow();
            EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
            {
                if (hWnd == shell || hWnd == ownHandle || !IsWindow(hWnd))
                {
                    return true;
                }

                if ((int)GetProcessId(hWnd) != processId)
                {
                    return true;
                }

                SendMediaPauseOne(hWnd, handled, result);
                EnumChildWindows(hWnd, delegate(IntPtr child, IntPtr childParam)
                {
                    SendMediaPauseOne(child, handled, result);
                    return true;
                }, IntPtr.Zero);
                return true;
            }, IntPtr.Zero);
            return result;
        }

        public static MediaPauseResult SendMediaPlayPauseToWindowTree(IntPtr hWnd)
        {
            MediaPauseResult result = new MediaPauseResult();
            if (hWnd == IntPtr.Zero || !IsWindow(hWnd))
            {
                return result;
            }

            HashSet<long> handled = new HashSet<long>();
            SendMediaPlayPauseOne(hWnd, handled, result);
            EnumChildWindows(hWnd, delegate(IntPtr child, IntPtr lParam)
            {
                SendMediaPlayPauseOne(child, handled, result);
                return true;
            }, IntPtr.Zero);
            return result;
        }

        public static bool SendMediaPlayPauseKey()
        {
            INPUT[] inputs = new INPUT[2];
            inputs[0].type = INPUT_KEYBOARD;
            inputs[0].ki.wVk = VK_MEDIA_PLAY_PAUSE;
            inputs[1].type = INPUT_KEYBOARD;
            inputs[1].ki.wVk = VK_MEDIA_PLAY_PAUSE;
            inputs[1].ki.dwFlags = KEYEVENTF_KEYUP;
            uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
            return sent == inputs.Length;
        }

        private static void SendMediaPauseOne(IntPtr hWnd, HashSet<long> handled, MediaPauseResult result)
        {
            if (hWnd == IntPtr.Zero || !IsWindow(hWnd))
            {
                return;
            }

            long value = hWnd.ToInt64();
            if (handled != null && handled.Contains(value))
            {
                return;
            }
            if (handled != null)
            {
                handled.Add(value);
            }

            IntPtr command = new IntPtr(APPCOMMAND_MEDIA_PAUSE << 16);
            result.AddAttempt(PostMessage(hWnd, WM_APPCOMMAND, hWnd, command));
        }

        private static void SendMediaPlayPauseOne(IntPtr hWnd, HashSet<long> handled, MediaPauseResult result)
        {
            if (hWnd == IntPtr.Zero || !IsWindow(hWnd))
            {
                return;
            }

            long value = hWnd.ToInt64();
            if (handled != null && handled.Contains(value))
            {
                return;
            }
            if (handled != null)
            {
                handled.Add(value);
            }

            bool down = PostMessage(hWnd, WM_KEYDOWN, new IntPtr(VK_MEDIA_PLAY_PAUSE), IntPtr.Zero);
            bool up = PostMessage(hWnd, WM_KEYUP, new IntPtr(VK_MEDIA_PLAY_PAUSE), IntPtr.Zero);
            result.AddAttempt(down || up);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public KEYBDINPUT ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        public static bool HideWindowBestEffort(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero || !IsWindow(hWnd))
            {
                return false;
            }

            bool showRequested = ShowWindowAsync(hWnd, SW_HIDE);
            bool positionRequested = SetWindowPos(hWnd, IntPtr.Zero, 0, 0, 0, 0,
                SWP_HIDEWINDOW | SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS);
            return showRequested || positionRequested || !IsWindowVisible(hWnd) || IsIconic(hWnd);
        }

        public static bool RestoreWindowBestEffort(IntPtr hWnd)
        {
            return RestoreWindowAsyncBestEffort(hWnd, false, true, false, true, false);
        }

        public static bool RestoreWindowAsyncBestEffort(IntPtr hWnd, bool hasPreHideState, bool wasVisible, bool wasMinimized, bool wasForeground, bool wasTrayOnly)
        {
            if (hWnd == IntPtr.Zero || !IsWindow(hWnd))
            {
                return false;
            }

            if (hasPreHideState && !wasVisible && !wasMinimized)
            {
                bool hideRequested = ShowWindowAsync(hWnd, SW_HIDE);
                bool hidePositionRequested = SetWindowPos(hWnd, IntPtr.Zero, 0, 0, 0, 0,
                    SWP_HIDEWINDOW | SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS);
                return hideRequested || hidePositionRequested || !IsWindowVisible(hWnd) || wasTrayOnly;
            }

            if (hasPreHideState && wasMinimized)
            {
                bool minimizePositionRequested = SetWindowPos(hWnd, IntPtr.Zero, 0, 0, 0, 0,
                    SWP_SHOWWINDOW | SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS);
                bool minimizeRequested = ShowWindowAsync(hWnd, SW_SHOWMINNOACTIVE);
                return minimizePositionRequested || minimizeRequested || IsWindowVisible(hWnd) || IsIconic(hWnd);
            }

            if (hasPreHideState && wasForeground)
            {
                bool foregroundPositionRequested = SetWindowPos(hWnd, IntPtr.Zero, 0, 0, 0, 0,
                    SWP_SHOWWINDOW | SWP_NOMOVE | SWP_NOSIZE | SWP_ASYNCWINDOWPOS);
                bool restoreRequested = ShowWindowAsync(hWnd, SW_RESTORE);
                bool foregroundShowRequested = ShowWindowAsync(hWnd, SW_SHOW);
                SetForegroundWindow(hWnd);
                return foregroundPositionRequested || restoreRequested || foregroundShowRequested || IsWindowVisible(hWnd);
            }

            uint positionFlags = SWP_SHOWWINDOW | SWP_NOMOVE | SWP_NOSIZE | SWP_ASYNCWINDOWPOS;
            if (hasPreHideState)
            {
                positionFlags |= SWP_NOZORDER | SWP_NOACTIVATE;
            }

            bool positionRequested = SetWindowPos(hWnd, IntPtr.Zero, 0, 0, 0, 0, positionFlags);
            bool passiveShowRequested = ShowWindowAsync(hWnd, hasPreHideState ? SW_SHOWNA : SW_SHOW);
            if (!hasPreHideState)
            {
                SetForegroundWindow(hWnd);
            }
            return positionRequested || passiveShowRequested || IsWindowVisible(hWnd);
        }

        public static bool RestoreWindowBestEffort(IntPtr hWnd, bool hasPreHideState, bool wasVisible, bool wasMinimized, bool wasForeground, bool wasTrayOnly)
        {
            return RestoreWindowAsyncBestEffort(hWnd, hasPreHideState, wasVisible, wasMinimized, wasForeground, wasTrayOnly);
        }

        public static List<WindowSnapshot> GetTopLevelWindows(IntPtr ownHandle)
        {
            return GetTopLevelWindowSnapshots(ownHandle, false, true, false, true)
                .OrderBy(x => x.ProcessName)
                .ThenBy(x => x.Title)
                .ToList();
        }

        public static List<WindowSnapshot> GetWindowsForProcess(int processId, IntPtr ownHandle)
        {
            if (processId <= 0)
            {
                return new List<WindowSnapshot>();
            }

            return GetTopLevelWindowSnapshots(ownHandle, false, false, false)
                .Where(x => x.ProcessId == processId)
                .ToList();
        }

        public static List<WindowSnapshot> GetWindowsForProcessFast(int processId, IntPtr ownHandle)
        {
            List<WindowSnapshot> results = new List<WindowSnapshot>();
            if (processId <= 0)
            {
                return results;
            }

            IntPtr shell = GetShellWindow();
            EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
            {
                if (hWnd == shell || hWnd == ownHandle || !IsWindowVisible(hWnd))
                {
                    return true;
                }

                if ((int)GetProcessId(hWnd) != processId)
                {
                    return true;
                }

                WindowSnapshot snapshot = new WindowSnapshot();
                snapshot.Hwnd = hWnd;
                snapshot.Title = ReadWindowText(hWnd);
                snapshot.ClassName = ReadClassName(hWnd);
                snapshot.ProcessId = processId;
                snapshot.ProcessName = ReadProcessName(hWnd);
                snapshot.Status = IsIconic(hWnd) ? "已最小化" : "可见";
                results.Add(snapshot);
                return true;
            }, IntPtr.Zero);

            return results;
        }

        public static List<WindowSnapshot> GetWindowsForRecord(WindowRecord record, IntPtr ownHandle, bool includeHidden)
        {
            List<WindowSnapshot> results = new List<WindowSnapshot>();
            if (record == null)
            {
                return results;
            }

            HashSet<int> candidateProcessIds = GetCandidateProcessIds(record);
            if (candidateProcessIds.Count == 0)
            {
                AppLog.Info("GetWindowsForRecord skipped because target process is not running. ProcessId=" + record.ProcessId.ToString() +
                    ", ProcessName=" + record.ProcessName);
                return results;
            }

            IntPtr shell = GetShellWindow();
            EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
            {
                if (hWnd == shell || hWnd == ownHandle)
                {
                    return true;
                }
                if (!includeHidden && !IsWindowVisible(hWnd))
                {
                    return true;
                }

                int processId = (int)GetProcessId(hWnd);
                if (processId <= 0)
                {
                    return true;
                }

                if (!candidateProcessIds.Contains(processId))
                {
                    return true;
                }

                WindowSnapshot snapshot = GetWindowSnapshot(hWnd, false);
                if (ScoreWindowMatch(record, snapshot) >= 25 ||
                    (record.ProcessId > 0 && snapshot.ProcessId == record.ProcessId))
                {
                    results.Add(snapshot);
                }
                return true;
            }, IntPtr.Zero);

            return results;
        }

        private static HashSet<int> GetCandidateProcessIds(WindowRecord record)
        {
            HashSet<int> ids = new HashSet<int>();
            if (record == null)
            {
                return ids;
            }

            if (record.ProcessId > 0)
            {
                try
                {
                    using (Process process = Process.GetProcessById(record.ProcessId))
                    {
                        if (!process.HasExited)
                        {
                            ids.Add(record.ProcessId);
                        }
                    }
                }
                catch
                {
                }
            }

            string processName = NormalizeProcessName(record.ProcessName);
            if (!string.IsNullOrEmpty(processName))
            {
                try
                {
                    foreach (Process process in Process.GetProcessesByName(processName))
                    {
                        using (process)
                        {
                            try
                            {
                                if (!process.HasExited)
                                {
                                    ids.Add(process.Id);
                                }
                            }
                            catch
                            {
                            }
                        }
                    }
                }
                catch
                {
                }
            }

            return ids;
        }

        private static string NormalizeProcessName(string processName)
        {
            if (string.IsNullOrWhiteSpace(processName))
            {
                return "";
            }

            string name = processName.Trim();
            try
            {
                name = Path.GetFileNameWithoutExtension(name);
            }
            catch
            {
            }
            return name;
        }

        public static WindowSnapshot FindBestWindowMatch(WindowRecord record, IntPtr ownHandle)
        {
            if (record == null)
            {
                return null;
            }

            List<WindowSnapshot> candidates = GetTopLevelWindowSnapshots(ownHandle, false, true, false);
            WindowSnapshot best = null;
            int bestScore = 0;
            foreach (WindowSnapshot candidate in candidates)
            {
                int score = ScoreWindowMatch(record, candidate);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = candidate;
                }
            }

            return bestScore >= 45 ? best : null;
        }

        public static WindowSnapshot FindBestWindowMatchByProcess(WindowRecord record, IntPtr ownHandle, bool includeHidden)
        {
            if (record == null)
            {
                return null;
            }

            List<WindowSnapshot> candidates = GetWindowsForRecord(record, ownHandle, includeHidden);
            if (candidates.Count == 0)
            {
                return null;
            }
            if (candidates.Count == 1)
            {
                return candidates[0];
            }

            WindowSnapshot best = null;
            int bestScore = 0;
            foreach (WindowSnapshot candidate in candidates)
            {
                int score = ScoreWindowMatch(record, candidate);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = candidate;
                }
            }

            return bestScore >= 25 ? best : candidates[0];
        }

        public static bool IsLikelySameWindow(WindowRecord record, WindowSnapshot snapshot)
        {
            return ScoreWindowMatch(record, snapshot) >= 45;
        }

        public static void UpdateRecordFromSnapshot(WindowRecord record, WindowSnapshot snapshot)
        {
            if (record == null || snapshot == null)
            {
                return;
            }

            record.Hwnd = snapshot.Hwnd.ToInt64();
            record.Title = string.IsNullOrEmpty(snapshot.Title) ? record.Title : snapshot.Title;
            record.ProcessName = string.IsNullOrEmpty(snapshot.ProcessName) ? record.ProcessName : snapshot.ProcessName;
            record.ProcessId = snapshot.ProcessId;
            record.ProcessPath = string.IsNullOrEmpty(snapshot.ProcessPath) ? record.ProcessPath : snapshot.ProcessPath;
            record.ClassName = string.IsNullOrEmpty(snapshot.ClassName) ? record.ClassName : snapshot.ClassName;
        }

        // 改为 public：BossKeyService 对复用同一份快照列表的匹配需要打分。
        // 打分权重与阈值语义不变，仅供「挑最优候选」使用。
        public static int ScoreWindowMatch(WindowRecord record, WindowSnapshot snapshot)
        {
            if (record == null || snapshot == null)
            {
                return 0;
            }

            int score = 0;
            if (!string.IsNullOrEmpty(record.ProcessPath) &&
                !string.IsNullOrEmpty(snapshot.ProcessPath) &&
                string.Equals(record.ProcessPath, snapshot.ProcessPath, StringComparison.OrdinalIgnoreCase))
            {
                score += 80;
            }
            if (!string.IsNullOrEmpty(record.ProcessName) &&
                !string.IsNullOrEmpty(snapshot.ProcessName) &&
                string.Equals(record.ProcessName, snapshot.ProcessName, StringComparison.OrdinalIgnoreCase))
            {
                score += 45;
            }
            if (!string.IsNullOrEmpty(record.ClassName) &&
                !string.IsNullOrEmpty(snapshot.ClassName) &&
                string.Equals(record.ClassName, snapshot.ClassName, StringComparison.OrdinalIgnoreCase))
            {
                score += 25;
            }
            if (!string.IsNullOrEmpty(record.Title) &&
                !string.IsNullOrEmpty(snapshot.Title))
            {
                if (string.Equals(record.Title, snapshot.Title, StringComparison.OrdinalIgnoreCase))
                {
                    score += 20;
                }
                else if (record.Title.IndexOf(snapshot.Title, StringComparison.OrdinalIgnoreCase) >= 0 ||
                         snapshot.Title.IndexOf(record.Title, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    score += 10;
                }
            }
            return score;
        }

        private static List<WindowSnapshot> GetTopLevelWindowSnapshots(IntPtr ownHandle, bool includeHidden, bool requireTitle)
        {
            return GetTopLevelWindowSnapshots(ownHandle, includeHidden, requireTitle, true);
        }

        // 改为 public：BossKeyService 需要「枚举一次 + 内存匹配」，
        // 自己拿快照列表后对多条记录复用，避免每条记录各枚举一次。
        public static List<WindowSnapshot> GetTopLevelWindowSnapshots(IntPtr ownHandle, bool includeHidden, bool requireTitle, bool includeProcessPath)
        {
            return GetTopLevelWindowSnapshots(ownHandle, includeHidden, requireTitle, includeProcessPath, false);
        }

        private static List<WindowSnapshot> GetTopLevelWindowSnapshots(IntPtr ownHandle, bool includeHidden, bool requireTitle, bool includeProcessPath, bool includeOwnWindow)
        {
            List<WindowSnapshot> results = new List<WindowSnapshot>();
            IntPtr shell = GetShellWindow();

            EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
            {
                if (hWnd == shell || (!includeOwnWindow && hWnd == ownHandle))
                {
                    return true;
                }
                if (!includeHidden && !IsWindowVisible(hWnd))
                {
                    return true;
                }

                string title = ReadWindowText(hWnd);
                if (requireTitle && string.IsNullOrWhiteSpace(title))
                {
                    return true;
                }

                results.Add(GetWindowSnapshot(hWnd, includeProcessPath, title));
                return true;
            }, IntPtr.Zero);

            return results;
        }

        public static WindowSnapshot GetWindowSnapshot(IntPtr hWnd)
        {
            return GetWindowSnapshot(hWnd, true);
        }

        public static WindowSnapshot GetWindowSnapshot(IntPtr hWnd, bool includeProcessPath)
        {
            return GetWindowSnapshot(hWnd, includeProcessPath, null);
        }

        private static WindowSnapshot GetWindowSnapshot(IntPtr hWnd, bool includeProcessPath, string knownTitle)
        {
            WindowSnapshot snapshot = new WindowSnapshot();
            snapshot.Hwnd = hWnd;
            snapshot.Title = knownTitle == null ? ReadWindowText(hWnd) : knownTitle;
            snapshot.ClassName = ReadClassName(hWnd);
            snapshot.ProcessId = (int)GetProcessId(hWnd);
            snapshot.ProcessName = ReadProcessName(hWnd);
            snapshot.ProcessPath = includeProcessPath ? ReadProcessPath(snapshot.ProcessId) : "";
            if (!IsWindow(hWnd))
            {
                snapshot.Status = "已失效";
            }
            else if (!IsWindowVisible(hWnd))
            {
                snapshot.Status = "已隐藏";
            }
            else if (IsIconic(hWnd))
            {
                snapshot.Status = "已最小化";
            }
            else
            {
                snapshot.Status = "可见";
            }
            return snapshot;
        }

        private static string ReadWindowText(IntPtr hWnd)
        {
            try
            {
                IntPtr lengthResult;
                IntPtr lengthOk = SendMessageTimeout(hWnd, WM_GETTEXTLENGTH, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 60, out lengthResult);
                if (lengthOk == IntPtr.Zero)
                {
                    return "";
                }

                int length = lengthResult.ToInt32();
                int capacity = Math.Min(Math.Max(length + 1, 256), 1024);
                StringBuilder builder = new StringBuilder(capacity);
                IntPtr textResult;
                IntPtr textOk = SendMessageTimeout(hWnd, WM_GETTEXT, new IntPtr(builder.Capacity), builder, SMTO_ABORTIFHUNG, 60, out textResult);
                if (textOk == IntPtr.Zero)
                {
                    return "";
                }
                return builder.ToString();
            }
            catch
            {
                int length = GetWindowTextLength(hWnd);
                StringBuilder builder = new StringBuilder(Math.Max(length + 1, 256));
                GetWindowText(hWnd, builder, builder.Capacity);
                return builder.ToString();
            }
        }

        private static string ReadClassName(IntPtr hWnd)
        {
            StringBuilder builder = new StringBuilder(256);
            GetClassName(hWnd, builder, builder.Capacity);
            return builder.ToString();
        }

        private static string ReadProcessName(IntPtr hWnd)
        {
            try
            {
                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);
                if (pid == 0)
                {
                    return "";
                }
                using (Process process = Process.GetProcessById((int)pid))
                {
                    return process.ProcessName;
                }
            }
            catch
            {
                return "";
            }
        }

        private static string ReadProcessPath(int processId)
        {
            if (processId <= 0)
            {
                return "";
            }

            IntPtr handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
            if (handle != IntPtr.Zero)
            {
                try
                {
                    uint size = 1024;
                    StringBuilder buffer = new StringBuilder((int)size);
                    if (QueryFullProcessImageName(handle, 0, buffer, ref size))
                    {
                        string path = buffer.ToString();
                        if (!string.IsNullOrEmpty(path))
                        {
                            return path;
                        }
                    }
                }
                catch
                {
                }
                finally
                {
                    CloseHandle(handle);
                }
            }

            // 回退：QueryFullProcessImageName 在受保护进程上不可用
            try
            {
                using (Process process = Process.GetProcessById(processId))
                {
                    return process.MainModule.FileName;
                }
            }
            catch
            {
                return "";
            }
        }

        #region 进程规则匹配（ProcessName + ClassName + ProcessPath）

        /// <summary>
        /// 规则键：三元组拼成的字符串，用于日志与去重判断。
        /// </summary>
        public static string GetRuleKey(WindowRecord record)
        {
            if (record == null)
            {
                return "";
            }
            return NormalizeProcessName(record.ProcessName) + "|" +
                (record.ClassName ?? "") + "|" +
                (record.ProcessPath ?? "");
        }

        /// <summary>
        /// 三元组判定：进程名与类名必须一致，路径在双方都有值时也必须一致。
        ///
        /// 与 ScoreWindowMatch 的区别：那个是模糊打分（用于「猜」），
        /// 这个是硬判定（用于「认」）—— 规则匹配宁可漏，不可错，
        /// 认错窗口会导致把无关程序藏起来。
        /// </summary>
        public static bool RuleMatches(WindowRecord record, WindowSnapshot snapshot)
        {
            if (record == null || snapshot == null)
            {
                return false;
            }

            // 至少要有一个稳定锚点，只有标题的记录不允许走规则匹配
            if (string.IsNullOrEmpty(record.ProcessName) && string.IsNullOrEmpty(record.ProcessPath))
            {
                return false;
            }

            if (!string.IsNullOrEmpty(record.ProcessName) && !string.IsNullOrEmpty(snapshot.ProcessName))
            {
                if (!string.Equals(NormalizeProcessName(record.ProcessName),
                    NormalizeProcessName(snapshot.ProcessName), StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            if (!string.IsNullOrEmpty(record.ClassName) && !string.IsNullOrEmpty(snapshot.ClassName))
            {
                if (!string.Equals(record.ClassName, snapshot.ClassName, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            if (!string.IsNullOrEmpty(record.ProcessPath) && !string.IsNullOrEmpty(snapshot.ProcessPath))
            {
                if (!string.Equals(record.ProcessPath, snapshot.ProcessPath, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// 按三元组在顶级窗口里找目标。找不到返回 null（进程可能还没启动）。
        /// 多个候选时用 ScoreWindowMatch 打分取最优（比如 MuMu 有多个 Qt 子窗口）。
        /// </summary>
        public static WindowSnapshot FindWindowByRule(WindowRecord record, IntPtr ownHandle)
        {
            if (record == null)
            {
                return null;
            }

            // 记录带路径时才去读候选的进程路径，省掉大量 OpenProcess 开销
            bool needPath = !string.IsNullOrEmpty(record.ProcessPath);
            List<WindowSnapshot> candidates = GetTopLevelWindowSnapshots(ownHandle, true, false, needPath);
            if (candidates.Count == 0)
            {
                return null;
            }

            WindowSnapshot best = null;
            int bestScore = 0;
            foreach (WindowSnapshot candidate in candidates)
            {
                if (!RuleMatches(record, candidate))
                {
                    continue;
                }
                int score = ScoreWindowMatch(record, candidate);
                if (best == null || score > bestScore)
                {
                    bestScore = score;
                    best = candidate;
                }
            }

            return best;
        }

        /// <summary>
        /// 在调用方给定的候选快照列表里按三元组找最佳匹配。找不到返回 null。
        ///
        /// 与 FindWindowByRule 的区别：本方法不自己枚举窗口，候选由调用方提供，
        /// 因此多条记录可以复用同一份快照（枚举一次 + 内存匹配），
        /// 避免 O(记录数 × 窗口数)。挑选逻辑与 FindWindowByRule 完全一致：
        /// RuleMatches 硬过滤后按 ScoreWindowMatch 取最高分，不引入阈值/权重变化。
        /// </summary>
        public static WindowSnapshot FindBestInCandidates(WindowRecord record, List<WindowSnapshot> candidates)
        {
            if (record == null || candidates == null || candidates.Count == 0)
            {
                return null;
            }

            WindowSnapshot best = null;
            int bestScore = 0;
            foreach (WindowSnapshot candidate in candidates)
            {
                if (!RuleMatches(record, candidate))
                {
                    continue;
                }
                int score = ScoreWindowMatch(record, candidate);
                if (best == null || score > bestScore)
                {
                    bestScore = score;
                    best = candidate;
                }
            }

            return best;
        }

        #endregion
    }
}
