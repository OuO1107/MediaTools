#nullable enable

using System;
using System.Collections.Generic;
using System.Numerics;

namespace MediaTools.WinUI.Win2D;

/// <summary>画布活动模式：区分静态空态、温和扫描态、实时飞入分类态、撤销态与结果展示态。</summary>
public enum SorterVisualActivity
{
    Idle = 0,
    Scanning = 1,
    Sorting = 2,
    Undoing = 3,
    Results = 4
}

/// <summary>单个在空中的整理素材几何块（支持单项 Weight=1 或大批量自动聚合 Weight>1）。</summary>
internal readonly record struct SorterFlyingToken(
    int Id,
    CategoryBlockKind Kind,
    int Weight,
    Vector2 Start,
    Vector2 Control,
    Vector2 Target,
    double LaunchMs,
    double DurationMs);

/// <summary>
/// 纯数学驱动的素材整理飞入与自动降级聚合引擎（无 WinUI/Win2D 依赖，可独立单测）。
/// 保证：1) 并发多素材同时启飞；2) 同屏活跃块严格封顶不拖慢整理；3) 大批量自动聚合并严格守恒计数。
/// </summary>
internal sealed class SorterFlightEngine
{
    public const int SlotCount = 5;
    public const int MaxActiveFlights = 24;
    public const int AggregationBurstThreshold = 10;
    public const int HighVolumeSettledThreshold = 240;
    public const int UltraBurstThreshold = 160;
    public const double DefaultDurationMs = 370;

    private readonly int[] _settled = new int[SlotCount];
    private readonly int[] _inFlight = new int[SlotCount];
    private readonly double[] _lastLandingMs = new double[SlotCount];
    private readonly List<SorterFlyingToken> _active = new(MaxActiveFlights);
    private int _nextId;
    private int _launchCursor;
    private bool _usedAggregation;

    public IReadOnlyList<SorterFlyingToken> ActiveFlights => _active;
    public bool HasActiveFlights => _active.Count > 0;
    public bool IsAggregating => _usedAggregation;

    public int SettledCount(int slot) => (uint)slot < SlotCount ? _settled[slot] : 0;
    public int InFlightCount(int slot) => (uint)slot < SlotCount ? _inFlight[slot] : 0;
    public int TotalCount(int slot) => SettledCount(slot) + InFlightCount(slot);

    public int TotalSettled
    {
        get
        {
            int sum = 0;
            for (int i = 0; i < SlotCount; i++) sum += _settled[i];
            return sum;
        }
    }

    public int TotalInFlight
    {
        get
        {
            int sum = 0;
            for (int i = 0; i < SlotCount; i++) sum += _inFlight[i];
            return sum;
        }
    }

    public int TotalAccounted => TotalSettled + TotalInFlight;

    public void Reset()
    {
        Array.Clear(_settled, 0, SlotCount);
        Array.Clear(_inFlight, 0, SlotCount);
        Array.Clear(_lastLandingMs, 0, SlotCount);
        _active.Clear();
        _nextId = 0;
        _launchCursor = 0;
        _usedAggregation = false;
    }

    /// <summary>返回该分类区最近一次着陆距今的柔和脉冲强度（0..1，150ms 线性衰减，非发光仅用于边框/数字微反馈）。</summary>
    public float LandingPulse(int slot, double nowMs)
    {
        if ((uint)slot >= SlotCount || _lastLandingMs[slot] <= 0) return 0f;
        double elapsed = nowMs - _lastLandingMs[slot];
        if (elapsed < 0 || elapsed >= 160) return 0f;
        return (float)(1.0 - elapsed / 160.0);
    }

