using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using MediaTools.Core.Theme;

namespace MediaTools.App.Dialogs
{
    /// <summary>对话框语义色。决定标题左侧图标的画刷与形状。</summary>
    public enum DialogKind
    {
        Info,
        Warning,
        Error,
        Success
    }

    /// <summary>
    /// Win11 ContentDialog 形态的模态对话框（2026-10-19 新增）。
    ///
    /// <b>为什么不用 System.Windows.MessageBox</b>：它是 Win32 的经典消息框 ——
    /// 系统字体、方角、按钮风格停留在 Win7，和本应用其它部分放在一起像两个时代。
    /// Win11 原生应用一律用 ContentDialog：遮罩压暗 + 圆角卡片 + 右下角按钮。
    ///
    /// <b>为什么是「盖住 Owner 的透明宿主窗 + 居中卡片」而不是「小窗 + DWM 背板」</b>：
    /// ContentDialog 的两个识别特征是**遮罩**和**居中卡片**。DWM 背板（Mica）只能给
    /// 整个窗口用，做不出「只暗背景、不暗卡片」的效果；而用 AllowsTransparency 的宿主
    /// 窗一次就能拿到遮罩 + 卡片阴影，且卡片本身是不透明表面（Brush.Bg.Card），
    /// 不依赖 Mica —— 因此这里不违反「Mica 窗口禁止 AllowsTransparency」那条红线
    /// （红线针对的是主窗口，主窗口仍然走 DWM 背板）。
    ///
    /// <b>宿主尺寸</b>：宽高取 Owner 的 ActualWidth/ActualHeight + CenterOwner，
    /// 两者都是 DIP，跨 DPI 不需要换算；比 GetWindowRect 少一次 P/Invoke 和一次缩放。
    /// </summary>
    public static class FluentDialog
    {
        /// <summary>Win11 ContentDialog 的宽度上限（320–548）。</summary>
        private const double MaxDialogWidth = 548;

        /// <summary>单按钮提示框。无返回值。</summary>
        public static void Notify(string title, string message, DialogKind kind = DialogKind.Info)
        {
            ShowCore(title, BuildMessage(message), "确定", null, null, kind, MaxDialogWidth);
        }

        /// <summary>双按钮确认框。返回 true 表示点了主按钮（或按了回车）。</summary>
        public static bool Confirm(string title, string message, string primaryText = "确定",
            string secondaryText = "取消", DialogKind kind = DialogKind.Info)
        {
            return ShowCore(title, BuildMessage(message), primaryText, secondaryText, null, kind, MaxDialogWidth);
        }

        /// <summary>
        /// 自定义内容对话框（内容由调用方构造）。commit 返回 false 时不关闭
        /// （例如校验没通过），返回 true 或为 null 时关闭并返回 true。
        /// </summary>
        /// 说明：最后一个参数 configure 是「宿主构造完成、ShowDialog 之前」的钩子
        /// （宿主窗 + 主按钮）。调用方用它挂「双击列表项等同点主按钮」这类交互 ——
        /// 主按钮的点击逻辑只有一份，双击只需 RaiseEvent(Click)，不必把 commit 抄一遍。
        public static bool ShowCustom(string title, UIElement content, string primaryText,
            string secondaryText, Func<bool> commit, DialogKind kind = DialogKind.Info,
            Action<Window, Button> configure = null)
        {
            return ShowCore(title, content, primaryText, secondaryText, commit, kind, 760, configure);
        }

        private static TextBlock BuildMessage(string message)
        {
            TextBlock body = Fluent.Text(message, 14, true, false);
            body.Margin = new Thickness(0, 12, 0, 0);
            return body;
        }

        private static bool ShowCore(string title, UIElement content, string primaryText,
            string secondaryText, Func<bool> commit, DialogKind kind, double maxWidth,
            Action<Window, Button> configure = null)
        {
            Window owner = ResolveOwner();
            Window host = BuildHost(owner);
            bool accepted = false;

            // ---- 卡片 ----
            Border card = new Border();
            card.SetResourceReference(Border.BackgroundProperty, "Brush.Bg.Card");
            card.SetResourceReference(Border.BorderBrushProperty, "Brush.Stroke.Card");
            card.BorderThickness = Fluent.TokenThickness("Thickness.Stroke", new Thickness(1));
            card.CornerRadius = new CornerRadius(8);
            card.Padding = new Thickness(24);
            card.MaxWidth = maxWidth;
            // 四周 24：长文案把卡片撑高时不至于贴住宿主边缘（ContentDialog 也是这个留白）。
            card.Margin = new Thickness(24);
            card.HorizontalAlignment = HorizontalAlignment.Center;
            card.VerticalAlignment = VerticalAlignment.Center;
            // 阴影：ContentDialog 是浮起来的层，必须有投影；x:Shared="False" 的令牌
            // 每次取用都是新实例，可以安全地挂在这里（契约 A6 只禁止常驻全页）。
            card.Effect = LookupEffect("Shadow.Flyout");

            Grid body = new Grid();
            body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // ---- 标题行：语义图标 + 标题 ----
            StackPanel header = new StackPanel();
            header.Orientation = Orientation.Horizontal;
            header.Margin = new Thickness(0, 0, 0, 4);

            System.Windows.Shapes.Path icon = Fluent.Icon(IconKeyFor(kind), Fluent.StyleIcon);
            icon.Width = 20;
            icon.Height = 20;
            icon.Margin = new Thickness(0, 2, 12, 0);
            icon.VerticalAlignment = VerticalAlignment.Top;
            icon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, BrushKeyFor(kind));
            header.Children.Add(icon);

