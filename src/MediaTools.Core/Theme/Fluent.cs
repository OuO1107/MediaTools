using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace MediaTools.Core.Theme
{
    /// <summary>
    /// Fluent 控件工厂。设计规范里所有组件在这里落成真实的 WPF Style：
    /// 圆角 4（控件）/ 8（卡片）/ 12（层），卡片与统计块 hover 抬升 -2px，
    /// 主按钮 hover 抬升 -1px 并叠加强调色光晕，导航项与列表行不抬升（38px 行位移会抖）。
    /// 颜色全部走 DynamicResource，主题切换后自动刷新。
    /// </summary>
    public static class Fluent
    {
        public const double RadiusControl = 4;
        public const double RadiusCard = 8;
        public const double RadiusLayer = 12;

        public const string StyleCard = "FluentCardStyle";
        public const string StyleStat = "FluentStatStyle";
        public const string StyleAccentButton = "FluentAccentButtonStyle";
        public const string StyleDangerButton = "FluentDangerButtonStyle";
        public const string StyleGhostButton = "FluentGhostButtonStyle";
        public const string StyleNavItem = "FluentNavItemStyle";
        public const string StylePill = "FluentPillStyle";

        /// <summary>
        /// 注册样式。
        ///
        /// useXamlLayer = true 时（App 启动时传入，表示 Themes/*.xaml 已经挂上）：
        /// Button / TextBox / CheckBox / ComboBox / ProgressBar 的<b>隐式</b>样式
        /// 交给 Themes/Controls.xaml，本类不再注册 —— 否则写进 Application.Resources
        /// 的本地字典会盖过 MergedDictionaries，XAML 那套等于白做。
        /// 本类独有的具名样式照旧注册，元素工厂（Card / Row / Pill / InfoBar / KeyCap）
        /// 仍然可用；按钮的三个变体则直接别名到 XAML 样式，两套外观统一。
        /// </summary>
        public static void EnsureStyles(bool useXamlLayer = false)
        {
            ResourceDictionary res = Application.Current.Resources;

            if (useXamlLayer)
            {
                res[StyleAccentButton] = Alias(res, "ButtonAccent") ?? BuildButtonStyle(true, false);
                res[StyleDangerButton] = Alias(res, "ButtonDanger") ?? BuildButtonStyle(false, true);
                res[StyleGhostButton] = Alias(res, "ButtonGhost") ?? BuildButtonStyle(false, false, true);
                res[StylePill] = Alias(res, "Pill") ?? BuildPillStyle();

                // 这两个 XAML 层没有对应件（XAML 的 NavItem 是 RadioButton，
                // 而这里给 ListBoxItem 用；卡片工厂返回 Border，XAML 的 Card 是 ContentControl）
                res[StyleNavItem] = BuildNavItemStyle();
                res[StyleCard] = BuildCardStyle(false);
                res[StyleStat] = BuildCardStyle(true);

                // ListView 不让位：三个 View 的表格都靠它，XAML 层没有 ListView 样式
                res[typeof(ListView)] = BuildListViewStyle();
                return;
            }

            res[StyleCard] = BuildCardStyle(false);
            res[StyleStat] = BuildCardStyle(true);
            res[StyleAccentButton] = BuildButtonStyle(true, false);
            res[StyleDangerButton] = BuildButtonStyle(false, true);
            res[StyleGhostButton] = BuildButtonStyle(false, false, true);
            res[StyleNavItem] = BuildNavItemStyle();
            res[StylePill] = BuildPillStyle();

            // 隐式样式：所有按钮 / 输入框 / 开关 / 列表 / 进度条默认就是 Fluent 观感
            res[typeof(Button)] = BuildButtonStyle(false, false);
            res[typeof(TextBox)] = BuildTextBoxStyle();
            res[typeof(CheckBox)] = BuildToggleSwitchStyle();
            res[typeof(ListView)] = BuildListViewStyle();
            res[typeof(ProgressBar)] = BuildProgressBarStyle();
            res[typeof(ComboBox)] = BuildComboBoxStyle();
        }

        /// <summary>从已合并的字典里取样式；取不到返回 null，交给调用方回落。</summary>
        private static Style Alias(ResourceDictionary res, string key)
        {
            return res.Contains(key) ? res[key] as Style : null;
        }

        #region 按钮

        private static Style BuildButtonStyle(bool accent, bool danger, bool ghost = false)
        {
            Style style = new Style(typeof(Button));

            FrameworkElementFactory border = new FrameworkElementFactory(typeof(Border));
            border.Name = "Bd";
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(RadiusControl));
            border.SetValue(Border.SnapsToDevicePixelsProperty, true);
            border.SetValue(Border.BackgroundProperty, TemplateBinding(Control.BackgroundProperty));
            border.SetValue(Border.BorderBrushProperty, TemplateBinding(Control.BorderBrushProperty));
            border.SetValue(Border.BorderThicknessProperty, TemplateBinding(Control.BorderThicknessProperty));

            FrameworkElementFactory content = new FrameworkElementFactory(typeof(ContentPresenter));
            content.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            content.SetValue(ContentPresenter.RecognizesAccessKeyProperty, true);
            content.SetValue(FrameworkElement.MarginProperty, TemplateBinding(Control.PaddingProperty));
            border.AppendChild(content);

            ControlTemplate template = new ControlTemplate(typeof(Button));
            template.VisualTree = border;

            // 鼠标悬停：抬升 -1px + 阴影（accent 按钮额外加强调色光晕）
            Trigger hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Border.RenderTransformProperty, new TranslateTransform(0, -1), "Bd"));
            if (accent)
            {
                hover.Setters.Add(new Setter(Border.EffectProperty, new DropShadowEffect
                {
                    Color = ThemeManager.AccentColor,
                    BlurRadius = 12,
                    ShadowDepth = 2,
                    Opacity = 0.45
                }, "Bd"));
            }
            else
            {
                hover.Setters.Add(new Setter(Border.BackgroundProperty, Dynamic(ThemeKeys.SubtleFill), "Bd"));
            }
            template.Triggers.Add(hover);

            // 按下：回落到 0，去掉阴影
            Trigger pressed = new Trigger { Property = ButtonBase.IsPressedProperty, Value = true };
            pressed.Setters.Add(new Setter(Border.RenderTransformProperty, new TranslateTransform(0, 0), "Bd"));
            pressed.Setters.Add(new Setter(Border.EffectProperty, null, "Bd"));
            pressed.Setters.Add(new Setter(UIElement.OpacityProperty, 0.92, "Bd"));
            template.Triggers.Add(pressed);

            Trigger disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
            disabled.Setters.Add(new Setter(Control.ForegroundProperty, Dynamic(ThemeKeys.TextDisabled), "Bd"));
            disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.6, "Bd"));
            template.Triggers.Add(disabled);

            style.Setters.Add(new Setter(Control.TemplateProperty, template));
            style.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 32.0));
            style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(16, 0, 16, 0)));
            style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
            style.Setters.Add(new Setter(Control.FontSizeProperty, 14.0));
            style.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Center));
            style.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, null));

            if (accent)
            {
                style.Setters.Add(new Setter(Control.BackgroundProperty, Dynamic(ThemeKeys.AccentFill)));
                style.Setters.Add(new Setter(Control.ForegroundProperty, Dynamic(ThemeKeys.AccentText)));
                style.Setters.Add(new Setter(Control.BorderBrushProperty, Dynamic(ThemeKeys.AccentFillSolid)));
                style.Setters.Add(new Setter(Control.FontWeightProperty, FontWeights.SemiBold));
            }
            else if (danger)
            {
                style.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
                style.Setters.Add(new Setter(Control.ForegroundProperty, Dynamic(ThemeKeys.DangerFill)));
                style.Setters.Add(new Setter(Control.BorderBrushProperty, Dynamic(ThemeKeys.DangerFill)));
            }
            else if (ghost)
            {
                style.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
                style.Setters.Add(new Setter(Control.BorderBrushProperty, Brushes.Transparent));
                style.Setters.Add(new Setter(Control.ForegroundProperty, Dynamic(ThemeKeys.TextPrimary)));
            }
            else
            {
                style.Setters.Add(new Setter(Control.BackgroundProperty, Dynamic(ThemeKeys.ControlFillDefault)));
                style.Setters.Add(new Setter(Control.ForegroundProperty, Dynamic(ThemeKeys.TextPrimary)));
                style.Setters.Add(new Setter(Control.BorderBrushProperty, Dynamic(ThemeKeys.ControlStroke)));
            }
            return style;
        }

        #endregion

        #region 输入框

        private static Style BuildTextBoxStyle()
        {
            Style style = new Style(typeof(TextBox));

            FrameworkElementFactory border = new FrameworkElementFactory(typeof(Border));
            border.Name = "Bd";
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(RadiusControl));
            border.SetValue(Border.BackgroundProperty, TemplateBinding(Control.BackgroundProperty));
            border.SetValue(Border.BorderBrushProperty, TemplateBinding(Control.BorderBrushProperty));
            border.SetValue(Border.BorderThicknessProperty, TemplateBinding(Control.BorderThicknessProperty));
            border.SetValue(Border.SnapsToDevicePixelsProperty, true);

            FrameworkElementFactory host = new FrameworkElementFactory(typeof(ScrollViewer));
            host.Name = "PART_ContentHost";
            host.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Hidden);
            border.AppendChild(host);

            ControlTemplate template = new ControlTemplate(typeof(TextBox));
            template.VisualTree = border;

            Trigger focus = new Trigger { Property = UIElement.IsKeyboardFocusedProperty, Value = true };
            focus.Setters.Add(new Setter(Border.BorderBrushProperty, Dynamic(ThemeKeys.AccentFillSolid), "Bd"));
            focus.Setters.Add(new Setter(Border.BorderThicknessProperty, new Thickness(1, 1, 1, 2), "Bd"));
            template.Triggers.Add(focus);

            Trigger disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
            disabled.Setters.Add(new Setter(Control.ForegroundProperty, Dynamic(ThemeKeys.TextDisabled), "Bd"));
            template.Triggers.Add(disabled);

            style.Setters.Add(new Setter(Control.TemplateProperty, template));
            style.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 32.0));
            style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(12, 0, 12, 0)));
            style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
            style.Setters.Add(new Setter(Control.FontSizeProperty, 14.0));
            style.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Center));
            style.Setters.Add(new Setter(Control.BackgroundProperty, Dynamic(ThemeKeys.ControlFillDefault)));
            style.Setters.Add(new Setter(Control.ForegroundProperty, Dynamic(ThemeKeys.TextPrimary)));
            style.Setters.Add(new Setter(Control.BorderBrushProperty, Dynamic(ThemeKeys.ControlStroke)));
            return style;
        }

        private static Style BuildComboBoxStyle()
        {
            Style style = new Style(typeof(ComboBox));
            style.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 32.0));
            style.Setters.Add(new Setter(Control.FontSizeProperty, 14.0));
            style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(12, 0, 8, 0)));
            style.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Center));
            style.Setters.Add(new Setter(Control.BackgroundProperty, Dynamic(ThemeKeys.ControlFillDefault)));
            style.Setters.Add(new Setter(Control.ForegroundProperty, Dynamic(ThemeKeys.TextPrimary)));
            style.Setters.Add(new Setter(Control.BorderBrushProperty, Dynamic(ThemeKeys.ControlStroke)));
            style.Setters.Add(new Setter(FrameworkElement.SnapsToDevicePixelsProperty, true));
            return style;
        }

        #endregion

        #region 开关（ToggleSwitch）

        private static Style BuildToggleSwitchStyle()
        {
            Style style = new Style(typeof(CheckBox));

            FrameworkElementFactory track = new FrameworkElementFactory(typeof(Border));
            track.Name = "Track";
            track.SetValue(FrameworkElement.WidthProperty, 40.0);
            track.SetValue(FrameworkElement.HeightProperty, 20.0);
            track.SetValue(Border.CornerRadiusProperty, new CornerRadius(10));
            track.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            track.SetValue(Border.BackgroundProperty, Brushes.Transparent);
            track.SetValue(Border.BorderBrushProperty, Dynamic(ThemeKeys.ControlStroke));
            track.SetValue(Border.SnapsToDevicePixelsProperty, true);

            FrameworkElementFactory knob = new FrameworkElementFactory(typeof(Border));
            knob.Name = "Knob";
            knob.SetValue(FrameworkElement.WidthProperty, 10.0);
            knob.SetValue(FrameworkElement.HeightProperty, 10.0);
            knob.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
            knob.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Left);
            knob.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            knob.SetValue(FrameworkElement.MarginProperty, new Thickness(4, 0, 0, 0));
            knob.SetValue(Border.BackgroundProperty, Dynamic(ThemeKeys.TextSecondary));
            track.AppendChild(knob);

            ControlTemplate template = new ControlTemplate(typeof(CheckBox));
            template.VisualTree = track;

            Trigger on = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = true };
            on.Setters.Add(new Setter(Border.BackgroundProperty, Dynamic(ThemeKeys.AccentFillSolid), "Track"));
            on.Setters.Add(new Setter(Border.BorderBrushProperty, Dynamic(ThemeKeys.AccentFillSolid), "Track"));
            on.Setters.Add(new Setter(FrameworkElement.WidthProperty, 12.0, "Knob"));
            on.Setters.Add(new Setter(FrameworkElement.HeightProperty, 12.0, "Knob"));
            on.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(24, 0, 0, 0), "Knob"));
            on.Setters.Add(new Setter(Border.BackgroundProperty, Brushes.White, "Knob"));
            template.Triggers.Add(on);

            Trigger off2 = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = false };
            off2.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(5, 0, 0, 0), "Knob"));
            template.Triggers.Add(off2);

            Trigger disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
            disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.5));
            template.Triggers.Add(disabled);

            style.Setters.Add(new Setter(Control.TemplateProperty, template));
            style.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, null));
            style.Setters.Add(new Setter(FrameworkElement.CursorProperty, System.Windows.Input.Cursors.Hand));
            return style;
        }

        #endregion

        #region 卡片 / 导航 / 列表 / 进度

        private static Style BuildCardStyle(bool stat)
        {
            Style style = new Style(typeof(Border));
            style.Setters.Add(new Setter(Border.BackgroundProperty, Dynamic(ThemeKeys.LayerFillDefault)));
            style.Setters.Add(new Setter(Border.BorderBrushProperty, Dynamic(ThemeKeys.CardStroke)));
            style.Setters.Add(new Setter(Border.BorderThicknessProperty, new Thickness(1)));
            style.Setters.Add(new Setter(Border.CornerRadiusProperty, new CornerRadius(RadiusCard)));
            style.Setters.Add(new Setter(Border.PaddingProperty, new Thickness(stat ? 12 : 20, stat ? 12 : 20, stat ? 16 : 20, stat ? 12 : 20)));
            style.Setters.Add(new Setter(Border.SnapsToDevicePixelsProperty, true));
            style.Setters.Add(new Setter(UIElement.EffectProperty, new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 4,
                ShadowDepth = 1,
                Opacity = 0.14
            }));
            style.Setters.Add(new Setter(UIElement.RenderTransformProperty, new TranslateTransform(0, 0)));

            // hover 抬升 -2px：用 RenderTransform，不用 Margin（改 Margin 会触发重新布局并抖动）
            Trigger hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(UIElement.RenderTransformProperty, new TranslateTransform(0, -2)));
            hover.Setters.Add(new Setter(UIElement.EffectProperty, new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 14,
                ShadowDepth = 3,
                Opacity = 0.16
            }));
            hover.Setters.Add(new Setter(Border.BorderBrushProperty, Dynamic(ThemeKeys.AccentSubtle)));
            style.Triggers.Add(hover);

            Style copy = new Style(typeof(Border), style);
            return copy;
        }

        private static Style BuildNavItemStyle()
        {
            Style style = new Style(typeof(ListBoxItem));
            style.Setters.Add(new Setter(FrameworkElement.HeightProperty, 38.0));
            style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(12, 0, 12, 0)));
            style.Setters.Add(new Setter(Control.FontSizeProperty, 14.0));
            style.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
            style.Setters.Add(new Setter(Control.ForegroundProperty, Dynamic(ThemeKeys.TextPrimary)));
            style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
            style.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Center));
            style.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, null));

            // 导航项不做位移：38px 高的行在鼠标扫过时会连续触发进出，视觉抖动
            Trigger hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Control.BackgroundProperty, Dynamic(ThemeKeys.SubtleFillTertiary)));
            style.Triggers.Add(hover);

            Trigger selected = new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true };
            selected.Setters.Add(new Setter(Control.BackgroundProperty, Dynamic(ThemeKeys.AccentSubtle)));
            selected.Setters.Add(new Setter(Control.FontWeightProperty, FontWeights.SemiBold));
            style.Triggers.Add(selected);
            return style;
        }

        private static Style BuildListViewStyle()
        {
            Style style = new Style(typeof(ListView));
            style.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
            style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
            style.Setters.Add(new Setter(Control.ForegroundProperty, Dynamic(ThemeKeys.TextPrimary)));
            style.Setters.Add(new Setter(Control.FontSizeProperty, 13.0));
            return style;
        }

        private static Style BuildProgressBarStyle()
        {
            Style style = new Style(typeof(ProgressBar));
            style.Setters.Add(new Setter(FrameworkElement.HeightProperty, 4.0));
            style.Setters.Add(new Setter(Control.BackgroundProperty, Dynamic(ThemeKeys.SubtleFill)));
            style.Setters.Add(new Setter(Control.ForegroundProperty, Dynamic(ThemeKeys.ProgressFill)));
            style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
            return style;
        }

        private static Style BuildPillStyle()
        {
            Style style = new Style(typeof(Border));
            style.Setters.Add(new Setter(Border.CornerRadiusProperty, new CornerRadius(9)));
            style.Setters.Add(new Setter(Border.PaddingProperty, new Thickness(7, 1, 7, 1)));
            style.Setters.Add(new Setter(Border.BorderThicknessProperty, new Thickness(0)));
            style.Setters.Add(new Setter(TextElement.FontSizeProperty, 11.0));
            style.Setters.Add(new Setter(TextElement.FontWeightProperty, FontWeights.SemiBold));
            style.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
            return style;
        }

        #endregion

        #region 辅助方法

        private static TemplateBindingExtension TemplateBinding(DependencyProperty property)
        {
            return new TemplateBindingExtension(property);
        }

        private static DynamicResourceExtension Dynamic(string key)
        {
            return new DynamicResourceExtension(key);
        }

        public static TextBlock Text(string value, double size, bool secondary, bool bold)
        {
            TextBlock tb = new TextBlock();
            tb.Text = value ?? string.Empty;
            tb.FontSize = size;
            tb.TextWrapping = TextWrapping.Wrap;
            tb.SetResourceReference(TextBlock.ForegroundProperty,
                secondary ? ThemeKeys.TextSecondary : ThemeKeys.TextPrimary);
            if (bold) tb.FontWeight = FontWeights.SemiBold;
            return tb;
        }

        public static TextBlock Title(string value)
        {
            TextBlock tb = Text(value, 26, false, true);
            tb.FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI, Microsoft YaHei UI");
            tb.LineHeight = 32;
            return tb;
        }

        public static TextBlock CardTitle(string value)
        {
            TextBlock tb = Text(value, 15, false, true);
            tb.FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI, Microsoft YaHei UI");
            return tb;
        }

        public static TextBlock Caption(string value)
        {
            return Text(value, 12, true, false);
        }

        /// <summary>卡片：渐变底 + 1px 描边 + hover 抬升。</summary>
        public static Border Card(string title, string subtitle, UIElement content)
        {
            Border card = new Border();
            card.Style = (Style)Application.Current.Resources[StyleCard];
            card.Margin = new Thickness(0, 0, 0, 16);

            StackPanel panel = new StackPanel();
            if (!string.IsNullOrEmpty(title) || !string.IsNullOrEmpty(subtitle))
            {
                DockPanel header = new DockPanel();
                header.Margin = new Thickness(0, 0, 0, 4);
                if (!string.IsNullOrEmpty(title)) header.Children.Add(CardTitle(title));
                if (!string.IsNullOrEmpty(subtitle))
                {
                    TextBlock hint = Caption(subtitle);
                    hint.HorizontalAlignment = HorizontalAlignment.Right;
                    DockPanel.SetDock(hint, Dock.Right);
                    header.Children.Add(hint);
                }
                panel.Children.Add(header);
            }
            if (!string.IsNullOrEmpty(title) && content != null) panel.Children.Add(Spacer(12));
            if (content != null) panel.Children.Add(content);
            card.Child = panel;
            return card;
        }

        public static Border Stat(string label, string value)
        {
            Border card = new Border();
            card.Style = (Style)Application.Current.Resources[StyleStat];
            StackPanel panel = new StackPanel();
            panel.Children.Add(Caption(label));
            TextBlock num = Text(value, 22, false, true);
            num.FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI");
            panel.Children.Add(num);
            card.Child = panel;
            return card;
        }

        /// <summary>设置行：左标题 + 副说明，右控件。</summary>
        public static Border Row(string title, string description, FrameworkElement control)
        {
            Grid grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            StackPanel text = new StackPanel();
            text.VerticalAlignment = VerticalAlignment.Center;
            text.Children.Add(Text(title, 14, false, true));
            if (!string.IsNullOrEmpty(description)) text.Children.Add(Caption(description));
            Grid.SetColumn(text, 0);
            grid.Children.Add(text);

            if (control != null)
            {
                control.VerticalAlignment = VerticalAlignment.Center;
                control.Margin = new Thickness(16, 0, 0, 0);
                Grid.SetColumn(control, 1);
                grid.Children.Add(control);
            }

            Border wrap = new Border();
            wrap.Padding = new Thickness(0, 12, 0, 12);
            wrap.BorderThickness = new Thickness(0, 0, 0, 1);
            wrap.SetResourceReference(Border.BorderBrushProperty, ThemeKeys.DividerStroke);
            wrap.Child = grid;
            return wrap;
        }

        /// <summary>提示条：主动暴露降级与风险，不静默失败。</summary>
        public static Border InfoBar(string kind, string message, UIElement action)
        {
            Border bar = new Border();
            bar.CornerRadius = new CornerRadius(RadiusCard);
            bar.Padding = new Thickness(12, 12, 12, 12);
            bar.Margin = new Thickness(0, 0, 0, 16);
            bar.BorderThickness = new Thickness(1);

            string brushKey = kind == "warn" ? ThemeKeys.WarningFill : ThemeKeys.AccentFillSolid;
            bar.SetResourceReference(Border.BorderBrushProperty, brushKey);
            bar.Background = new SolidColorBrush(Color.FromArgb(0x1A, 0x00, 0x00, 0x00));

            Grid grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            if (action != null) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            TextBlock icon = new TextBlock();
            icon.Text = kind == "warn" ? "!" : "i";
            icon.FontWeight = FontWeights.Bold;
            icon.Margin = new Thickness(0, 0, 12, 0);
            icon.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
            Grid.SetColumn(icon, 0);
            grid.Children.Add(icon);

            TextBlock text = Text(message, 13, false, false);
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

        public static Border Pill(string text, string kind)
        {
            Border pill = new Border();
            pill.Style = (Style)Application.Current.Resources[StylePill];
            pill.Background = new SolidColorBrush(Color.FromArgb(0x20, 0x00, 0x00, 0x00));
            TextBlock label = Text(text, 11, false, true);
            string key = kind == "ok" ? ThemeKeys.SuccessFill
                : kind == "warn" ? ThemeKeys.WarningFill
                : ThemeKeys.TextSecondary;
            label.SetResourceReference(TextBlock.ForegroundProperty, key);
            pill.Child = label;
            return pill;
        }

        /// <summary>键帽：34px 方块，2px 下边框，用于快捷键展示。</summary>
        public static Border KeyCap(string text)
        {
            Border key = new Border();
            key.MinWidth = 34;
            key.Height = 34;
            key.Padding = new Thickness(10, 0, 10, 0);
            key.CornerRadius = new CornerRadius(RadiusControl);
            key.BorderThickness = new Thickness(1, 1, 1, 2);
            key.Background = ThemeManager.FromHex(ThemeManager.IsDark ? "#323232" : "#FFFFFF");
            key.SetResourceReference(Border.BorderBrushProperty, ThemeKeys.ControlStroke);
            key.Effect = new DropShadowEffect { BlurRadius = 3, ShadowDepth = 1, Opacity = 0.14 };
            TextBlock tb = Text(text, 13, false, true);
            tb.HorizontalAlignment = HorizontalAlignment.Center;
            tb.VerticalAlignment = VerticalAlignment.Center;
            key.Child = tb;
            return key;
        }

        public static UIElement Spacer(double height)
        {
            Border b = new Border();
            b.Height = height;
            return b;
        }

        public static Button Button(string text, bool accent, bool danger, bool ghost)
        {
            Button button = new Button();
            button.Content = text;
            if (accent) button.SetResourceReference(FrameworkElement.StyleProperty, StyleAccentButton);
            else if (danger) button.SetResourceReference(FrameworkElement.StyleProperty, StyleDangerButton);
            else if (ghost) button.SetResourceReference(FrameworkElement.StyleProperty, StyleGhostButton);
            return button;
        }

        #endregion
    }
}
