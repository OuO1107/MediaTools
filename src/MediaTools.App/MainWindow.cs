using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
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
            SetResourceReference(BackgroundProperty, ThemeKeys.MicaBackground);
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI");
            FontSize = 14;
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;

            Grid shell = new Grid();
            shell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(248) });
            shell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            Border navBorder = new Border();
            navBorder.Padding = new Thickness(8, 24, 8, 12);
            navBorder.SetResourceReference(BackgroundProperty, ThemeKeys.AppBackground);

            DockPanel navHost = new DockPanel();
            StackPanel navPanel = new StackPanel();
            navPanel.Children.Add(Fluent.Caption("工具"));
            navPanel.Children.Add(Fluent.Spacer(4));

            _nav = new ListBox();
            _nav.SelectionChanged += OnNavigate;
            AddNavItem("素材整理", "sorter");
            AddNavItem("时间线转换", "resolve");
            AddNavItem("老板键", "bosskey");
            navPanel.Children.Add(_nav);
            DockPanel.SetDock(navPanel, Dock.Top);
            navHost.Children.Add(navPanel);

            StackPanel footer = new StackPanel();
            DockPanel.SetDock(footer, Dock.Bottom);
            footer.Children.Add(Fluent.Caption("应用"));
            ListBox appNav = new ListBox();
            ListBoxItem settingsItem = new ListBoxItem();
            settingsItem.Content = "设置";
            settingsItem.Tag = "settings";
            settingsItem.Selected += delegate { Navigate("settings"); };
            appNav.Items.Add(settingsItem);
            footer.Children.Add(appNav);
            footer.Children.Add(Fluent.Spacer(8));
            TextBlock version = Fluent.Caption("版本 1.0.0 · 管理员权限");
            version.SetResourceReference(TextBlock.ForegroundProperty, ThemeKeys.TextTertiary);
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

        /// <summary>全局快捷键与托盘重建消息都在这里收口。</summary>
        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WM_HOTKEY = 0x0312;
            if (msg == WM_HOTKEY && wParam.ToInt32() == MediaTools.Modules.BossKey.BossKeyService.HotkeyId)
            {
                _context.BossKey.HandleHotkey();
                handled = true;
            }
            return IntPtr.Zero;
        }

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
