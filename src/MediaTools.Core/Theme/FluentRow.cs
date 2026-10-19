using System.Windows;
using System.Windows.Controls;

namespace MediaTools.Core.Theme
{
    // Fluent 分部：设置行（Row）与提示条（InfoBar）—— 只拼布局，视觉全部来自轨 A 的 InfoBar* 样式与 Brush.* 令牌。

    public static partial class Fluent
    {
        /// <summary>设置行：左标题 + 副说明，右控件，底部 1px 分隔线。</summary>
        public static Border Row(string title, string description, FrameworkElement control)
        {
            Grid grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            StackPanel text = new StackPanel();
            text.VerticalAlignment = VerticalAlignment.Center;

            TextBlock titleText = Text(title, FontSizeBody, false, true);
            Style titleStyle = LookupStyle(StyleTextRowTitle);
            if (titleStyle != null) titleText.Style = titleStyle;
            text.Children.Add(titleText);

            if (!string.IsNullOrEmpty(description))
            {
                TextBlock descText = Text(description, FontSizeCaption, true, false);
                Style descStyle = LookupStyle(StyleTextRowDesc);
                if (descStyle != null) descText.Style = descStyle;
                text.Children.Add(descText);
            }
            Grid.SetColumn(text, 0);
            grid.Children.Add(text);

            if (control != null)
            {
                control.VerticalAlignment = VerticalAlignment.Center;
                // 左侧 16 = Space.16：文字与右侧控件的间隔。
                control.Margin = new Thickness(TokenDouble("Space.16", 16), 0, 0, 0);
                Grid.SetColumn(control, 1);
                grid.Children.Add(control);
            }

            Border wrap = new Border();
            // Padding.Row 令牌（0,12,0,12）：与 Layout/Row.xaml 的行距同源。
            wrap.Padding = TokenThickness("Padding.Row", new Thickness(0, 12, 0, 12));
            wrap.BorderThickness = new Thickness(0, 0, 0, 1);
            wrap.SetResourceReference(Border.BorderBrushProperty, "Brush.Stroke.Divider");
            wrap.Child = grid;
            return wrap;
        }

        /// <summary>
        /// 提示条：主动暴露降级与风险，不静默失败。
        /// kind = "warn" 走警告配色（InfoBarWarn），"error" 走错误配色，其余走强调色（InfoBar）。
        /// 左侧图标是矢量几何（见方法内的 UI-07 说明），不是文字符号。
        /// </summary>
        public static Border InfoBar(string kind, string message, UIElement action)
        {
            string styleKey = StyleInfoBar;
            string brushKey = "Brush.Accent";
            string iconKey = "Geo.Icon.Info";
            if (kind == "warn") { styleKey = StyleInfoBarWarn; brushKey = "Brush.Warning"; iconKey = "Geo.Icon.Warn"; }
            else if (kind == "error") { styleKey = StyleInfoBarError; brushKey = "Brush.Danger"; iconKey = "Geo.Icon.Warn"; }

            Border bar = new Border();
            ApplyStyle(bar, styleKey);
            bar.Margin = new Thickness(0, 0, 0, TokenDouble("Space.CardGap", 16));

            Grid grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            if (action != null) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // 左侧图标用矢量几何（审计 UI-07）。改造前这里是一个 TextBlock，内容按类型取
            // "i" / "!" / "×" —— 文字符号的基线与字重随字体和 DPI 漂移，不同机器上「浮」的
            // 位置不一致，且与导航栏那套 24×24 / 1.6px 描边的图标不是同一套规格。
            // 换成 Icons.xaml 的几何后：warn / error 共用 Geo.Icon.Warn，靠 Stroke 颜色
            // （Warning / Danger）区分语义；info 用本批新增的 Geo.Icon.Info（圆 + 竖线 + 点）。
            // 外观样式仍走 StyleIcon，描边粗细 / 线帽 / 对齐与其它图标一致。
            System.Windows.Shapes.Path icon = Icon(iconKey, StyleIcon);
            icon.Margin = new Thickness(0, 0, TokenDouble("Space.12", 12), 0);
            icon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, brushKey);
            Grid.SetColumn(icon, 0);
            grid.Children.Add(icon);

            // 正文 14（FontSize.Body）：InfoBar 的正文是正文档，不是 13 的说明档。
            TextBlock text = Text(message, FontSizeBody, false, false);
            Grid.SetColumn(text, 1);
            grid.Children.Add(text);

            if (action != null)
            {
                Grid.SetColumn(action, 2);
                grid.Children.Add(action);
            }

            bar.Child = grid;
            return bar;
        }
    }
}
