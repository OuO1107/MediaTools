#nullable enable

using System;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using MediaTools.WinUI.Pages;
using global::Windows.Graphics;

namespace MediaTools.WinUI
{
    public sealed partial class MainWindow : Window
    {
        private const string ShellTitle = "素材工作台";
        private bool _syncingNavigation;
        private bool _isClosed;
        private bool _hasActivated;
        private bool _exitRequested;
        // 段 5：窗口级看护跨页存活；构造不提权，只有页面按钮可以启动小进程。
        internal static MainWindow? ActiveShell { get; private set; }
        internal MediaTools.Windows.BossKey.BossKeyController BossKey { get; private set; } = null!;

        public MainWindow()
        {
            StartupTrace.Mark("MainWindow.ctor.begin");
            StartupTrace.Run("MainWindow.InitializeComponent", InitializeComponent);
            ContentFrame.NavigationFailed += OnContentNavigationFailed;
            ShellRoot.Loaded += OnShellLoaded;
            StartupTrace.Run("MainWindow.SetShellTitle", () => SetShellTitle(ShellTitle));
            StartupTrace.Run("MainWindow.Resize", () => AppWindow.Resize(new SizeInt32(1180, 800)));
            StartupTrace.Mark("MainWindow.TitleBar.begin");
            if (AppWindowTitleBar.IsCustomizationSupported())
            {
                // 只登记一次拖拽区；原生 TitleBar 管理 LeftHeader 交互区和系统按钮留白。
                ExtendsContentIntoTitleBar = true;
                AppTitleBar.Visibility = Visibility.Visible;
                SetTitleBar(AppTitleBar);
                AppWindow.TitleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
                AppWindow.TitleBar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
            }
            else
            {
                // 旧平台没有自定义顶栏，保留原侧栏入口。
                Navigation.IsPaneToggleButtonVisible = true;
            }
            StartupTrace.Mark("MainWindow.TitleBar.end");
            Activated += OnShellActivated;
            AppWindow.Closing += OnAppWindowClosing;
            ShellRoot.ActualThemeChanged += OnShellActualThemeChanged;
            ActiveShell = this;
            string? settingsFile = ((App)Application.Current).Settings.FilePath;
            BossKey = StartupTrace.Create("MainWindow.BossKeyController", () => new MediaTools.Windows.BossKey.BossKeyController(
                WinRT.Interop.WindowNative.GetWindowHandle(this),
                settingsFile is null ? null : System.IO.Path.GetDirectoryName(settingsFile)));
            Closed += (_, _) =>
            {
                StartupTrace.Mark("MainWindow.Closed");
                _isClosed = true;
                Activated -= OnShellActivated;
                AppWindow.Closing -= OnAppWindowClosing;
                ShellRoot.ActualThemeChanged -= OnShellActualThemeChanged;
                ShellRoot.Loaded -= OnShellLoaded;
                ContentFrame.NavigationFailed -= OnContentNavigationFailed;
                BossKey.Dispose();
                ActiveShell = null;
            };
            StartupTrace.Mark("MainWindow.FirstNavigation.begin");
            Navigation.SelectedItem = Navigation.MenuItems[0];
            StartupTrace.Mark("MainWindow.FirstNavigation.end");
            StartupTrace.Mark("MainWindow.ctor.end");
        }

        private void OnShellLoaded(object sender, RoutedEventArgs args) =>
            StartupTrace.Mark("MainWindow.ShellRoot.Loaded page=" + ContentFrame.CurrentSourcePageType?.FullName);

        private void OnContentNavigationFailed(object sender, NavigationFailedEventArgs args) =>
            StartupTrace.Failure("Frame.NavigationFailed page=" + args.SourcePageType?.FullName, args.Exception);

        private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
        {
            var app = (App)Application.Current;
            if (Settings.ShellBehavior.CloseToTray(app.Settings.Snapshot.Startup, app.TrayAvailable, _exitRequested))
            {
                args.Cancel = true;
                AppWindow.Hide();
            }
        }

        internal void ShowFromTray()
        {
            if (_isClosed) return;
            AppWindow.Show();
            if (AppWindow.Presenter is OverlappedPresenter presenter && presenter.State == OverlappedPresenterState.Minimized)
                presenter.Restore();
            Activate();
        }

        internal void CloseForExit()
        {
            _exitRequested = true;
            Close();
        }

        private void SetShellTitle(string title)
        {
            Title = title;
            AppTitleBar.Title = title;
        }

        private void OnShellActivated(object sender, WindowActivatedEventArgs args)
        {
            StartupTrace.Mark("MainWindow.Activated state=" + args.WindowActivationState);
            if (_isClosed || args.WindowActivationState == WindowActivationState.Deactivated)
            {
                return;
            }

            // OnLaunched 先 ApplyTheme 再 Activate；在窗口激活后确定性设置原生标题栏主题。
            _hasActivated = true;
            StartupTrace.Run("MainWindow.UpdateTitleBarColors", UpdateTitleBarColors);
        }

