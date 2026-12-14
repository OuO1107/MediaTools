#nullable enable

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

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
            var saved = Read();
            return saved.Snapshot();
        }

        internal WinUiSettings Read()
        {
            EnsureNoReparsePaths(FilePath);
            try
            {
                using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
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

        private static void EnsureNoReparsePaths(string path)
        {
            if (!global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) return;
            string full = Path.GetFullPath(path);
            if (!global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(full))
                throw new IOException("隔离设置路径越出 TestRoot，拒绝读取或写入。");
            string? cursor = full;
            while (cursor is not null)
            {
                if ((File.Exists(cursor) || Directory.Exists(cursor))
                    && (File.GetAttributes(cursor) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("隔离设置路径包含重解析点，拒绝读取或写入。");
                cursor = Path.GetDirectoryName(cursor);
            }
        }

        public void Save(WinUiSettings settings)
        {
            var candidate = settings.Copy();
            candidate.Normalize();
            Commit(settings.Baseline, candidate);
            settings.Baseline = candidate;
        }

        // 同一路径的多个实例（包括不同进程）必须在锁内完成读取、三方合并和原子替换。
        internal WinUiSettings Commit(WinUiSettings? baseline, WinUiSettings candidate)
        {
            EnsureNoReparsePaths(FilePath);
            if (candidate.Version != 1) throw new InvalidDataException("不能保存不支持的设置版本。");
            var directory = Path.GetDirectoryName(FilePath)!;
            Directory.CreateDirectory(directory);
            using var lease = AcquireWriter(Path.Combine(directory, ".settings.lock"));
            if (Directory.Exists(FilePath)) throw new IOException("设置文件路径已被目录占用。");
            if (baseline is not null) candidate = Merge(baseline, candidate, Read());
            Write(directory, candidate);
            return candidate;
        }

        private static FileStream AcquireWriter(string path)
        {
            var timer = Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
                }
                catch (IOException error) when ((error.HResult & 0xffff) is 32 or 80 or 183 && timer.ElapsedMilliseconds < 5000)
                {
                    Thread.Sleep(10);
                }
            }
        }

        internal static WinUiSettings Merge(WinUiSettings baseline, WinUiSettings edited, WinUiSettings latest)
        {
            if (ReferenceEquals(baseline, latest)) return edited;
            static JsonObject Tree(WinUiSettings value) => JsonSerializer.SerializeToNode(value, JsonOptions)!.AsObject();
            var merged = Tree(latest);
            ApplyChanges(Tree(baseline), Tree(edited), merged, "");
            var result = merged.Deserialize<WinUiSettings>(JsonOptions)!;
            result.Normalize();
            return result;
        }

        // 对象按字段合并，绑定列表等数组作为整体处理，不能猜测用户删改的是哪一项。
        private static void ApplyChanges(JsonObject before, JsonObject after, JsonObject current, string prefix)
        {
            var keys = new System.Collections.Generic.HashSet<string>(before.Select(pair => pair.Key));
            keys.UnionWith(after.Select(pair => pair.Key));
            foreach (string key in keys)
            {
                bool had = before.TryGetPropertyValue(key, out var old);
                bool has = after.TryGetPropertyValue(key, out var next);
                bool exists = current.TryGetPropertyValue(key, out var saved);
                if ((has == had && JsonNode.DeepEquals(old, next)) || (exists == has && JsonNode.DeepEquals(saved, next))) continue;
                if (old is JsonObject a && next is JsonObject b && saved is JsonObject c)
                    ApplyChanges(a, b, c, prefix + key + ".");
                else if (had != exists || !JsonNode.DeepEquals(old, saved))
                    throw new IOException("设置已被另一处更改，请重新读取后再保存：" + prefix + key);
                else if (!has) current.Remove(key);
                else current[key] = next?.DeepClone();
            }
        }

        private void Write(string directory, WinUiSettings candidate)
        {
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
