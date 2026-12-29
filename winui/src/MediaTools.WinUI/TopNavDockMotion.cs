#nullable enable
using System;

namespace MediaTools.WinUI;

internal readonly record struct TopNavDockItemSpec(
    double CollapsedWidth,
    double LabelWidth,
    double LabelGap = 6d,
    double ExpandedExtraPadding = 4d)
{
    /// <summary>文字槽固定布局宽（含左侧间距与尾部 8px 余量，一次布局永不改写，绝不裁切末字）。</summary>
    public double LabelSlotWidth => LabelWidth > 0d ? LabelGap + LabelWidth + 8d : 0d;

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
    public double CapsuleLeft { get; init; }
    public double CapsuleWidth { get; init; }
    public double CapsuleScaleX { get; init; } = 1d;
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

    internal static TopNavDockTargetState Interpolate(TopNavDockTargetState from, TopNavDockTargetState to, double weight)
    {
        double Blend(double a, double b) => a + (b - a) * weight;
        double[] BlendItems(double[] a, double[] b)
        {
            var values = new double[a.Length];
            for (int i = 0; i < values.Length; i++) values[i] = Blend(a[i], b[i]);
            return values;
        }
        return new TopNavDockTargetState
        {
            ActiveIndex = to.ActiveIndex,
            HoveredIndex = to.HoveredIndex,
            ExpandedIndex = to.ExpandedIndex,
            CapsuleLeft = Blend(from.CapsuleLeft, to.CapsuleLeft),
            CapsuleWidth = Blend(from.CapsuleWidth, to.CapsuleWidth),
            CapsuleScaleX = Blend(from.CapsuleScaleX, to.CapsuleScaleX),
            ItemOffsets = BlendItems(from.ItemOffsets, to.ItemOffsets),
            ItemWidths = BlendItems(from.ItemWidths, to.ItemWidths),
            LabelOpacities = BlendItems(from.LabelOpacities, to.LabelOpacities),
            LabelTranslateXs = BlendItems(from.LabelTranslateXs, to.LabelTranslateXs),
            LabelClipRightInsets = BlendItems(from.LabelClipRightInsets, to.LabelClipRightInsets),
            ActivePillX = from.ActivePillOpacity <= 0 ? to.ActivePillX : to.ActivePillOpacity <= 0 ? from.ActivePillX : Blend(from.ActivePillX, to.ActivePillX),
            ActivePillWidth = from.ActivePillOpacity <= 0 ? to.ActivePillWidth : to.ActivePillOpacity <= 0 ? from.ActivePillWidth : Blend(from.ActivePillWidth, to.ActivePillWidth),
            ActivePillOpacity = Blend(from.ActivePillOpacity, to.ActivePillOpacity),
            HoverPillX = from.HoverPillOpacity <= 0 ? to.HoverPillX : to.HoverPillOpacity <= 0 ? from.HoverPillX : Blend(from.HoverPillX, to.HoverPillX),
            HoverPillWidth = from.HoverPillOpacity <= 0 ? to.HoverPillWidth : to.HoverPillOpacity <= 0 ? from.HoverPillWidth : Blend(from.HoverPillWidth, to.HoverPillWidth),
            HoverPillOpacity = Blend(from.HoverPillOpacity, to.HoverPillOpacity),
        };
    }

}

/// <summary>
/// 顶部悬浮图标坞纯目标态几何与命中计算器（无 WinUI 依赖，驱动纯 GPU Composition 零重排动画）：
/// - 选中页常驻展开「图标 + 名称」，其余收起为图标；
/// - 悬停其他图标时立刻跟手预览展开，移开恢复选中态；
/// - 背景毛玻璃胶囊与前景图标层分离：背景用纯 GPU Scale.X 伸缩、前景层无任何父级 Clip，彻底根除展开两端裁切。
/// </summary>
internal sealed class TopNavDockLayout
{
    public const double DefaultSpacing = 2d;
    public const double CapsuleHorizontalPadding = 8d;
    /// <summary>宿主层两侧安全余量，避免 ShapeVisual 1px 描边在非整数 DPI 或弹簧微超调时被边界削平。</summary>
    public const double HostSafetyMargin = 8d;

    private readonly TopNavDockItemSpec[] _specs;
    private readonly double _spacing;

    public int ItemCount => _specs.Length;
    public double Spacing => _spacing;
    public double CollapsedTotalWidth { get; private set; }
    public double MaxExpandedDelta { get; private set; }
    public double MaxInnerWidth { get; private set; }
    public double MaxCapsuleWidth { get; private set; }
    public double HostWidth => MaxCapsuleWidth + HostSafetyMargin * 2d;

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
            labelTranslateXs[i] = isExpanded ? 0d : -5d;
            labelClipRightInsets[i] = isExpanded ? 0d : spec.LabelSlotWidth;

            x += width;
            if (i < count - 1) x += _spacing;
        }

        double capsuleWidth = activeInnerWidth + CapsuleHorizontalPadding;
        double capsuleScaleX = MaxCapsuleWidth > 0d ? Math.Clamp(capsuleWidth / MaxCapsuleWidth, 0.2d, 1d) : 1d;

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
            CapsuleLeft = innerLeft,
            CapsuleWidth = capsuleWidth,
            CapsuleScaleX = capsuleScaleX,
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

    /// <summary>
    /// 合成器弹簧把姿态立刻写成终点布局，画面上的图标还停在上一帧。
    /// 弹簧未结束时命中同时承认切换前布局：指针仍在当前悬停项的旧范围内时保持该项，
    /// 避免刚移上去就被终点坐标判到右侧邻居，造成阴影错位或被清掉。
    /// </summary>
    public int HitTestStable(TopNavDockTargetState? from, TopNavDockTargetState dest, int hoveredIndex, double canvasX)
    {
        int destHit = HitTestCanvasX(dest, canvasX);
        if ((uint)hoveredIndex < (uint)dest.ItemOffsets.Length)
        {
            if (destHit == hoveredIndex) return hoveredIndex;
            if (from is not null && HitTestCanvasX(from, canvasX) == hoveredIndex) return hoveredIndex;
        }
        return destHit;
    }

    /// <summary>
    /// 基于静止宿主坐标系将指针 X 直接映射为当前目标导航项下标：
    /// - 不依赖 XAML 延迟更新的按钮命中盒，消除鼠标快速划过时的错位与 2px 缝隙抖动；
    /// - 指针位于当前已展开项范围内时保持稳定防乒乓，滑出可见胶囊范围时立即返回 -1。
    /// </summary>
    public int HitTestCanvasX(TopNavDockTargetState state, double canvasX)
    {
        if (state is null || !double.IsFinite(canvasX)) return -1;
        int count = state.ItemOffsets.Length;
        if (count == 0) return -1;

        double firstLeft = state.ItemOffsets[0] - 4d;
        double lastRight = state.ItemOffsets[count - 1] + state.ItemWidths[count - 1] + 4d;
        if (canvasX < firstLeft || canvasX > lastRight) return -1;

        double halfGap = _spacing * 0.5d;
        for (int i = 0; i < count; i++)
        {
            double left = i == 0 ? firstLeft : state.ItemOffsets[i] - halfGap;
            double right = i == count - 1 ? lastRight : state.ItemOffsets[i] + state.ItemWidths[i] + halfGap;
            if (canvasX >= left && canvasX <= right)
                return i;
        }
        return -1;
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