        private void OnShellActualThemeChanged(FrameworkElement sender, object args)
        {
            // ActualTheme 已变化；在 UI 主题事件中直接重推，避免异步队列形成不确定窗口。
            if (_hasActivated && !_isClosed)
            {
                UpdateTitleBarColors();
            }
        }

        private void UpdateTitleBarColors()
        {
            if (_isClosed || !AppWindowTitleBar.IsCustomizationSupported()) return;

            var titleBar = AppWindow.TitleBar;
            // 先清显式颜色覆盖，再应用当前主题；按钮字形在下方显式重推。
            titleBar.BackgroundColor = null;
            titleBar.ForegroundColor = null;
            titleBar.InactiveBackgroundColor = null;
            titleBar.InactiveForegroundColor = null;
            titleBar.ButtonBackgroundColor = null;
            titleBar.ButtonForegroundColor = null;
            titleBar.ButtonInactiveBackgroundColor = null;
            titleBar.ButtonInactiveForegroundColor = null;
            titleBar.ButtonHoverBackgroundColor = null;
            titleBar.ButtonHoverForegroundColor = null;
            titleBar.ButtonPressedBackgroundColor = null;
            titleBar.ButtonPressedForegroundColor = null;
            // 先清覆盖再选主题；“系统”档也只看根元素的实际明暗，不另读设置或系统注册表。
            titleBar.PreferredTheme = ShellRoot.ActualTheme == ElementTheme.Dark
                ? TitleBarTheme.Dark : TitleBarTheme.Light;
            if (ExtendsContentIntoTitleBar)
            {
                // 内容延伸时不能只依赖 PreferredTheme 刷新原生按钮字形。
                var buttonForeground = ShellRoot.ActualTheme == ElementTheme.Dark
                    ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
                titleBar.ButtonForegroundColor = buttonForeground;
                titleBar.ButtonHoverForegroundColor = buttonForeground;
                titleBar.ButtonPressedForegroundColor = buttonForeground;
                // 仅常态/失焦背景透明；悬停、按下和不可用语义仍由系统绘制。
                titleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
                titleBar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
            }
        }

        private void OnTitleBarPaneToggleClick(object sender, RoutedEventArgs args)
        {
            Navigation.IsPaneOpen = !Navigation.IsPaneOpen;
        }

        private void OnNavigationSelectionChanged(
            NavigationView sender, NavigationViewSelectionChangedEventArgs args)
        {
            // XAML 初始化时可能先触发空选择；只在 Frame 与选项均就绪后导航。
            if (_syncingNavigation || ContentFrame is null || args.SelectedItem is not NavigationViewItem item)
            {
                return;
            }

            Type? pageType = (item.Tag as string) switch
            {
                "ingest" => typeof(IngestPage),
                "sorter" => typeof(SorterPage),
                "timeline" => typeof(TimelinePage),
                "lut" => typeof(LutSplitPage),
                "bosskey" => typeof(BossKeyPage),
                "settings" => typeof(SettingsPage),
                _ => null
            };

            if (pageType is null || ContentFrame.CurrentSourcePageType == pageType)
            {
                return;
            }

            bool navigated = StartupTrace.Create("Frame.Navigate page=" + pageType.FullName,
                () => ContentFrame.Navigate(pageType, null, args.RecommendedNavigationTransitionInfo));
            if (!navigated)
            {
                StartupTrace.Mark("Frame.Navigate.false page=" + pageType.FullName);
                throw new InvalidOperationException("占位页面导航失败：" + pageType.Name);
            }

            // 本段只有顶层页签，没有后退入口，不累积不可见的导航历史。
            ContentFrame.BackStack.Clear();
        }

        private void OnContentNavigated(object sender, NavigationEventArgs args)
        {
            StartupTrace.Mark("Frame.Navigated page=" + args.SourcePageType?.FullName);
            string? tag = args.SourcePageType == typeof(SorterPage) ? "sorter"
                : args.SourcePageType == typeof(IngestPage) ? "ingest"
                : args.SourcePageType == typeof(TimelinePage) ? "timeline"
                : args.SourcePageType == typeof(LutSplitPage) ? "lut"
                : args.SourcePageType == typeof(BossKeyPage) ? "bosskey"
                : args.SourcePageType == typeof(SettingsPage) ? "settings" : null;
            if (tag is null) return;
            _syncingNavigation = true;
            try
            {
                foreach (object entry in Navigation.MenuItems)
                    if (entry is NavigationViewItem item && (item.Tag as string) == tag)
                        Navigation.SelectedItem = item;
                foreach (object entry in Navigation.FooterMenuItems)
                    if (entry is NavigationViewItem item && (item.Tag as string) == tag)
                        Navigation.SelectedItem = item;
            }
            finally { _syncingNavigation = false; }
            ContentFrame.BackStack.Clear();
        }
    }
}
