#nullable enable

using System;
using System.Linq;
using MediaTools.Core.Settings;

namespace MediaTools.WinUI.Settings
{
    internal static class ShellBehavior
    {
        internal static bool StartHidden(StartupOptions startup, bool trayAvailable, string[] arguments)
            => trayAvailable && (startup.StartMinimized || arguments.Any(argument =>
                string.Equals(argument, "--minimized", StringComparison.OrdinalIgnoreCase)));

        internal static bool CloseToTray(StartupOptions startup, bool trayAvailable, bool exitRequested)
            => startup.MinimizeToTrayOnClose && trayAvailable && !exitRequested;
    }
}