    /// <summary>
    /// 将新完成的五桶增量转化为飞行任务或直接落位。
    /// pathFactory 接收 (类别, 并发槽序, 本批总起飞数) 返回 (起点, 贝塞尔控制点, 目标着陆点)。
    /// </summary>
    public void EnqueueDeltas(
        ReadOnlySpan<int> deltas,
        double nowMs,
        bool animationsEnabled,
        Func<CategoryBlockKind, int, int, (Vector2 Start, Vector2 Control, Vector2 Target)> pathFactory)
    {
        int len = Math.Min(deltas.Length, SlotCount);
        int totalDelta = 0;
        int nonEmptySlots = 0;
        for (int i = 0; i < len; i++)
        {
            if (deltas[i] > 0)
            {
                totalDelta += deltas[i];
                nonEmptySlots++;
            }
        }
        if (totalDelta <= 0) return;

        // 关闭系统动画时零飞行粒子，直接落位计数。
        if (!animationsEnabled)
        {
            for (int i = 0; i < len; i++)
                if (deltas[i] > 0)
                {
                    _settled[i] += deltas[i];
                    _lastLandingMs[i] = nowMs;
                }
            return;
        }

        int available = Math.Max(0, MaxActiveFlights - _active.Count);
        if (available == 0)
        {
            // 同屏活跃飞行已达硬上限：优先合并进同类别刚起飞(<95ms)的在途聚合块，否则直接落位，绝不丢数也不破帧率。
            _usedAggregation = true;
            for (int i = 0; i < len; i++)
            {
                int count = deltas[i];
                if (count <= 0) continue;
                int mergedIndex = FindRecentActiveIndex((CategoryBlockKind)i, nowMs);
                if (mergedIndex >= 0)
                {
                    SorterFlyingToken existing = _active[mergedIndex];
                    _active[mergedIndex] = existing with { Weight = existing.Weight + count };
                    _inFlight[i] += count;
                }
                else
                {
                    _settled[i] += count;
                    _lastLandingMs[i] = nowMs;
                }
            }
            return;
        }

        bool shouldAggregate = totalDelta > AggregationBurstThreshold
            || totalDelta > available
            || TotalAccounted >= HighVolumeSettledThreshold;

        if (!shouldAggregate)
        {
            // 第一档：逐个/并发独立起飞（并发时所有完成项带轻微错峰同时飞向对应分类区）。
            int ordinal = 0;
            for (int slot = 0; slot < len; slot++)
            {
                int count = deltas[slot];
                for (int k = 0; k < count; k++)
                {
                    LaunchToken((CategoryBlockKind)slot, weight: 1, ordinal, totalDelta, nowMs, pathFactory);
                    ordinal++;
                }
            }
            return;
        }

        // 第二/三档：大批量自动降级聚合。每个非空分类按预算拆分若干聚合包，保证总权重严格等于 totalDelta。
        _usedAggregation = true;
        int packetBudget = totalDelta >= UltraBurstThreshold
            ? Math.Min(nonEmptySlots, available)
            : Math.Min(available, Math.Max(nonEmptySlots, Math.Min(8, available)));

        Span<int> packetsPerSlot = stackalloc int[SlotCount];
        int assigned = 0;

        // 优先保证有增量的每个分类至少分到 1 个聚合包（预算不足时按增量降序分配）。
        if (packetBudget >= nonEmptySlots)
        {
            for (int i = 0; i < len; i++)
            {
                if (deltas[i] > 0) { packetsPerSlot[i] = 1; assigned++; }
            }
            int extra = packetBudget - assigned;
            while (extra > 0)
            {
                int bestSlot = -1;
                double bestRatio = 1.0;
                for (int i = 0; i < len; i++)
                {
                    if (deltas[i] <= packetsPerSlot[i]) continue;
                    double ratio = (double)deltas[i] / Math.Max(1, packetsPerSlot[i]);
                    if (ratio > bestRatio)
                    {
                        bestRatio = ratio;
                        bestSlot = i;
                    }
                }
                if (bestSlot < 0) break;
                packetsPerSlot[bestSlot]++;
                assigned++;
                extra--;
            }
        }
        else
        {
            // 极窄剩余槽位：按增量最大的分类分配剩余预算，其余直接落位，总计数依旧严格守恒。
            for (int step = 0; step < packetBudget; step++)
            {
                int bestSlot = -1;
                int bestDelta = 0;
                for (int i = 0; i < len; i++)
                {
                    if (packetsPerSlot[i] == 0 && deltas[i] > bestDelta)
                    {
                        bestDelta = deltas[i];
                        bestSlot = i;
                    }
                }
                if (bestSlot < 0) break;
                packetsPerSlot[bestSlot] = 1;
                assigned++;
            }
        }

        int launchIndex = 0;
        for (int slot = 0; slot < len; slot++)
        {
            int count = deltas[slot];
            if (count <= 0) continue;
            int packets = packetsPerSlot[slot];
            if (packets <= 0)
            {
                _settled[slot] += count;
                _lastLandingMs[slot] = nowMs;
                continue;
            }
            int baseWeight = count / packets;
            int remainder = count % packets;
            for (int p = 0; p < packets; p++)
            {
                int weight = baseWeight + (p < remainder ? 1 : 0);
                if (weight <= 0) continue;
                LaunchToken((CategoryBlockKind)slot, weight, launchIndex, Math.Max(1, assigned), nowMs, pathFactory);
                launchIndex++;
            }
        }
    }

