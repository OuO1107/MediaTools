#nullable enable
using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MediaTools.WinUI.Pages;

/// <summary>解析历史与格式转换历史共用的统一卡片网格面板：响应 3/2/1 列等宽均分、所有卡片严格等高对齐。</summary>
public sealed class UniformHistoryGridPanel : Panel
{
    public static readonly DependencyProperty CardHeightProperty = DependencyProperty.Register(
        nameof(CardHeight),
        typeof(double),
        typeof(UniformHistoryGridPanel),
        new PropertyMetadata(UniformHistoryGridLayout.DefaultCardHeight, OnLayoutPropertyChanged));

    public static readonly DependencyProperty SpacingProperty = DependencyProperty.Register(
        nameof(Spacing),
        typeof(double),
        typeof(UniformHistoryGridPanel),
        new PropertyMetadata(UniformHistoryGridLayout.DefaultSpacing, OnLayoutPropertyChanged));

    public double CardHeight
    {
        get => (double)GetValue(CardHeightProperty);
        set => SetValue(CardHeightProperty, value);
    }

    public double Spacing
    {
        get => (double)GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    private static void OnLayoutPropertyChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
        => ((UniformHistoryGridPanel)sender).InvalidateMeasure();

    protected override global::Windows.Foundation.Size MeasureOverride(global::Windows.Foundation.Size availableSize)
    {
        if (Children.Count == 0) return new global::Windows.Foundation.Size(0, 0);
        UniformHistoryGridMetrics metrics = UniformHistoryGridLayout.Compute(
            Children.Count, availableSize.Width, CardHeight, Spacing);
        var childConstraint = new global::Windows.Foundation.Size(metrics.SlotWidth, metrics.CardHeight);
        for (int index = 0; index < Children.Count; index++)
            Children[index].Measure(childConstraint);
        double width = double.IsFinite(availableSize.Width) && availableSize.Width > 0d
            ? availableSize.Width
            : metrics.TotalWidth;
        return new global::Windows.Foundation.Size(width, metrics.TotalHeight);
    }

    protected override global::Windows.Foundation.Size ArrangeOverride(global::Windows.Foundation.Size finalSize)
    {
        if (Children.Count == 0) return finalSize;
        UniformHistoryGridMetrics metrics = UniformHistoryGridLayout.Compute(
            Children.Count, finalSize.Width, CardHeight, Spacing);
        double spacing = double.IsFinite(Spacing) && Spacing >= 0d ? Spacing : UniformHistoryGridLayout.DefaultSpacing;
        for (int index = 0; index < Children.Count; index++)
        {
            int col = index % metrics.Columns;
            int row = index / metrics.Columns;
            double x = col * (metrics.SlotWidth + spacing);
            double y = row * (metrics.CardHeight + spacing);
            Children[index].Arrange(new global::Windows.Foundation.Rect(x, y, metrics.SlotWidth, metrics.CardHeight));
        }
        return new global::Windows.Foundation.Size(Math.Max(finalSize.Width, metrics.TotalWidth), metrics.TotalHeight);
    }
}
