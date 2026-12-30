#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using MediaTools.Core;

namespace MediaTools.Services.Lut;

/// <summary>单条 .cube 目录缓存项（mtime + size 失效键与已解析网格尺寸）。</summary>
public sealed record LutDirectoryCacheEntry(
    string Path,
    long FileLength,
    long LastWriteTimeUtcTicks,
    int GridSize);

/// <summary>某个 LUT 文件夹库的持久化缓存快照。</summary>
public sealed record LutDirectoryCacheData(
    string RootPath,
    DateTimeOffset ScannedAt,
    List<LutDirectoryCacheEntry> Entries);

/// <summary>
/// 分离 LUT 文件夹库的本地持久化缓存（信封读写与匹配规则位于原生后端 lutcube.dircache.*）。
/// 落在 <c>Roaming\MediaTools\cache\lut-directory-cache.json</c>，自动排除在配置导出包之外。
/// </summary>
public sealed class LutDirectoryCache
{
    public const string FileName = "lut-directory-cache.json";
    public const int CurrentSchemaVersion = 1;

    private readonly object _gate = new();
    private readonly string _cachePath;

    public string CachePath => _cachePath;

    public LutDirectoryCache(string? explicitPath = null)
    {
        _cachePath = string.IsNullOrWhiteSpace(explicitPath)
            ? Path.Combine(AppPaths.AppFolder, "cache", FileName)
            : Path.GetFullPath(explicitPath);
    }

    public static string NormalizeRoot(string rootPath)
    {
        var payload = new JsonObject { ["rootPath"] = rootPath is null ? null : JsonValue.Create(rootPath) };
        return LutCubeNative.Call("lutcube.dircache.normalizeroot", payload)["normalized"]?.GetValue<string>() ?? string.Empty;
    }

    public static bool TryStat(string filePath, out long fileLength, out long lastWriteTimeUtcTicks)
    {
        fileLength = -1;
        lastWriteTimeUtcTicks = 0;
        try
        {
            var payload = new JsonObject { ["filePath"] = JsonValue.Create(filePath) };
            JsonObject response = LutCubeNative.Call("lutcube.dircache.trystat", payload);
            fileLength = response["fileLength"]?.GetValue<long>() ?? -1;
            lastWriteTimeUtcTicks = response["lastWriteTimeUtcTicks"]?.GetValue<long>() ?? 0;
            return response["ok"]?.GetValue<bool>() == true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    public static bool MatchesFile(LutDirectoryCacheEntry entry, long fileLength, long lastWriteTimeUtcTicks)
    {
        var payload = new JsonObject
        {
            ["entryFileLength"] = JsonValue.Create(entry.FileLength),
            ["entryLastWriteTimeUtcTicks"] = JsonValue.Create(entry.LastWriteTimeUtcTicks),
            ["fileLength"] = JsonValue.Create(fileLength),
            ["lastWriteTimeUtcTicks"] = JsonValue.Create(lastWriteTimeUtcTicks)
        };
        return LutCubeNative.Call("lutcube.dircache.matchesfile", payload)["matches"]?.GetValue<bool>() == true;
    }

    public IReadOnlyList<LutDirectoryCacheEntry> LoadForRoot(string rootPath)
    {
        lock (_gate)
        {
            var payload = new JsonObject
            {
                ["cachePath"] = JsonValue.Create(_cachePath),
                ["rootPath"] = rootPath is null ? null : JsonValue.Create(rootPath)
            };
            JsonObject response = LutCubeNative.Call("lutcube.dircache.load", payload);
            var entries = new List<LutDirectoryCacheEntry>();
            if (response["entries"] is JsonArray array)
            {
                foreach (JsonNode? node in array)
                {
                    if (node is not JsonObject item) continue;
                    entries.Add(new LutDirectoryCacheEntry(
                        item["path"]?.GetValue<string>() ?? string.Empty,
                        item["fileLength"]?.GetValue<long>() ?? 0,
                        item["lastWriteTimeUtcTicks"]?.GetValue<long>() ?? 0,
                        item["gridSize"]?.GetValue<int>() ?? 0));
                }
            }
            return entries;
        }
    }

    public bool SaveForRoot(string rootPath, IEnumerable<LutDirectoryCacheEntry> entries)
    {
        lock (_gate)
        {
            var list = new JsonArray();
            foreach (LutDirectoryCacheEntry entry in entries)
            {
                list.Add(new JsonObject
                {
                    ["path"] = JsonValue.Create(entry.Path),
                    ["fileLength"] = JsonValue.Create(entry.FileLength),
                    ["lastWriteTimeUtcTicks"] = JsonValue.Create(entry.LastWriteTimeUtcTicks),
                    ["gridSize"] = JsonValue.Create(entry.GridSize)
                });
            }
            var payload = new JsonObject
            {
                ["cachePath"] = JsonValue.Create(_cachePath),
                ["rootPath"] = rootPath is null ? null : JsonValue.Create(rootPath),
                ["savedAt"] = JsonValue.Create(DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture)),
                ["entries"] = list
            };
            return LutCubeNative.Call("lutcube.dircache.save", payload)["saved"]?.GetValue<bool>() == true;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            LutCubeNative.Call("lutcube.dircache.clear", new JsonObject { ["cachePath"] = JsonValue.Create(_cachePath) });
        }
    }
}
