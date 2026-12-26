#nullable enable
using System;

namespace MediaTools.WinUI.Pages;

public readonly record struct UniformHistoryGridMetrics(
    int Columns,
    double SlotWidth,
    double CardHeight,
    double TotalWidth,
    double TotalHeight);

/// <summary>解析历史与格式转换历史共用的等宽等高网格布局纯计算器（无 WinUI 依赖，便于自测）。</summary>
public static class UniformHistoryGridLayout
{
    public const double DefaultCardHeight = 118d;
    public const double DefaultSpacing = 10d;
    public const double ThreeColumnBreakpoint = 1040d;
    public const double TwoColumnBreakpoint = 620d;

    public static int ComputeColumns(double availableWidth)
    {
        if (double.IsNaN(availableWidth) || availableWidth <= 0d) return 1;
        if (!double.IsFinite(availableWidth)) return 3;
        if (availableWidth >= ThreeColumnBreakpoint) return 3;
        if (availableWidth >= TwoColumnBreakpoint) return 2;
        return 1;
    }

    public static UniformHistoryGridMetrics Compute(
        int itemCount,
        double availableWidth,
        double cardHeight = DefaultCardHeight,
        double spacing = DefaultSpacing)
    {
        double safeHeight = double.IsFinite(cardHeight) && cardHeight > 0d ? cardHeight : DefaultCardHeight;
        double safeSpacing = double.IsFinite(spacing) && spacing >= 0d ? spacing : DefaultSpacing;
        if (itemCount <= 0)
            return new UniformHistoryGridMetrics(ComputeColumns(availableWidth), 0d, safeHeight, 0d, 0d);

        int columns = ComputeColumns(availableWidth);
        double effectiveWidth = double.IsFinite(availableWidth) && availableWidth > 0d
            ? availableWidth
            : columns * 340d + (columns - 1) * safeSpacing;

        double rawSlot = (effectiveWidth - safeSpacing * (columns - 1)) / columns;
        double slotWidth = Math.Max(1d, Math.Floor(rawSlot));
        int rows = (itemCount + columns - 1) / columns;
        double totalHeight = rows * safeHeight + Math.Max(0, rows - 1) * safeSpacing;
        double totalWidth = columns * slotWidth + Math.Max(0, columns - 1) * safeSpacing;

        return new UniformHistoryGridMetrics(columns, slotWidth, safeHeight, totalWidth, totalHeight);
    }
}
