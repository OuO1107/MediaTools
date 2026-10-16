using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using MediaTools.Core.Theme;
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
        private bool _syncing;
        private IntPtr _windowHandle;
        private HwndSource _source;

        /// <summary>当前 DPI 缩放（1.0 = 96dpi）。WM_DPICHANGED 时更新，供需要按 DPI 换算的代码使用。</summary>
        private static double _dpiScaleX = 1.0;
        private static double _dpiScaleY = 1.0;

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

            Grid shell = new Grid();
            shell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(248) });
            shell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            // Mica 可用时两块区域都改用半透明薄层（Brush.Bg.*Overlay），
            // 让 DWM 背板透上来；不可用时走原来的不透明纯色。
            // 原型 .nav / .content 都是无背景的，只有 .app 有底色，这里保持一致。
            string navBrush = ThemeManager.SupportsMica ? "Brush.Bg.NavOverlay" : "Brush.Bg.App";
            string contentBrush = ThemeManager.SupportsMica ? "Brush.Bg.ContentOverlay" : "Brush.Bg.Mica";

            Border navBorder = new Border();
            navBorder.Padding = new Thickness(8, 24, 8, 12);
            navBorder.SetResourceReference(BackgroundProperty, navBrush);

            DockPanel navHost = new DockPanel();
            StackPanel navPanel = new StackPanel();
            navPanel.Children.Add(NavCaption("工具"));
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
            _nav.SelectionChanged += OnNavigate;
            AddNavItem("素材整理", "sorter", "Geo.Icon.Sorter", null);
            AddNavItem("时间线转换", "resolve", "Geo.Icon.Resolve", null);
            ListBoxItem bossKeyItem = BuildNavItem("老板键", "bosskey", "Geo.Icon.BossKey", "Geo.Icon.BossKeySlash");
            _nav.Items.Add(bossKeyItem);
            // 徽标显示当前隐藏了几个窗口（原型 .navitem .badge「隐藏 3」）。
            // BossKeyService.Changed 在绑定/释放时都会发，所以这里刷新一次即可持续跟随。
            _bossBadge = AttachBadge(bossKeyItem);
            SetBadge(_bossBadge, context.BossKey.HiddenCount.ToString());
            navPanel.Children.Add(_nav);
            DockPanel.SetDock(navPanel, Dock.Top);
            navHost.Children.Add(navPanel);

            StackPanel footer = new StackPanel();
            DockPanel.SetDock(footer, Dock.Bottom);
            footer.Children.Add(NavCaption("应用"));
            _appNav = new ListBox();
            _appNav.ItemContainerStyle = Fluent.LookupStyle(Fluent.StyleNavItem);
            _appNav.Background = Brushes.Transparent;
            _appNav.BorderThickness = new Thickness(0);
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
            TextBlock version = Fluent.Caption("版本 1.0.0 · 管理员权限");
            version.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text.Tertiary");
            footer.Children.Add(version);
            navHost.Children.Add(footer);

            navBorder.Child = navHost;
            Grid.SetColumn(navBorder, 0);
            shell.Children.Add(navBorder);

            _contentHost = new Border();
            _contentHost.SetResourceReference(BackgroundProperty, contentBrush);
            Grid.SetColumn(_contentHost, 1);
            shell.Children.Add(_contentHost);

            // 内容宿主里放一个 Grid 承载所有页面（叠放），_contentHost 本身仍是背景/边框宿主，
            // contentBrush 逻辑不受影响。页面在这里被一次性挂上树后就永不摘除，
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
            shell.Children.Add(_toastLayer);

            Content = shell;

            // 只登记工厂，不构造页面：启动构造 4 页 → 1 页。
            // 下面 Navigate("sorter") 会让 sorter 立即构造，其余 3 页推迟到用户第一次点到。
            // 工厂必须建在 Navigate 之前，否则 Navigate 会因页面名不在表里而拒绝。
            _pageFactories["sorter"] = delegate { return new SorterView(context); };
            _pageFactories["resolve"] = delegate { return new ResolveView(context); };
            _pageFactories["bosskey"] = delegate { return new BossKeyView(context); };
            _pageFactories["settings"] = delegate { return new SettingsView(context); };

            // 隐藏窗口数变化时刷新老板键徽标
            context.BossKey.Changed += delegate
            {
                SetBadge(_bossBadge, context.BossKey.HiddenCount.ToString());
            };

            SourceInitialized += OnSourceInitialized;
            Closing += OnClosing;
            Loaded += delegate { Core.Shell.WindowStateService.Restore(this, context.Settings.WindowState); };
            Navigate("sorter");
        }

        /// <summary>
        /// 在右下角弹一条轻提示，3.2 秒后自动淡出移除。
        /// 供各 View 在长任务完成时调用（扫描完成、整理完成、转换完成）。
        /// </summary>
        public void ShowToast(string message)
        {
            if (string.IsNullOrEmpty(message) || _toastLayer == null) return;

            ContentControl toast = Fluent.Toast(message);
            _toastLayer.Children.Add(toast);

            // 只保留最近 3 条，多的从最旧的开始移除，避免连续操作时堆成一面墙
            while (_toastLayer.Children.Count > 3)
            {
                _toastLayer.Children.RemoveAt(0);
            }

            System.Windows.Threading.DispatcherTimer timer =
                new System.Windows.Threading.DispatcherTimer();
            timer.Interval = TimeSpan.FromMilliseconds(3200);
            timer.Tick += delegate
            {
                timer.Stop();
                if (toast.Parent is Panel panel) panel.Children.Remove(toast);
            };
            timer.Start();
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
        /// </summary>
        private static ListBoxItem BuildNavItem(string text, string tag, string iconKey, string iconOverlayKey)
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
            }
            ThemeManager.ApplyToWindow(_windowHandle);
            _context.BossKey.RegisterHotkey(_windowHandle);
        }

        /// <summary>全局快捷键、托盘重建与 DPI 变更都在这里收口。</summary>
        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WM_HOTKEY = 0x0312;
            const int WM_DPICHANGED = 0x02E0;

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

            return IntPtr.Zero;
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
        private static void ApplyDpiChanged(IntPtr hwnd, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                uint dpiX = (uint)(wParam.ToInt64() & 0xFFFF);
                uint dpiY = (uint)((wParam.ToInt64() >> 16) & 0xFFFF);
                _dpiScaleX = dpiX == 0 ? 1.0 : dpiX / 96.0;
                _dpiScaleY = dpiY == 0 ? 1.0 : dpiY / 96.0;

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
