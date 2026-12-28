#nullable enable

using System;
using System.Collections.Generic;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using global::Windows.Foundation;
using global::Windows.UI;

namespace MediaTools.WinUI.Controls;

[ContentProperty(Name = nameof(Choices))]
public sealed class StudioSelectionGroup : UserControl
{
    private readonly Grid _root = new();
    private readonly Border _layer = new() { IsHitTestVisible = false };
    private readonly List<ToggleButton> _choices = new();
    private readonly HashSet<ToggleButton> _observed = new();
    private ShapeVisual? _visual;
    private CompositionRoundedRectangleGeometry? _pill;
    private CompositionSpriteShape? _shape;
    private ToggleButton? _selected;
    private Rect _bounds;
    private bool _queued;
    private bool _animate;

    public StudioSelectionGroup()
    {
        IsTabStop = false;
        _root.Children.Add(_layer);
        Content = _root;
        Loaded += (_, _) => Update();
        Unloaded += (_, _) =>
        {
            foreach (var item in _observed) Observe(item, false);
            _observed.Clear();
            _selected = null;
        };
        LayoutUpdated += (_, _) =>
        {
            if (!IsLoaded) return;
            long started = UiPerfCounters.Start();
            Update();
            UiPerfCounters.Stop("selectionGroup", started);
        };
        ActualThemeChanged += (_, _) =>
        {
            ApplyBrushes();
            foreach (var item in _choices) ApplyForeground(item, false);
        };
    }

    public UIElement? Choices
    {
        get => _root.Children.Count > 1 ? _root.Children[1] : null;
        set
        {
            if (_root.Children.Count > 1) _root.Children.RemoveAt(1);
            if (value is not null) _root.Children.Add(value);
        }
    }

    public string FillResource { get; set; } = "StudioSegmentActiveSurfaceBrush";
    public string StrokeResource { get; set; } = "StudioSegmentActiveBorderBrush";
    public string SelectedForegroundResource { get; set; } = "StudioTextPrimaryBrush";
    public bool OutlineOnly { get; set; }
    public double PillHeight { get; set; } = double.NaN;

    // 直接由选项组成的容器在子项未变时复用上次结果；嵌套结构仍逐次遍历。
    private bool SameChoices(UIElement choices)
    {
        if (choices is RadioButtons group)
        {
            var items = group.Items;
            if (items.Count != _choices.Count) return false;
            for (int i = 0; i < _choices.Count; i++)
                if (!ReferenceEquals(items[i], _choices[i])) return false;
            return true;
        }
        if (choices is not Panel panel) return false;
        var children = panel.Children;
        if (children.Count != _choices.Count) return false;
        for (int i = 0; i < _choices.Count; i++)
            if (!ReferenceEquals(children[i], _choices[i])) return false;
        return true;
    }

