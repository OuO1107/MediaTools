#nullable enable

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MediaTools.WinUI.Controls;

/// <summary>工作台统一页头：24px 主标题 + 可选状态胶囊/副标题 + 可选中间槽与右侧操作区。</summary>
public sealed partial class StudioPageHeader : UserControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(StudioPageHeader),
        new PropertyMetadata(string.Empty, OnLayoutPropertyChanged));

    public static readonly DependencyProperty SubtitleProperty = DependencyProperty.Register(
        nameof(Subtitle), typeof(string), typeof(StudioPageHeader),
        new PropertyMetadata(string.Empty, OnLayoutPropertyChanged));

    public static readonly DependencyProperty TitleBadgeContentProperty = DependencyProperty.Register(
        nameof(TitleBadgeContent), typeof(object), typeof(StudioPageHeader),
        new PropertyMetadata(null, OnLayoutPropertyChanged));

    public static readonly DependencyProperty SubtitleContentProperty = DependencyProperty.Register(
        nameof(SubtitleContent), typeof(object), typeof(StudioPageHeader),
        new PropertyMetadata(null, OnLayoutPropertyChanged));

    public static readonly DependencyProperty MiddleContentProperty = DependencyProperty.Register(
        nameof(MiddleContent), typeof(object), typeof(StudioPageHeader),
        new PropertyMetadata(null, OnLayoutPropertyChanged));

    public static readonly DependencyProperty ActionsContentProperty = DependencyProperty.Register(
        nameof(ActionsContent), typeof(object), typeof(StudioPageHeader),
        new PropertyMetadata(null, OnLayoutPropertyChanged));

    public static readonly DependencyProperty WrapActionsProperty = DependencyProperty.Register(
        nameof(WrapActions), typeof(bool), typeof(StudioPageHeader),
        new PropertyMetadata(false, OnLayoutPropertyChanged));

    public static readonly DependencyProperty WrapMiddleProperty = DependencyProperty.Register(
        nameof(WrapMiddle), typeof(bool), typeof(StudioPageHeader),
        new PropertyMetadata(false, OnLayoutPropertyChanged));

    public StudioPageHeader()
    {
        InitializeComponent();
        UpdatePresentation();
    }

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string Subtitle
    {
        get => (string)GetValue(SubtitleProperty);
        set => SetValue(SubtitleProperty, value);
    }

    public object? TitleBadgeContent
    {
        get => GetValue(TitleBadgeContentProperty);
        set => SetValue(TitleBadgeContentProperty, value);
    }

    public object? SubtitleContent
    {
        get => GetValue(SubtitleContentProperty);
        set => SetValue(SubtitleContentProperty, value);
    }

    public object? MiddleContent
    {
        get => GetValue(MiddleContentProperty);
        set => SetValue(MiddleContentProperty, value);
    }

    public object? ActionsContent
    {
        get => GetValue(ActionsContentProperty);
        set => SetValue(ActionsContentProperty, value);
    }

    public bool WrapActions
    {
        get => (bool)GetValue(WrapActionsProperty);
        set => SetValue(WrapActionsProperty, value);
    }

    public bool WrapMiddle
    {
        get => (bool)GetValue(WrapMiddleProperty);
        set => SetValue(WrapMiddleProperty, value);
    }

    private static void OnLayoutPropertyChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
        => ((StudioPageHeader)sender).UpdatePresentation();

    private void UpdatePresentation()
    {
        TitleText.Text = Title ?? string.Empty;

        bool hasBadge = TitleBadgeContent is not null;
        TitleBadgePresenter.Content = TitleBadgeContent;
        TitleBadgePresenter.Visibility = hasBadge ? Visibility.Visible : Visibility.Collapsed;

        bool hasSubtitleText = !string.IsNullOrWhiteSpace(Subtitle);
        SubtitleText.Text = Subtitle ?? string.Empty;
        SubtitleText.Visibility = hasSubtitleText ? Visibility.Visible : Visibility.Collapsed;

        bool hasSubtitleContent = SubtitleContent is not null;
        SubtitlePresenter.Content = SubtitleContent;
        SubtitlePresenter.Visibility = hasSubtitleContent ? Visibility.Visible : Visibility.Collapsed;

        bool hasMiddle = MiddleContent is not null;
        MiddlePresenter.Content = MiddleContent;
        MiddlePresenter.Visibility = hasMiddle ? Visibility.Visible : Visibility.Collapsed;

        bool hasActions = ActionsContent is not null;
        ActionsPresenter.Content = ActionsContent;
        ActionsPresenter.Visibility = hasActions ? Visibility.Visible : Visibility.Collapsed;

        if (hasMiddle && !WrapMiddle)
        {
            TitleColumn.Width = GridLength.Auto;
            MiddleColumn.Width = new GridLength(1, GridUnitType.Star);
        }
        else
        {
            TitleColumn.Width = new GridLength(1, GridUnitType.Star);
            MiddleColumn.Width = GridLength.Auto;
        }

        if (hasMiddle && WrapMiddle)
        {
            Grid.SetRow(MiddlePresenter, 1);
            Grid.SetColumn(MiddlePresenter, 0);
            Grid.SetColumnSpan(MiddlePresenter, 3);
            MiddlePresenter.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
        else
        {
            Grid.SetRow(MiddlePresenter, 0);
            Grid.SetColumn(MiddlePresenter, 1);
            Grid.SetColumnSpan(MiddlePresenter, 1);
            MiddlePresenter.HorizontalAlignment = HorizontalAlignment.Left;
        }

        if (hasActions && WrapActions)
        {
            Grid.SetColumnSpan(HeadingPanel, 3);
            Grid.SetRow(ActionsPresenter, 1);
            Grid.SetColumn(ActionsPresenter, 0);
            Grid.SetColumnSpan(ActionsPresenter, 3);
            ActionsPresenter.HorizontalAlignment = HorizontalAlignment.Left;
        }
        else
        {
            Grid.SetColumnSpan(HeadingPanel, 1);
            Grid.SetRow(ActionsPresenter, 0);
            Grid.SetColumn(ActionsPresenter, 2);
            Grid.SetColumnSpan(ActionsPresenter, 1);
            ActionsPresenter.HorizontalAlignment = HorizontalAlignment.Right;
        }
    }
}
