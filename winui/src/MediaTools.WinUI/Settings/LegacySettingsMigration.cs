#nullable enable

using System;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace MediaTools.WinUI.Settings
{
    /// <summary>纯转换与提交分离；从不调用会改写旧文件的 SettingsStore。</summary>
    public static class LegacySettingsMigration
    {
        public static WinUiSettings Plan(string original, string sourcePath)
        {
            var result = SettingsNative.Call("settings.legacy.plan",
                SettingsNative.Payload(("original", original), ("sourcePath", sourcePath)));
            string json = result.RequiredString("json");
            return JsonSerializer.Deserialize<WinUiSettings>(json, SettingsNative.Indented)
                ?? throw new InvalidDataException("旧设置不能为 null。");
        }

        public static bool Import(string sourcePath, string destinationDirectory, bool guardLegacyInstance = false)
        {
            Mutex? legacyMutex = null;
            bool ownsMutex = false;
            try
            {
                if (guardLegacyInstance && Mutex.TryOpenExisting("Local\\MediaTools-SingleInstance", out legacyMutex))
                {
                    try { ownsMutex = legacyMutex.WaitOne(0); }
                    catch (AbandonedMutexException) { ownsMutex = true; }
                    if (!ownsMutex) throw new InvalidDataException("旧版本仍在运行；请先恢复隐藏内容并正常退出旧版本，再重启迁移。");
                }
                var result = SettingsNative.Call("settings.legacy.import",
                    SettingsNative.Payload(
                        ("sourcePath", sourcePath),
                        ("destinationDirectory", destinationDirectory)));
                return result.RequiredBool("imported");
            }
            finally
            {
                if (ownsMutex) legacyMutex!.ReleaseMutex();
                legacyMutex?.Dispose();
            }
        }
    }
}
