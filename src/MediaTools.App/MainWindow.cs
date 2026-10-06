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
        private readonly Dictionary<string, UIElement> _pages = new Dictionary<string, UIElement>();
        private readonly ListBox _nav;
        private readonly Border _contentHost;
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
            // 窗口底色走轨 A 的 Brush.Bg.Mica（不支持 Mica 时的纯色回落），
            // ThemeManager.ApplyToWindow 再给窗口叠上真正的 Mica 材质。
            SetResourceReference(BackgroundProperty, "Brush.Bg.Mica");
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI");
            FontSize = 14;
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;

            Grid shell = new Grid();
            shell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(248) });
            shell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            Border navBorder = new Border();
            navBorder.Padding = new Thickness(8, 24, 8, 12);
            navBorder.SetResourceReference(BackgroundProperty, "Brush.Bg.App");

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
            AddNavItem("素材整理", "sorter");
            AddNavItem("时间线转换", "resolve");
            AddNavItem("老板键", "bosskey");
            navPanel.Children.Add(_nav);
            DockPanel.SetDock(navPanel, Dock.Top);
            navHost.Children.Add(navPanel);

            StackPanel footer = new StackPanel();
            DockPanel.SetDock(footer, Dock.Bottom);
            footer.Children.Add(NavCaption("应用"));
            ListBox appNav = new ListBox();
            appNav.ItemContainerStyle = Fluent.LookupStyle(Fluent.StyleNavItem);
            appNav.Background = Brushes.Transparent;
            appNav.BorderThickness = new Thickness(0);
            ListBoxItem settingsItem = new ListBoxItem();
            settingsItem.Content = "设置";
            settingsItem.Tag = "settings";
            settingsItem.Selected += delegate { Navigate("settings"); };
            appNav.Items.Add(settingsItem);
            footer.Children.Add(appNav);
            footer.Children.Add(Fluent.Spacer(8));
            TextBlock version = Fluent.Caption("版本 1.0.0 · 管理员权限");
            version.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text.Tertiary");
            footer.Children.Add(version);
            navHost.Children.Add(footer);

            navBorder.Child = navHost;
            Grid.SetColumn(navBorder, 0);
            shell.Children.Add(navBorder);

            _contentHost = new Border();
            Grid.SetColumn(_contentHost, 1);
            shell.Children.Add(_contentHost);

            Content = shell;

            _pages["sorter"] = new SorterView(context);
            _pages["resolve"] = new ResolveView(context);
            _pages["bosskey"] = new BossKeyView(context);
            _pages["settings"] = new SettingsView(context);

            SourceInitialized += OnSourceInitialized;
            Closing += OnClosing;
            Loaded += delegate { Core.Shell.WindowStateService.Restore(this, context.Settings.WindowState); };
            Navigate("sorter");
        }

        private void AddNavItem(string text, string tag)
        {
            ListBoxItem item = new ListBoxItem();
            item.Content = text;
            item.Tag = tag;
            _nav.Items.Add(item);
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

        public void Navigate(string page)
        {
            if (string.IsNullOrEmpty(page) || !_pages.ContainsKey(page)) return;
            _contentHost.Child = _pages[page];

            // 同步导航选中态
            foreach (object raw in _nav.Items)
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
