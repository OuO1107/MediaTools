// 窗口快照工厂：从一个窗口句柄读取标题 / 类名 / 进程名 / 进程路径，组装 WindowSnapshot。
// 标题读取优先走 SendMessageTimeout（WM_GETTEXT 系列），失败时回退 GetWindowText；
// 调用方已知标题时通过 knownTitle 传入，避免重复读一次。
using System;
using System.Diagnostics;
using System.Text;

namespace MediaTools.Modules.BossKey
{
    internal static class WindowSnapshotFactory
    {
        internal static WindowSnapshot GetWindowSnapshot(IntPtr hWnd)
        {
            return GetWindowSnapshot(hWnd, true);
        }

        internal static WindowSnapshot GetWindowSnapshot(IntPtr hWnd, bool includeProcessPath)
        {
            return GetWindowSnapshot(hWnd, includeProcessPath, null);
        }

        internal static WindowSnapshot GetWindowSnapshot(IntPtr hWnd, bool includeProcessPath, string knownTitle)
        {
            WindowSnapshot snapshot = new WindowSnapshot();
            snapshot.Hwnd = hWnd;
            snapshot.Title = knownTitle == null ? ReadWindowText(hWnd) : knownTitle;
            snapshot.ClassName = ReadClassName(hWnd);
            snapshot.ProcessId = (int)ProcessInfoReader.GetProcessId(hWnd);
            snapshot.ProcessName = ReadProcessName(hWnd);
            snapshot.ProcessPath = includeProcessPath ? ProcessInfoReader.ReadProcessPath(snapshot.ProcessId) : "";
            if (!NativeMethods.IsWindow(hWnd))
            {
                snapshot.Status = "已失效";
            }
            else if (!NativeMethods.IsWindowVisible(hWnd))
            {
                snapshot.Status = "已隐藏";
            }
            else if (NativeMethods.IsIconic(hWnd))
            {
                snapshot.Status = "已最小化";
            }
            else
            {
                snapshot.Status = "可见";
            }
            return snapshot;
        }

        internal static string ReadWindowText(IntPtr hWnd)
        {
            try
            {
                IntPtr lengthResult;
                IntPtr lengthOk = NativeMethods.SendMessageTimeout(hWnd, NativeMethods.WM_GETTEXTLENGTH,
                    IntPtr.Zero, IntPtr.Zero, NativeMethods.SMTO_ABORTIFHUNG, 60, out lengthResult);
                if (lengthOk == IntPtr.Zero)
                {
                    return "";
                }

                int length = lengthResult.ToInt32();
                int capacity = Math.Min(Math.Max(length + 1, 256), 1024);
                StringBuilder builder = new StringBuilder(capacity);
                IntPtr textResult;
                IntPtr textOk = NativeMethods.SendMessageTimeout(hWnd, NativeMethods.WM_GETTEXT,
                    new IntPtr(builder.Capacity), builder, NativeMethods.SMTO_ABORTIFHUNG, 60, out textResult);
                if (textOk == IntPtr.Zero)
                {
                    return "";
                }
                return builder.ToString();
            }
            catch
            {
                int length = NativeMethods.GetWindowTextLength(hWnd);
                StringBuilder builder = new StringBuilder(Math.Max(length + 1, 256));
                NativeMethods.GetWindowText(hWnd, builder, builder.Capacity);
                return builder.ToString();
            }
        }

        internal static string ReadClassName(IntPtr hWnd)
        {
            StringBuilder builder = new StringBuilder(256);
            NativeMethods.GetClassName(hWnd, builder, builder.Capacity);
            return builder.ToString();
        }

        internal static string ReadProcessName(IntPtr hWnd)
        {
            try
            {
                uint pid;
                NativeMethods.GetWindowThreadProcessId(hWnd, out pid);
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
    }
}
