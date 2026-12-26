#nullable enable
using System;

namespace MediaTools.WinUI;

internal readonly record struct TopNavDockItemSpec(
    double CollapsedWidth,
    double LabelWidth,
    double LabelGap = 6d,
    double ExpandedExtraPadding = 4d)
{
    public double ExpandedDelta => LabelWidth > 0d ? LabelGap + LabelWidth + ExpandedExtraPadding : 0d;
    public double ExpandedWidth => CollapsedWidth + ExpandedDelta;
}

internal sealed class TopNavDockFrame
{
    public double[] ItemWidths { get; }
    public double[] ItemOffsets { get; }
    public double[] LabelSlotWidths { get; }
    public double[] LabelOpacities { get; }
    public double[] LabelTranslateXs { get; }
    public double[] ExpandFactors { get; }
    public double TotalWidth { get; set; }
    public double ActivePillX { get; set; }
    public double ActivePillWidth { get; set; }
    public double ActivePillOpacity { get; set; }
    public bool IsSettled { get; set; }

    public TopNavDockFrame(int count)
    {
        ItemWidths = new double[count];
        ItemOffsets = new double[count];
        LabelSlotWidths = new double[count];
        LabelOpacities = new double[count];
        LabelTranslateXs = new double[count];
        ExpandFactors = new double[count];
    }
}

/// <summary>
/// 顶部悬浮图标坞纯物理弹簧动画计算器（无 WinUI 依赖，便于自测）：
/// - 常态仅展示图标；悬停某一项时该项平滑展开为「图标 + 名称」，相邻图标平滑让位；
/// - 点击切换页面时，选中胶囊平滑滑移并自动贴合目标项宽度（含悬停展开态）。
/// </summary>
internal sealed class TopNavDockAnimator
{
    private const double ItemOmega = 19.5;
    private const double ItemZeta = 0.88;
    private const double PillOmega = 21.5;
    private const double PillZeta = 0.80;
    private const double OpacityOmega = 24.0;
    private const double OpacityZeta = 0.92;
    private const double PositionEpsilon = 0.0012;
    private const double VelocityEpsilon = 0.004;
    private const double PixelEpsilon = 0.08;
    private const double MaxStepSeconds = 0.008;

    private readonly TopNavDockItemSpec[] _specs;
    private readonly double[] _expandPos;
    private readonly double[] _expandVel;
    private readonly double _spacing;
    private readonly TopNavDockFrame _frame;

    private int _hoveredIndex = -1;
    private int _activeIndex = -1;
    private bool _pillInitialized;
    private bool _pillSwitching;
    private double _pillX;
    private double _pillVelX;
    private double _pillW;
    private double _pillVelW;
    private double _pillOpacity;
    private double _pillOpacityVel;
    private double _maxDockWidth = double.PositiveInfinity;

    public int ItemCount => _specs.Length;
    public int HoveredIndex => _hoveredIndex;
    public int ActiveIndex => _activeIndex;
    public double Spacing => _spacing;
    public TopNavDockFrame CurrentFrame => _frame;

    public double CollapsedTotalWidth { get; private set; }

    public TopNavDockAnimator(TopNavDockItemSpec[] specs, double spacing = 2d)
    {
        if (specs is null || specs.Length == 0)
            throw new ArgumentException("至少需要一个导航项。", nameof(specs));
        _specs = (TopNavDockItemSpec[])specs.Clone();
        _spacing = Math.Max(0d, spacing);
        _expandPos = new double[_specs.Length];
        _expandVel = new double[_specs.Length];
        _frame = new TopNavDockFrame(_specs.Length);
        RecalculateCollapsedTotalWidth();
        ComputeLayoutIntoFrame();
        _frame.IsSettled = true;
    }

    public void UpdateLabelWidth(int index, double labelWidth)
    {
        if ((uint)index >= (uint)_specs.Length) return;
        double sanitized = double.IsFinite(labelWidth) && labelWidth > 0d ? Math.Ceiling(labelWidth) : 0d;
        TopNavDockItemSpec old = _specs[index];
        if (Math.Abs(old.LabelWidth - sanitized) < 0.5) return;
        _specs[index] = old with { LabelWidth = sanitized };
        ComputeLayoutIntoFrame();
    }

    public void SetMaxDockWidth(double maxDockWidth)
    {
        _maxDockWidth = double.IsFinite(maxDockWidth) && maxDockWidth > 0d
            ? maxDockWidth
            : double.PositiveInfinity;
        ComputeLayoutIntoFrame();
    }

    public bool SetHoveredIndex(int index, bool motionEnabled = true)
    {
        int normalized = (uint)index < (uint)_specs.Length ? index : -1;
        if (_hoveredIndex == normalized && motionEnabled) return false;
        _hoveredIndex = normalized;
        if (!motionEnabled)
        {
            for (int i = 0; i < _specs.Length; i++)
            {
                _expandPos[i] = i == _hoveredIndex ? 1d : 0d;
                _expandVel[i] = 0d;
            }
            ComputeLayoutIntoFrame();
            SnapActivePillToTarget();
            _frame.IsSettled = true;
            return true;
        }
        _frame.IsSettled = false;
        return true;
    }

