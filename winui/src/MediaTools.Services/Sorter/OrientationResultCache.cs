#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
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
    string Error,
    bool ThreeFramesAgree = false,
    bool RequiresRotationFix = false,
    int TargetRotation = 0);

public sealed record OrientationCacheData(List<OrientationCacheEntry> Entries);

/// <summary>
/// 方向识别结果本地持久化缓存的宿主接缝：路径归一化、命中失效判定、瞬态失败过滤、
/// 容量淘汰与脏状态由 Rust <c>orient.cache.*</c> 维护；磁盘 JSON 信封仍复用
/// <see cref="LocalJsonCache{T}"/>，保持既有 schema 与旧缓存兼容。
/// </summary>
public sealed class OrientationResultCache
{
    public const string FileName = "orientation-results-cache.json";
    public const int CurrentSchemaVersion = 2;
    public const string PolicyVersion = "accurate_v4";
    private const int MaxEntries = 20000;

    private sealed record OpenResponse(ulong Id);
    private sealed record LoadResponse(bool Ok);
    private sealed record HitResponse(bool Hit, OrientationCacheEntry? Entry);
    private sealed record PutResponse(bool Changed);
    private sealed record SnapshotResponse(bool Dirty, OrientationCacheEntry[]? Entries);
    private sealed record StampResponse(bool Ok, string FullPath, long Length, long MtimeTicks);
    private sealed record SimpleResponse(bool Ok);

    private readonly object _gate = new();
    private readonly LocalJsonCache<OrientationCacheData> _store;
    private readonly ulong _handle;
    private bool _loaded;
    private bool _disposed;

    public string CachePath => _store.CachePath;

    public OrientationResultCache(string? explicitPath = null)
    {
        _store = new LocalJsonCache<OrientationCacheData>(FileName, CurrentSchemaVersion, explicitPath);
        _handle = OrientNative.Call<OpenResponse>("orient.cache.open", new { }).Id;
    }

    ~OrientationResultCache()
    {
        try
        {
            if (_disposed) return;
            _disposed = true;
            OrientNative.Call<SimpleResponse>("orient.cache.destroy", new { id = _handle });
        }
        catch (Exception)
        {
            // 进程关闭时原生边界可能已卸载；内存索引随进程回收。
        }
    }

    public static bool TryGetModelStamp(string modelPath, out string fullPath, out long length, out long mtimeTicks)
    {
        fullPath = string.Empty;
        length = -1;
        mtimeTicks = 0;
        try
        {
            StampResponse stamp = OrientNative.Call<StampResponse>("orient.cache.model_stamp",
                new { modelPath = modelPath ?? string.Empty });
            fullPath = stamp.FullPath ?? string.Empty;
            length = stamp.Length;
            mtimeTicks = stamp.MtimeTicks;
            return stamp.Ok;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void EnsureLoadedLocked()
    {
        if (_loaded) return;
        LocalCacheEnvelope<OrientationCacheData>? envelope = _store.Load();
        OrientationCacheEntry[] entries = envelope?.Payload?.Entries is { Count: > 0 } loaded
            ? loaded.ToArray() : Array.Empty<OrientationCacheEntry>();
        OrientNative.Call<LoadResponse>("orient.cache.load", new { id = _handle, entries });
        _loaded = true;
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
        lock (_gate)
        {
            EnsureLoadedLocked();
            HitResponse response = OrientNative.Call<HitResponse>("orient.cache.try_get", new
            {
                id = _handle,
                sourcePath = sourcePath ?? string.Empty,
                sourceLength,
                sourceMtimeNs,
                modelPath = modelPath ?? string.Empty,
                modelLength,
                modelMtimeTicks,
                policyVersion = PolicyVersion
            });
            if (!response.Hit || response.Entry is null) return false;
            entry = response.Entry;
            return true;
        }
    }

    public void Put(OrientationCacheEntry entry)
    {
        if (entry is null || string.IsNullOrWhiteSpace(entry.SourcePath)) return;
        lock (_gate)
        {
            EnsureLoadedLocked();
            OrientNative.Call<PutResponse>("orient.cache.put", new { id = _handle, entry, maxEntries = MaxEntries });
        }
    }

    public bool Flush()
    {
        OrientationCacheEntry[] snapshot;
        lock (_gate)
        {
            if (!_loaded) return false;
            SnapshotResponse response = OrientNative.Call<SnapshotResponse>("orient.cache.snapshot", new { id = _handle });
            if (!response.Dirty || response.Entries is null) return false;
            snapshot = response.Entries;
        }
        bool saved = _store.Save(new OrientationCacheData(snapshot.ToList()));
        if (!saved)
        {
            lock (_gate)
            {
                if (!_disposed) OrientNative.Call<SimpleResponse>("orient.cache.mark_dirty", new { id = _handle });
            }
        }
        return saved;
    }

    public void Clear()
    {
        lock (_gate)
        {
            OrientNative.Call<SimpleResponse>("orient.cache.clear", new { id = _handle });
            _loaded = true;
            _store.Clear();
        }
    }
}
