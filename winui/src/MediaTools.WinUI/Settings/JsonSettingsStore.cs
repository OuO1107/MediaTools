#nullable enable

using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace MediaTools.WinUI.Settings
{
    /// <summary>独立本地目录内的 JSON 存储。目录由宿主注入，便于无 UI 实测。</summary>
    public sealed class JsonSettingsStore
    {
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true
        };

        public string FilePath { get; }

        public JsonSettingsStore(string directory)
        {
            FilePath = Path.Combine(Path.GetFullPath(directory), "settings.json");
        }

        public WinUiSettings Load()
        {
            try
            {
                using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length > 4 * 1024 * 1024)
                {
                    throw new InvalidDataException("设置文件过大，已停止读取，原文件未改动。");
                }
                var settings = JsonSerializer.Deserialize<WinUiSettings>(stream, JsonOptions)
                    ?? throw new JsonException("设置文件不能是 null。");
                if (settings.Version != 1)
                {
                    throw new InvalidDataException("设置版本不受支持，原文件未改动。");
                }
                settings.Normalize();
                return settings;
            }
            catch (FileNotFoundException)
            {
                return new WinUiSettings();
            }
            catch (DirectoryNotFoundException)
            {
                return new WinUiSettings();
            }
        }

        public void Save(WinUiSettings settings)
        {
            var candidate = settings.Copy();
            if (candidate.Version != 1)
            {
                throw new InvalidDataException("不能保存不支持的设置版本。");
            }
            candidate.Normalize();
            var directory = Path.GetDirectoryName(FilePath)!;
            Directory.CreateDirectory(directory);
            var temporary = Path.Combine(directory, ".settings-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, candidate, JsonOptions);
                    if (stream.Length > 4 * 1024 * 1024)
                        throw new InvalidDataException("设置结果过大，原文件未改动。");
                    stream.Flush(flushToDisk: true);
                }
                // 同目录替换：写入失败时，上一份完整设置仍在；不先删除目标文件。
                File.Move(temporary, FilePath, overwrite: true);
            }
            catch
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
                {
                    // 不以清理异常盖掉真正的保存错误；遗留临时文件不会被 Load 读取。
                    Debug.WriteLine("[WinUI.Settings.Cleanup] " + cleanupError);
                }
                throw;
            }
        }
    }
}
