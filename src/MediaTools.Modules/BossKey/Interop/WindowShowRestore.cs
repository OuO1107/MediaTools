// 窗口隐藏与恢复：BossKey「藏窗口 / 按隐藏前状态还原」的 best-effort 实现，
// 全部经由 ShowWindowAsync + SetWindowPos 组合完成（异步 API，不等待目标线程）。
// 返回值语义：动作请求成功或「当前状态已经符合预期」即算 true。
using System;

namespace MediaTools.Modules.BossKey
{
    internal static class WindowShowRestore
    {
        internal static bool HideWindowBestEffort(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero || !NativeMethods.IsWindow(hWnd))
            {
                return false;
            }

            bool showRequested = NativeMethods.ShowWindowAsync(hWnd, NativeMethods.SW_HIDE);
            bool positionRequested = NativeMethods.SetWindowPos(hWnd, IntPtr.Zero, 0, 0, 0, 0,
                NativeMethods.SWP_HIDEWINDOW | NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE |
                NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_ASYNCWINDOWPOS);
            return showRequested || positionRequested || !NativeMethods.IsWindowVisible(hWnd) ||
                NativeMethods.IsIconic(hWnd);
        }

        internal static bool RestoreWindowBestEffort(IntPtr hWnd)
        {
            return RestoreWindowAsyncBestEffort(hWnd, false, true, false, true, false);
        }

        internal static bool RestoreWindowAsyncBestEffort(IntPtr hWnd, bool hasPreHideState, bool wasVisible, bool wasMinimized, bool wasForeground, bool wasTrayOnly)
        {
            if (hWnd == IntPtr.Zero || !NativeMethods.IsWindow(hWnd))
            {
                return false;
            }

            if (hasPreHideState && !wasVisible && !wasMinimized)
            {
                bool hideRequested = NativeMethods.ShowWindowAsync(hWnd, NativeMethods.SW_HIDE);
                bool hidePositionRequested = NativeMethods.SetWindowPos(hWnd, IntPtr.Zero, 0, 0, 0, 0,
                    NativeMethods.SWP_HIDEWINDOW | NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE |
                    NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_ASYNCWINDOWPOS);
                return hideRequested || hidePositionRequested || !NativeMethods.IsWindowVisible(hWnd) ||
                    wasTrayOnly;
            }

            if (hasPreHideState && wasMinimized)
            {
                bool minimizePositionRequested = NativeMethods.SetWindowPos(hWnd, IntPtr.Zero, 0, 0, 0, 0,
                    NativeMethods.SWP_SHOWWINDOW | NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE |
                    NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_ASYNCWINDOWPOS);
                bool minimizeRequested = NativeMethods.ShowWindowAsync(hWnd, NativeMethods.SW_SHOWMINNOACTIVE);
                return minimizePositionRequested || minimizeRequested ||
                    NativeMethods.IsWindowVisible(hWnd) || NativeMethods.IsIconic(hWnd);
            }

            if (hasPreHideState && wasForeground)
            {
                bool foregroundPositionRequested = NativeMethods.SetWindowPos(hWnd, IntPtr.Zero, 0, 0, 0, 0,
                    NativeMethods.SWP_SHOWWINDOW | NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE |
                    NativeMethods.SWP_ASYNCWINDOWPOS);
                bool restoreRequested = NativeMethods.ShowWindowAsync(hWnd, NativeMethods.SW_RESTORE);
                bool foregroundShowRequested = NativeMethods.ShowWindowAsync(hWnd, NativeMethods.SW_SHOW);
                NativeMethods.SetForegroundWindow(hWnd);
                return foregroundPositionRequested || restoreRequested || foregroundShowRequested ||
                    NativeMethods.IsWindowVisible(hWnd);
            }

            uint positionFlags = NativeMethods.SWP_SHOWWINDOW | NativeMethods.SWP_NOMOVE |
                NativeMethods.SWP_NOSIZE | NativeMethods.SWP_ASYNCWINDOWPOS;
            if (hasPreHideState)
            {
                positionFlags |= NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE;
            }

            bool positionRequested = NativeMethods.SetWindowPos(hWnd, IntPtr.Zero, 0, 0, 0, 0, positionFlags);
            bool passiveShowRequested = NativeMethods.ShowWindowAsync(hWnd,
                hasPreHideState ? NativeMethods.SW_SHOWNA : NativeMethods.SW_SHOW);
            if (!hasPreHideState)
            {
                NativeMethods.SetForegroundWindow(hWnd);
            }
            return positionRequested || passiveShowRequested || NativeMethods.IsWindowVisible(hWnd);
        }

        internal static bool RestoreWindowBestEffort(IntPtr hWnd, bool hasPreHideState, bool wasVisible, bool wasMinimized, bool wasForeground, bool wasTrayOnly)
        {
            return RestoreWindowAsyncBestEffort(hWnd, hasPreHideState, wasVisible, wasMinimized,
                wasForeground, wasTrayOnly);
        }
    }
}
