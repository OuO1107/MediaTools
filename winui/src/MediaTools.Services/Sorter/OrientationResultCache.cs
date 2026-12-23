#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using MediaTools.Modules.Sorter;
using MediaTools.Shared.Cache;

namespace MediaTools.Services.Sorter;

/// <summary>单条视频准确模式方向识别持久化缓存条目（仅用于跳过未变动视频的重复计算）。</summary>
public sealed record OrientationCacheEntry(
    string SourcePath,
    long SourceLength,
    long SourceMtimeNanoseconds,
    string ModelPath,
    long ModelLength,
    long ModelMtimeTicks,
    string PolicyVersion,
    int? Width,
    int? Height,
    int Rotation,
    int? DisplayWidth,
    int? DisplayHeight,
    double DurationSeconds,
    bool? Sideways,
    int VisualRotation,
    double VisualScore,
    int FramesUsed,
    string Category,
    string OrientationSource,
    string Error);

public sealed record OrientationCacheData(List<OrientationCacheEntry> Entries);

/// <summary>
/// 方向识别结果本地持久化缓存（复用 <see cref="LocalJsonCache{T}"/>）。
/// 放在配置家 <c>%APPDATA%\MediaTools\cache\orientation-results-cache.json</c>，不进配置导出包。
/// 失效条件：视频大小 + 修改时间 + 模型路径/大小/修改时间 + 策略版本任一变化即重算。
/// </summary>
public sealed class OrientationResultCache
{
    public const string FileName = "orientation-results-cache.json";
    public const int CurrentSchemaVersion = 1;
    public const string PolicyVersion = "accurate_v3";
    private const int MaxEntries = 20000;

    private readonly object _gate = new();
    private readonly LocalJsonCache<OrientationCacheData> _store;
    private Dictionary<string, OrientationCacheEntry>? _map;
    private bool _dirty;

    public string CachePath => _store.CachePath;

    public OrientationResultCache(string? explicitPath = null)
    {
        _store = new LocalJsonCache<OrientationCacheData>(FileName, CurrentSchemaVersion, explicitPath);
    }

    public static bool TryGetModelStamp(string modelPath, out string fullPath, out long length, out long mtimeTicks)
    {
        fullPath = string.Empty;
        length = -1;
        mtimeTicks = 0;
        if (string.IsNullOrWhiteSpace(modelPath)) return false;
        try
        {
            fullPath = Path.GetFullPath(modelPath);
            var info = new FileInfo(fullPath);
            if (!info.Exists) return false;
            length = info.Length;
            mtimeTicks = info.LastWriteTimeUtc.Ticks;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private Dictionary<string, OrientationCacheEntry> EnsureLoaded()
    {
        if (_map is not null) return _map;
        var map = new Dictionary<string, OrientationCacheEntry>(StringComparer.OrdinalIgnoreCase);
        LocalCacheEnvelope<OrientationCacheData>? envelope = _store.Load();
        if (envelope?.Payload?.Entries is { Count: > 0 } entries)
        {
            foreach (OrientationCacheEntry entry in entries)
                if (!string.IsNullOrWhiteSpace(entry.SourcePath))
                    map[entry.SourcePath] = entry;
        }
        _map = map;
        return map;
    }

    public bool TryGet(
        string sourcePath,
        long sourceLength,
        long sourceMtimeNs,
        string modelPath,
        long modelLength,
        long modelMtimeTicks,
        out OrientationCacheEntry? entry)
    {
        entry = null;
        if (sourceLength < 0 || modelLength < 0) return false;
        lock (_gate)
        {
            var map = EnsureLoaded();
            if (!map.TryGetValue(sourcePath, out var candidate)) return false;
            if (candidate.SourceLength != sourceLength
                || candidate.SourceMtimeNanoseconds != sourceMtimeNs
                || !string.Equals(candidate.ModelPath, modelPath, StringComparison.OrdinalIgnoreCase)
                || candidate.ModelLength != modelLength
                || candidate.ModelMtimeTicks != modelMtimeTicks
                || !string.Equals(candidate.PolicyVersion, PolicyVersion, StringComparison.Ordinal))
                return false;
            entry = candidate;
            return true;
        }
    }

    public void Put(OrientationCacheEntry entry)
    {
        if (entry is null || string.IsNullOrWhiteSpace(entry.SourcePath)) return;
        // 不缓存“不可用”瞬态失败，确保模型或运行库补齐后立即可重算。
        if (string.Equals(entry.OrientationSource, "accurate_unavailable_review", StringComparison.Ordinal)) return;
        lock (_gate)
        {
            var map = EnsureLoaded();
            if (map.Count >= MaxEntries && !map.ContainsKey(entry.SourcePath))
                map.Clear();
            map[entry.SourcePath] = entry;
            _dirty = true;
        }
    }

    public bool Flush()
    {
        List<OrientationCacheEntry> snapshot;
        lock (_gate)
        {
            if (!_dirty || _map is null) return false;
            snapshot = new List<OrientationCacheEntry>(_map.Values);
            _dirty = false;
        }
        return _store.Save(new OrientationCacheData(snapshot));
    }

    public void Clear()
    {
        lock (_gate)
        {
            _map = new Dictionary<string, OrientationCacheEntry>(StringComparer.OrdinalIgnoreCase);
            _dirty = false;
            _store.Clear();
        }
    }
}
