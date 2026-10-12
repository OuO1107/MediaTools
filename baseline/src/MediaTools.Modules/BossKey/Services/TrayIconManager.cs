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
    public static class TrayIconManager
    {
        private const int WM_USER = 0x0400;
        private const int TB_HIDEBUTTON = WM_USER + 4;
        private const int TB_GETBUTTON = WM_USER + 23;
        private const int TB_BUTTONCOUNT = WM_USER + 24;
        private const uint SMTO_ABORTIFHUNG = 0x0002;
        private const uint TOOLBAR_MESSAGE_TIMEOUT_MS = 200;

        private const byte TBSTATE_HIDDEN = 0x08;

        private const uint PROCESS_VM_OPERATION = 0x0008;
        private const uint PROCESS_VM_READ = 0x0010;
        private const uint PROCESS_VM_WRITE = 0x0020;
        private const uint PROCESS_QUERY_INFORMATION = 0x0400;
        private const uint MEM_COMMIT = 0x1000;
        private const uint MEM_RESERVE = 0x2000;
        private const uint MEM_RELEASE = 0x8000;
        private const uint PAGE_READWRITE = 0x04;

        private delegate bool EnumChildProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr FindWindow(string className, string windowName);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr parent, EnumChildProc enumProc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern IntPtr GetParent(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder className, int maxCount);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inheritHandle, uint processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr VirtualAllocEx(IntPtr process, IntPtr address, UIntPtr size, uint allocationType, uint protect);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool VirtualFreeEx(IntPtr process, IntPtr address, UIntPtr size, uint freeType);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadProcessMemory(IntPtr process, IntPtr baseAddress, [Out] byte[] buffer, int size, out IntPtr bytesRead);

        public static List<TrayIconRecord> SetProcessIconsHidden(int processId, bool hidden)
        {
            List<TrayIconRecord> changed = new List<TrayIconRecord>();
            if (processId <= 0)
            {
                AppLog.Warn("TrayIconManager skipped invalid process id.");
                return changed;
            }

            try
            {
                List<IntPtr> toolbars = GetTrayToolbars();
                AppLog.Info("TrayIconManager scanning. ProcessId=" + processId.ToString() +
                    ", Hidden=" + hidden.ToString() +
                    ", ToolbarCount=" + toolbars.Count.ToString());
                foreach (IntPtr toolbar in toolbars)
                {
                    HideIconsInToolbar(toolbar, processId, hidden, changed);
                }
                AppLog.Info("TrayIconManager finished. ProcessId=" + processId.ToString() +
                    ", Hidden=" + hidden.ToString() +
                    ", Changed=" + changed.Count.ToString());
            }
            catch (Exception ex)
            {
                AppLog.Error("TrayIconManager failed.", ex);
            }

            return changed;
        }

        public static int GetTrayToolbarCount()
        {
            try
            {
                return GetTrayToolbars().Count;
            }
            catch (Exception ex)
            {
                AppLog.Error("TrayIconManager toolbar count failed.", ex);
                return 0;
            }
        }

        public static void RestoreIcons(WindowRecord record)
        {
            if (record == null)
            {
                return;
            }

            if (record.HiddenTrayIcons != null)
            {
                foreach (TrayIconRecord icon in record.HiddenTrayIcons)
                {
                    if (icon == null || icon.ToolbarHwnd == 0)
                    {
                        continue;
                    }

                    IntPtr toolbar = new IntPtr(icon.ToolbarHwnd);
                    if (Win32.IsWindow(toolbar))
                    {
                        IntPtr restoreResult;
                        if (!TrySendToolbarMessage(toolbar, TB_HIDEBUTTON, new IntPtr(icon.CommandId), IntPtr.Zero, out restoreResult))
                        {
                            break;
                        }
                        AppLog.Info("Tray icon restored. Toolbar=" + WindowRecord.FormatHandle(icon.ToolbarHwnd) +
                            ", CommandId=" + icon.CommandId.ToString() +
                            ", ProcessId=" + icon.ProcessId.ToString());
                    }
                }
            }

            if (record.ProcessId > 0)
            {
                SetProcessIconsHidden(record.ProcessId, false);
            }
        }

        private static void HideIconsInToolbar(IntPtr toolbar, int targetProcessId, bool hidden, List<TrayIconRecord> changed)
        {
            if (toolbar == IntPtr.Zero || !Win32.IsWindow(toolbar))
            {
                return;
            }

            uint toolbarProcessId;
            GetWindowThreadProcessId(toolbar, out toolbarProcessId);
            if (toolbarProcessId == 0)
            {
                return;
            }

            IntPtr process = OpenProcess(PROCESS_VM_OPERATION | PROCESS_VM_READ | PROCESS_VM_WRITE | PROCESS_QUERY_INFORMATION, false, toolbarProcessId);
            if (process == IntPtr.Zero)
            {
                return;
            }

            IntPtr remoteButton = IntPtr.Zero;
            try
            {
                int buttonSize = IntPtr.Size == 8 ? 32 : 20;
                remoteButton = VirtualAllocEx(process, IntPtr.Zero, new UIntPtr((uint)buttonSize), MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
                if (remoteButton == IntPtr.Zero)
                {
                    return;
                }

                IntPtr countResult;
                if (!TrySendToolbarMessage(toolbar, TB_BUTTONCOUNT, IntPtr.Zero, IntPtr.Zero, out countResult))
                {
                    return;
                }
                int count = countResult.ToInt32();
                if (count <= 0 || count > 2048)
                {
                    return;
                }

                byte[] buttonBytes = new byte[buttonSize];
                for (int i = 0; i < count; i++)
                {
                    IntPtr ok;
                    if (!TrySendToolbarMessage(toolbar, TB_GETBUTTON, new IntPtr(i), remoteButton, out ok))
                    {
                        break;
                    }
                    if (ok == IntPtr.Zero)
                    {
                        continue;
                    }

                    IntPtr read;
                    if (!ReadProcessMemory(process, remoteButton, buttonBytes, buttonBytes.Length, out read))
                    {
                        continue;
                    }

                    int commandId = BitConverter.ToInt32(buttonBytes, 4);
                    byte state = buttonBytes[8];
                    if (hidden && (state & TBSTATE_HIDDEN) == TBSTATE_HIDDEN)
                    {
                        continue;
                    }

                    IntPtr dataPointer = ReadIntPtr(buttonBytes, IntPtr.Size == 8 ? 16 : 12);
                    if (dataPointer == IntPtr.Zero)
                    {
                        continue;
                    }

                    IntPtr ownerHwnd = ReadOwnerWindow(process, dataPointer);
                    if (ownerHwnd == IntPtr.Zero)
                    {
                        continue;
                    }

                    uint ownerProcessId;
                    GetWindowThreadProcessId(ownerHwnd, out ownerProcessId);
                    if ((int)ownerProcessId != targetProcessId)
                    {
                        continue;
                    }

                    IntPtr hideResult;
                    if (!TrySendToolbarMessage(toolbar, TB_HIDEBUTTON, new IntPtr(commandId), hidden ? new IntPtr(1) : IntPtr.Zero, out hideResult))
                    {
                        break;
                    }
                    changed.Add(new TrayIconRecord
                    {
                        ToolbarHwnd = toolbar.ToInt64(),
                        CommandId = commandId,
                        OwnerHwnd = ownerHwnd.ToInt64(),
                        ProcessId = targetProcessId
                    });
                    AppLog.Info("Tray icon state changed. Hidden=" + hidden.ToString() +
                        ", Toolbar=" + WindowRecord.FormatHandle(toolbar.ToInt64()) +
                        ", CommandId=" + commandId.ToString() +
                        ", OwnerHwnd=" + WindowRecord.FormatHandle(ownerHwnd.ToInt64()) +
                        ", ProcessId=" + targetProcessId.ToString());
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("TrayIconManager toolbar scan failed.", ex);
            }
            finally
            {
                if (remoteButton != IntPtr.Zero)
                {
                    VirtualFreeEx(process, remoteButton, UIntPtr.Zero, MEM_RELEASE);
                }
                CloseHandle(process);
            }
        }

        private static bool TrySendToolbarMessage(IntPtr hWnd, int message, IntPtr wParam, IntPtr lParam, out IntPtr result)
        {
            IntPtr ok = SendMessageTimeout(hWnd, message, wParam, lParam, SMTO_ABORTIFHUNG, TOOLBAR_MESSAGE_TIMEOUT_MS, out result);
            return ok != IntPtr.Zero;
        }

        private static IntPtr ReadOwnerWindow(IntPtr process, IntPtr dataPointer)
        {
            int size = IntPtr.Size == 8 ? 32 : 24;
            byte[] data = new byte[size];
            IntPtr read;
            if (!ReadProcessMemory(process, dataPointer, data, data.Length, out read))
            {
                return IntPtr.Zero;
            }
            return ReadIntPtr(data, 0);
        }

        private static IntPtr ReadIntPtr(byte[] buffer, int offset)
        {
            if (IntPtr.Size == 8)
            {
                return new IntPtr(BitConverter.ToInt64(buffer, offset));
            }
            return new IntPtr(BitConverter.ToInt32(buffer, offset));
        }

        private static List<IntPtr> GetTrayToolbars()
        {
            List<IntPtr> toolbars = new List<IntPtr>();
            IntPtr shellTray = FindWindow("Shell_TrayWnd", null);
            IntPtr overflow = FindWindow("NotifyIconOverflowWindow", null);

            AddToolbarDescendants(shellTray, false, toolbars);
            AddToolbarDescendants(overflow, true, toolbars);
            return toolbars;
        }

        private static void AddToolbarDescendants(IntPtr root, bool includeAllToolbars, List<IntPtr> toolbars)
        {
            if (root == IntPtr.Zero)
            {
                return;
            }

            EnumChildWindows(root, delegate(IntPtr hWnd, IntPtr lParam)
            {
                string className = ReadClassName(hWnd);
                if (string.Equals(className, "ToolbarWindow32", StringComparison.Ordinal))
                {
                    if (includeAllToolbars || HasAncestorClass(hWnd, "TrayNotifyWnd"))
                    {
                        if (!toolbars.Contains(hWnd))
                        {
                            toolbars.Add(hWnd);
                        }
                    }
                }
                return true;
            }, IntPtr.Zero);
        }

        private static bool HasAncestorClass(IntPtr hWnd, string className)
        {
            IntPtr parent = GetParent(hWnd);
            while (parent != IntPtr.Zero)
            {
                if (string.Equals(ReadClassName(parent), className, StringComparison.Ordinal))
                {
                    return true;
                }
                parent = GetParent(parent);
            }
            return false;
        }

        private static string ReadClassName(IntPtr hWnd)
        {
            StringBuilder builder = new StringBuilder(256);
            GetClassName(hWnd, builder, builder.Capacity);
            return builder.ToString();
        }
    }

}
