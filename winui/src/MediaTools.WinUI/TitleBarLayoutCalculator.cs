#nullable enable
using System;
using System.Collections.Generic;

namespace MediaTools.WinUI;

internal readonly record struct TitleBarCenterNavLayout(
    bool ShowTopNav,
    int TargetColumn,
    int TargetColumnSpan);

internal readonly record struct TitleBarHorizontalSpan(int X, int Width)
{
    public int End => X + Width;
}

internal readonly record struct TitleBarRegionPlan(
    IReadOnlyList<TitleBarHorizontalSpan> DragSpans,
    IReadOnlyList<TitleBarHorizontalSpan> PassthroughSpans);

/// <summary>顶部悬浮导航栏布局与非客户区透传区域纯计算，避免按钮被右侧操作区遮挡或落入拖拽区失效。</summary>
internal static class TitleBarLayoutCalculator
{
    internal const double DefaultCenterNavWidth = 440;
    internal const double DefaultLeftGroupWidth = 144;
    internal const double DefaultRightActionsWidth = 264;
    internal const double SideClearance = 12;

    internal static TitleBarCenterNavLayout ComputeCenterNavLayout(
        double barWidth,
        double leftWidth,
        double navWidth,
        double rightWidth,
        bool sidebarOpen)
    {
        if (sidebarOpen || !double.IsFinite(barWidth) || barWidth <= 0)
            return new TitleBarCenterNavLayout(ShowTopNav: false, TargetColumn: 1, TargetColumnSpan: 1);

        double effectiveLeft = double.IsFinite(leftWidth) && leftWidth > 0 ? leftWidth : DefaultLeftGroupWidth;
        double effectiveNav = double.IsFinite(navWidth) && navWidth > 0 ? navWidth : DefaultCenterNavWidth;
        double effectiveRight = double.IsFinite(rightWidth) && rightWidth > 0 ? rightWidth : DefaultRightActionsWidth;

        // 只有左右胶囊与中间悬浮导航岛之间留足安全间距时才显示悬浮岛，绝不与右侧按钮重叠遮挡。
        bool fitsBetweenSides = barWidth >= effectiveLeft + effectiveNav + effectiveRight + SideClearance * 2;
        if (!fitsBetweenSides)
            return new TitleBarCenterNavLayout(ShowTopNav: false, TargetColumn: 1, TargetColumnSpan: 1);

        double centeredLeft = (barWidth - effectiveNav) / 2.0;
        double centeredRight = (barWidth + effectiveNav) / 2.0;
        bool canCenterFull = centeredLeft >= effectiveLeft + SideClearance
            && centeredRight <= barWidth - effectiveRight - SideClearance;

        return new TitleBarCenterNavLayout(
            ShowTopNav: true,
            TargetColumn: canCenterFull ? 0 : 1,
            TargetColumnSpan: canCenterFull ? 3 : 1);
    }

    internal static TitleBarRegionPlan ComputeRegions(
        int totalWidth,
        IEnumerable<TitleBarHorizontalSpan> interactiveSpans,
        bool modalOpen)
    {
        int right = Math.Max(0, totalWidth);
        if (right == 0)
            return new TitleBarRegionPlan(Array.Empty<TitleBarHorizontalSpan>(), Array.Empty<TitleBarHorizontalSpan>());

        if (modalOpen)
        {
            return new TitleBarRegionPlan(
                Array.Empty<TitleBarHorizontalSpan>(),
                new[] { new TitleBarHorizontalSpan(0, right) });
        }

        var normalized = new List<TitleBarHorizontalSpan>();
        if (interactiveSpans is not null)
        {
            foreach (TitleBarHorizontalSpan span in interactiveSpans)
            {
                if (span.Width <= 0) continue;
                int x = Math.Clamp(span.X, 0, right);
                int end = Math.Clamp(span.End, 0, right);
                if (end > x) normalized.Add(new TitleBarHorizontalSpan(x, end - x));
            }
        }

        normalized.Sort((a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Width.CompareTo(b.Width));

        // 合并重叠或相邻的交互区，避免透传区和拖拽区出现缝隙或互相覆盖。
        var mergedPassthrough = new List<TitleBarHorizontalSpan>(normalized.Count);
        foreach (TitleBarHorizontalSpan span in normalized)
        {
            if (mergedPassthrough.Count == 0)
            {
                mergedPassthrough.Add(span);
                continue;
            }
            TitleBarHorizontalSpan prev = mergedPassthrough[^1];
            if (span.X <= prev.End)
            {
                int newEnd = Math.Max(prev.End, span.End);
                mergedPassthrough[^1] = new TitleBarHorizontalSpan(prev.X, newEnd - prev.X);
            }
            else
            {
                mergedPassthrough.Add(span);
            }
        }

        var drag = new List<TitleBarHorizontalSpan>(mergedPassthrough.Count + 1);
        int cursor = 0;
        foreach (TitleBarHorizontalSpan input in mergedPassthrough)
        {
            if (input.X > cursor)
                drag.Add(new TitleBarHorizontalSpan(cursor, input.X - cursor));
            cursor = Math.Max(cursor, input.End);
        }
        if (right > cursor)
            drag.Add(new TitleBarHorizontalSpan(cursor, right - cursor));

        return new TitleBarRegionPlan(drag, mergedPassthrough);
    }
}
