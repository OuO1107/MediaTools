// 顶层窗口枚举：按调用方给定的过滤条件（可见性 / 要求标题 / 是否读进程路径 /
// 是否包含自身窗口）枚举顶层窗口，产出 WindowSnapshot 列表；
// GetWindowsForRecord 则先按绑定记录收敛候选进程集合，再枚举过滤。
// EnumWindows 的包装（EnumTopLevelWindows）也收在这里，统一 lParam 传 Zero。
using System;
using System.Collections.Generic;
using System.Linq;

using MediaTools.Core.Logging;

namespace MediaTools.Modules.BossKey
{
    internal static class WindowEnumerator
    {
        internal static List<WindowSnapshot> GetTopLevelWindows(IntPtr ownHandle)
        {
            return GetTopLevelWindowSnapshots(ownHandle, false, true, false, true)
                .OrderBy(x => x.ProcessName)
                .ThenBy(x => x.Title)
                .ToList();
        }

        internal static List<WindowSnapshot> GetWindowsForRecord(WindowRecord record, IntPtr ownHandle, bool includeHidden)
        {
            List<WindowSnapshot> results = new List<WindowSnapshot>();
            if (record == null)
            {
                return results;
            }

            HashSet<int> candidateProcessIds = ProcessInfoReader.GetCandidateProcessIds(record);
            if (candidateProcessIds.Count == 0)
            {
                AppLog.Info("BossKey", "GetWindowsForRecord skipped because target process is not running. ProcessId=" + record.ProcessId.ToString() +
                    ", ProcessName=" + record.ProcessName);
                return results;
            }

            IntPtr shell = NativeMethods.GetShellWindow();
            EnumTopLevelWindows(delegate(IntPtr hWnd, IntPtr lParam)
            {
                if (hWnd == shell || hWnd == ownHandle)
                {
                    return true;
                }
                if (!includeHidden && !NativeMethods.IsWindowVisible(hWnd))
                {
                    return true;
                }

                int processId = (int)ProcessInfoReader.GetProcessId(hWnd);
                if (processId <= 0)
                {
                    return true;
                }

                if (!candidateProcessIds.Contains(processId))
                {
                    return true;
                }

                WindowSnapshot snapshot = WindowSnapshotFactory.GetWindowSnapshot(hWnd, false);
                if (WindowMatchPolicy.Score(record, snapshot) >= WindowMatchPolicy.ThresholdWeak ||
                    (record.ProcessId > 0 && snapshot.ProcessId == record.ProcessId))
                {
                    results.Add(snapshot);
                }
                return true;
            });

            return results;
        }

        // 改为 public：BossKeyService 需要「枚举一次 + 内存匹配」，
        // 自己拿快照列表后对多条记录复用，避免每条记录各枚举一次。
        internal static List<WindowSnapshot> GetTopLevelWindowSnapshots(IntPtr ownHandle, bool includeHidden, bool requireTitle, bool includeProcessPath)
        {
            return GetTopLevelWindowSnapshots(ownHandle, includeHidden, requireTitle, includeProcessPath, false);
        }

        internal static List<WindowSnapshot> GetTopLevelWindowSnapshots(IntPtr ownHandle, bool includeHidden, bool requireTitle, bool includeProcessPath, bool includeOwnWindow)
        {
            List<WindowSnapshot> results = new List<WindowSnapshot>();
            IntPtr shell = NativeMethods.GetShellWindow();

            EnumTopLevelWindows(delegate(IntPtr hWnd, IntPtr lParam)
            {
                if (hWnd == shell || (!includeOwnWindow && hWnd == ownHandle))
                {
                    return true;
                }
                if (!includeHidden && !NativeMethods.IsWindowVisible(hWnd))
                {
                    return true;
                }

                string title = WindowSnapshotFactory.ReadWindowText(hWnd);
                if (requireTitle && string.IsNullOrWhiteSpace(title))
                {
                    return true;
                }

                results.Add(WindowSnapshotFactory.GetWindowSnapshot(hWnd, includeProcessPath, title));
                return true;
            });

            return results;
        }

        // EnumWindows 的包装：lParam 统一传 Zero，调用方只需提供回调。
        internal static void EnumTopLevelWindows(NativeMethods.EnumWindowsProc callback)
        {
            NativeMethods.EnumWindows(callback, IntPtr.Zero);
        }
    }
}
