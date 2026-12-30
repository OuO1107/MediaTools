#nullable enable

using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using MediaTools.Services.Native;

namespace MediaTools.WinUI.Settings
{
    /// <summary>设置域原生操作入口：业务规则全部在 Rust settings 模块，C# 只做类型映射与宿主异常语义。</summary>
    internal static class SettingsNative
    {
        internal static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
        internal static readonly JsonSerializerOptions IndentedCaseInsensitive = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

        internal static string Serialize<T>(T value, JsonSerializerOptions? options = null)
            => JsonSerializer.Serialize(value, options ?? Indented);

        internal static JsonObject Call(string operation, JsonObject payload)
        {
            var response = NativeBackendHost.Execute<JsonObject, JsonObject>(operation, payload);
            if (response.Success && response.Payload is not null) return response.Payload;
            throw Map(response.Error ?? "");
        }

        internal static JsonObject Payload(params (string Key, object? Value)[] values)
        {
            var payload = new JsonObject();
            foreach (var (key, value) in values)
            {
                if (value is null) continue;
                payload[key] = value switch
                {
                    bool b => JsonValue.Create(b),
                    int i => JsonValue.Create(i),
                    long l => JsonValue.Create(l),
                    double d => JsonValue.Create(d),
                    string s => JsonValue.Create(s),
                    JsonNode n => n,
                    _ => JsonSerializer.SerializeToNode(value, Indented)
                };
            }
            return payload;
        }

        internal static string RequiredString(this JsonObject payload, string key)
            => payload[key]?.GetValue<string>() ?? throw new InvalidOperationException("原生返回缺少字段：" + key);

        internal static string? OptionalString(this JsonObject payload, string key)
            => payload[key] is null ? null : payload[key]!.GetValue<string>();

        internal static bool RequiredBool(this JsonObject payload, string key)
            => payload[key]?.GetValue<bool>() ?? throw new InvalidOperationException("原生返回缺少字段：" + key);

        internal static Exception Map(string error)
        {
            int split = error.IndexOf('|');
            if (split <= 0) return new IOException(error);
            string code = error[..split];
            string message = error[(split + 1)..];
            return code switch
            {
                "A" => new ArgumentException(message),
                "I" => new InvalidDataException(message),
                "J" => new JsonException(message),
                "IO" => new IOException(message),
                "U" => new UnauthorizedAccessException(message),
                "NF" => new FileNotFoundException(message),
                "NS" => new InvalidOperationException(message),
                _ => new IOException(error)
            };
        }
    }

    /// <summary>独立本地目录内的 JSON 存储。目录由宿主注入，便于无 UI 实测。</summary>
    public sealed class JsonSettingsStore
    {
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
            var result = SettingsNative.Call("settings.store.read", SettingsNative.Payload(("path", FilePath)));
            if (result["exists"]?.GetValue<bool>() != true) return new WinUiSettings();
            string json = result.RequiredString("json");
            var settings = JsonSerializer.Deserialize<WinUiSettings>(json, SettingsNative.Indented)
                ?? throw new JsonException("设置文件不能是 null。");
            if (settings.Version != 1)
                throw new InvalidDataException("设置版本不受支持，原文件未改动。");
            return settings;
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

        // 同一路径的多个实例（包括不同进程）必须在原生锁内完成读取、三方合并和原子替换。
        internal WinUiSettings Commit(WinUiSettings? baseline, WinUiSettings candidate)
        {
            EnsureNoReparsePaths(FilePath);
            if (candidate.Version != 1) throw new InvalidDataException("不能保存不支持的设置版本。");
            var payload = SettingsNative.Payload(
                ("path", FilePath),
                ("candidateJson", SettingsNative.Serialize(candidate)),
                ("baselineJson", baseline is null ? null : SettingsNative.Serialize(baseline)),
                ("defaultJson", SettingsNative.Serialize(new WinUiSettings())));
            var result = SettingsNative.Call("settings.store.commit", payload);
            string json = result.RequiredString("json");
            var committed = JsonSerializer.Deserialize<WinUiSettings>(json, SettingsNative.Indented)
                ?? throw new JsonException("设置结果不能是 null。");
            return committed;
        }

        internal static WinUiSettings Merge(WinUiSettings baseline, WinUiSettings edited, WinUiSettings latest)
        {
            if (ReferenceEquals(baseline, latest)) return edited;
            var payload = SettingsNative.Payload(
                ("baselineJson", SettingsNative.Serialize(baseline)),
                ("editedJson", SettingsNative.Serialize(edited)),
                ("latestJson", SettingsNative.Serialize(latest)));
            var result = SettingsNative.Call("settings.merge", payload);
            string json = result.RequiredString("json");
            return JsonSerializer.Deserialize<WinUiSettings>(json, SettingsNative.Indented)
                ?? throw new JsonException("设置合并结果不能是 null。");
        }
    }
}
