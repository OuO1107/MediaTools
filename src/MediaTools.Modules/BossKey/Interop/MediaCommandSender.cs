// 媒体暂停命令下发：向目标窗口树 / 目标进程的全部窗口广播 APPCOMMAND_MEDIA_PAUSE，
// handled 集合保证同一窗口只记一次尝试结果。
using System;
using System.Collections.Generic;

namespace MediaTools.Modules.BossKey
{
    internal static class MediaCommandSender
    {
        internal static MediaPauseResult SendMediaPauseToWindowTree(IntPtr hWnd)
        {
            MediaPauseResult result = new MediaPauseResult();
            if (hWnd == IntPtr.Zero || !NativeMethods.IsWindow(hWnd))
            {
                return result;
            }

            HashSet<long> handled = new HashSet<long>();
            SendMediaPauseOne(hWnd, handled, result);
            NativeMethods.EnumChildWindows(hWnd, delegate(IntPtr child, IntPtr lParam)
            {
                SendMediaPauseOne(child, handled, result);
                return true;
            }, IntPtr.Zero);
            return result;
        }

        internal static MediaPauseResult SendMediaPauseToProcessWindows(int processId, IntPtr ownHandle)
        {
            MediaPauseResult result = new MediaPauseResult();
            if (processId <= 0)
            {
                return result;
            }

            HashSet<long> handled = new HashSet<long>();
            IntPtr shell = NativeMethods.GetShellWindow();
            NativeMethods.EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
            {
                if (hWnd == shell || hWnd == ownHandle || !NativeMethods.IsWindow(hWnd))
                {
                    return true;
                }

                if ((int)ProcessInfoReader.GetProcessId(hWnd) != processId)
                {
                    return true;
                }

                SendMediaPauseOne(hWnd, handled, result);
                NativeMethods.EnumChildWindows(hWnd, delegate(IntPtr child, IntPtr childParam)
                {
                    SendMediaPauseOne(child, handled, result);
                    return true;
                }, IntPtr.Zero);
                return true;
            }, IntPtr.Zero);
            return result;
        }

        internal static void SendMediaPauseOne(IntPtr hWnd, HashSet<long> handled, MediaPauseResult result)
        {
            if (hWnd == IntPtr.Zero || !NativeMethods.IsWindow(hWnd))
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

            IntPtr command = new IntPtr(NativeMethods.APPCOMMAND_MEDIA_PAUSE << 16);
            result.AddAttempt(NativeMethods.PostMessage(hWnd, NativeMethods.WM_APPCOMMAND, hWnd, command));
        }
    }
}