    public bool SetActiveIndex(int index, bool animate, bool motionEnabled = true)
    {
        int normalized = (uint)index < (uint)_specs.Length ? index : -1;
        bool changed = _activeIndex != normalized;
        bool wasVisible = _activeIndex >= 0;
        bool shouldAnimateSwitch = motionEnabled && animate && _pillInitialized
            && normalized >= 0 && changed && (wasVisible || _pillOpacity >= 0.05);

        _activeIndex = normalized;
        _pillSwitching = shouldAnimateSwitch;
        ComputeLayoutIntoFrame();

        if (!motionEnabled || !animate || !_pillInitialized)
        {
            SnapActivePillToTarget();
            _pillInitialized = true;
            _pillSwitching = false;
            _frame.IsSettled = AreItemSpringsSettled();
            return changed;
        }

        if (normalized >= 0 && !shouldAnimateSwitch && !wasVisible && _pillOpacity < 0.05)
        {
            // 从设置页等非坞页面进入时，直接落位到目标项再淡入，避免从 X=0 横飞。
            _pillX = _frame.ItemOffsets[normalized];
            _pillW = _frame.ItemWidths[normalized];
            _pillVelX = 0d;
            _pillVelW = 0d;
            _frame.ActivePillX = _pillX;
            _frame.ActivePillWidth = _pillW;
        }

        _frame.IsSettled = false;
        return changed;
    }

    /// <summary>返回包含当前悬停目标所需的目标总宽（用于提前预留标题栏透传区，避免动画期间边缘误触拖拽区）。</summary>
    public double ComputeTargetTotalWidth()
    {
        double extra = _hoveredIndex >= 0 ? _specs[_hoveredIndex].ExpandedDelta : 0d;
        double total = CollapsedTotalWidth + extra;
        if (double.IsFinite(_maxDockWidth))
            total = Math.Min(total, Math.Max(CollapsedTotalWidth, _maxDockWidth));
        return total;
    }

    public TopNavDockFrame Step(double deltaSeconds, bool motionEnabled = true)
    {
        if (!motionEnabled)
        {
            for (int i = 0; i < _specs.Length; i++)
            {
                _expandPos[i] = i == _hoveredIndex ? 1d : 0d;
                _expandVel[i] = 0d;
            }
            ComputeLayoutIntoFrame();
            SnapActivePillToTarget();
            _pillInitialized = true;
            _pillSwitching = false;
            _frame.IsSettled = true;
            return _frame;
        }

        double clampedDt = double.IsFinite(deltaSeconds) ? Math.Clamp(deltaSeconds, 0.001, 0.033) : 0.016;
        int subSteps = Math.Max(1, (int)Math.Ceiling(clampedDt / MaxStepSeconds));
        double h = clampedDt / subSteps;

        for (int s = 0; s < subSteps; s++)
        {
            for (int i = 0; i < _specs.Length; i++)
            {
                double target = i == _hoveredIndex ? 1d : 0d;
                StepSpring(ref _expandPos[i], ref _expandVel[i], target, ItemOmega, ItemZeta, h);
                if (_expandPos[i] < 0d)
                {
                    _expandPos[i] = 0d;
                    if (_expandVel[i] < 0d) _expandVel[i] = 0d;
                }
                else if (_expandPos[i] > 1.04d)
                {
                    _expandPos[i] = 1.04d;
                }
            }
        }

        bool itemsSettled = true;
        for (int i = 0; i < _specs.Length; i++)
        {
            double target = i == _hoveredIndex ? 1d : 0d;
            if (Math.Abs(_expandPos[i] - target) <= PositionEpsilon && Math.Abs(_expandVel[i]) <= VelocityEpsilon)
            {
                _expandPos[i] = target;
                _expandVel[i] = 0d;
            }
            else
            {
                itemsSettled = false;
            }
        }

        ComputeLayoutIntoFrame();

        double targetOpacity = _activeIndex >= 0 ? 1d : 0d;
        bool pillSettled = true;

        for (int s = 0; s < subSteps; s++)
        {
            StepSpring(ref _pillOpacity, ref _pillOpacityVel, targetOpacity, OpacityOmega, OpacityZeta, h);
            _pillOpacity = Math.Clamp(_pillOpacity, 0d, 1d);

            if (_activeIndex >= 0)
            {
                double targetX = _frame.ItemOffsets[_activeIndex];
                double targetW = _frame.ItemWidths[_activeIndex];
                if (_pillSwitching)
                {
                    StepSpring(ref _pillX, ref _pillVelX, targetX, PillOmega, PillZeta, h);
                    StepSpring(ref _pillW, ref _pillVelW, targetW, PillOmega, PillZeta, h);
                }
                else
                {
                    _pillX = targetX;
                    _pillW = targetW;
                    _pillVelX = 0d;
                    _pillVelW = 0d;
                }
            }
        }

        if (Math.Abs(_pillOpacity - targetOpacity) <= PositionEpsilon && Math.Abs(_pillOpacityVel) <= VelocityEpsilon)
        {
            _pillOpacity = targetOpacity;
            _pillOpacityVel = 0d;
        }
        else
        {
            pillSettled = false;
        }

        if (_activeIndex >= 0 && _pillSwitching)
        {
            double targetX = _frame.ItemOffsets[_activeIndex];
            double targetW = _frame.ItemWidths[_activeIndex];
            if (Math.Abs(_pillX - targetX) <= PixelEpsilon && Math.Abs(_pillVelX) <= 0.5
                && Math.Abs(_pillW - targetW) <= PixelEpsilon && Math.Abs(_pillVelW) <= 0.5)
            {
                _pillX = targetX;
                _pillW = targetW;
                _pillVelX = 0d;
                _pillVelW = 0d;
                _pillSwitching = false;
            }
            else
            {
                pillSettled = false;
            }
        }

        _pillInitialized = true;
        _frame.ActivePillX = _pillX;
        _frame.ActivePillWidth = Math.Max(0d, _pillW);
        _frame.ActivePillOpacity = _pillOpacity;
        _frame.IsSettled = itemsSettled && pillSettled;
        return _frame;
    }

