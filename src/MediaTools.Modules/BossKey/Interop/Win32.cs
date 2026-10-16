// Win32 门面（facade）：BossKey 模块 Win32 互操作的对外统一入口。
// 原先 900 行的「什么都干」实现已按职责拆到 Interop 下各文件，本类只保留
// 公开 API 形状并逐条一行转发，保证 BossKeyService / Diagnostics /
// SettingsModels / TrayIconManager / MainWindow 等既有调用点一行都不用改：
//   NativeMethods.cs        [DllImport] / struct / 常量（消息号 / 标志位）
//   WindowEnumerator.cs     顶层窗口枚举
//   WindowSnapshotFactory.cs 窗口快照组装
//   ProcessInfoReader.cs    进程信息读取与判定
//   WindowShowRestore.cs    窗口隐藏与恢复
//   MediaCommandSender.cs   媒体暂停命令下发
//   WindowMatcher.cs        三元组匹配与打分
// 公开成员（常量 / extern / 方法）的签名与语义与拆分前完全一致。
using System;
using System.Collections.Generic;

namespace MediaTools.Modules.BossKey
{
    public static class Win32
    {
        public const int WM_HOTKEY = NativeMethods.WM_HOTKEY;
        public const int SW_HIDE = NativeMethods.SW_HIDE;
        public const int SW_SHOWNORMAL = NativeMethods.SW_SHOWNORMAL;
        public const int SW_SHOWNOACTIVATE = NativeMethods.SW_SHOWNOACTIVATE;
        public const int SW_SHOW = NativeMethods.SW_SHOW;
        public const int SW_SHOWMINNOACTIVE = NativeMethods.SW_SHOWMINNOACTIVE;
        public const int SW_SHOWNA = NativeMethods.SW_SHOWNA;
        public const int SW_RESTORE = NativeMethods.SW_RESTORE;
        public const int SW_SHOWDEFAULT = NativeMethods.SW_SHOWDEFAULT;

        public const uint MOD_ALT = NativeMethods.MOD_ALT;
        public const uint MOD_CONTROL = NativeMethods.MOD_CONTROL;
        public const uint MOD_SHIFT = NativeMethods.MOD_SHIFT;
        public const uint MOD_WIN = NativeMethods.MOD_WIN;
        public const uint MOD_NOREPEAT = NativeMethods.MOD_NOREPEAT;

        public static bool IsWindow(IntPtr hWnd)
        {
            return NativeMethods.IsWindow(hWnd);
        }

        public static bool IsWindowVisible(IntPtr hWnd)
        {
            return NativeMethods.IsWindowVisible(hWnd);
        }

        public static bool IsIconic(IntPtr hWnd)
        {
            return NativeMethods.IsIconic(hWnd);
        }

        public static bool SetForegroundWindow(IntPtr hWnd)
        {
            return NativeMethods.SetForegroundWindow(hWnd);
        }

        public static IntPtr GetForegroundWindow()
        {
            return NativeMethods.GetForegroundWindow();
        }

        public static bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk)
        {
            return NativeMethods.RegisterHotKey(hWnd, id, fsModifiers, vk);
        }

        public static bool UnregisterHotKey(IntPtr hWnd, int id)
        {
            return NativeMethods.UnregisterHotKey(hWnd, id);
        }

        public static int RegisterWindowMessage(string message)
        {
            return NativeMethods.RegisterWindowMessage(message);
        }

        public static uint GetProcessId(IntPtr hWnd)
        {
            return ProcessInfoReader.GetProcessId(hWnd);
        }

        public static long GetProcessStartTimeUtcTicks(int processId)
        {
            return ProcessInfoReader.GetProcessStartTimeUtcTicks(processId);
        }

        public static bool IsSameProcessInstance(WindowRecord record)
        {
            return ProcessInfoReader.IsSameProcessInstance(record);
        }

        public static MediaPauseResult SendMediaPauseToWindowTree(IntPtr hWnd)
        {
            return MediaCommandSender.SendMediaPauseToWindowTree(hWnd);
        }

