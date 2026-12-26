#nullable enable
using System;

namespace MediaTools.WinUI;

internal readonly record struct TopNavDockItemSpec(
    double CollapsedWidth,
    double LabelWidth,
    double LabelGap = 6d,
    double ExpandedExtraPadding = 4d)
{
    /// <summary>文字槽固定布局宽（含左侧间距与尾部防抗锯齿裁切余量，一次布局永不改写）。</summary>
    public double LabelSlotWidth => LabelWidth > 0d ? LabelGap + LabelWidth + 4d : 0d;

    public double ExpandedDelta => LabelWidth > 0d ? LabelGap + LabelWidth + ExpandedExtraPadding : 0d;

    public double ExpandedWidth => CollapsedWidth + ExpandedDelta;
}

internal sealed class TopNavDockTargetState
{
    public int ActiveIndex { get; init; } = -1;
    public int HoveredIndex { get; init; } = -1;
    public int ExpandedIndex { get; init; } = -1;
    public double CollapsedTotalWidth { get; init; }
    public double MaxInnerWidth { get; init; }
    public double MaxCapsuleWidth { get; init; }
    public double ActiveInnerWidth { get; init; }
    public double CapsuleClipLeft { get; init; }
    public double CapsuleClipWidth { get; init; }
    public required double[] ItemOffsets { get; init; }
    public required double[] ItemWidths { get; init; }
    public required double[] LabelOpacities { get; init; }
    public required double[] LabelTranslateXs { get; init; }
    public required double[] LabelClipRightInsets { get; init; }
    public double ActivePillX { get; init; }
    public double ActivePillWidth { get; init; }
    public double ActivePillOpacity { get; init; }
    public double HoverPillX { get; init; }
    public double HoverPillWidth { get; init; }
    public double HoverPillOpacity { get; init; }
}

/// <summary>
/// 顶部悬浮图标坞纯目标态几何计算器（无 WinUI 依赖，驱动纯 GPU Composition 零重排动画）：
/// - 选中页常驻展开「图标 + 名称」，其余收起为图标；
/// - 悬停其他图标时平滑预览展开该项，移开后恢复当前选中页展开态；
/// - 容器固定按最大展开宽度预留布局，动画全程只动 GPU Translation / Opacity / Clip，零布局重排、绝不裁切两侧。
/// </summary>
internal sealed class TopNavDockLayout
{
    public const double DefaultSpacing = 2d;
    public const double CapsuleHorizontalPadding = 8d;

    private readonly TopNavDockItemSpec[] _specs;
    private readonly double _spacing;

    public int ItemCount => _specs.Length;
    public double Spacing => _spacing;
    public double CollapsedTotalWidth { get; private set; }
    public double MaxExpandedDelta { get; private set; }
    public double MaxInnerWidth { get; private set; }
    public double MaxCapsuleWidth { get; private set; }

    public TopNavDockLayout(TopNavDockItemSpec[] specs, double spacing = DefaultSpacing)
    {
        if (specs is null || specs.Length == 0)
            throw new ArgumentException("至少需要一个导航项。", nameof(specs));
        _specs = (TopNavDockItemSpec[])specs.Clone();
        _spacing = Math.Max(0d, spacing);
        RecalculateMetrics();
    }

    public TopNavDockItemSpec GetSpec(int index) => _specs[index];

    public bool UpdateLabelWidth(int index, double labelWidth)
    {
        if ((uint)index >= (uint)_specs.Length) return false;
        double sanitized = double.IsFinite(labelWidth) && labelWidth > 0d ? Math.Ceiling(labelWidth) : 0d;
        TopNavDockItemSpec old = _specs[index];
        if (Math.Abs(old.LabelWidth - sanitized) < 0.5) return false;
        _specs[index] = old with { LabelWidth = sanitized };
        RecalculateMetrics();
        return true;
    }