    private void RecalculateCollapsedTotalWidth()
    {
        double sum = 0d;
        for (int i = 0; i < _specs.Length; i++)
        {
            if (i > 0) sum += _spacing;
            sum += _specs[i].CollapsedWidth;
        }
        CollapsedTotalWidth = sum;
    }

    private void ComputeLayoutIntoFrame()
    {
        double rawExtraSum = 0d;
        for (int i = 0; i < _specs.Length; i++)
        {
            double p = Math.Clamp(_expandPos[i], 0d, 1d);
            rawExtraSum += _specs[i].ExpandedDelta * p;
        }

        double budgetScale = 1d;
        if (double.IsFinite(_maxDockWidth) && rawExtraSum > 0.01d)
        {
            double allowedExtra = Math.Max(0d, _maxDockWidth - CollapsedTotalWidth);
            if (rawExtraSum > allowedExtra)
                budgetScale = allowedExtra / rawExtraSum;
        }

        double x = 0d;
        for (int i = 0; i < _specs.Length; i++)
        {
            double p = Math.Clamp(_expandPos[i], 0d, 1d);
            double effectiveP = p * budgetScale;
            TopNavDockItemSpec spec = _specs[i];
            double extra = spec.ExpandedDelta * effectiveP;
            double itemW = spec.CollapsedWidth + extra;
            double labelSlot = (spec.LabelGap + spec.LabelWidth) * effectiveP;

            _frame.ExpandFactors[i] = effectiveP;
            _frame.ItemOffsets[i] = x;
            _frame.ItemWidths[i] = itemW;
            _frame.LabelSlotWidths[i] = Math.Max(0d, labelSlot);
            _frame.LabelOpacities[i] = SmoothStep(0.14, 0.84, effectiveP);
            _frame.LabelTranslateXs[i] = (1d - effectiveP) * -6d;

            x += itemW;
            if (i < _specs.Length - 1) x += _spacing;
        }

        _frame.TotalWidth = x;
        if (_activeIndex >= 0 && !_pillSwitching)
        {
            _pillX = _frame.ItemOffsets[_activeIndex];
            _pillW = _frame.ItemWidths[_activeIndex];
            _frame.ActivePillX = _pillX;
            _frame.ActivePillWidth = _pillW;
        }
        _frame.ActivePillOpacity = _pillOpacity;
    }

    private void SnapActivePillToTarget()
    {
        if (_activeIndex >= 0)
        {
            _pillX = _frame.ItemOffsets[_activeIndex];
            _pillW = _frame.ItemWidths[_activeIndex];
            _pillOpacity = 1d;
        }
        else
        {
            _pillOpacity = 0d;
        }
        _pillVelX = 0d;
        _pillVelW = 0d;
        _pillOpacityVel = 0d;
        _frame.ActivePillX = _pillX;
        _frame.ActivePillWidth = _pillW;
        _frame.ActivePillOpacity = _pillOpacity;
    }

    private bool AreItemSpringsSettled()
    {
        for (int i = 0; i < _specs.Length; i++)
        {
            double target = i == _hoveredIndex ? 1d : 0d;
            if (Math.Abs(_expandPos[i] - target) > PositionEpsilon || Math.Abs(_expandVel[i]) > VelocityEpsilon)
                return false;
        }
        return true;
    }

    private static void StepSpring(ref double pos, ref double vel, double target, double omega, double zeta, double dt)
    {
        double acc = omega * omega * (target - pos) - 2d * zeta * omega * vel;
        vel += acc * dt;
        pos += vel * dt;
    }

    private static double SmoothStep(double edge0, double edge1, double x)
    {
        double t = Math.Clamp((x - edge0) / (edge1 - edge0), 0d, 1d);
        return t * t * (3d - 2d * t);
    }
}
