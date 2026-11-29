#nullable enable

using System;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using MediaTools.WinUI.Settings;

namespace MediaTools.WinUI
{
    public partial class App : Application
    {
        private Window? _window;
        internal SettingsService Settings { get; }

        public App()
        {
            InitializeComponent();
            try
            {
                // 未打包应用的 LocalSettings 使用注册表；本任务改用独立 LocalPath 文件。
                var data = Microsoft.Windows.Storage.ApplicationData.GetForUnpackaged(
                    "MediaTools", "MediaTools.WinUI");
                Settings = new SettingsService(new JsonSettingsStore(data.LocalPath));
            }
            catch (Exception error)
            {
                // 平台目录、JSON 或权限异常均让设置只读，错误在设置页明确展示。
                Debug.WriteLine("[WinUI.Settings.Load] " + error);
                Settings = SettingsService.ReadOnly(
                    $"设置读取失败（0x{error.HResult:X8}）。请检查本地设置文件及目录权限，修复后重启。原文件未改动。 ");
            }
        }

        internal void ApplyTheme()
        {
            if (_window?.Content is FrameworkElement root)
            {
                root.RequestedTheme = Settings.Snapshot.ThemeMode switch
                {
                    "Light" => ElementTheme.Light,
                    "Dark" => ElementTheme.Dark,
                    _ => ElementTheme.Default
                };
            }
        }

        protected override void OnLaunched(LaunchActivatedEventArgs args)
        {
            // 只装配隔离的新设置，不启动业务服务、不读取旧设置、不拉起提权 Agent。
            // 保持窗口强引用；入口与 bootstrap 均由新工程生成，不运行旧 WPF App。
            _window = new MainWindow();
            _window.AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "MediaTools.ico"));
            ApplyTheme();
            _window.Activate();
        }
    }
}