    private void Collect(DependencyObject root)
    {
        if (root is RadioButtons group)
        {
            foreach (object? item in group.Items)
                if (item is ToggleButton radio) _choices.Add(radio);
            return;
        }
        if (root is ToggleButton choice)
        {
            _choices.Add(choice);
            return;
        }
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++) Collect(VisualTreeHelper.GetChild(root, i));
    }

    private void Observe(ToggleButton item, bool attach)
    {
        if (attach)
        {
            item.Checked += OnChoiceChanged;
            item.Unchecked += OnChoiceChanged;
            item.Indeterminate += OnChoiceChanged;
        }
        else
        {
            item.Checked -= OnChoiceChanged;
            item.Unchecked -= OnChoiceChanged;
            item.Indeterminate -= OnChoiceChanged;
        }
    }

    private void OnChoiceChanged(object sender, RoutedEventArgs args)
    {
        _animate = true;
        if (_queued) return;
        _queued = DispatcherQueue.TryEnqueue(() => { _queued = false; Update(); });
    }

    private void Update()
    {
        if (!IsLoaded || Choices is not { } choices) return;
        if (_observed.Count == 0 || !SameChoices(choices))
        {
            _choices.Clear();
            Collect(choices);
            _observed.RemoveWhere(item =>
            {
                if (_choices.Contains(item)) return false;
                Observe(item, false);
                return true;
            });
        }
        ToggleButton? selected = null;
        foreach (var item in _choices)
        {
            if (_observed.Add(item))
            {
                Observe(item, true);
                ApplyForeground(item, false);
            }
            if (item.IsChecked == true && item.IsLoaded && item.Visibility == Visibility.Visible
                && item.ActualWidth > 0 && item.ActualHeight > 0) selected = item;
        }

        bool changed = !ReferenceEquals(_selected, selected);
        bool animate = _animate && changed && _selected is not null && StudioMotion.Enabled;
        _animate = false;
        if (changed)
        {
            if (_selected is { } old && _observed.Contains(old)) ApplyForeground(old, animate);
            if (selected is not null) ApplyForeground(selected, animate);
        }
        _selected = selected;
        if (selected is null)
        {
            if (_visual is not null) _visual.Opacity = 0;
            return;
        }

        var point = selected.TransformToVisual(_root).TransformPoint(new Point());
        double height = double.IsNaN(PillHeight) ? selected.ActualHeight : PillHeight;
        double inset = OutlineOnly ? 2 : 0;
        var bounds = new Rect(point.X + inset, point.Y, Math.Max(1, selected.ActualWidth - 2 * inset), height);
        if (!changed && _visual is not null && bounds.Equals(_bounds) && _visual.Opacity == 1) return;
        EnsurePill();
        _bounds = bounds;
        _visual!.Size = new((float)_root.ActualWidth, (float)_root.ActualHeight);
        _visual.Opacity = 1;
        var offset = new Vector2((float)bounds.X + .5f, (float)bounds.Y + .5f);
        var size = new Vector2(MathF.Max(1, (float)bounds.Width - 1), MathF.Max(1, (float)bounds.Height - 1));
        if (animate)
        {
            StudioInteractionMotion.Selection.Move(_pill!, "Offset", offset);
            StudioInteractionMotion.Selection.Move(_pill!, "Size", size);
        }
        else
        {
            _pill!.StopAnimation("Offset");
            _pill.StopAnimation("Size");
            _pill.Offset = offset;
            _pill.Size = size;
        }
    }

    private void EnsurePill()
    {
        if (_visual is not null) return;
        var compositor = ElementCompositionPreview.GetElementVisual(_layer).Compositor;
        _visual = compositor.CreateShapeVisual();
        _pill = compositor.CreateRoundedRectangleGeometry();
        _pill.CornerRadius = new(OutlineOnly ? 8 : 6);
        _shape = compositor.CreateSpriteShape(_pill);
        _shape.StrokeThickness = OutlineOnly ? 2 : 1;
        _visual.Shapes.Add(_shape);
        if (OutlineOnly) Canvas.SetZIndex(_layer, 1);
        ElementCompositionPreview.SetElementChildVisual(_layer, _visual);
        ApplyBrushes();
    }

    private void ApplyBrushes()
    {
        if (_shape is null) return;
        if (!OutlineOnly) _shape.FillBrush = ToCompositionBrush(FillResource);
        _shape.StrokeBrush = ToCompositionBrush(StrokeResource);
    }

    private CompositionBrush ToCompositionBrush(string key)
    {
        var compositor = _shape!.Compositor;
        var brush = StudioMotion.Brush(this, key);
        if (brush is LinearGradientBrush gradient)
        {
            var result = compositor.CreateLinearGradientBrush();
            result.StartPoint = new((float)gradient.StartPoint.X, (float)gradient.StartPoint.Y);
            result.EndPoint = new((float)gradient.EndPoint.X, (float)gradient.EndPoint.Y);
            foreach (var stop in gradient.GradientStops)
                result.ColorStops.Add(compositor.CreateColorGradientStop((float)stop.Offset, PremultiplyOpacity(stop.Color, gradient.Opacity)));
            return result;
        }
        return compositor.CreateColorBrush(brush is SolidColorBrush solid
            ? PremultiplyOpacity(solid.Color, solid.Opacity)
            : Microsoft.UI.Colors.Transparent);
    }

    private static Color PremultiplyOpacity(Color color, double opacity)
    {
        byte alpha = (byte)Math.Clamp(Math.Round(color.A * opacity), 0, 255);
        return Color.FromArgb(alpha, color.R, color.G, color.B);
    }

    private void ApplyForeground(ToggleButton item, bool animate)
    {
        static ContentPresenter? FindPresenter(DependencyObject node)
        {
            if (node is ContentPresenter presenter) return presenter;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                if (FindPresenter(VisualTreeHelper.GetChild(node, i)) is { } child) return child;
            return null;
        }
        var presenter = FindPresenter(item);
        if (presenter is null) return;
        var target = item.IsChecked == true
            ? StudioMotion.Brush(item, SelectedForegroundResource)
            : item.Foreground;
        if (target is null) return;
        StudioInteractionMotion.FadeForeground(presenter, target, animate);
    }
}