            TextBlock heading = Fluent.Text(title ?? string.Empty, 20, false, true);
            heading.VerticalAlignment = VerticalAlignment.Center;
            header.Children.Add(heading);

            Grid.SetRow(header, 0);
            body.Children.Add(header);

            Grid.SetRow(content, 1);
            // 内容与标题之间留 8：ContentDialog 的标题/正文间距就是 8。
            FrameworkElement contentElement = content as FrameworkElement;
            if (contentElement != null) contentElement.Margin = new Thickness(0, 8, 0, 0);
            body.Children.Add(content);

            // ---- 按钮行：次要在左、主要在右（Win11 顺序）----
            StackPanel actions = new StackPanel();
            actions.Orientation = Orientation.Horizontal;
            actions.HorizontalAlignment = HorizontalAlignment.Right;
            actions.Margin = new Thickness(0, 24, 0, 0);

            double gap = Fluent.TokenDouble("Space.ControlGap", 8);
            Button primary = Fluent.Button(primaryText, true, false, false);
            AutomationProperties.SetName(primary, primaryText);
            primary.Click += delegate
            {
                if (commit != null && !commit()) return;
                accepted = true;
                host.DialogResult = true;
                host.Close();
            };

            if (!string.IsNullOrEmpty(secondaryText))
            {
                Button secondary = Fluent.Button(secondaryText, false, false, true);
                AutomationProperties.SetName(secondary, secondaryText);
                secondary.Margin = new Thickness(0, 0, gap, 0);
                secondary.Click += delegate
                {
                    accepted = false;
                    host.DialogResult = false;
                    host.Close();
                };
                actions.Children.Add(secondary);
            }

            actions.Children.Add(primary);
            Grid.SetRow(actions, 2);
            body.Children.Add(actions);

            card.Child = body;
            host.Content = card;

            // 回车 = 主按钮，Esc = 取消。挂在宿主上（冒泡能收到卡片里的按键）。
            host.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Escape)
                {
                    e.Handled = true;
                    accepted = false;
                    host.DialogResult = false;
                    host.Close();
                }
            };
            host.Loaded += delegate { primary.Focus(); };
            if (configure != null) configure(host, primary);

            host.ShowDialog();
            return accepted;
        }

        /// <summary>
        /// 构造遮罩宿主：铺满 Owner、半透明 Smoke 底、无边框、不进任务栏。
        /// Owner 为空（启动早期异常）时退化成居中固定尺寸窗口 —— 此时没有遮罩，
        /// 但对话框本身仍然可用，不会因为「找不到主窗口」而吞掉错误提示。
        /// </summary>
        private static Window BuildHost(Window owner)
        {
            Window host = new Window();
            host.WindowStyle = WindowStyle.None;
            host.AllowsTransparency = true;
            host.ShowInTaskbar = false;
            host.ResizeMode = ResizeMode.NoResize;
            host.Background = Brushes.Transparent;
            host.FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI");
            host.FontSize = 14;
            host.UseLayoutRounding = true;

            if (owner != null && owner.IsLoaded)
            {
                host.Owner = owner;
                host.WindowStartupLocation = WindowStartupLocation.CenterOwner;
                host.Width = Math.Max(owner.ActualWidth, 480);
                host.Height = Math.Max(owner.ActualHeight, 360);
                // 遮罩铺在宿主上（而不是卡片上）：卡片不透明，遮罩只负责压暗背景。
                host.Background = LookupBrush("Brush.Smoke");
            }
            else
            {
                host.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                host.SizeToContent = SizeToContent.WidthAndHeight;
                host.Background = Brushes.Transparent;
            }

            return host;
        }

        private static Window ResolveOwner()
        {
            try
            {
                Application app = Application.Current;
                if (app == null) return null;
                Window main = app.MainWindow;
                if (main != null && main.IsLoaded) return main;
                foreach (Window w in app.Windows)
                {
                    if (w.IsVisible && w.IsLoaded) return w;
                }
            }
            catch
            {
                // 主题/窗口尚未初始化时静默降级：对话框仍可显示，不能因为取 Owner 抛异常
                // 把「要提示用户的那件事」本身弄丢。
            }
            return null;
        }

        private static string IconKeyFor(DialogKind kind)
        {
            switch (kind)
            {
                case DialogKind.Warning:
                case DialogKind.Error:
                    return "Geo.Icon.Warn";
                case DialogKind.Success:
                    return "Geo.Icon.Check";
                default:
                    return "Geo.Icon.Info";
            }
        }

        private static string BrushKeyFor(DialogKind kind)
        {
            switch (kind)
            {
                case DialogKind.Warning:
                    return "Brush.Warning";
                case DialogKind.Error:
                    return "Brush.Danger";
                case DialogKind.Success:
                    return "Brush.Success";
                default:
                    return "Brush.Accent";
            }
        }

        private static Brush LookupBrush(string key)
        {
            object value = Application.Current == null ? null : Application.Current.Resources[key];
            return value as Brush ?? Brushes.Black;
        }

        private static Effect LookupEffect(string key)
        {
            object value = Application.Current == null ? null : Application.Current.Resources[key];
            Effect effect = value as Effect;
            return effect ?? new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 16,
                ShadowDepth = 8,
                Direction = 270,
                Opacity = 0.16
            };
        }
    }
}
