#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using global::Windows.Foundation;
using global::Windows.UI;

namespace MediaTools.WinUI.Win2D;

/// <summary>
/// 可复用的五分类占比条。Values 接受五个计数或权重，控件按总和绘制比例。
/// 颜色从 StudioTokens/AccentResources 读取；主题、系统强调色变化后自动重绘。
/// </summary>
public sealed class CategoryShareBar : UserControl
{
    private static readonly string[] BrushKeys =
    {
        "StudioCategoryHorizontalBrush",
        "StudioCategoryVerticalBrush",
        "StudioCategorySquareBrush",
        "StudioCategoryImageBrush",
        "StudioCategoryReviewBrush"
    };

    private readonly CanvasControl _canvas;
    private bool _subscribed;

    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(
        nameof(Values), typeof(IReadOnlyList<double>), typeof(CategoryShareBar),
        new PropertyMetadata(Array.Empty<double>(), OnValuesChanged));

    public static readonly DependencyProperty BarHeightProperty = DependencyProperty.Register(
        nameof(BarHeight), typeof(double), typeof(CategoryShareBar),
        new PropertyMetadata(10d, OnValuesChanged));

    public IReadOnlyList<double> Values
    {
        get => (IReadOnlyList<double>)(GetValue(ValuesProperty) ?? Array.Empty<double>());
        set => SetValue(ValuesProperty, value ?? Array.Empty<double>());
    }

    public double BarHeight
    {
        get => (double)GetValue(BarHeightProperty);
        set => SetValue(BarHeightProperty, value);
    }

    public CategoryShareBar()
    {
        _canvas = new CanvasControl();
        _canvas.ForceSoftwareRenderer = CanvasAcceleration.ForceSoftwareRenderer;
        _canvas.Draw += OnDraw;
        Content = _canvas;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        ActualThemeChanged += OnActualThemeChanged;
    }

    /// <summary>用五项分类计数更新占比条，调用方不需要预先计算百分比。</summary>
    public void SetCounts(IReadOnlyList<int>? counts)
    {
        IReadOnlyList<double> current = Values;
        int length = counts is null ? 0 : Math.Min(5, counts.Count);
        if (current.Count == length)
        {
            bool same = true;
            for (int index = 0; index < length && same; index++) same = current[index] == Math.Max(0, counts![index]);
            if (same) return;
        }
        Values = counts is null
            ? Array.Empty<double>()
            : counts.Take(5).Select(static value => (double)Math.Max(0, value)).ToArray();
        Invalidate();
    }

    private static void OnValuesChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args) =>
        ((CategoryShareBar)sender).Invalidate();

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (_subscribed) return;
        AccentResources.ResourcesChanged += OnResourcesChanged;
        _subscribed = true;
        Invalidate();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        if (!_subscribed) return;
        AccentResources.ResourcesChanged -= OnResourcesChanged;
        _subscribed = false;
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args) => Invalidate();

    private void OnResourcesChanged(object? sender, EventArgs args)
    {
        _canvas.ForceSoftwareRenderer = CanvasAcceleration.ForceSoftwareRenderer;
        Invalidate();
    }

    private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        var session = args.DrawingSession;
        double width = sender.ActualWidth;
        double height = sender.ActualHeight;
        if (width <= 0 || height <= 0) return;

        double barHeight = Math.Clamp(BarHeight, 1, height);
        float radius = (float)(barHeight / 2);
        double top = (height - barHeight) / 2;
        var bar = new Rect(0, top, width, barHeight);
        session.FillRoundedRectangle(bar, radius, radius, ReadColor("StudioSurfaceControlBrush", Color.FromArgb(0, 0, 0, 0)));

        double total = Values.Take(5).Sum(static value => Math.Max(0, value));
        if (total <= 0) return;

        double left = 0;
        int index = 0;
        foreach (double value in Values.Take(5))
        {
            double positive = Math.Max(0, value);
            if (positive <= 0) { index++; continue; }
            double segmentWidth = width * positive / total;
            Color color = ReadColor(BrushKeys[index], Color.FromArgb(0, 0, 0, 0));
            session.FillRectangle(new Rect(left, top, segmentWidth, barHeight), color);
            left += segmentWidth;
            index++;
        }
    }

    private Color ReadColor(string key, Color fallback)
    {
        if (TryFindBrush(key, out SolidColorBrush? brush))
        {
            SolidColorBrush resolved = brush!;
            byte alpha = (byte)Math.Clamp(Math.Round(resolved.Opacity * 255), 0, 255);
            Color color = resolved.Color;
            return Color.FromArgb(alpha, color.R, color.G, color.B);
        }
        return fallback;
    }

    private bool TryFindBrush(string key, out SolidColorBrush? brush)
    {
        brush = null;
        if (Application.Current?.Resources is not ResourceDictionary resources) return false;
        string theme = StudioAccessibility.HighContrast ? "HighContrast"
            : ActualTheme == ElementTheme.Light ? "Light" : "Default";
        foreach (ResourceDictionary dictionary in resources.MergedDictionaries.Reverse())
        {
            if (dictionary.ThemeDictionaries.TryGetValue(theme, out object? themed)
                && themed is ResourceDictionary themeDictionary
                && themeDictionary.TryGetValue(key, out object? themedValue)
                && themedValue is SolidColorBrush themedBrush)
            {
                brush = themedBrush;
                return true;
            }
            if (dictionary.TryGetValue(key, out object? value) && value is SolidColorBrush directBrush)
            {
                brush = directBrush;
                return true;
            }
        }
        if (resources.TryGetValue(key, out object? rootValue) && rootValue is SolidColorBrush rootBrush)
        {
            brush = rootBrush;
            return true;
        }
        return false;
    }

    private void Invalidate() => _canvas.Invalidate();
}
