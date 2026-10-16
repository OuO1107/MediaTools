using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MediaTools.Core.Theme
{
    /// <summary>
    /// 轨 A（Themes/*.xaml）的薄适配层。<b>本类不再定义任何样式</b>。
    ///
    /// 改造前这里有 595 行，用 FrameworkElementFactory 在 C# 里把卡片 / 按钮 /
    /// 开关 / 输入框 / 列表的样式重建了一遍，与 Themes/*.xaml 构成两套并行的真相。
    /// 现在样式只有 XAML 一个来源，本类只做三件事：
    ///   1. 把 C# 构造出来的元素挂上轨 A 的具名样式（按 Key 查 Application.Resources）；
    ///   2. 组合布局（标题 + 内容 的卡片骨架、图标 + 文案 + 按钮 的提示条）；
    ///   3. 供四个 View 复用的文本 / 按钮 / 分隔线等小构件。
    ///
    /// 所有颜色与尺寸都来自 {DynamicResource} 令牌，切主题自动刷新，本类不含色值。
    ///
    /// 关于 EnsureStyles：轨 A 已经提供了全部隐式样式（Button / TextBox / CheckBox /
    /// ComboBox / ProgressBar / ScrollBar）与具名样式，本方法保留只是为了兼容
    /// <b>调用方</b>——它现在只做一次「轨 A 是否已挂载」的自检，不再写任何资源。
    /// 原因见架构约定 13：往 Application.Resources 的本地字典写隐式样式会完全盖住
    /// MergedDictionaries，把 XAML 那套变成白做。
    ///
    /// 类型选择的硬约束（决策 A）：
    ///   Card / Stat / KeyCap / Row 返回 Border，而轨 A 的 Card / StatCard / HotkeyKey
    ///   是 ContentControl（因为要 hover 抬升，RenderTransform 必须写在模板内部）。
    ///   ContentControl 的样式套不到 Border 上，所以轨 A 另有一份等规格的 Border 宿主：
    ///   CardShell / StatShell / HotkeyKeyShell / HotkeyKeyGhostShell。
    ///   同一批令牌、同一套视觉，只是宿主类型不同。
    /// </summary>
    public static class Fluent
    {
        // ---------------------------------------------------------------- 尺寸常量
        // 这三个常量是轨 A 圆角三档的镜像，仅供调用方做非样式用途的几何计算
        // （例如按圆角推算裁剪区域）。样式本身一律走 {DynamicResource Radius.*}。

        public const double RadiusControl = 4;
        public const double RadiusCard = 8;
        public const double RadiusLayer = 12;

        // ---------------------------------------------------------------- 样式 Key
        // 与 Themes/Layout.xaml、Themes/Controls.xaml 里的 x:Key 一一对应。
        // 放在这里是为了让调用方读代码时能直接看到「这个构件对应轨 A 哪个样式」。

        public const string StyleCard = "CardShell";
        public const string StyleStat = "StatShell";
        public const string StyleKeyCap = "HotkeyKeyShell";
        public const string StyleKeyCapGhost = "HotkeyKeyGhostShell";
        public const string StyleSegmented = "Segmented";
        public const string StyleSegmentItem = "SegmentItem";
        public const string StyleAccentButton = "ButtonAccent";
        public const string StyleDangerButton = "ButtonDanger";
        public const string StyleGhostButton = "ButtonGhost";
        public const string StyleNavItem = "ListOptionItem";
        public const string StylePill = "Pill";

        public const string StyleTableList = "TableList";
        public const string StyleTableRowItem = "TableRowItem";
        // 没有 StyleTableGridView：GridView 不是 FrameworkElement，WPF 硬禁止在它上面
        // 定义 Style。表头样式通过给 GridView 实例赋 ColumnHeaderContainerStyle 实现。
        public const string StyleTableHeaderCell = "TableHeaderCell";
        public const string StyleTableHeaderCellNum = "TableHeaderCellNum";
        public const string StyleListBox = "ListOptions";

        public const string StyleTextPageTitle = "Text.PageTitle";
        public const string StyleTextPageDesc = "Text.PageDesc";
        public const string StyleTextCardTitle = "Text.CardTitle";
        public const string StyleTextCardSub = "Text.CardSub";
        public const string StyleTextStatValue = "Text.StatValue";
        public const string StyleTextStatKey = "Text.StatKey";
        public const string StyleTextMono = "Text.Mono";
        public const string StyleTextRowTitle = "Text.RowTitle";
        public const string StyleTextRowDesc = "Text.RowDesc";
        public const string StyleProgressStatus = "ProgressStatus";
        public const string StyleProgressPercent = "ProgressPercent";
        public const string StyleTableCell = "TableCell";
        public const string StyleTableCellStrong = "TableCellStrong";
        public const string StyleTableCellNum = "TableCellNum";
        public const string StyleTableCellMuted = "TableCellMuted";

        // GridView 单元格模板：GridViewCell 是 WPF 内部类型无法写样式，
        // 「数字列右对齐」只能靠每列挂一个 CellTemplate，模板本身归轨 A 管。
        public const string StyleTableCellTemplate = "TableCellTemplate";
        public const string StyleTableCellNumTemplate = "TableCellNumTemplate";
        public const string StyleTableCellMutedTemplate = "TableCellMutedTemplate";

        public const string StyleInfoBar = "InfoBar";
        public const string StyleInfoBarWarn = "InfoBarWarn";
        public const string StyleInfoBarError = "InfoBarError";
        public const string StylePillOk = "PillOk";
        public const string StylePillWarn = "PillWarn";
        public const string StylePillIdle = "PillIdle";
        public const string StylePillError = "PillError";
        public const string StyleNavBadge = "NavBadge";
        public const string StyleNavCaption = "NavCaption";
        // 说明：StyleLogView / StyleLogLine* 与 StyleTextCardHint / StyleTextFieldDesc /
        // StyleTextFieldLabel 这 8 个常量已随其指向的样式一起删除 —— 那些样式在
        // Themes/Layout.xaml 里被判定为 0 引用并清理掉了。保留悬空常量是陷阱：
        // 调用方拿到常量、LookupStyle 返回 null、ApplyStyle 抛异常或静默无样式。
        public const string StyleLogBox = "LogBox";
        public const string StyleDropZone = "DropZone";
        public const string StyleDropZoneDragOver = "DropZoneDragOver";
        public const string StyleToast = "Toast";

        // 图标（外观在 Controls.xaml，几何在 Icons.xaml）
        public const string StyleIcon = "Icon";
        public const string StyleIconNav = "NavItemIcon";
        public const string StyleIconLarge = "IconLarge";

        // ---------------------------------------------------------------- 资源查找

        /// <summary>
        /// 系统是否启用了高对比度。高对比度下必须换用 Themes/HighContrast.xaml，
        /// 因为 Light/Dark 里的不透明硬编码色会完全覆盖 WPF 的系统高对比度回退。
        ///
        /// <b>交接点（留给编排者，本批不改 ThemeLoader.cs）</b>：
        ///   ThemeLoader.Attach 需要改为 —— 若 <see cref="HighContrastEnabled"/> 为 true，
        ///   索引 1 挂 Themes/HighContrast.xaml 而不是 Light|Dark.xaml；
        ///   ThemeLoader.SetTheme 也要相应处理：高对比度优先于深浅色，
        ///   即高对比度生效期间 SetTheme 不应把索引 1 换成 Light/Dark。
        ///   ThemeLoader.ApplySystemAccent 同理要跳过 —— 它会往索引 1 写强调色令牌，
        ///   而 HighContrast.xaml 的强调色必须保持系统高亮色，不能被系统强调色覆盖。
        ///
        /// 本属性只做只读探测，不写任何资源；XAML 侧读不到 SystemParameters
        /// （它是 CLR 静态属性，不是依赖属性），所以探测只能由 C# 提供。
        /// </summary>
        public static bool HighContrastEnabled
        {
            get { return SystemParameters.HighContrast; }
        }

        /// <summary>
        /// 兼容性入口。轨 A 挂载后，隐式样式与具名样式都已就位，本方法不再注册任何东西。
        ///
        /// useXamlLayer 保留是为了不改变调用方的语义：调用方（App.OnStartup）传 true
        /// 表示「Themes/*.xaml 已经挂上」。这里做一次自检 —— 万一调用顺序错了
        /// （没先Attach 就 EnsureStyles），这里能立刻发现，而不是等到页面白板一片。
        /// </summary>
        public static void EnsureStyles(bool useXamlLayer = false)
        {
            if (!useXamlLayer)
            {
                // 旧签名允许调用方要求「不挂 XAML 层」。本轮起轨 A 是唯一来源，
                // 没有 XAML 层就没有样式可言，所以这里不再回落到 C# 重建。
                return;
            }

            ResourceDictionary resources = Application.Current == null ? null : Application.Current.Resources;
            if (resources == null || resources.MergedDictionaries.Count == 0)
            {
                throw new InvalidOperationException(
                    "EnsureStyles(true) 必须在 ThemeLoader.Attach() 之后调用：轨 A 的样式字典尚未挂载。");
            }
        }

        /// <summary>按 Key 取轨 A 的具名样式；取不到返回 null（由调用方决定回落）。</summary>
        public static Style LookupStyle(string key)
        {
            ResourceDictionary resources = Application.Current == null ? null : Application.Current.Resources;
            if (resources == null || key == null) return null;
            return resources[key] as Style;
        }

        /// <summary>按 Key 取轨 A 的 DataTemplate（表格单元格模板等）；取不到返回 null。</summary>
        public static DataTemplate LookupDataTemplate(string key)
        {
            ResourceDictionary resources = Application.Current == null ? null : Application.Current.Resources;
            if (resources == null || key == null) return null;
            return resources[key] as DataTemplate;
        }

        /// <summary>套用轨 A 具名样式。样式缺失时抛异常而不是静默返回无样式控件 ——
        /// 视觉走样比启动崩溃更难排查。</summary>
        private static void ApplyStyle(FrameworkElement element, string key)
        {
            Style style = LookupStyle(key);
            if (style == null)
            {
                throw new InvalidOperationException(
                    "轨 A 样式缺失：" + key + "。请确认 ThemeLoader.Attach() 已执行，"
                    + "且 Themes/Layout.xaml / Controls.xaml 里有这个 x:Key。");
            }
            element.Style = style;
        }

        // ---------------------------------------------------------------- 文本构件

        /// <summary>
        /// 通用文本块。size / secondary / bold 由调用方给，其余排版属性（字体、行高、
        /// 文本装饰）跟随轨 A 的 Text.* 样式基线，避免这里再抄一份字体设定。
        /// </summary>
        public static TextBlock Text(string value, double size, bool secondary, bool bold)
        {
            TextBlock text = new TextBlock();
            text.Text = value ?? string.Empty;
            text.FontSize = size;
            text.TextWrapping = TextWrapping.Wrap;
            if (bold) text.FontWeight = FontWeights.SemiBold;
            if (secondary)
            {
                text.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text.Secondary");
            }
            else
            {
                text.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text.Primary");
            }
            return text;
        }

        public static TextBlock Title(string value)
        {
            TextBlock text = Text(value, FontSizeH1, false, true);
            Style style = LookupStyle(StyleTextPageTitle);
            if (style != null) text.Style = style;
            return text;
        }

        public static TextBlock CardTitle(string value)
        {
            TextBlock text = Text(value, FontSizeH2, false, true);
            Style style = LookupStyle(StyleTextCardTitle);
            if (style != null) text.Style = style;
            return text;
        }

        public static TextBlock Caption(string value)
        {
            return Text(value, FontSizeCaption, true, false);
        }

        /// <summary>次级说明正文（可换行，13px）。</summary>
        public static TextBlock Hint(string value)
        {
            TextBlock text = Text(value, FontSizeSmall, true, false);
            Style style = LookupStyle(StyleTextCardSub);
            if (style != null) text.Style = style;
            return text;
        }

        // 与 Tokens.xaml 的 FontSize.* 保持一致。写在代码里是因为这些值要参与
        // 布局计算（如统计块数值的行高），不能依赖资源查找在构造期可用。
        private const double FontSizeH1 = 26;
        private const double FontSizeH2 = 15;
        private const double FontSizeBody = 14;
        private const double FontSizeSmall = 13;
        private const double FontSizeCaption = 12;
        private const double FontSizeDisplay = 22;

        // ---------------------------------------------------------------- 容器构件

        /// <summary>
        /// 卡片：标题（左）+ 副说明（右，贴标题同一行的右端）+ 内容。
        /// 套轨 A 的 CardShell —— hover 抬升 -2px、描边染 34% 强调色。
        /// </summary>
        public static Border Card(string title, string subtitle, UIElement content)
        {
            Border card = new Border();
            ApplyStyle(card, StyleCard);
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

        /// <summary>
        /// 统计块。
        ///
        /// <b>反射契约（决策 A 的硬约束，勿改）</b>：SorterView 用
        ///   (TextBlock)((StackPanel)card.Child).Children[1]
        /// 取数值 TextBlock 做实时刷新。所以 .Child 必须是 StackPanel，
        /// Children[0] 是标题、Children[1] 必须是那个数值 TextBlock。
        /// </summary>
        public static Border Stat(string label, string value)
        {
            Border card = new Border();
            ApplyStyle(card, StyleStat);

            StackPanel panel = new StackPanel();
            TextBlock key = Text(label, FontSizeCaption, true, false);
            Style keyStyle = LookupStyle(StyleTextStatKey);
            if (keyStyle != null) key.Style = keyStyle;
            panel.Children.Add(key);

            TextBlock number = Text(value, FontSizeDisplay, false, true);
            Style valueStyle = LookupStyle(StyleTextStatValue);
            if (valueStyle != null) number.Style = valueStyle;
            panel.Children.Add(number);

            card.Child = panel;
            return card;
        }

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
                control.Margin = new Thickness(16, 0, 0, 0);
                Grid.SetColumn(control, 1);
                grid.Children.Add(control);
            }

            Border wrap = new Border();
            wrap.Padding = new Thickness(0, 12, 0, 12);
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
            bar.Margin = new Thickness(0, 0, 0, 16);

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
            icon.Margin = new Thickness(0, 0, 12, 0);
            icon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, brushKey);
            Grid.SetColumn(icon, 0);
            grid.Children.Add(icon);

            TextBlock text = Text(message, FontSizeSmall, false, false);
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

        /// <summary>状态徽标。kind = "ok" / "warn" / "error" / "idle"（默认 idle）。</summary>
        public static Border Pill(string text, string kind)
        {
            string styleKey = StylePillIdle;
            if (kind == "ok") styleKey = StylePillOk;
            else if (kind == "warn") styleKey = StylePillWarn;
            else if (kind == "error") styleKey = StylePillError;

            Border pill = new Border();
            ApplyStyle(pill, styleKey);
            TextBlock label = Text(text, 11, false, true);
            label.TextWrapping = TextWrapping.NoWrap;
            pill.Child = label;
            return pill;
        }

        /// <summary>
        /// 键帽：34px 方块 / 圆角 4 / 2px 下边框，套轨 A 的 HotkeyKeyShell。
        /// 文字为空时用 HotkeyKeyGhostShell（虚线占位），与轨 A 的 HotkeyKeyGhost 对齐。
        /// </summary>
        public static Border KeyCap(string text)
        {
            bool empty = string.IsNullOrEmpty(text);
            Border key = new Border();
            ApplyStyle(key, empty ? StyleKeyCapGhost : StyleKeyCap);

            TextBlock label = Text(text ?? string.Empty, 13, false, true);
            label.HorizontalAlignment = HorizontalAlignment.Center;
            label.VerticalAlignment = VerticalAlignment.Center;
            label.TextWrapping = TextWrapping.NoWrap;
            key.Child = label;
            return key;
        }

        /// <summary>固定高度间隔。宽度撑满，让 StackPanel 纵向排列时生效。</summary>
        public static UIElement Spacer(double height)
        {
            Border spacer = new Border();
            spacer.Height = height;
            return spacer;
        }

        /// <summary>
        /// 按钮。accent / danger / ghost 三个变体对应轨 A 的 ButtonAccent /
        /// ButtonDanger / ButtonGhost；都不传就是轨 A 的隐式 Button 样式。
        /// 用 SetResourceReference 而不是直接赋 Style —— 这样主题字典整体替换后
        /// 样式引用仍然有效（ARCH 约定：切主题只换 MergedDictionaries[1]）。
        /// </summary>
        public static Button Button(string text, bool accent, bool danger, bool ghost)
        {
            Button button = new Button();
            button.Content = text;
            if (accent) button.SetResourceReference(FrameworkElement.StyleProperty, StyleAccentButton);
            else if (danger) button.SetResourceReference(FrameworkElement.StyleProperty, StyleDangerButton);
            else if (ghost) button.SetResourceReference(FrameworkElement.StyleProperty, StyleGhostButton);
            return button;
        }

        /// <summary>
        /// 分段控件（轨 A 的 Segmented + SegmentItem）。用于「二选一/三选一」这类
        /// 选项少、不需要下拉的场景 —— 原型里的「识别模式」「主题」都是它。
        ///
        /// 为什么不用 ComboBox：下拉把当前值藏起来，用户得点开才知道选了什么；
        /// 分段把所有选项平铺，选中态一目了然，且两个选项时比下拉少一次点击。
        ///
        /// 返回 ListBox 而非自定义控件：轨 A 的 Segmented 样式本身就是
        /// ListBox + 横向 StackPanel 的模板，套上样式即可，不需要额外类型。
        /// 调用方通过 <c>ListBox.SelectedIndex</c> 读写当前值。
        /// </summary>
        public static ListBox SegmentedListBox(string[] items, int selectedIndex)
        {
            ListBox box = new ListBox();
            box.SetResourceReference(FrameworkElement.StyleProperty, StyleSegmented);
            foreach (string item in items) box.Items.Add(item);
            if (selectedIndex >= 0 && selectedIndex < items.Length)
            {
                box.SelectedIndex = selectedIndex;
            }
            else if (items.Length > 0)
            {
                box.SelectedIndex = 0;
            }
            return box;
        }

        /// <summary>
        /// 侧栏徽标（轨 A 的 NavBadge）：强调色底 + 强调色字 + 胶囊圆角。
        /// 宽度自适应内容，垂直居中（原型里是 margin-left:auto 靠右）。
        ///
        /// 这里<b>不能</b>复用 Text()：它会无条件写 FontSize，而 FontSize 的合法
        /// 下限是 1，传 0 / 传 double.NaN 都会抛 ArgumentException
        /// （"不是属性 FontSize 的有效值"），ClearValue 也救不回来 ——
        /// 异常在赋值那一刻就抛了。所以直接建 TextBlock，字号由
        /// NavBadge 样式的 TextElement.FontSize（11px）经继承链下发。
        /// </summary>
        public static Border NavBadge(string text)
        {
            Border badge = new Border();
            ApplyStyle(badge, StyleNavBadge);
            TextBlock label = new TextBlock();
            label.Text = text ?? string.Empty;
            label.FontWeight = FontWeights.SemiBold;
            label.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Accent");
            badge.Child = label;
            return badge;
        }

        /// <summary>
        /// 轻提示（轨 A 的 Toast 样式）。返回的元素需要挂到一个浮层容器里，
        /// 容器建议是覆盖整个窗口的 Grid（MainWindow.ToastLayer 就是）。
        /// 3.2s 后自动淡出并自行移除，调用方只管 Show。
        /// </summary>
        public static ContentControl Toast(string message)
        {
            ContentControl toast = new ContentControl();
            ApplyStyle(toast, StyleToast);

            StackPanel panel = new StackPanel();
            panel.Orientation = Orientation.Horizontal;
            panel.Children.Add(Icon("Geo.Icon.Check", StyleIcon));
            panel.Children.Add(Text(message, FontSizeSmall, false, false));
            toast.Content = panel;
            return toast;
        }

        // ---------------------------------------------------------------- 图标

        /// <summary>
        /// 矢量图标。geometryKey 传 Themes/Icons.xaml 里的 x:Key（如 "Geo.Icon.Sorter"）。
        ///
        /// 用法：<c>Fluent.Icon("Geo.Icon.Sorter", Fluent.StyleIconNav)</c>。
        /// 几何资源与主题无关（纯 PathGeometry，不含颜色），
        /// 所以切主题时图标不需要重建，只有 Stroke 会跟着 DynamicResource 变。
        ///
        /// 返回类型写 System.Windows.Shapes.Path 全名：这个文件所在工程引用了
        /// System.IO，写裸 Path 会命中 System.IO.Path 而报 CS0246。
        /// </summary>
        public static System.Windows.Shapes.Path Icon(string geometryKey, string styleKey)
        {
            System.Windows.Shapes.Path path = new System.Windows.Shapes.Path();
            Style style = LookupStyle(styleKey);
            if (style != null) path.Style = style;

            Geometry geometry = LookupResource(geometryKey) as Geometry;
            if (geometry == null)
            {
                throw new InvalidOperationException(
                    "图标几何缺失：" + geometryKey + "。请确认 Themes/Icons.xaml 里有这个 x:Key。");
            }
            path.Data = geometry;
            return path;
        }

        /// <summary>从 Application 资源里按 Key 取对象，取不到返回 null（不抛）。</summary>
        private static object LookupResource(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            ResourceDictionary resources = Application.Current != null
                ? Application.Current.Resources
                : null;
            return resources != null ? resources[key] : null;
        }

        // ---------------------------------------------------------------- 令牌读取（C# 侧）

        /// <summary>
        /// 读轨 A 的 <see cref="Thickness"/> 令牌（如 <c>Padding.Page</c>）。
        ///
        /// <b>为什么需要它</b>：改造前 C# 侧完全绕开了令牌 —— 四个 View 各自写
        /// <c>new Thickness(0, 0, 24, 32)</c>，而 Tokens.xaml 里的 <c>Padding.Page</c>
        /// 写的是另一个值，于是「令牌是唯一来源」这句话只对 XAML 部分成立。
        /// 有了这个入口，C# 与 XAML 读的是同一份值。
        ///
        /// 取不到时回落 fallback 而不是抛异常：令牌缺失不该让页面构造失败
        /// （与 <see cref="ApplyStyle"/> 的「样式缺失要抛」不同 —— 那是设计期契约，
        /// 而这里的 fallback 让「令牌还没挂上」也能跑起来）。
        /// </summary>
        public static Thickness TokenThickness(string key, Thickness fallback)
        {
            object value = LookupResource(key);
            return value is Thickness ? (Thickness)value : fallback;
        }

        /// <summary>读轨 A 的 double 令牌（如 <c>Size.NavWidth</c>）。取不到时回落 fallback。</summary>
        public static double TokenDouble(string key, double fallback)
        {
            object value = LookupResource(key);
            if (value is double) return (double)value;
            // XAML 里用 <sys:Double> 声明，加载后就是 double；这里兼容一下 int 声明的情况
            if (value is int) return (int)value;
            return fallback;
        }

        // ---------------------------------------------------------------- 轨道 A 便捷套用

        /// <summary>给已有元素套轨 A 的具名样式（供 View 内部按需使用）。</summary>
        public static void Style(FrameworkElement element, string styleKey)
        {
            ApplyStyle(element, styleKey);
        }

        /// <summary>
        /// 给 GridView 挂轨 A 的表头容器样式。
        ///
        /// 单独开一个方法是因为 GridView 继承 ListViewBase 而不是 FrameworkElement：
        /// 既没有 Style 属性（不能走 <see cref="Style"/>），
        /// 也接受不了任何 FrameworkElement 属性（实测 MC4005）。
        /// 它唯一能接的样式入口就是 ColumnHeaderContainerStyle。
        /// </summary>
        public static void StyleGridView(GridView view, string headerStyleKey)
        {
            Style style = LookupStyle(headerStyleKey);
            if (style == null)
            {
                throw new InvalidOperationException(
                    "轨 A 样式缺失：" + headerStyleKey + "。请确认 Themes/Controls.xaml 里有这个 x:Key。");
            }
            view.ColumnHeaderContainerStyle = style;
        }

        /// <summary>等宽日志 / 路径文本（对应轨 A 的 Text.Mono）。</summary>
        public static TextBlock Mono(string value)
        {
            TextBlock text = Text(value, 12, true, false);
            Style style = LookupStyle(StyleTextMono);
            if (style != null) text.Style = style;
            return text;
        }

        /// <summary>页面副标题（对应轨 A 的 Text.PageDesc）。</summary>
        public static TextBlock PageDesc(string value)
        {
            TextBlock text = Text(value, FontSizeSmall, true, false);
            Style style = LookupStyle(StyleTextPageDesc);
            if (style != null) text.Style = style;
            return text;
        }
    }
}