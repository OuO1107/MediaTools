using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shell;
using System.Collections.Specialized;
using System.Text;
using System.Windows.Interop;
using MediaTools.Core.Theme;
using MediaTools.Core.Logging;
using MediaTools.App.Views;

namespace MediaTools.App
{
    /// <summary>
    /// 主壳。左侧 248px 单级导航 + 右侧内容区。
    /// 托盘、自启、单实例、快捷键路由都由这里统一收口，模块不再各自注册。
    /// </summary>
    public class MainWindow : Window
    {
        public static MainWindow Instance { get; private set; }

        private readonly AppContext _context;

        // 工厂与实例分离：构造函数里只登记「怎么造」，不造；首次导航到某页时才 new。
        // 改造前只有一个 Dictionary<string, UIElement>，构造函数里一次性 new 出 4 个页面 ——
        // 用户启动后只看得到 sorter，却付了 4 棵视觉树的构建成本（483+272+518+328 行构造逻辑）。
        private readonly Dictionary<string, Func<UIElement>> _pageFactories = new Dictionary<string, Func<UIElement>>();
        private readonly Dictionary<string, UIElement> _pages = new Dictionary<string, UIElement>();

        // 4 个页面的常驻宿主：全部 Children.Add 进来叠放，切页只切 Visibility。
        private readonly Grid _pageHost;

        private readonly ListBox _nav;
        private readonly ListBox _appNav;
        private readonly Border _contentHost;
        private readonly Border _bossBadge;
        private readonly StackPanel _toastLayer;
        // 每条 toast 的定时器：用来在「超过 3 条、提前移除最旧 toast」时同步 Stop 掉它的 timer。
        // 改造前 timer 只在 Tick 里 Stop，被提前挤出视觉树的那条 timer 会一直跑到到期，
        // 再对一个已经不在树上的元素空转回调。
        private readonly Dictionary<ContentControl, System.Windows.Threading.DispatcherTimer> _toastTimers =
            new Dictionary<ContentControl, System.Windows.Threading.DispatcherTimer>();
        // 系统「减少动效」开关统一读 App.AnimationsEnabled（F-01 起 App 订阅
        // SystemParameters.StaticPropertyChanged 动态刷新）。本类曾自带一份
        // static readonly 启动快照，会话中改系统动画开关后两套开关行为不一致，已删。

        // 契约 §4 响应式基线：窗口宽 <1080px 折叠为 64px 图标栏，≥1080 恢复 248
        //（Size.NavWidth 令牌）。Tokens.xaml 没有「折叠宽」与「断点」这两个键，
        // 红线 A7 禁止自造资源键，故用类内常量承载并在此标注出处 ——
        // 改契约基线时两处一起改。
        private const double CollapsedNavWidth = 64;
        private const double ResponsiveBreakpoint = 1080;
        // 折叠态图标左右留白：64 - 8×2（navBorder 边距）- 12×2（导航项内边距）= 24 内容宽，
        // (24 - 18 图标)/2 = 3，让 18px 图标在 64px 轨道里居中（竖条仍贴左缘）。
        private const double CollapsedIconInset = 3;

        // 折叠态要动的导航三部件：项（ToolTip）、标签（淡入淡出）、图标盒（边距）。
        // 集中登记而不是到时候用 VisualTreeHelper 现场找 —— 导航项是代码构造、
        // 结构固定，但现场找会把「结构约定」藏进查找代码，BuildNavItem 一改
        // 布局顺序就静默失效，且报错点在动画里、离出错原因很远。
        private readonly List<NavItemParts> _navItems = new List<NavItemParts>();
        private ColumnDefinition _navColumn;
        // 侧栏两态（2026-10-19 第三版）：展开(248) / 紧凑(64，只剩图标)。
        // 之前那版还有第三个「隐藏成 48px 单图标轨道」的状态，用户实测反馈
        // 「隐藏后要显示小图标，我好切换」—— 只剩一个汉堡等于每次切页都要先展开，
        // 反而更麻烦。现在「收起」= 图标栏：4 个页面图标都在，点一下直接切页，
        // 顶栏的汉堡随时可以把文字标签放回来。
        private Border _navBorder;
        private DockPanel _navHost;
        private Grid _shellRoot;
        private Button _navToggle;
        private Button _maximizeButton;
        // 用户手动定过折叠态后，不再被窗口宽度自动覆盖（除非跨过断点）。
        private bool _navManual;
        private bool _lastAutoCollapsed;
        private TextBlock _toolsCaption;
        private TextBlock _appsCaption;
        private TextBlock _versionText;
        private bool _navCollapsed;
        private bool _syncing;
        private IntPtr _windowHandle;
        private HwndSource _source;
        private string _currentPage;
        private string _dropRejection;
        private bool _shellDropRegistered;

        public IntPtr WindowHandle
        {
            get { return _windowHandle; }
        }

