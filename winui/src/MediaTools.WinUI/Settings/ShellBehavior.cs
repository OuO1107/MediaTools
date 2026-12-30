#nullable enable

using System;
using MediaTools.Core.Settings;

namespace MediaTools.WinUI.Settings
{
    internal static class ShellBehavior
    {
        /// <summary>只有开机自启计划任务会带上的启动参数。</summary>
        internal const string AutoStartArgument = "--startup";

        internal static bool IsAutoStart(string[] arguments)
        {
            var args = new System.Text.Json.Nodes.JsonArray();
            foreach (string argument in arguments) args.Add(argument);
            var result = SettingsNative.Call("settings.shell.isautostart",
                SettingsNative.Payload(("arguments", args)));
            return result.RequiredBool("value");
        }

        /// <summary>仅开机自启且开启该设置时隐藏到托盘；手动启动一律显示主界面。</summary>
        internal static bool StartHidden(StartupOptions startup, bool trayAvailable, string[] arguments)
        {
            var args = new System.Text.Json.Nodes.JsonArray();
            foreach (string argument in arguments) args.Add(argument);
            var result = SettingsNative.Call("settings.shell.starthidden",
                SettingsNative.Payload(
                    ("startMinimized", startup.StartMinimized),
                    ("trayAvailable", trayAvailable),
                    ("arguments", args)));
            return result.RequiredBool("value");
        }

        internal static bool CloseToTray(StartupOptions startup, bool trayAvailable, bool exitRequested)
        {
            var result = SettingsNative.Call("settings.shell.closetotray",
                SettingsNative.Payload(
                    ("minimizeToTrayOnClose", startup.MinimizeToTrayOnClose),
                    ("trayAvailable", trayAvailable),
                    ("exitRequested", exitRequested)));
            return result.RequiredBool("value");
        }
    }
}
