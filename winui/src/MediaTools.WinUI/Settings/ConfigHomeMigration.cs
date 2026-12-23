#nullable enable
using System;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace MediaTools.WinUI.Settings;

/// <summary>将旧位置 WinUI/WPF 配置非破坏性地收拢到统一配置家（默认 %APPDATA%\MediaTools）。</summary>
public static class ConfigHomeMigration
{
    public static string? Consolidate(string targetDir, string? legacyWinUiDir, bool guardLegacyInstance = false)
    {
        if (string.IsNullOrWhiteSpace(targetDir)) return null;
        string targetFull = Path.GetFullPath(targetDir);
        string? legacyFull = string.IsNullOrWhiteSpace(legacyWinUiDir) ? null : Path.GetFullPath(legacyWinUiDir);
        if (legacyFull is not null && string.Equals(targetFull, legacyFull, StringComparison.OrdinalIgnoreCase))
            legacyFull = null;

        Directory.CreateDirectory(targetFull);
        string targetSettings = Path.Combine(targetFull, "settings.json");
        string targetBossKey = Path.Combine(targetFull, "bosskey.json");
        string? legacySettings = legacyFull is not null ? Path.Combine(legacyFull, "settings.json") : null;
        string? legacyBossKey = legacyFull is not null ? Path.Combine(legacyFull, "bosskey.json") : null;

        if (!File.Exists(targetSettings))
        {
            if (legacySettings is not null && File.Exists(legacySettings))
            {
                CopyAtomically(legacySettings, targetSettings);
                if (legacyBossKey is not null && File.Exists(legacyBossKey) && !File.Exists(targetBossKey))
                    CopyAtomically(legacyBossKey, targetBossKey);
                return $"已将旧目录配置迁入 {targetFull}（原文件保留未删）。";
            }
            return null;
        }

        // targetSettings 已存在：辨识是否为旧版 WPF v1（含 SettingsVersion、不含 Version）
        if (IsLegacyWpfSettings(targetSettings))
        {
            if (legacySettings is not null && File.Exists(legacySettings) && IsValidWinUiSettings(legacySettings))
            {
                BackupLegacyFile(targetFull, targetSettings);
                CopyAtomically(legacySettings, targetSettings);
                if (legacyBossKey is not null && File.Exists(legacyBossKey) && !File.Exists(targetBossKey))
                    CopyAtomically(legacyBossKey, targetBossKey);
                return $"检测到旧版配置与较新 WinUI 配置，已迁入 {targetFull} 并备份旧版文件。";
            }

            return MigrateLegacyWpfInPlace(targetFull, targetSettings, guardLegacyInstance);
        }

        // targetSettings 已是当前 WinUI 或损坏文件：绝不覆盖 settings.json；仅补缺 bosskey.json。
        if (!File.Exists(targetBossKey) && legacyBossKey is not null && File.Exists(legacyBossKey))
        {
            CopyAtomically(legacyBossKey, targetBossKey);
            return $"已补迁老板键配置到 {targetFull}（原文件保留未删）。";
        }

        return null;
    }

    internal static bool IsLegacyWpfSettings(string filePath)
    {
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is <= 0 or > 4 * 1024 * 1024) return false;
            using var doc = JsonDocument.Parse(stream);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("SettingsVersion", out _)
                && !doc.RootElement.TryGetProperty("Version", out _);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    internal static bool IsValidWinUiSettings(string filePath)
    {
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is <= 0 or > 4 * 1024 * 1024) return false;
            using var doc = JsonDocument.Parse(stream);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("Version", out var v)
                && v.ValueKind == JsonValueKind.Number
                && v.TryGetInt32(out int num)
                && num == 1;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static string MigrateLegacyWpfInPlace(string targetDir, string targetSettings, bool guardLegacyInstance)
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
            string original;
            using (var stream = new FileStream(targetSettings, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (stream.Length > 1024 * 1024)
                    throw new InvalidDataException("旧配置超过迁移上限，原件保留，未完成迁移。");
                using var reader = new StreamReader(stream);
                original = reader.ReadToEnd();
            }
            WinUiSettings migrated = LegacySettingsMigration.Plan(original, targetSettings);
            string backupPath = BackupLegacyFile(targetDir, targetSettings);
            string temp = Path.Combine(targetDir, ".migration-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, migrated, new JsonSerializerOptions { WriteIndented = true });
                    stream.Flush(true);
                }
                File.Move(temp, targetSettings, overwrite: true);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            return $"已迁移旧版配置到当前格式，原文件已备份至 {backupPath}。请在老板键页核对窗口及热键。";
        }
        finally
        {
            if (ownsMutex) legacyMutex!.ReleaseMutex();
            legacyMutex?.Dispose();
        }
    }

    private static string BackupLegacyFile(string targetDir, string sourcePath)
    {
        string backupDir = Path.Combine(targetDir, "backups");
        Directory.CreateDirectory(backupDir);
        string backupPath = Path.Combine(backupDir, $"settings.legacy-v1-{DateTimeOffset.Now:yyyyMMdd-HHmmss-fff}.json");
        CopyAtomically(sourcePath, backupPath);
        return backupPath;
    }

    private static void CopyAtomically(string source, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        string temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.Copy(source, temp, overwrite: false);
            File.Move(temp, destination, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
