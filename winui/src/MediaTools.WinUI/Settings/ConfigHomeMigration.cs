#nullable enable
using System;
using System.IO;
using System.Threading;

namespace MediaTools.WinUI.Settings;

/// <summary>将旧位置 WinUI/WPF 配置非破坏性地收拢到统一配置家（规则由 Rust settings.home.consolidate 实现）。</summary>
public static class ConfigHomeMigration
{
    public static string? Consolidate(string targetDir, string? legacyWinUiDir, bool guardLegacyInstance = false)
    {
        Mutex? legacyMutex = null;
        bool ownsMutex = false;
        try
        {
            if (guardLegacyInstance && Mutex.TryOpenExisting("Local\\MediaTools-SingleInstance", out legacyMutex))
            {
                try { ownsMutex = legacyMutex.WaitOne(0); }
                catch (AbandonedMutexException) { ownsMutex = true; }
                if (!ownsMutex)
                    throw new InvalidDataException("旧版本仍在运行；请先恢复隐藏内容并正常退出旧版本，再重启迁移。");
            }
            var result = SettingsNative.Call("settings.home.consolidate",
                SettingsNative.Payload(("targetDir", targetDir), ("legacyWinUiDir", legacyWinUiDir)));
            return result["notice"] is null ? null : result["notice"]!.GetValue<string>();
        }
        finally
        {
            if (ownsMutex) legacyMutex!.ReleaseMutex();
            legacyMutex?.Dispose();
        }
    }
}
