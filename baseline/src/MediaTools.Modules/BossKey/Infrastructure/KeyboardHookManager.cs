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
    public class KeyboardHookManager : IDisposable
    {
        private const int WH_KEYBOARD_LL = 13;
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_SYSKEYDOWN = 0x0104;
        private const int VK_CONTROL = 0x11;
        private const int VK_MENU = 0x12;
        private const int VK_SHIFT = 0x10;
        private const int VK_LWIN = 0x5B;
        private const int VK_RWIN = 0x5C;
        private const uint WM_QUIT = 0x0012;
        private const uint PM_NOREMOVE = 0x0000;

        private readonly Action _onHotkey;
        private readonly LowLevelKeyboardProc _proc;
        private ManualResetEvent _startedEvent;
        private Thread _hookThread;
        private IntPtr _hook;
        private uint _hookThreadId;
        private uint _modifiers;
        private uint _key;

        public KeyboardHookManager(Action onHotkey)
        {
            _onHotkey = onHotkey;
            _proc = HookCallback;
        }

        public void SetHotkey(uint modifiers, uint key)
        {
            _modifiers = modifiers;
            _key = key;
        }

        public void Start()
        {
            if (_key == 0)
            {
                return;
            }

            if (_hookThread != null && _hookThread.IsAlive)
            {
                return;
            }

            _startedEvent = new ManualResetEvent(false);
            _hookThread = new Thread(HookThreadMain);
            _hookThread.Name = "BossKeyKeyboardHook";
            _hookThread.IsBackground = true;
            _hookThread.SetApartmentState(ApartmentState.STA);
            _hookThread.Start();
            if (!_startedEvent.WaitOne(1500))
            {
                AppLog.Warn("Keyboard hook thread did not signal startup in time.");
            }
        }

        public void Dispose()
        {
            if (_hook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_hook);
                _hook = IntPtr.Zero;
                AppLog.Info("Keyboard hook removed.");
            }

            if (_hookThreadId != 0)
            {
                PostThreadMessage(_hookThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            }

            if (_hookThread != null && _hookThread.IsAlive)
            {
                _hookThread.Join(1000);
            }
            _hookThread = null;
            _hookThreadId = 0;

            if (_startedEvent != null)
            {
                _startedEvent.Close();
                _startedEvent = null;
            }
        }

        private void HookThreadMain()
        {
            _hookThreadId = GetCurrentThreadId();
            MSG bootstrap;
            PeekMessage(out bootstrap, IntPtr.Zero, 0, 0, PM_NOREMOVE);

            _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
            if (_hook == IntPtr.Zero)
            {
                AppLog.Warn("Keyboard hook install failed. Error=" + Marshal.GetLastWin32Error().ToString());
                if (_startedEvent != null)
                {
                    _startedEvent.Set();
                }
                return;
            }
            else
            {
                AppLog.Info("Keyboard hook installed on dedicated thread.");
            }

            if (_startedEvent != null)
            {
                _startedEvent.Set();
            }

            MSG message;
            while (GetMessage(out message, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref message);
                DispatchMessage(ref message);
            }

            if (_hook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_hook);
                _hook = IntPtr.Zero;
                AppLog.Info("Keyboard hook removed.");
            }
        }

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && (wParam.ToInt32() == WM_KEYDOWN || wParam.ToInt32() == WM_SYSKEYDOWN))
            {
                int vkCode = Marshal.ReadInt32(lParam);
                if (_key != 0 && vkCode == (int)_key && ModifiersMatch())
                {
                    try
                    {
                        ThreadPool.QueueUserWorkItem(delegate
                        {
                            _onHotkey();
                        });
                    }
                    catch
                    {
                    }
                    return new IntPtr(1);
                }
            }

            return CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        private bool ModifiersMatch()
        {
            bool ctrl = IsDown(VK_CONTROL);
            bool alt = IsDown(VK_MENU);
            bool shift = IsDown(VK_SHIFT);
            bool win = IsDown(VK_LWIN) || IsDown(VK_RWIN);

            if (((_modifiers & Win32.MOD_CONTROL) != 0) != ctrl) return false;
            if (((_modifiers & Win32.MOD_ALT) != 0) != alt) return false;
            if (((_modifiers & Win32.MOD_SHIFT) != 0) != shift) return false;
            if (((_modifiers & Win32.MOD_WIN) != 0) != win) return false;
            return true;
        }

        private static bool IsDown(int virtualKey)
        {
            return (GetAsyncKeyState(virtualKey) & 0x8000) != 0;
        }

        private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public int pt_x;
            public int pt_y;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int virtualKey);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PeekMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessage(ref MSG lpMsg);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string moduleName);
    }

}
