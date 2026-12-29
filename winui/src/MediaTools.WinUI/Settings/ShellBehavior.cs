#nullable enable

using System;
using System.Linq;
using MediaTools.Core.Settings;

namespace MediaTools.WinUI.Settings
{
    internal static class ShellBehavior
    {
        /// <summary>只有开机自启计划任务会带上的启动参数。</summary>
        internal const string AutoStartArgument = "--startup";

        internal static bool IsAutoStart(string[] arguments)
            => arguments.Any(argument => string.Equals(argument, AutoStartArgument, StringComparison.OrdinalIgnoreCase));

        /// <summary>仅开机自启且开启该设置时隐藏到托盘；手动启动一律显示主界面。</summary>
        internal static bool StartHidden(StartupOptions startup, bool trayAvailable, string[] arguments)
            => trayAvailable && startup.StartMinimized && IsAutoStart(arguments);

        internal static bool CloseToTray(StartupOptions startup, bool trayAvailable, bool exitRequested)
            => startup.MinimizeToTrayOnClose && trayAvailable && !exitRequested;
    }
}
