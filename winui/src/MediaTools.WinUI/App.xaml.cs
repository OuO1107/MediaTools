#nullable enable

using System;
using System.Diagnostics;
using System.IO;
using Microsoft.UI.Xaml;
using MediaTools.WinUI.Settings;
using global::Windows.UI.ViewManagement;

namespace MediaTools.WinUI
{
    public partial class App : Application
    {
        private MainWindow? _window;
        private TrayApplicationIcon? _tray;
        private AccentResources? _accent;
        private readonly UISettings _uiSettings = new UISettings();
        private readonly AccessibilitySettings _accessibility = new AccessibilitySettings();
        internal SettingsService Settings { get; }
        internal bool TrayAvailable => _tray?.IsAvailable == true;
        internal string CurrentAccentColor => _accent?.CurrentColor ?? Settings.Snapshot.CustomAccentColor;
        internal string? RuntimeWarning { get; private set; }
        // 与整理/转换已复用的 AppLog 保持同一日志目录；不读取旧设置文件。
        internal string LogDirectory => MediaTools.Core.AppPaths.LogFolder;

        public App()
        {
            InitializeComponent();
            try
            {
                var data = Microsoft.Windows.Storage.ApplicationData.GetForUnpackaged("MediaTools", "MediaTools.WinUI");
                Settings = new SettingsService(new JsonSettingsStore(data.LocalPath));
            }
            catch (Exception error)
            {
                Debug.WriteLine("[WinUI.Settings.Load] " + error);
                Settings = SettingsService.ReadOnly(
                    $"设置读取失败（0x{error.HResult:X8}）。请检查本地设置文件及目录权限，修复后重启。原文件未改动。");
            }
        }

        internal void ApplyTheme()
        {
            var saved = Settings.Snapshot;
            _accent?.Apply(saved);
            if (_window?.Content is FrameworkElement root)
            {
                root.RequestedTheme = saved.ThemeMode switch
                {
                    "Light" => ElementTheme.Light,
                    "Dark" => ElementTheme.Dark,
                    _ => ElementTheme.Default
                };
            }
        }

        protected override void OnLaunched(LaunchActivatedEventArgs args)
        {
            // 在任何页面创建前发布原生强调色画刷，后续更新同一画刷使主按钮即时变色。
            _accent = new AccentResources(Resources);
            ApplyTheme();
            _window = new MainWindow();
            _window.AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "MediaTools.ico"));
            _window.Closed += OnWindowClosed;
            _uiSettings.ColorValuesChanged += OnSystemColorsChanged;
            _accessibility.HighContrastChanged += OnHighContrastChanged;
            try
            {
                _tray = new TrayApplicationIcon(_window.DispatcherQueue,
                    () => _window?.ShowFromTray(), () => _window?.CloseForExit());
            }
            catch (Exception error)
            {
                ReportRuntimeFailure("托盘图标创建失败；窗口不会隐藏，关闭窗口将正常退出。", error);
            }
            ApplyTheme();
            if (ShellBehavior.StartHidden(Settings.Snapshot.Startup, TrayAvailable, Environment.GetCommandLineArgs()))
                _window.AppWindow.Hide();
            else _window.Activate();
            WriteLog("应用启动；托盘=" + TrayAvailable);
        }

        private void OnSystemColorsChanged(UISettings sender, object args) => QueueAppearanceUpdate();
        private void OnHighContrastChanged(AccessibilitySettings sender, object args) => QueueAppearanceUpdate();

        private void QueueAppearanceUpdate()
        {
            _window?.DispatcherQueue.TryEnqueue(() =>
            {
                if (_window is not null) ApplyTheme();
            });
        }

        private void OnWindowClosed(object sender, WindowEventArgs args)
        {
            _uiSettings.ColorValuesChanged -= OnSystemColorsChanged;
            _accessibility.HighContrastChanged -= OnHighContrastChanged;
            _tray?.Dispose();
            _tray = null;
            _window = null;
            WriteLog("应用正常退出");
            Exit();
        }

        internal void ReportRuntimeFailure(string message, Exception error)
        {
            RuntimeWarning = message + $"（0x{error.HResult:X8}）";
            Debug.WriteLine("[WinUI] " + message + " " + error);
            WriteLog(RuntimeWarning);
        }

        private void WriteLog(string message) => MediaTools.Core.Logging.AppLog.Info("WinUI", message);
    }
}
