#nullable enable
using System;
using System.IO;
using System.Text.Json;
using MediaTools.Core;

namespace MediaTools.Shared.Cache;

/// <summary>通用本地 JSON 缓存信封（带 schema 版本与保存时间）。</summary>
public sealed record LocalCacheEnvelope<T>(int SchemaVersion, DateTimeOffset SavedAt, T Payload);

/// <summary>
/// 可复用的本地 JSON 文件缓存（默认落 <c>%APPDATA%\MediaTools\cache\</c>，隔离测试自动映射 TestRoot）。
///
/// 约定：
/// 1) 只做尽力加速，不进配置导出包；
/// 2) 缺失、损坏、反序列化失败或 schemaVersion 不匹配一律静默返回 null，由调用方重扫覆盖；
/// 3) 写入使用临时文件原子替换，失败不破坏旧缓存、不抛给 UI 线程。
/// </summary>
public sealed class LocalJsonCache<T> where T : class
{
    private static readonly JsonSerializerOptions DefaultJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly object _gate = new();

    public string CachePath { get; }
    public int SchemaVersion { get; }

    public static string CacheDirectory => Path.Combine(AppPaths.AppFolder, "cache");

    public LocalJsonCache(string fileName, int schemaVersion, string? explicitPath = null)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            throw new ArgumentException("缓存文件名不能为空。", nameof(fileName));
        if (schemaVersion <= 0)
            throw new ArgumentOutOfRangeException(nameof(schemaVersion), "缓存 schema 版本必须为正整数。");
        SchemaVersion = schemaVersion;
        CachePath = string.IsNullOrWhiteSpace(explicitPath)
            ? Path.Combine(CacheDirectory, fileName)
            : Path.GetFullPath(explicitPath);
    }

    public LocalCacheEnvelope<T>? Load()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(CachePath)) return null;
                var info = new FileInfo(CachePath);
                // 防止意外超大损坏文件拖慢启动。
                if (info.Length <= 0 || info.Length > 64L * 1024 * 1024) return null;
                using var stream = new FileStream(CachePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var envelope = JsonSerializer.Deserialize<LocalCacheEnvelope<T>>(stream, DefaultJsonOptions);
                if (envelope is null || envelope.SchemaVersion != SchemaVersion || envelope.Payload is null)
                    return null;
                return envelope;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or ArgumentException)
            {
                return null;
            }
        }
    }

    public bool Save(T payload)
    {
        if (payload is null) return false;
        lock (_gate)
        {
            string? directory = Path.GetDirectoryName(CachePath);
            if (string.IsNullOrWhiteSpace(directory)) return false;
            string temp = CachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(directory);
                var envelope = new LocalCacheEnvelope<T>(SchemaVersion, DateTimeOffset.Now, payload);
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, envelope, DefaultJsonOptions);
                    stream.Flush(true);
                }
                File.Move(temp, CachePath, overwrite: true);
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or ArgumentException)
            {
                TryDelete(temp);
                return false;
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            TryDelete(CachePath);
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
