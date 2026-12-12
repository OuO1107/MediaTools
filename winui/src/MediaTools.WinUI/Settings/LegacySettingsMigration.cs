#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using MediaTools.Core.Settings;
using MediaTools.Windows.BossKey;

namespace MediaTools.WinUI.Settings
{
    /// <summary>纯转换与提交分离；从不调用会改写旧文件的 SettingsStore。</summary>
    public static class LegacySettingsMigration
    {
        private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

        public static WinUiSettings Plan(string original, string sourcePath)
        {
            using var json = JsonDocument.Parse(original);
            JsonElement root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("SettingsVersion", out var version)
                || version.GetInt32() != 1)
                throw new InvalidDataException("旧设置版本未知，保留原文件；请先用原版本检查设置。");
            var legacy = root.Deserialize<AppSettings>() ?? throw new InvalidDataException("旧设置不能为 null。");
            legacy.EnsureDefaults();
            var record = new LegacyMigrationRecord { SourcePath = sourcePath, OriginalJson = original };
            var options = new BossKeyOptions { RestoreOnExit = true, HideSelf = false,
                HideTray = legacy.BossKeyGuard.HideTray, MatchByProcessName = false };
            BossKeyChord chord = BossKeyChord.Default;
            var bindings = new List<BossKeyBinding>();
            var pending = new List<LegacyPendingBinding>();
            if (!string.IsNullOrWhiteSpace(legacy.BossKeyRaw))
            {
                using var bossJson = JsonDocument.Parse(legacy.BossKeyRaw);
                JsonElement boss = bossJson.RootElement;
                if (boss.ValueKind != JsonValueKind.Object || !boss.TryGetProperty("SettingsVersion", out var bossVersion)
                    || bossVersion.GetInt32() != 5)
                    throw new InvalidDataException("旧老板键版本未知，保留完整原配置；请先用原版本升级。");
                if (HasRecoveryState(boss))
                    throw new InvalidDataException("旧老板键仍有未释放隐藏／托盘／音频记录，拒绝完成迁移。请先用原来安装的旧版本恢复并正常退出；若旧版已不可用，请保留旧目录并取得旧版恢复包，不要删除或清空账本。");
                if (boss.TryGetProperty("Hotkey", out var hotkey) && hotkey.ValueKind != JsonValueKind.Null)
                {
                    chord = new BossKeyChord(hotkey.GetProperty("Modifiers").GetUInt32(), hotkey.GetProperty("Key").GetUInt32());
                    record.HotkeyNeedsRebind = !chord.IsValid;
                }
                if (boss.TryGetProperty("BoundWindows", out var windows) && windows.ValueKind != JsonValueKind.Null)
                {
                    int index = 0;
                    foreach (JsonElement window in windows.EnumerateArray())
                    {
                        var binding = new BossKeyBinding {
                            ProcessPath = Text(window, "ProcessPath"), Title = Text(window, "Title"),
                            ClassName = Text(window, "ClassName"), ProcessId = Number(window, "ProcessId"),
                            ProcessStartTicks = Long(window, "ProcessStartTimeUtcTicks"), Handle = Long(window, "Hwnd")
                        };
                        // 超限整组转为待处理，不将前64项偷偷当作完整旧清单。
                        string reason = windows.GetArrayLength() > 64 ? "旧清单超过64项，请显式选择当前需要的窗口重新绑定。"
                            : !binding.IsValid || !Path.IsPathFullyQualified(binding.ProcessPath)
                                ? "身份不完整（需完整路径、PID、启动时间及类名），不猜配当前窗口。" : "";
                        if (reason.Length == 0) bindings.Add(binding);
                        else pending.Add(new LegacyPendingBinding { Index = index, Reason = reason,
                            Title = Text(window, "Title"), ProcessPath = Text(window, "ProcessPath"), Original = window.Clone() });
                        index++;
                    }
                }
            }
            record.PendingBindings = pending.ToArray();
            record.StartupHandoffPending = legacy.Startup.StartWithWindows;
            // 无效热键原值仍保留在候选中。新宿主拒绝启动，只有显式重新录制保存才解除门禁。
            record.BossKeyCandidate = JsonSerializer.SerializeToElement(new {
                Version = 2, Modifiers = chord.Modifiers, Key = chord.Key, Bindings = bindings, Options = options
            });
            var result = new WinUiSettings {
                ThemeMode = legacy.Appearance.ThemeMode, FollowAccentColor = legacy.Appearance.FollowAccentColor,
                CustomAccentColor = legacy.Appearance.CustomAccentColor,
                Startup = new StartupOptions { StartWithWindows = false,
                    StartMinimized = legacy.Startup.StartMinimized,
                    MinimizeToTrayOnClose = legacy.Startup.MinimizeToTrayOnClose },
                Tools = legacy.Tools, Sorter = legacy.Sorter, Resolve = legacy.Resolve,
                Workspace = new WorkspaceOptions { DraftRoot = legacy.Resolve.DraftRoot },
                Shell = legacy.WindowState.Width > 0 && legacy.WindowState.Height > 0
                    ? new StudioShellOptions { Width = legacy.WindowState.Width, Height = legacy.WindowState.Height,
                        Maximized = legacy.WindowState.Maximized } : new StudioShellOptions(),
                LegacyMigration = record
            };
            result.Normalize();
            return result;
        }

