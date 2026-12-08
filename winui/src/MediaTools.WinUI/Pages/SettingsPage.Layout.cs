#nullable enable

using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MediaTools.WinUI.Pages
{
    public sealed partial class SettingsPage
    {
        private void OnAccentCardSizeChanged(object sender, SizeChangedEventArgs args)
        {
            bool wrapped = ActualWidth < 760;
            Grid.SetRow(AccentPalette, wrapped ? 1 : 0);
            Grid.SetColumn(AccentPalette, wrapped ? 0 : 1);
            Grid.SetColumnSpan(AccentPalette, wrapped ? 2 : 1);
            AccentPalette.HorizontalAlignment = wrapped ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        }

        private void OnSettingsCardSizeChanged(object sender, SizeChangedEventArgs args)
        {
            // 对齐官方 SettingsCard：按卡片实宽换行，不用窗口宽度猜导航栏占位。
            var card = (Border)sender;
            var row = (Grid)card.Child;
            var header = (FrameworkElement)row.Children[0];
            var content = (FrameworkElement)row.Children[1];
            bool wrapped = content is not ToggleSwitch && args.NewSize.Width < (double)Resources["SettingsCardWrapThreshold"];

            Grid.SetRow(content, wrapped ? 1 : 0);
            Grid.SetColumn(content, wrapped ? 0 : 1);
            Grid.SetColumnSpan(content, wrapped ? 2 : 1);
            Grid.SetColumnSpan(header, wrapped ? 2 : 1);
            row.ColumnSpacing = wrapped ? 0 : (double)Resources["SettingsCardHorizontalHeaderContentSpacing"];
            row.RowSpacing = wrapped ? (double)Resources["SettingsCardVerticalHeaderContentSpacing"] : 0;
            content.HorizontalAlignment = wrapped ? HorizontalAlignment.Left : HorizontalAlignment.Right;

            // 保留控件原有宽度；仅在窄卡中用可用内容宽度钳位，避免固定宽度越界。
            content.MaxWidth = Math.Max(0, args.NewSize.Width
                - card.Padding.Left - card.Padding.Right
                - card.BorderThickness.Left - card.BorderThickness.Right);
        }
    }
}