    public TopNavDockTargetState ComputeTarget(int activeIndex, int hoveredIndex)
    {
        int active = (uint)activeIndex < (uint)_specs.Length ? activeIndex : -1;
        int hovered = (uint)hoveredIndex < (uint)_specs.Length ? hoveredIndex : -1;
        // 悬停预览优先；移开后恢复当前选中页常驻展开；处于设置页等非坞页且无悬停时全收起。
        int expanded = hovered >= 0 ? hovered : active;

        double activeDelta = expanded >= 0 ? _specs[expanded].ExpandedDelta : 0d;
        double activeInnerWidth = CollapsedTotalWidth + activeDelta;
        double innerLeft = Math.Max(0d, (MaxInnerWidth - activeInnerWidth) / 2d);

        int count = _specs.Length;
        var itemOffsets = new double[count];
        var itemWidths = new double[count];
        var labelOpacities = new double[count];
        var labelTranslateXs = new double[count];
        var labelClipRightInsets = new double[count];

        double x = innerLeft;
        for (int i = 0; i < count; i++)
        {
            TopNavDockItemSpec spec = _specs[i];
            bool isExpanded = i == expanded;
            double width = isExpanded ? spec.ExpandedWidth : spec.CollapsedWidth;

            itemOffsets[i] = x;
            itemWidths[i] = width;
            labelOpacities[i] = isExpanded ? 1d : 0d;
            labelTranslateXs[i] = isExpanded ? 0d : -6d;
            labelClipRightInsets[i] = isExpanded ? 0d : spec.LabelSlotWidth;

            x += width;
            if (i < count - 1) x += _spacing;
        }

        double activePillX = active >= 0 ? itemOffsets[active] : 0d;
        double activePillW = active >= 0 ? itemWidths[active] : 0d;
        double activePillOpacity = active >= 0 ? 1d : 0d;

        bool showHoverPill = hovered >= 0 && hovered != active;
        double hoverPillX = showHoverPill ? itemOffsets[hovered] : 0d;
        double hoverPillW = showHoverPill ? itemWidths[hovered] : 0d;
        double hoverPillOpacity = showHoverPill ? 1d : 0d;

        return new TopNavDockTargetState
        {
            ActiveIndex = active,
            HoveredIndex = hovered,
            ExpandedIndex = expanded,
            CollapsedTotalWidth = CollapsedTotalWidth,
            MaxInnerWidth = MaxInnerWidth,
            MaxCapsuleWidth = MaxCapsuleWidth,
            ActiveInnerWidth = activeInnerWidth,
            CapsuleClipLeft = innerLeft,
            CapsuleClipWidth = activeInnerWidth + CapsuleHorizontalPadding,
            ItemOffsets = itemOffsets,
            ItemWidths = itemWidths,
            LabelOpacities = labelOpacities,
            LabelTranslateXs = labelTranslateXs,
            LabelClipRightInsets = labelClipRightInsets,
            ActivePillX = activePillX,
            ActivePillWidth = activePillW,
            ActivePillOpacity = activePillOpacity,
            HoverPillX = hoverPillX,
            HoverPillWidth = hoverPillW,
            HoverPillOpacity = hoverPillOpacity
        };
    }

    private void RecalculateMetrics()
    {
        double collapsedSum = 0d;
        double maxDelta = 0d;
        for (int i = 0; i < _specs.Length; i++)
        {
            if (i > 0) collapsedSum += _spacing;
            collapsedSum += _specs[i].CollapsedWidth;
            if (_specs[i].ExpandedDelta > maxDelta)
                maxDelta = _specs[i].ExpandedDelta;
        }
        CollapsedTotalWidth = collapsedSum;
        MaxExpandedDelta = maxDelta;
        MaxInnerWidth = Math.Ceiling(collapsedSum + maxDelta);
        MaxCapsuleWidth = Math.Ceiling(MaxInnerWidth + CapsuleHorizontalPadding);
    }
}