        public MainWindow(AppContext context)
        {
            Instance = this;
            _context = context;

            Title = "素材工作台";
            Width = 1180;
            Height = 800;
            MinWidth = 900;
            MinHeight = 620;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            AllowDrop = true;
            PreviewDragOver += OnFileDragOver;
            PreviewDrop += OnFileDrop;
            DragLeave += delegate { _dropRejection = null; };

            // 窗口底色 —— Mica 能不能透出来，全看这一行（Bug: 背板被自身底色盖住）。
            //
            // DWM 的 Mica 是画在窗口**背后**的，WPF 只要不在窗口上涂不透明色就能看见它。
            // 原来这里无条件刷 Brush.Bg.Mica（#FF1C1C1C / #FFEFEFEF，Alpha 全 FF），
            // 等于在背板上又糊了一层实色，Mica 就永远看不见 —— 而
            // ThemeManager.ApplyToWindow 设的 DWMWA_SYSTEMBACKDROP_TYPE=2 是生效的，
            // 只是被这层实色挡住了，属于典型的「设了但看不见」。
            //
            // 所以这里按能力分两条路：
            //   · 支持 Mica（Win11 22621+）：窗口背景设为 Transparent，让 DWM 背板透出来，
            //     真正的底色交给 ThemeManager.ApplyToWindow 去开背板；文字对比度由
            //     Mica 自身的浅/深灰保证（与 Bg.Mica 回落色同色系）。
            //   · 不支持：不透明 Brush.Bg.Mica，否则窗口会整块透明、透出桌面。
            //
            // 注意不能用 AllowsTransparency=true：那是另一套分层窗口合成，
            // 会让 DWM 背板与圆角一起失效，Mica 反而彻底出不来。
            if (ThemeManager.SupportsMica)
            {
                Background = Brushes.Transparent;
            }
            else
            {
                SetResourceReference(BackgroundProperty, "Brush.Bg.Mica");
            }

            FontFamily = new System.Windows.Media.FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI");
            FontSize = 14;
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;

            // ── 沉浸式标题栏（2026-10-19 第三版）──────────────────────────────
            // 之前是「系统标题栏 + 侧栏里再放一行产品名和汉堡」，等于两层顶栏，
            // 用户反馈「顶栏好丑」。现在按 Win11 资源管理器 / 设置的做法：
            // 客户区向上吃进标题栏，自己画一条 48px 的标题行（汉堡 + 产品名），
            // 右侧的最小化/最大化/关闭仍由系统画（UseAeroCaptionButtons）——
            // 这样既拿到沉浸式观感，又保留原生的拖动、双击最大化、Aero Snap 与
            // 高 DPI 下的按钮尺寸，不用自己实现三颗按钮的 hover/press 状态。
            WindowChrome chrome = new WindowChrome();
            chrome.CaptionHeight = Fluent.TokenDouble("Size.TitleBarHeight", 48);
            chrome.ResizeBorderThickness = new Thickness(6);
            // GlassFrameThickness=0：不要系统的玻璃边框，标题栏区域完全交给客户区。
            chrome.GlassFrameThickness = new Thickness(0);
            chrome.CornerRadius = new CornerRadius(0);   // 圆角由 DWM 的 33 号属性负责
            // 系统 caption 按钮画在「玻璃框」区域里，而沉浸式标题栏必须把
            // GlassFrameThickness 设为 0（否则顶部会留一条系统边框）——
            // 玻璃框没了，系统按钮也跟着不画。所以关掉它，自己在标题栏里画三颗
            // （样式见 Themes/Controls/Button.xaml 的 CaptionButton / CaptionCloseButton）。
            chrome.UseAeroCaptionButtons = false;
            WindowChrome.SetWindowChrome(this, chrome);

            // 根网格：第 0 行是标题栏，第 1 行是「侧栏 + 内容」。
            // 底色铺在根上而不是分别铺在侧栏/内容区上 —— 这样标题栏、侧栏、内容区
            // 是**同一块连续表面**（用户要求「左右颜色统一」），换主题只改一处。
            _shellRoot = new Grid();
            _shellRoot.RowDefinitions.Add(new RowDefinition
            {
                Height = new GridLength(Fluent.TokenDouble("Size.TitleBarHeight", 48))
            });
            _shellRoot.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            Grid shell = new Grid();
            Grid.SetRow(shell, 1);
            _shellRoot.Children.Add(shell);
            // 导航宽度读轨 A 的 Size.NavWidth 令牌（改造前写死 248，与令牌重复定义）。
            // 列引用留下来：响应式折叠时直接切它的 Width（契约许可「列宽可直接切换」）。
            _navColumn = new ColumnDefinition
            {
                Width = new GridLength(Fluent.TokenDouble("Size.NavWidth", 248))
            };
            shell.ColumnDefinitions.Add(_navColumn);
            shell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            // 统一表面（2026-10-19 用户定稿，第二次）：侧栏与内容区**同一支画刷**，
            // 整窗一块连续表面，层级交给卡片描边/阴影与文字色阶承担。
            //
            // 为什么放弃「侧栏裸 Mica」：那条路只有在 Mica 真的渲染时才成立。实测事故是
            // 系统「透明效果」关掉后 DWM 不出背板，而侧栏此时是全透明的 ——
            // 浅色主题下整条侧栏变成纯黑（窗口客户区的底色透出来），文字几乎不可读。
            // 统一表面后，侧栏和内容区都是近实色纸，Mica 失效也不会塌出黑块。
            //
            // 支持 Mica：两侧都用 ContentOverlay（94% 白 / 90% 深），保留 6%~10% 的
            // 背板微光；不支持：两侧都用 Bg.Card（纯白 / #2B2B2B），完全实色。
            // 高对比度：HC 字典里这两支都是系统实色，自然兜底。
            string surfaceBrush = ThemeManager.SupportsMica ? "Brush.Bg.ContentOverlay" : "Brush.Bg.Card";
            _shellRoot.SetResourceReference(Panel.BackgroundProperty, surfaceBrush);

            _navBorder = new Border();
            // 顶部留白收窄：标题栏已经占了 48px，再留 24 会让第一个分组标题离得太远。
            _navBorder.Padding = new Thickness(8, 8, 8, 12);

            // LastChildFill 默认 true：最后一个子元素会**忽略 Dock**、填满剩余空间。
            // footer 是最后加入的，于是它不贴底而是紧跟在「设置」下面 ——
            // 用户看到的「版本号悬在半空」就是这个。关掉它，Dock.Bottom 才生效。
            _navHost = new DockPanel();
            _navHost.LastChildFill = false;

            StackPanel navPanel = new StackPanel();
            _toolsCaption = NavCaption("工具");
            navPanel.Children.Add(_toolsCaption);
            navPanel.Children.Add(Fluent.Spacer(4));

            _nav = new ListBox();
            // 导航项用轨 A 的 ListOptionItem（38px 行高、hover 只换背景不抬升）。
            // 注意轨 A 的 NavItem 是 RadioButton + 导航组，这里是单选列表语义，
            // 用同一批令牌（Padding.NavItem / Radius.NavItem / Brush.Accent.Badge）的
            // ListOptionItem 承载，视觉与 NavItem 一致。
            //
            // 只能用 ItemContainerStyle 承载：ListOptionItem 的 TargetType 是
            // ListBoxItem，SetResourceReference(StyleProperty) 会把它套到 ListBox 上，
            // WPF 抛 InvalidOperationException（TargetType 不匹配）且编译期无感 ——
            // 字符串 Key 不参与编译期类型检查。
            _nav.ItemContainerStyle = Fluent.LookupStyle(Fluent.StyleNavItem);
            _nav.Background = Brushes.Transparent;
            _nav.BorderThickness = new Thickness(0);
            // 收起态只是把标签 Opacity 降到 0，它们**仍占布局宽度** ——
            // ListBox 默认 Auto 横向滚动，于是导航下方冒出一条 3px 的横向滑块
            // （用户截图里那条「横」）。导航永远不该横向滚动，直接禁用。
            ScrollViewer.SetHorizontalScrollBarVisibility(_nav, ScrollBarVisibility.Disabled);
            _nav.SelectionChanged += OnNavigate;
            AddNavItem("素材整理", "sorter", "Geo.Icon.Sorter", "Geo.Icon.SorterArrow");
            AddNavItem("时间线转换", "resolve", "Geo.Icon.Resolve", null);
            ListBoxItem bossKeyItem = BuildNavItem("老板键", "bosskey", "Geo.Icon.BossKey", "Geo.Icon.BossKeySlash");
            _nav.Items.Add(bossKeyItem);
            // 徽标显示当前隐藏了几个窗口（原型 .navitem .badge「隐藏 3」）。
            // BossKeyService.Changed 在绑定/释放时都会发，所以这里刷新一次即可持续跟随。
            _bossBadge = AttachBadge(bossKeyItem);
            SetBadge(_bossBadge, context.BossKey.HiddenCount.ToString());
            navPanel.Children.Add(_nav);
            DockPanel.SetDock(navPanel, Dock.Top);
            _navHost.Children.Add(navPanel);

            StackPanel footer = new StackPanel();
            DockPanel.SetDock(footer, Dock.Bottom);
            _appsCaption = NavCaption("应用");
            footer.Children.Add(_appsCaption);
            _appNav = new ListBox();
            _appNav.ItemContainerStyle = Fluent.LookupStyle(Fluent.StyleNavItem);
            _appNav.Background = Brushes.Transparent;
            _appNav.BorderThickness = new Thickness(0);
            ScrollViewer.SetHorizontalScrollBarVisibility(_appNav, ScrollBarVisibility.Disabled);
            ListBoxItem settingsItem = BuildNavItem("设置", "settings", "Geo.Icon.Settings", "Geo.Icon.SettingsSpokes");
            _appNav.Items.Add(settingsItem);
            // 用 SelectionChanged 而不是 Selected：两个导航列表要能互相取消选中，
            // 而 Selected 只在「从未选中→选中」时触发，第二次点同一项就哑了。
            _appNav.SelectionChanged += delegate
            {
                ListBoxItem item = _appNav.SelectedItem as ListBoxItem;
                if (item != null) Navigate(item.Tag as string);
            };
            footer.Children.Add(_appNav);
            footer.Children.Add(Fluent.Spacer(8));
            _versionText = Fluent.Caption("版本 1.0.0 · 管理员权限");
            // 恢复 Tertiary：统一表面下（浅 ≈#FEFEFE 4.50:1 / 深 ≈#2B2B2B 5.0:1）重新达标，
            // 压暗轨道时代升 Secondary 的理由已消失。
            _versionText.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text.Tertiary");
            footer.Children.Add(_versionText);
            _navHost.Children.Add(footer);

            _navBorder.Child = _navHost;
            Grid.SetColumn(_navBorder, 0);
            shell.Children.Add(_navBorder);
            // Tab 顺序（UI-09）：视觉顺序是侧栏在左，但设计规范 §5.3 要求
            // 「页头操作 → 主内容 → 侧栏」，即先主内容后侧栏。
            // WPF 默认按视觉树顺序给 Tab，而侧栏先于内容区加入 shell.Children，
            // 所以显式给侧栏一个更大的 TabIndex，把内容区排到前面。
            // 不改 shell.Children 顺序 —— 那会影响左右布局。
            KeyboardNavigation.SetTabIndex(_navBorder, 100);

            // 内容区不单独铺色：底色在 _shellRoot 上，两者天然同色（统一表面）。
            _contentHost = new Border();

            // 统一表面下不再有「纸」造型：左上圆角与左/上 1px 分隔线是「纸浮于异色底」
            // 的视觉语言（WinUI Layer），侧栏同色后它们只会变成一条凭空的缝 + 一个
            // 没有含义的圆角。层级感交给卡片描边/阴影、文字色阶与导航选中态承担。

            Grid.SetColumn(_contentHost, 1);
            shell.Children.Add(_contentHost);
            KeyboardNavigation.SetTabIndex(_contentHost, 0);

            // 内容宿主里放一个 Grid 承载所有页面（叠放）。底色在 _shellRoot 上，
            // _contentHost 只当布局容器。页面在这里被一次性挂上树后就永不摘除，
            // 切页只剩 Visibility 变化（见 Navigate）。
            //
            // 为什么常驻不会带来持续布局开销：Collapsed 的元素被 WPF 从布局与渲染中整体跳过，
            // 不量测、不排布、不绘制，所以 3 个不可见页面并不持续吃 CPU；
            // 代价是它们的内存（各自的 ScrollViewer/ListView 及数据）会一直留着。
            _pageHost = new Grid();
            _contentHost.Child = _pageHost;

            // Toast 浮层：覆盖整窗、默认不吃鼠标的 Grid，右下角纵向堆叠。
            // 放在 shell 之后添加 = 视觉树最上层，不需要额外 Panel.ZIndex。
            _toastLayer = new StackPanel();
            _toastLayer.Orientation = Orientation.Vertical;
            _toastLayer.HorizontalAlignment = HorizontalAlignment.Right;
            _toastLayer.VerticalAlignment = VerticalAlignment.Bottom;
            _toastLayer.Margin = new Thickness(0, 0, 24, 24);
            _toastLayer.IsHitTestVisible = false;   // 不挡下面的按钮
            // Toast 浮层纯展示，不该进 Tab 序列（UI-09）。
            KeyboardNavigation.SetIsTabStop(_toastLayer, false);
            _toastLayer.Focusable = false;
            Grid.SetRow(_toastLayer, 1);
            _shellRoot.Children.Add(_toastLayer);

            // 标题栏最后加入：视觉树最上层，且它的 caption 区域盖住根网格顶部。
            _shellRoot.Children.Add(BuildTitleBar());

            Content = _shellRoot;

            // 只登记工厂，不构造页面：启动构造 4 页 → 1 页。
            // 下面 Navigate("sorter") 会让 sorter 立即构造，其余 3 页推迟到用户第一次点到。
            // 工厂必须建在 Navigate 之前，否则 Navigate 会因页面名不在表里而拒绝。
            _pageFactories["sorter"] = delegate { return new SorterView(context); };
            _pageFactories["resolve"] = delegate { return new ResolveView(context); };
            _pageFactories["bosskey"] = delegate { return new BossKeyView(context); };
            _pageFactories["settings"] = delegate { return new SettingsView(context); };

            // 隐藏窗口数变化时刷新老板键徽标。
            // 必须 BeginInvoke 封送回 UI 线程：ProcessExit / 外部结束路径会在非 UI 线程
            // 触发 Changed（BossKeyService.RaiseChanged 无封送），而徽标是 DispatcherObject，
            // 跨线程直接改依赖属性会抛 InvalidOperationException（BossKeyView 的订阅者
            // 用的就是 BeginInvoke，这里对齐）。
            context.BossKey.Changed += delegate
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    SetBadge(_bossBadge, context.BossKey.HiddenCount.ToString());
                    // 折叠态 64px 轨道放不下 ~36px 的徽标（会被禁用横向滚动的滚动区裁掉），
                    // 计数变化也不把它放出来；展开时的可见性由 ApplyNavChrome 按当前计数恢复。
                    if (_navCollapsed) _bossBadge.Visibility = Visibility.Collapsed;
                }));
            };

            SourceInitialized += OnSourceInitialized;
            Closed += OnWindowClosed;
            Closing += OnClosing;
            // 最大化后按钮要变成「还原」字形，否则用户没法判断当前状态。
            StateChanged += delegate { UpdateMaximizeGlyph(); };
            // 响应式（契约 §4）：窗口宽度变化时折叠 / 展开侧栏。
            SizeChanged += OnWindowSizeChanged;
            Loaded += delegate { Core.Shell.WindowStateService.Restore(this, context.Settings.WindowState); };
            Navigate("sorter");
        }

        /// <summary>
        /// 在右下角弹一条轻提示，令牌时长（Motion.Ms.ToastHold，2.6s）后淡出移除。
        /// 供各 View 在长任务完成时调用（扫描完成、整理完成、转换完成）。
        /// </summary>
        public void ShowToast(string message)
        {
            if (string.IsNullOrEmpty(message) || _toastLayer == null) return;

            ContentControl toast = Fluent.Toast(message);
            _toastLayer.Children.Add(toast);

            // 时长改为读令牌，不再硬编码：设计规范 §4 要求 2.6s，Tokens.xaml 的
            // Motion.Ms.ToastHold 正是这个值（改造前它是 0 引用的死令牌，代码里硬编码 3200ms）。
            // 令牌缺失时回落 2600，保证行为不因资源缺失而退化。
            double holdMs = ReadResourceDouble("Motion.Ms.ToastHold", 2600);

            System.Windows.Threading.DispatcherTimer timer =
                new System.Windows.Threading.DispatcherTimer();
            timer.Interval = TimeSpan.FromMilliseconds(holdMs);
            timer.Tick += delegate
            {
                timer.Stop();
                FadeOutAndRemoveToast(toast);
            };
            _toastTimers[toast] = timer;
            timer.Start();

            // 只保留最近 3 条，多的从最旧的开始移除，避免连续操作时堆成一面墙。
            // 移除时必须同步 Stop 掉那条 toast 的 timer —— 改造前只 Remove 不 Stop，
            // 被挤出视觉树的 toast 的 timer 仍在跑，到期还会去动一个已不在树上的元素。
            while (_toastLayer.Children.Count > 3)
            {
                ContentControl oldest = _toastLayer.Children[0] as ContentControl;
                if (oldest == null)
                {
                    _toastLayer.Children.RemoveAt(0);
                    continue;
                }
                RemoveToast(oldest);
            }
        }

        /// <summary>停掉 toast 的定时器并从浮层里摘除。幂等：已摘除的再调用无副作用。</summary>
        private void RemoveToast(ContentControl toast)
        {
            System.Windows.Threading.DispatcherTimer timer;
            if (_toastTimers.TryGetValue(toast, out timer))
            {
                timer.Stop();
                _toastTimers.Remove(toast);
            }
            Panel panel = toast.Parent as Panel;
            if (panel != null) panel.Children.Remove(toast);
        }

        /// <summary>
        /// 到期淡出：把 Opacity 从 1 动画到 0，动画结束后再从视觉树移除。
        /// 改造前是直接 Remove，没有淡出（设计规范 §4 要求 Toast 有淡出）。
        /// </summary>
        private void FadeOutAndRemoveToast(ContentControl toast)
        {
            // 尊重系统「减少动效」：关闭时跳过动画，直接移除。
            if (!App.AnimationsEnabled)
            {
                RemoveToast(toast);
                return;
            }

            // 时长读令牌 Motion.Duration.Toast（Duration），读不到回落 300ms。
            Duration duration = ReadResourceDuration("Motion.Duration.Toast", TimeSpan.FromMilliseconds(300));
            DoubleAnimation fade = new DoubleAnimation(1.0, 0.0, duration);
            fade.Completed += delegate { RemoveToast(toast); };
            toast.BeginAnimation(UIElement.OpacityProperty, fade);
        }

        /// <summary>读应用资源里的 double 令牌；缺失或类型不符时回落。</summary>
        private static double ReadResourceDouble(string key, double fallback)
        {
            object value = Application.Current == null ? null : Application.Current.Resources[key];
            return value is double ? (double)value : fallback;
        }

        /// <summary>读应用资源里的 Duration 令牌；缺失或类型不符时回落。</summary>
        private static Duration ReadResourceDuration(string key, Duration fallback)
        {
            object value = Application.Current == null ? null : Application.Current.Resources[key];
            return value is Duration ? (Duration)value : fallback;
        }

        private void AddNavItem(string text, string tag, string iconKey, string iconOverlayKey)
        {
            _nav.Items.Add(BuildNavItem(text, tag, iconKey, iconOverlayKey));
        }

        /// <summary>
        /// 给某个导航项挂一个徽标。返回徽标本身，调用方在状态变化时改它的文案。
        /// 初始为隐藏 —— 隐藏数为 0 时不该占位（原型 .navitem .badge 只在有内容时出现）。
        /// 徽标挂在第 2 列（宽度 Auto 的占位列），文案变长不会推动左侧布局。
        /// </summary>
        private static Border AttachBadge(ListBoxItem item)
        {
            Border badge = Fluent.NavBadge("0");
            badge.Visibility = Visibility.Collapsed;
            Grid content = item.Content as Grid;
            if (content != null && content.ColumnDefinitions.Count >= 3)
            {
                Grid.SetColumn(badge, 2);
                content.Children.Add(badge);
            }
            return badge;
        }

        /// <summary>更新徽标文案；空串或 "0" 视为无内容并隐藏。</summary>
        private static void SetBadge(Border badge, string value)
        {
            TextBlock label = badge.Child as TextBlock;
            if (label != null) label.Text = value;
            badge.Visibility = string.IsNullOrEmpty(value) || value == "0"
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        /// <summary>
        /// 构造一个导航项：图标 + 文字 +（可选）徽标，横向排布。
        ///
        /// 图标叠两层（主体 + 细节，如「眼睛 + 斜杠」「齿轮 + 辐条」）：
        /// 原型里那几个 SVG 是单条多子路径的 path，WPF 的 Path 一个 Data 只能画一条，
        /// 所以拆成两个同尺寸 Path 叠在 Grid 里 —— 视觉与 SVG 的多子路径等价。
        /// 两层用同一画刷（NavItemIcon 的 DataTrigger 会一起切强调色），描边粗细一致。
        ///
        /// 折叠成图标栏后两层都保留：齿轮只留圆环或只留辐条都认不出是「设置」，
        /// 整枚隐藏更会让设置项在图标栏里彻底不可达 —— 与契约 §4「只留 18px 图标」
        /// 和折叠态 ToolTip / 可达性要求矛盾（详见 ApplyNavChrome 注释）。
        /// </summary>
        private ListBoxItem BuildNavItem(string text, string tag, string iconKey, string iconOverlayKey)
        {
            Grid row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            Grid iconBox = new Grid();
            iconBox.Margin = new Thickness(0, 0, 12, 0);
            iconBox.Children.Add(Fluent.Icon(iconKey, Fluent.StyleIconNav));
            if (!string.IsNullOrEmpty(iconOverlayKey))
            {
                iconBox.Children.Add(Fluent.Icon(iconOverlayKey, Fluent.StyleIconNav));
            }
            Grid.SetColumn(iconBox, 0);
            row.Children.Add(iconBox);

            TextBlock label = Fluent.Text(text, 14, false, false);
            label.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(label, 1);
            row.Children.Add(label);

            ListBoxItem item = new ListBoxItem();
            item.Content = row;
            item.Tag = tag;
            // 无障碍（审计 UI-08 / 契约 §5 备忘 4）：折叠成图标栏后文字标签被隐藏，
            // 读屏软件只能靠 Name 识别目标，所以展开态也常驻设置，不随折叠开关。
            AutomationProperties.SetName(item, text);
            _navItems.Add(new NavItemParts { Item = item, Label = label, IconBox = iconBox });
            return item;
        }

        /// <summary>侧栏分组标题（轨 A 的 NavCaption：12px 三级色）。</summary>
        private static TextBlock NavCaption(string value)
        {
            TextBlock text = Fluent.Caption(value);
            Style style = Fluent.LookupStyle(Fluent.StyleNavCaption);
            if (style != null) text.Style = style;
            return text;
        }

        private void OnSourceInitialized(object sender, EventArgs e)
        {
            _windowHandle = new WindowInteropHelper(this).Handle;
            _source = HwndSource.FromHwnd(_windowHandle);
            if (_source != null)
            {
                _source.AddHook(WndProc);
                // 只给当前 HWND 放行 Shell HDROP 所需消息，不改进程级 UIPI 策略。
                bool filterReady = false;
                try
                {
                    filterReady = NativeMethods.ChangeWindowMessageFilterEx(
                        _windowHandle, NativeMethods.WM_DROPFILES, NativeMethods.MSGFLT_ALLOW, IntPtr.Zero)
                        && NativeMethods.ChangeWindowMessageFilterEx(
                            _windowHandle, NativeMethods.WM_COPYDATA, NativeMethods.MSGFLT_ALLOW, IntPtr.Zero)
                        && NativeMethods.ChangeWindowMessageFilterEx(
                            _windowHandle, NativeMethods.WM_COPYGLOBALDATA, NativeMethods.MSGFLT_ALLOW, IntPtr.Zero);
                }
                catch (Exception ex)
                {
                    AppLog.Warn("MainWindow", "管理员 Shell 拖放过滤器不可用；WPF/OLE 拖放仍保持启用。", ex);
                }
                if (filterReady)
                {
                    try
                    {
                        using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                        {
                            if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                            {
                                // HwndSource 构造时已注册 OLE 目标。跨权限拖放会先在 OLE 层失败，
                                // 仅放行 WM_DROPFILES 不会使它回退到 Shell；只为管理员窗口撤销 OLE。
                                int result = NativeMethods.RevokeDragDrop(_windowHandle);
                                if (result < 0 && result != NativeMethods.DRAGDROP_E_NOTREGISTERED)
                                    Marshal.ThrowExceptionForHR(result);
                                AppLog.Info("MainWindow", "管理员窗口已切换为 Shell 文件拖放接收。");
                            }
                        }
                        NativeMethods.DragAcceptFiles(_windowHandle, true);
                        _shellDropRegistered = true;
                    }
                    catch (Exception ex)
                    {
                        AppLog.Warn("MainWindow", "Shell 文件拖放接收初始化失败；请使用选择目录入口。", ex);
                    }
                }
                else if (!_shellDropRegistered)
                {
                    AppLog.Warn("MainWindow", "管理员 Shell 拖放过滤器登记失败；WPF/OLE 拖放仍保持启用。");
                }
            }
            ReapplyWindowBackdrop();
            _context.BossKey.RegisterHotkey(_windowHandle);
        }

        private void OnWindowClosed(object sender, EventArgs e)
        {
            if (_source != null) _source.RemoveHook(WndProc);
            if (_shellDropRegistered && _windowHandle != IntPtr.Zero)
            {
                NativeMethods.DragAcceptFiles(_windowHandle, false);
                _shellDropRegistered = false;
            }
            _source = null;
            _windowHandle = IntPtr.Zero;
        }

        /// <summary>全局快捷键、托盘重建、DPI 变更与系统主题变化都在这里收口。</summary>
        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            // WM_HOTKEY 改引用 BossKey 模块 Win32 的常量，避免 0x0312 在本类与
            // Modules\BossKey\Interop\Win32.cs 各定义一次（B21：消息常量重复）。
            // WM_DPICHANGED 是 DWM/窗口消息，与 BossKey 的 Win32 无关，故仍在本类定义。
            const int WM_HOTKEY = MediaTools.Modules.BossKey.Win32.WM_HOTKEY;
            const int WM_DPICHANGED = 0x02E0;
            // WM_SETTINGCHANGE：系统设置项变更广播（审计 F-06 的标准做法 ——
            // 此前本类只接 HOTKEY 与 DPICHANGED，运行期切深浅色 / 强调色不生效）。
            const int WM_SETTINGCHANGE = 0x001A;
            if (msg == (int)NativeMethods.WM_DROPFILES)
            {
                handled = true;
                HandleShellDrop(wParam);
                return IntPtr.Zero;
            }

            if (msg == WM_HOTKEY && wParam.ToInt32() == MediaTools.Modules.BossKey.BossKeyService.HotkeyId)
            {
                _context.BossKey.HandleHotkey();
                handled = true;
                return IntPtr.Zero;
            }

            if (msg == WM_DPICHANGED)
            {
                handled = true;
                ApplyDpiChanged(hwnd, wParam, lParam);
                return IntPtr.Zero;
            }

            if (msg == WM_SETTINGCHANGE)
            {
                // lParam 指向宽字符字符串：深浅模式与强调色变更广播的是
                // "ImmersiveColorSet" 及其家族名（Win10 起的颜色集消息，Win11 复用）。
                // 其余设置区（窗口度量、输入法等）不关主题事，不能跟着重放字典。
                string area = lParam == IntPtr.Zero ? null : Marshal.PtrToStringUni(lParam);
                if (!string.IsNullOrEmpty(area) &&
                    area.IndexOf("ImmersiveColorSet", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    // M6 契约签名（FLUENT-REFACTOR-CONTRACT §3）：无参、UI 线程亲和，
                    // 内部走 ThemeManager.Apply + ThemeLoader 重放字典并刷新 DWM 背板。
                    // WndProc 由 HwndSource.AddHook 挂在本窗口消息泵上，天然在 UI 线程。
                    App.ReapplySystemTheme();
                    handled = true;
                }
                return IntPtr.Zero;
            }

            return IntPtr.Zero;
        }

        private void HandleShellDrop(IntPtr handle)
        {
            try
            {
                uint count = NativeMethods.DragQueryFile(handle, uint.MaxValue, null, 0);
                if (count == 0)
                {
                    ShowToast("拖入内容为空，请重试。");
                    return;
                }
                if (count > 64)
                {
                    ShowToast("一次最多接收64个路径，请分批拖入。");
                    return;
                }
                StringCollection paths = new StringCollection();
                for (uint index = 0; index < count; index++)
                {
                    uint length = NativeMethods.DragQueryFile(handle, index, null, 0);
                    if (length == 0 || length > 32767) continue;
                    StringBuilder path = new StringBuilder((int)length + 1);
                    if (NativeMethods.DragQueryFile(handle, index, path, (uint)path.Capacity) > 0)
                        paths.Add(path.ToString());
                }
                string[] dropped = new string[paths.Count];
                paths.CopyTo(dropped, 0);
                string reason;
                if (!CanAcceptFileDrop(dropped, out reason))
                {
                    ShowToast(reason);
                    return;
                }
                UIElement page = _pages[_currentPage];
                SorterView sorter = page as SorterView;
                bool accepted = sorter != null
                    ? sorter.TryAcceptRoot(dropped[0], true)
                    : ((ResolveView)page).TryAcceptRoot(dropped[0], true);
                if (!accepted) ShowToast("拖入目录未能载入，请确认目标页面和目录内容。");
            }
            catch (Exception ex)
            {
                AppLog.Warn("MainWindow", "处理 Windows Shell 拖放消息失败。", ex);
                ShowToast("拖入未能载入，请重试。");
            }
            finally
            {
                if (handle != IntPtr.Zero) NativeMethods.DragFinish(handle);
            }
        }

        /// <summary>
        /// 响应 DPI 变更：把窗口挪到系统建议的位置并按新 DPI 重新缩放。
        ///
        /// PerMonitorV2 下系统不会自己拉伸窗口，它只在 wParam 里给出新 DPI、
        /// 在 lParam 里给出一个「按新 DPI 应该待的位置和大小」的 RECT。
        /// 必须照着这个 RECT 走，用户在 100% 和 150% 显示器之间拖窗口时
        /// 才不会被系统拉伸成糊的 —— 这正是 T15 要消除 WFO0003 时
        /// 必须同时补上的那一半：声明对了，行为也得自己对。
        /// </summary>
        private static class NativeMethods
        {
            internal const uint MSGFLT_ALLOW = 1;
            internal const uint WM_DROPFILES = 0x0233;
            internal const uint WM_COPYDATA = 0x004A;
            internal const uint WM_COPYGLOBALDATA = 0x0049;
            internal const int DRAGDROP_E_NOTREGISTERED = unchecked((int)0x80040100);

            [DllImport("ole32.dll", ExactSpelling = true, PreserveSig = true)]
            internal static extern int RevokeDragDrop(IntPtr hwnd);

            [DllImport("user32.dll", EntryPoint = "ChangeWindowMessageFilterEx", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint message, uint action,
                IntPtr changeFilterStruct);

            [DllImport("shell32.dll", EntryPoint = "DragAcceptFiles", SetLastError = false)]
            internal static extern void DragAcceptFiles(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool accept);

            [DllImport("shell32.dll", EntryPoint = "DragQueryFileW", CharSet = CharSet.Unicode, SetLastError = false)]
            internal static extern uint DragQueryFile(IntPtr drop, uint file, StringBuilder path, uint size);

            [DllImport("shell32.dll", EntryPoint = "DragFinish", SetLastError = false)]
            internal static extern void DragFinish(IntPtr drop);
        }

        private static void ApplyDpiChanged(IntPtr hwnd, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                // 改造前这里还从 wParam 解析新 DPI 存进 _dpiScaleX/_dpiScaleY，但两个字段
                // 全仓只写不读（构建门禁点名的死成员），故连同字段一起删除 —— 留一个
                // 无人消费的字段只会制造「有这接口」的假象。PerMonitorV2 下窗口的落点
                // 完全由 lParam 的 RECT 决定（见方法注释），DPI 系数并非必需。
                RECT suggested = Marshal.PtrToStructure<RECT>(lParam);
                SetWindowPos(hwnd, IntPtr.Zero,
                    suggested.Left, suggested.Top,
                    suggested.Right - suggested.Left,
                    suggested.Bottom - suggested.Top,
                    SWP_NOZORDER | SWP_NOACTIVATE);
            }
            catch (Exception ex)
            {
                // DPI 处理失败不该让窗口崩掉：退化成不处理即可，
                // 最坏结果是被系统拉伸，而不是整窗白屏。
                Core.Logging.AppLog.Warn("MainWindow", "处理 WM_DPICHANGED 失败。", ex);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
            int X, int Y, int cx, int cy, uint uFlags);

        private void OnNavigate(object sender, SelectionChangedEventArgs e)
        {
            ListBoxItem item = _nav.SelectedItem as ListBoxItem;
            if (item != null) Navigate(item.Tag as string);
        }

        private bool CanAcceptFileDrop(string[] paths, out string reason)
        {
            reason = "每次只能拖入一个目录。";
            if (paths == null || paths.Length != 1) return false;
            UIElement page;
            if (_currentPage != null && _pages.TryGetValue(_currentPage, out page))
            {
                SorterView sorter = page as SorterView;
                if (sorter != null) return sorter.CanAcceptRoot(paths[0], out reason);
                ResolveView resolve = page as ResolveView;
                if (resolve != null) return resolve.CanAcceptRoot(paths[0], out reason);
            }
            reason = "请先切到素材整理或时间线转换页，再拖入目录。";
            return false;
        }

        private void OnFileDragOver(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            string reason;
            bool accepted = CanAcceptFileDrop(e.Data.GetData(DataFormats.FileDrop) as string[], out reason);
            e.Effects = accepted ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
            if (!accepted && _dropRejection != reason)
            {
                _dropRejection = reason;
                ShowToast(reason);
            }
        }

        private void OnFileDrop(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            // 在隧道路由收口，局部 Drop 不再收到同一次事件。
            e.Handled = true;
            e.Effects = DragDropEffects.None;
            _dropRejection = null;
            string[] paths = e.Data.GetData(DataFormats.FileDrop) as string[];
            string reason;
            if (!CanAcceptFileDrop(paths, out reason))
            {
                ShowToast(reason);
                return;
            }
            UIElement page = _pages[_currentPage];
            SorterView sorter = page as SorterView;
            bool accepted = sorter != null
                ? sorter.TryAcceptRoot(paths[0], true)
                : ((ResolveView)page).TryAcceptRoot(paths[0], true);
            if (accepted) e.Effects = DragDropEffects.Copy;
        }

        /// <summary>
        /// 切页并同步两个导航列表的选中态。
        ///
        /// <b>为什么两个列表都要同步</b>：侧栏是「工具」+「应用」两个独立 ListBox
        /// （中间用 DockPanel.Top/Bottom 分开，中间留白）。
        /// 以前只同步了 _nav，_appNav 的选中项一旦点中就永远是选中态 ——
        /// 表现是「切到别的页面后设置项还亮着竖条，再点设置没反应」。
        ///
        /// <b>为什么用 _syncing 拦一道</b>：改 IsSelected 会触发 SelectionChanged，
        /// 而两个列表的 SelectionChanged 都回调到 Navigate —— 不拦就是无限递归
        /// （第二次进来时两个列表已经都是目标态，赋同值不触发事件，所以此处安全，
        /// 但依赖这个隐式行为太脆，显式拦一道更稳）。
        ///
        /// <b>页面常驻对 Unloaded 的影响（重要，B08 相关）</b>：4 个页面现在全部常驻在
        /// _pageHost 里，切页只改 Visibility，<b>因此切页不会再触发页面的 Unloaded</b>。
        /// BossKeyView 目前依赖 Unloaded 来结束快捷键录制（这是待修缺陷 B08 的修复方案），
        /// 在常驻模型下 Unloaded 只在窗口真正关闭、整棵树被拆除时才发，切页永远不发。
        /// 所以若将来实现「录制中切页自动结束录制」，必须用 <c>IsVisibleChanged</c>
        /// （判断变成不可见时结束录制）而不是 Unloaded —— 否则录制会一直挂着。
        /// </summary>
        public void Navigate(string page)
        {
            // 仍以页面名表校验合法性：表里没有 = 非法/空页面名，直接 return（语义不变）。
            if (string.IsNullOrEmpty(page) || !_pageFactories.ContainsKey(page)) return;
            _currentPage = page;

            // 懒构造：首次导航到该页时才在 UI 线程上 new 并挂进 _pageHost，之后复用同一实例。
            // 构造函数末尾的 Navigate("sorter") 会命中这条路径把 sorter 建出来，
            // 其余 3 页等到用户第一次点到才付出构建成本。
            UIElement target;
            if (!_pages.TryGetValue(page, out target))
            {
                target = _pageFactories[page]();
                _pages[page] = target;
                _pageHost.Children.Add(target);
            }

            // 切页 = 4 次 Visibility 赋值，视觉树一动不动。
            // 改造前这里是 _contentHost.Child = _pages[page]：把旧页从树上摘下、新页挂上，
            // 会卸载再挂载重量级 ScrollViewer + ListView，引发布局重算与可见抖动（50–150 ms）；
            // 现在目标页 Visible、其余 Collapsed，只是属性变更（< 5 ms）。
            foreach (UIElement child in _pageHost.Children)
            {
                child.Visibility = ReferenceEquals(child, target) ? Visibility.Visible : Visibility.Collapsed;
            }

            if (_syncing) return;
            _syncing = true;
            try
            {
                SyncSelection(_nav, page);
                SyncSelection(_appNav, page);
            }
            finally
            {
                _syncing = false;
            }

            // 进入动画放在 _syncing 拦判之后：同步会经 SelectionChanged 再进一次
            // Navigate（第二次在 _syncing 处返回），放前面会被重入放两遍。
            PlayPageEnterAnimation(target);
        }

        /// <summary>
        /// 目标页进入动画：300ms 淡入 + RenderTransform.Y 12→0
        /// （契约 §4「微交互：页面与浮层 300ms」，缓动 Motion.Ease.Normal
        /// 等价 CubicEase(0,0,.2,1)）。Duration 读 Motion.Duration.Normal 令牌、
        /// 回落 300ms 字面值；12px 位移读 Space.12 令牌（4px 网格一档）、回落 12。
        ///
        /// 只动 Opacity 与 RenderTransform（红线 A8，禁止 Width / Height / Margin）；
        /// App.AnimationsEnabled=false（系统减少动效，红线 A11）时整体跳过 ——
        /// 终态由默认属性值保证（Opacity 默认 1、无 RenderTransform 即 Y=0）。
        ///
        /// 页面常驻模型切页只改 Visibility，Unloaded 不再触发（B08 相关，见 Navigate
        /// 注释），所以动画挂在 Navigate 里而不是页面的 Loaded —— 那里永远只会响一次。
        /// </summary>
        private void PlayPageEnterAnimation(UIElement page)
        {
            if (page == null || !App.AnimationsEnabled) return;

            double offsetY = Fluent.TokenDouble("Space.12", 12);
            TranslateTransform rise = new TranslateTransform(0, offsetY);
            page.RenderTransform = rise;

            // 300ms = Motion.Duration.Normal；EaseOut 等价 CubicEase(0,0,.2,1)（Motion.Ease.Normal）。
            Duration duration = ReadResourceDuration("Motion.Duration.Normal",
                TimeSpan.FromMilliseconds(300));
            IEasingFunction ease = ReadEasingFunction("Motion.Ease.Normal", EasingMode.EaseOut);

            DoubleAnimation fade = new DoubleAnimation(0, 1, duration);
            fade.EasingFunction = ease;
            page.BeginAnimation(UIElement.OpacityProperty, fade);

            DoubleAnimation slide = new DoubleAnimation(offsetY, 0, duration);
            slide.EasingFunction = ease;
            rise.BeginAnimation(TranslateTransform.YProperty, slide);
        }

        /// <summary>
        /// 读动效缓动令牌（Tokens.xaml §8：Motion.Ease.* 是 x:Shared="False" 的
        /// CubicEase，注释明确「供 C# 侧复用」）。令牌缺失时回落语义等价的默认实例 ——
        /// 动画不应因资源缺失而缺席，也不该因此抛。
        /// </summary>
        private static IEasingFunction ReadEasingFunction(string key, EasingMode fallbackMode)
        {
            object value = Application.Current == null ? null : Application.Current.Resources[key];
            CubicEase ease = value as CubicEase;
            if (ease != null) return ease;
            return new CubicEase { EasingMode = fallbackMode };
        }

        private static void SyncSelection(ListBox list, string page)
        {
            if (list == null) return;
            foreach (object raw in list.Items)
            {
                ListBoxItem item = raw as ListBoxItem;
                if (item != null) item.IsSelected = (item.Tag as string) == page;
            }
        }

        /// <summary>折叠态要动的导航三部件：项（ToolTip）、标签（淡入淡出）、图标盒（边距）。</summary>
        private sealed class NavItemParts
        {
            public ListBoxItem Item;
            public TextBlock Label;
            public Grid IconBox;
        }

        /// <summary>响应式入口：跨过 1080 断点时折叠 / 展开侧栏（契约 §4）。</summary>
        private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
        {
            // 最小化时 ActualWidth=0，会把侧栏误判成折叠、恢复时又放一遍 ——
            // 白搭一次 150ms 淡入，直接跳过最小化态的判定。
            if (WindowState == WindowState.Minimized) return;

            bool auto = ActualWidth < ResponsiveBreakpoint;
            // 用户手动定过折叠态时，只要窗口还在断点的同一侧，就听用户的 ——
            // 否则「在 1000px 宽手动展开」会被下一次 SizeChanged 立刻打回 64px。
            if (_navManual && auto == _lastAutoCollapsed) return;
            // 真的跨过断点了：手动态失效，交还自动规则（符合「窗口太窄就该收」的直觉）。
            if (_navManual) _navManual = false;

            _lastAutoCollapsed = auto;
            SetNavCollapsed(auto);
        }

        /// <summary>
        /// 切换侧栏展开 / 折叠态（契约 §4：窗口宽 &lt;1080 → 64px 图标栏，≥1080 → 248）。
        ///
        /// 折叠时「先淡出标签、后收布局」，展开时「先放布局、后淡入」——
        /// 顺序不能反：折叠时若先缩列宽，Star 列的标签会被压成 0 宽，
        /// 150ms 淡出就什么都看不见了（等于瞬间消失，违背契约的「淡入淡出」）。
        /// </summary>
        private void SetNavCollapsed(bool collapsed)
        {
            if (_navCollapsed == collapsed) return;
            _navCollapsed = collapsed;

            if (collapsed)
            {
                FadeNavLabels(false, delegate { ApplyNavChrome(true); });
            }
            else
            {
                ApplyNavChrome(false);
                FadeNavLabels(true, null);
            }
        }

        /// <summary>
        /// 重放窗口级 DWM 外观（标题栏深浅 / Mica / 圆角），并按**真实结果**决定外壳底色。
        ///
        /// 两个调用点：
        ///   · OnSourceInitialized —— 窗口刚拿到句柄时；
        ///   · App 的 ThemeChanged 回调 —— 用户在设置页切深浅色之后（见那里的注释）。
        /// 句柄为零（窗口还没起来）直接跳过。
        /// </summary>
        public void ReapplyWindowBackdrop()
        {
            if (_windowHandle == IntPtr.Zero) return;
            ThemeManager.ApplyToWindow(_windowHandle);
            ApplyShellBackdrop();
        }

        /// <summary>
        /// 按 Mica 的真实可用性决定「窗口底色 + 整窗表面」。
        ///
        /// 底色只铺在 _shellRoot 一处：标题栏、侧栏、内容区都在它上面，
        /// 因此天然是同一块连续表面（用户要求「左右颜色统一」，第三版把标题栏也纳入了）。
        /// 只改两处引用，不重建视觉树 —— DynamicResource 会就地刷新。
        /// </summary>
        private void ApplyShellBackdrop()
        {
            if (ThemeManager.MicaApplied)
            {
                Background = Brushes.Transparent;
                if (_shellRoot != null)
                {
                    _shellRoot.SetResourceReference(Panel.BackgroundProperty, "Brush.Bg.ContentOverlay");
                }
                return;
            }

            // Mica 不可用：窗口必须有不透明底色，否则透明客户区会露出黑底。
            SetResourceReference(BackgroundProperty, "Brush.Bg.Mica");
            if (_shellRoot != null)
            {
                _shellRoot.SetResourceReference(Panel.BackgroundProperty, "Brush.Bg.Card");
            }
        }

        /// <summary>
        /// 沉浸式标题栏：左侧汉堡 + 产品名，右侧留给系统 caption 按钮。
        ///
        /// 为什么右侧要留 140px：`UseAeroCaptionButtons` 让 DWM 把最小化/最大化/关闭
        /// 画在客户区右上角（Win11 是 3×46 宽 ≈ 138）。不留位的话，将来往右放任何
        /// 内容都会钻到按钮下面，而且看起来像「按钮浮在内容上」。
        ///
        /// 拖拽：整条 48px 由 WindowChrome 的 CaptionHeight 接管（拖动、双击最大化、
        /// Aero Snap 都是原生的），只有标记了 IsHitTestVisibleInChrome 的元素可点。
        /// </summary>
        private Grid BuildTitleBar()
        {
            Grid bar = new Grid();
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            _navToggle = BuildNavIconButton("Geo.Icon.Menu", "收起侧栏");
            _navToggle.Margin = new Thickness(Fluent.TokenDouble("Space.12", 12), 0,
                Fluent.TokenDouble("Space.4", 4), 0);
            _navToggle.VerticalAlignment = VerticalAlignment.Center;
            _navToggle.Click += delegate { ToggleNavCollapsed(); };
            // 标题栏整条是 DWM 的拖拽区：不显式声明，点击会被当成「拖动窗口」。
            WindowChrome.SetIsHitTestVisibleInChrome(_navToggle, true);
            Grid.SetColumn(_navToggle, 0);
            bar.Children.Add(_navToggle);

            TextBlock title = Fluent.Text("素材工作台",
                Fluent.TokenDouble("FontSize.Caption", 12), false, false);
            title.VerticalAlignment = VerticalAlignment.Center;
            title.Margin = new Thickness(Fluent.TokenDouble("Space.4", 4), 0, 0, 0);
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            Grid.SetColumn(title, 1);
            bar.Children.Add(title);

            StackPanel captions = BuildCaptionButtons();
            Grid.SetColumn(captions, 2);
            bar.Children.Add(captions);

            return bar;
        }

        /// <summary>窗口状态变化时切换最大化按钮的字形与提示文案。</summary>
        private void UpdateMaximizeGlyph()
        {
            if (_maximizeButton == null) return;
            bool maximized = WindowState == WindowState.Maximized;
            _maximizeButton.Content = BuildCaptionGlyph(maximized ? "Restore" : "Maximize");
            string name = maximized ? "向下还原" : "最大化";
            AutomationProperties.SetName(_maximizeButton, name);
            _maximizeButton.ToolTip = name;
        }

        /// <summary>
        /// 标题栏右上角三颗按钮（最小化 / 最大化·还原 / 关闭）。
        /// 尺寸与顺序对齐 Win11：46×32、贴顶、从右到左「关闭 → 最大化 → 最小化」。
        /// </summary>
        private StackPanel BuildCaptionButtons()
        {
            StackPanel host = new StackPanel();
            host.Orientation = Orientation.Horizontal;
            host.HorizontalAlignment = HorizontalAlignment.Right;
            host.VerticalAlignment = VerticalAlignment.Top;

            host.Children.Add(CreateCaptionButton("Minimize", "最小化", false,
                delegate { WindowState = WindowState.Minimized; }));

            _maximizeButton = CreateCaptionButton("Maximize", "最大化", false,
                delegate
                {
                    WindowState = WindowState == WindowState.Maximized
                        ? WindowState.Normal
                        : WindowState.Maximized;
                });
            host.Children.Add(_maximizeButton);

            host.Children.Add(CreateCaptionButton("Close", "关闭", true,
                delegate { Close(); }));

            return host;
        }

        private Button CreateCaptionButton(string glyphKind, string automationName,
            bool isClose, Action action)
        {
            Button button = new Button();
            Style style = Fluent.LookupStyle(isClose ? "CaptionCloseButton" : "CaptionButton");
            if (style != null) button.Style = style;
            button.Content = BuildCaptionGlyph(glyphKind);
            AutomationProperties.SetName(button, automationName);
            button.ToolTip = automationName;
            button.Click += delegate { action(); };
            // 标题栏是 DWM 拖拽区，按钮必须显式声明可点，否则点击变成拖窗。
            WindowChrome.SetIsHitTestVisibleInChrome(button, true);
            return button;
        }

        /// <summary>
        /// caption 字形：10×10 的 1px 描边几何（Win11 的按钮图标就是细线）。
        /// 用绝对坐标 + Stretch=None，避免 Stretch 缩放把 1px 描边变成 0.8px 的发虚线。
        /// Stroke 绑到按钮 Foreground：关闭按钮 hover 时只改 Foreground 就能转白。
        /// </summary>
        private static System.Windows.Shapes.Path BuildCaptionGlyph(string kind)
        {
            System.Windows.Shapes.Path glyph = new System.Windows.Shapes.Path();
            glyph.Width = 10;
            glyph.Height = 10;
            glyph.Stretch = Stretch.None;
            glyph.StrokeThickness = 1;
            glyph.SnapsToDevicePixels = true;
            glyph.StrokeLineJoin = PenLineJoin.Miter;
            switch (kind)
            {
                case "Minimize":
                    glyph.Data = Geometry.Parse("M0,5 L10,5");
                    break;
                case "Restore":
                    // 还原：前面一个完整的框 + 后面一个错位的框
                    glyph.Data = Geometry.Parse("M2.5,0.5 L9.5,0.5 L9.5,7.5 M0.5,2.5 L7.5,2.5 L7.5,9.5 Z");
                    break;
                case "Close":
                    glyph.Data = Geometry.Parse("M0.5,0.5 L9.5,9.5 M9.5,0.5 L0.5,9.5");
                    break;
                default:
                    glyph.Data = Geometry.Parse("M0.5,0.5 L9.5,0.5 L9.5,9.5 L0.5,9.5 Z");
                    break;
            }
            glyph.SetBinding(System.Windows.Shapes.Shape.StrokeProperty,
                new System.Windows.Data.Binding("Foreground")
                {
                    RelativeSource = new System.Windows.Data.RelativeSource(
                        System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(Button), 1)
                });
            return glyph;
        }

        /// <summary>
        /// 侧栏图标按钮（折叠 / 展开共用）：32×32 命中区 + 16px 矢量图标 + 幽灵按钮样式。
        ///
        /// 为什么不复用 Fluent.Button：那是文字按钮，Padding 是 16,0，
        /// 图标塞进去会被左右内边距挤成一条竖线；这里必须 0 内边距 + 居中。
        /// </summary>
        private static Button BuildNavIconButton(string geometryKey, string automationName,
            double iconSize = 0, string strokeKey = null)
        {
            Button button = new Button();
            Style ghost = Fluent.LookupStyle(Fluent.StyleGhostButton);
            if (ghost != null) button.Style = ghost;
            System.Windows.Shapes.Path glyph = Fluent.Icon(geometryKey, Fluent.StyleIcon);
            // 隐藏态轨道上只有一个图标，16px + 次级色在深色纸上几乎看不见 ——
            // 那里放大到 18px 并用主文字色，保证「唯一的入口」一眼能找到。
            if (iconSize > 0)
            {
                glyph.Width = iconSize;
                glyph.Height = iconSize;
            }
            if (!string.IsNullOrEmpty(strokeKey))
            {
                glyph.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, strokeKey);
            }
            button.Content = glyph;
            double hit = Fluent.TokenDouble("Size.HitMin", 32);
            button.Width = hit;
            button.Height = hit;
            button.MinWidth = 0;
            button.Padding = new Thickness(0);
            button.HorizontalContentAlignment = HorizontalAlignment.Center;
            button.VerticalContentAlignment = VerticalAlignment.Center;
            // 图标按钮没有可见文字，读屏软件只能靠 Name 识别（契约 A9）。
            AutomationProperties.SetName(button, automationName);
            button.ToolTip = automationName;
            return button;
        }

        /// <summary>
        /// 把「当前折叠态」落到布局上（唯一写列宽的地方）。
        ///
        /// 两态：展开 248 / 紧凑 64。紧凑态**保留全部页面图标**（只隐藏文字标签），
        /// 所以收起侧栏之后依然能一键切页 —— 这是用户反馈的核心诉求：
        /// 「隐藏掉之后要显示小图标，我好切换」。
        /// </summary>
        private void ApplyNavMode()
        {
            // 构造期兜底：SizeChanged 理论上在 Show 之后才来，但构造函数里调整
            // 控件顺序是常事，这里少一个空引用就少一次「启动即崩」的可能。
            if (_navColumn == null || _navHost == null || _navBorder == null) return;

            _navColumn.Width = new GridLength(_navCollapsed
                ? CollapsedNavWidth
                : Fluent.TokenDouble("Size.NavWidth", 248));

            // 顶栏已经有 48px 标题行，侧栏顶部只留 8 的呼吸，避免和标题行之间出现大洞。
            _navBorder.Padding = new Thickness(8, Fluent.TokenDouble("Space.8", 8), 8,
                Fluent.TokenDouble("Space.12", 12));

            // 顶栏汉堡的语义跟着状态走，读屏与 ToolTip 都要说清楚点下去会发生什么。
            if (_navToggle != null)
            {
                string toggleName = _navCollapsed ? "展开侧栏" : "收起侧栏";
                AutomationProperties.SetName(_navToggle, toggleName);
                _navToggle.ToolTip = toggleName;
            }
        }

        /// <summary>
        /// 顶栏汉堡：手动切换「展开 / 紧凑」。标记为手动态，窗口宽度不再自动覆盖它
        /// （除非窗口真的跨过 1080 断点，见 OnWindowSizeChanged）。
        /// </summary>
        private void ToggleNavCollapsed()
        {
            _navManual = true;
            SetNavCollapsed(!_navCollapsed);
        }

        /// <summary>
        /// 侧栏 chrome 的折叠 / 展开：列宽直接切换（契约许可「列宽可直接切换」），
        /// 分组标题、版本号、图标边距同步切。<b>不动标签可见性</b> —— 那归
        /// FadeNavLabels 管，保证「先淡后收 / 先放后淡」的衔接（见 SetNavCollapsed 注释）。
        ///
        /// 齿轮图标两层都保留：只留圆环或只留辐条都认不出是「设置」，整枚隐藏更会让
        /// 设置项在图标栏里彻底不可达 —— 与契约 §4「只留 18px 图标」及折叠态
        /// ToolTip / AutomationProperties.Name 的可达性要求自相矛盾。
        /// 真正为 64px 轨道让位的是徽标：~36px 的计数徽标放进来会被禁用横向滚动的
        /// 滚动区裁掉，不如收起来，展开时再按当前隐藏窗口数恢复。
        /// </summary>
        private void ApplyNavChrome(bool collapsed)
        {
            // 列宽统一交给 ApplyNavMode：它还要看「是否被用户手动隐藏」，
            // 这里再写一次宽度就成了第二套真相（隐藏时会被这行改回 64/248）。
            ApplyNavMode();

            _toolsCaption.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
            _appsCaption.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
            _versionText.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;

            foreach (NavItemParts parts in _navItems)
            {
                // 展开态图标右边距 12 是给文字标签留的间隔；折叠态收到左右各 3，
                // 让 18px 图标在 24px 内容区里居中（算术见 CollapsedIconInset 注释）。
                parts.IconBox.Margin = collapsed
                    ? new Thickness(CollapsedIconInset, 0, CollapsedIconInset, 0)
                    : new Thickness(0, 0, 12, 0);
                // 折叠态没有文字，ToolTip 顶上；展开态文字就在手边，撤掉免打扰。
                parts.Item.ToolTip = collapsed ? parts.Label.Text : null;
            }

            if (collapsed)
            {
                _bossBadge.Visibility = Visibility.Collapsed;
            }
            else
            {
                // 展开时按当前隐藏窗口数恢复徽标可见性（SetBadge 内部按 "0"/空 隐藏）。
                SetBadge(_bossBadge, _context.BossKey.HiddenCount.ToString());
            }
        }

        /// <summary>
        /// 导航标签的 150ms 淡入 / 淡出（契约 §4「折叠动画 150ms 淡入淡出」；
        /// 红线 A8：只动 Opacity，不动 Width / Margin）。时长读 Motion.Ms.Fast 令牌，
        /// 缓动读 Motion.Ease.Fast（x:Shared="False" 的 CubicEase，Tokens.xaml §8
        /// 注明「供 C# 侧 Storyboard / DispatcherTimer 复用」）。
        ///
        /// 收尾用「剩余计数」而不是某一条动画的 Completed：四个标签是四条独立
        /// DoubleAnimation，任一条先完成都不代表全部结束；且动画被后来的
        /// BeginAnimation 替换时 Completed 不触发，正好用于丢弃已过期的目标态。
        /// 系统减少动效（App.AnimationsEnabled=false，红线 A11）时直接切终态。
        /// </summary>
        private void FadeNavLabels(bool show, Action completed)
        {
            List<TextBlock> labels = new List<TextBlock>();
            foreach (NavItemParts parts in _navItems)
            {
                if (parts.Label != null) labels.Add(parts.Label);
            }
            if (labels.Count == 0)
            {
                if (completed != null) completed();
                return;
            }

            if (!App.AnimationsEnabled)
            {
                foreach (TextBlock label in labels)
                {
                    // 先摘掉可能残留的动画，直接赋值才生效（动画优先级高于本地值）。
                    label.BeginAnimation(UIElement.OpacityProperty, null);
                    label.Opacity = show ? 1 : 0;
                    label.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                }
                if (completed != null) completed();
                return;
            }

            double ms = ReadResourceDouble("Motion.Ms.Fast", 150);   // 对应 Motion.Duration.Fast 150ms
            IEasingFunction ease = ReadEasingFunction("Motion.Ease.Fast", EasingMode.EaseInOut);
            int remaining = labels.Count;
            foreach (TextBlock label in labels)
            {
                if (show)
                {
                    label.BeginAnimation(UIElement.OpacityProperty, null);
                    label.Visibility = Visibility.Visible;
                    label.Opacity = 0;
                }
                // 单参构造（只给 To）：From 取当前值。显式 From 会在上一段动画进行中
                // 被打断时先跳回 From 再动画（150ms 内反复跨断点拖拽时可见闪跳）。
                DoubleAnimation fade = new DoubleAnimation(show ? 1.0 : 0.0,
                    TimeSpan.FromMilliseconds(ms));
                fade.EasingFunction = ease;
                fade.Completed += delegate
                {
                    remaining--;
                    if (remaining > 0) return;
                    if (!show)
                    {
                        // 淡出全部结束后才收 Visibility：提前切会让 WPF 直接跳过绘制，淡出看不见。
                        foreach (TextBlock done in labels) done.Visibility = Visibility.Collapsed;
                    }
                    if (completed != null) completed();
                };
                label.BeginAnimation(UIElement.OpacityProperty, fade);
            }
        }

        private void OnClosing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            Core.Shell.WindowStateService.Capture(this, _context.Settings.WindowState);
            if (_context.Settings.Startup.MinimizeToTrayOnClose && !App.IsExiting)
            {
                e.Cancel = true;
                Hide();
                App.Instance.ShowTrayHint();
                return;
            }
            _context.BossKey.ReleaseAll("application exit");
            _context.Save();
        }
    }
}