        private static bool HasRecoveryState(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Array) return value.EnumerateArray().Any(HasRecoveryState);
            if (value.ValueKind != JsonValueKind.Object) return false;
            foreach (JsonProperty property in value.EnumerateObject())
            {
                if (property.Name == "HiddenSession" && property.Value.ValueKind == JsonValueKind.True) return true;
                if (property.Name is "LastHiddenWindows" or "HiddenTrayIcons" or "HiddenAudioSessions"
                    && property.Value.ValueKind == JsonValueKind.Array && property.Value.GetArrayLength() != 0) return true;
                if (HasRecoveryState(property.Value)) return true;
            }
            return false;
        }
        private static string Text(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object
            && value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() ?? "" : "";
        private static long Long(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object
            && value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.Number
            && field.TryGetInt64(out long number) ? number : 0;
        private static int Number(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object
            && value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.Number
            && field.TryGetInt32(out int number) ? number : 0;

        public static bool Import(string sourcePath, string destinationDirectory, bool guardLegacyInstance = false)
        {
            string destination = Path.Combine(destinationDirectory, "settings.json");
            // 任一新配置存在即优先，包括坏文件；绝不以导入替换用户的新配置。
            if (File.Exists(destination) || File.Exists(Path.Combine(destinationDirectory, "bosskey.json"))) return false;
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
                string original;
                try
                {
                    using var stream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (stream.Length > 1024 * 1024) throw new InvalidDataException("旧配置超过迁移上限，原件保留，未完成迁移。");
                    using var reader = new StreamReader(stream);
                    original = reader.ReadToEnd();
                }
                catch (FileNotFoundException) { return false; }
                catch (DirectoryNotFoundException) { return false; }
                WinUiSettings candidate = Plan(original, sourcePath);
                Directory.CreateDirectory(destinationDirectory);
                string temporary = Path.Combine(destinationDirectory, ".migration-" + Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        JsonSerializer.Serialize(stream, candidate, WriteOptions);
                        if (stream.Length > 4 * 1024 * 1024)
                            throw new InvalidDataException("迁移结果超过设置上限，旧原件保留，未完成迁移。");
                        stream.Flush(true);
                    }
                    // 不覆盖；候选、原值、待处理项在同一文件中原子落位，没有双文件半成功。
                    File.Move(temporary, destination);
                    return true;
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
            finally
            {
                if (ownsMutex) legacyMutex!.ReleaseMutex();
                legacyMutex?.Dispose();
            }
        }
    }
}