        public static MediaPauseResult SendMediaPauseToProcessWindows(int processId, IntPtr ownHandle)
        {
            return MediaCommandSender.SendMediaPauseToProcessWindows(processId, ownHandle);
        }

        public static bool HideWindowBestEffort(IntPtr hWnd)
        {
            return WindowShowRestore.HideWindowBestEffort(hWnd);
        }

        public static bool RestoreWindowBestEffort(IntPtr hWnd)
        {
            return WindowShowRestore.RestoreWindowBestEffort(hWnd);
        }

        public static bool RestoreWindowAsyncBestEffort(IntPtr hWnd, bool hasPreHideState, bool wasVisible, bool wasMinimized, bool wasForeground, bool wasTrayOnly)
        {
            return WindowShowRestore.RestoreWindowAsyncBestEffort(hWnd, hasPreHideState, wasVisible,
                wasMinimized, wasForeground, wasTrayOnly);
        }

        public static bool RestoreWindowBestEffort(IntPtr hWnd, bool hasPreHideState, bool wasVisible, bool wasMinimized, bool wasForeground, bool wasTrayOnly)
        {
            return WindowShowRestore.RestoreWindowBestEffort(hWnd, hasPreHideState, wasVisible,
                wasMinimized, wasForeground, wasTrayOnly);
        }

        public static List<WindowSnapshot> GetTopLevelWindows(IntPtr ownHandle)
        {
            return WindowEnumerator.GetTopLevelWindows(ownHandle);
        }

        public static List<WindowSnapshot> GetWindowsForRecord(WindowRecord record, IntPtr ownHandle, bool includeHidden)
        {
            return WindowEnumerator.GetWindowsForRecord(record, ownHandle, includeHidden);
        }

        public static WindowSnapshot FindBestWindowMatch(WindowRecord record, IntPtr ownHandle)
        {
            return WindowMatcher.FindBestWindowMatch(record, ownHandle);
        }

        public static WindowSnapshot FindBestWindowMatchByProcess(WindowRecord record, IntPtr ownHandle, bool includeHidden)
        {
            return WindowMatcher.FindBestWindowMatchByProcess(record, ownHandle, includeHidden);
        }

        public static bool IsLikelySameWindow(WindowRecord record, WindowSnapshot snapshot)
        {
            return WindowMatcher.IsLikelySameWindow(record, snapshot);
        }

        public static void UpdateRecordFromSnapshot(WindowRecord record, WindowSnapshot snapshot)
        {
            WindowMatcher.UpdateRecordFromSnapshot(record, snapshot);
        }

        public static int ScoreWindowMatch(WindowRecord record, WindowSnapshot snapshot)
        {
            return WindowMatcher.ScoreWindowMatch(record, snapshot);
        }

        public static List<WindowSnapshot> GetTopLevelWindowSnapshots(IntPtr ownHandle, bool includeHidden, bool requireTitle, bool includeProcessPath)
        {
            return WindowEnumerator.GetTopLevelWindowSnapshots(ownHandle, includeHidden, requireTitle,
                includeProcessPath);
        }

        public static WindowSnapshot GetWindowSnapshot(IntPtr hWnd)
        {
            return WindowSnapshotFactory.GetWindowSnapshot(hWnd);
        }

        public static WindowSnapshot GetWindowSnapshot(IntPtr hWnd, bool includeProcessPath)
        {
            return WindowSnapshotFactory.GetWindowSnapshot(hWnd, includeProcessPath);
        }

        public static string GetRuleKey(WindowRecord record)
        {
            return WindowMatcher.GetRuleKey(record);
        }

        public static bool RuleMatches(WindowRecord record, WindowSnapshot snapshot)
        {
            return WindowMatcher.RuleMatches(record, snapshot);
        }

        public static WindowSnapshot FindWindowByRule(WindowRecord record, IntPtr ownHandle)
        {
            return WindowMatcher.FindWindowByRule(record, ownHandle);
        }

        public static WindowSnapshot FindBestInCandidates(WindowRecord record, List<WindowSnapshot> candidates)
        {
            return WindowMatcher.FindBestInCandidates(record, candidates);
        }
    }
}