    private void LaunchToken(
        CategoryBlockKind kind,
        int weight,
        int ordinal,
        int batchSize,
        double nowMs,
        Func<CategoryBlockKind, int, int, (Vector2 Start, Vector2 Control, Vector2 Target)> pathFactory)
    {
        int slot = (int)kind;
        int cursor = _launchCursor++;
        (Vector2 start, Vector2 control, Vector2 target) = pathFactory(kind, cursor, batchSize);
        // 并发同时到达时给 0–64ms 极微错峰，既看得出是一起飞来，又不会糊成一团。
        double stagger = batchSize <= 1 ? 0 : Math.Min(64, ordinal * 18.0);
        double duration = DefaultDurationMs + (cursor % 3) * 22.0;
        _active.Add(new SorterFlyingToken(
            ++_nextId, kind, weight, start, control, target, nowMs + stagger, duration));
        _inFlight[slot] += weight;
    }

    private int FindRecentActiveIndex(CategoryBlockKind kind, double nowMs)
    {
        for (int i = _active.Count - 1; i >= 0; i--)
        {
            if (_active[i].Kind == kind && nowMs - _active[i].LaunchMs <= 95)
                return i;
        }
        return -1;
    }

    /// <summary>推进飞行状态机，将到达终点的块并入对应分类区并更新着陆脉冲。</summary>
    public bool Advance(double nowMs)
    {
        for (int i = _active.Count - 1; i >= 0; i--)
        {
            SorterFlyingToken token = _active[i];
            if (nowMs >= token.LaunchMs + token.DurationMs)
            {
                int slot = (int)token.Kind;
                _settled[slot] += token.Weight;
                _inFlight[slot] = Math.Max(0, _inFlight[slot] - token.Weight);
                _lastLandingMs[slot] = nowMs;
                _active.RemoveAt(i);
            }
        }
        if (_active.Count == 0) return false;
        return true;
    }

    /// <summary>同步总计数下限（避免某些阶段直接给绝对计数而未走增量时落差）。</summary>
    public bool SyncFloorCounts(ReadOnlySpan<int> absoluteCounts, double nowMs)
    {
        bool changed = false;
        int len = Math.Min(absoluteCounts.Length, SlotCount);
        for (int i = 0; i < len; i++)
        {
            int target = Math.Max(0, absoluteCounts[i]);
            int accounted = _settled[i] + _inFlight[i];
            if (target > accounted)
            {
                _settled[i] += target - accounted;
                _lastLandingMs[i] = nowMs;
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>立即让所有在途块落位（用于用户切视图、筛选或强制收尾）。</summary>
    public void FlushAllToSettled(double nowMs)
    {
        for (int i = 0; i < _active.Count; i++)
        {
            int slot = (int)_active[i].Kind;
            _settled[slot] += _active[i].Weight;
            _lastLandingMs[slot] = nowMs;
        }
        Array.Clear(_inFlight, 0, SlotCount);
        _active.Clear();
    }

    /// <summary>计算飞行块当前时刻的屏幕坐标、缩放、透明度与微倾角。</summary>
    public static void Evaluate(
        in SorterFlyingToken token,
        double nowMs,
        out Vector2 position,
        out float scale,
        out float opacity,
        out float rotationRad)
    {
        double elapsed = nowMs - token.LaunchMs;
        if (elapsed <= 0)
        {
            position = token.Start;
            scale = 0.82f;
            opacity = 0f;
            rotationRad = 0f;
            return;
        }
        double u = Math.Clamp(elapsed / Math.Max(1.0, token.DurationMs), 0.0, 1.0);
        // 三次缓出曲线：出发利落，落位轻柔稳停。
        double inv = 1.0 - u;
        float t = (float)(1.0 - inv * inv * inv);
        float omt = 1f - t;

        position = (omt * omt) * token.Start
            + (2f * omt * t) * token.Control
            + (t * t) * token.Target;

        opacity = u < 0.16 ? (float)(u / 0.16) : 1f;
        scale = u < 0.80
            ? (float)(0.84 + 0.20 * (u / 0.80))
            : (float)(1.04 - 0.04 * ((u - 0.80) / 0.20));

        // 沿飞行方向极微倾角（最多 ±5.5°），落地前平稳归零。
        Vector2 tangent = 2f * omt * (token.Control - token.Start) + 2f * t * (token.Target - token.Control);
        float tiltEnvelope = (float)Math.Sin(u * Math.PI) * (float)(1.0 - u * 0.45);
        float rawTilt = tangent.LengthSquared() > 1f ? Math.Clamp(tangent.X / 480f, -0.095f, 0.095f) : 0f;
        rotationRad = rawTilt * tiltEnvelope;
    }
}
