using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using MediaTools.Core;
using MediaTools.Core.Platform;
using MediaTools.Core.Settings;
using MediaTools.Core.Theme;

namespace MediaTools.App.Views
{
    /// <summary>设置。缺失的外部工具不阻断使用，但副说明必须写清"缺了会怎样"。</summary>
    public class SettingsView : UserControl
    {
        private readonly AppContext _context;
        private readonly ComboBox _theme;
        private readonly CheckBox _followAccent;
        private readonly Button _swatch1;
        private readonly Button _swatch2;
        private readonly Button _swatch3;
        private readonly CheckBox _startWithWindows;
        private readonly CheckBox _startMinimized;
        private readonly CheckBox _minimizeToTray;
        private readonly TextBlock _pythonStatus;
        private readonly TextBlock _ffprobeStatus;
        private readonly TextBlock _ffmpegStatus;

        public SettingsView(AppContext context)
        {
            _context = context;

            ScrollViewer scroll = new ScrollViewer();
            scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            scroll.Padding = new Thickness(0, 0, 24, 32);
            StackPanel root = new StackPanel();
            root.Children.Add(Fluent.Spacer(16));
            root.Children.Add(Fluent.Title("设置"));
            root.Children.Add(Fluent.Caption("外观、启动行为与外部环境"));
            root.Children.Add(Fluent.Spacer(8));

            // 外观
            _theme = new ComboBox();
            _theme.MinWidth = 140;
            _theme.Items.Add("跟随系统");
            _theme.Items.Add("浅色");
            _theme.Items.Add("深色");
            _theme.SelectedIndex = ThemeIndex(_context.Settings.Appearance.ThemeMode);
            _theme.SelectionChanged += delegate
            {
                string mode = _theme.SelectedIndex == 1 ? "Light" : _theme.SelectedIndex == 2 ? "Dark" : "System";
                _context.Settings.Appearance.ThemeMode = mode;
                ThemeManager.Apply(mode);
                if (_context.Save != null) _context.Save();
            };

            _followAccent = new CheckBox();
            _followAccent.IsChecked = _context.Settings.Appearance.FollowAccentColor;
            _followAccent.Click += delegate
            {
                _context.Settings.Appearance.FollowAccentColor = _followAccent.IsChecked == true;
                ThemeManager.Apply(_context.Settings.Appearance.ThemeMode);
                if (_context.Save != null) _context.Save();
            };

            StackPanel accents = new StackPanel();
            accents.Orientation = Orientation.Horizontal;
            _swatch1 = BuildSwatch("#0067C0");
            _swatch2 = BuildSwatch("#0F7B6C");
            _swatch3 = BuildSwatch("#8E562E");
            accents.Children.Add(_swatch1);
            accents.Children.Add(_swatch2);
            accents.Children.Add(_swatch3);

            StackPanel appearance = new StackPanel();
            appearance.Children.Add(Fluent.Row("主题", "跟随 Windows 个性化设置", _theme));
            appearance.Children.Add(Fluent.Row("跟随系统强调色", "关闭后可指定固定强调色", _followAccent));
            appearance.Children.Add(Fluent.Row("强调色", "选择预设，或在下方输入 #RRGGBB", accents));
            root.Children.Add(Fluent.Card("外观", string.Empty, appearance));

            // 启动行为
            _startWithWindows = new CheckBox();
            _startWithWindows.IsChecked = _context.Settings.Startup.StartWithWindows;
            _startWithWindows.Click += delegate
            {
                _context.Settings.Startup.StartWithWindows = _startWithWindows.IsChecked == true;
                MediaTools.Core.Shell.StartupService.Apply(_startWithWindows.IsChecked == true, true);
                if (_context.Save != null) _context.Save();
            };
            _startMinimized = new CheckBox();
            _startMinimized.IsChecked = _context.Settings.Startup.StartMinimized;
            _startMinimized.Click += delegate
            {
                _context.Settings.Startup.StartMinimized = _startMinimized.IsChecked == true;
                if (_context.Save != null) _context.Save();
            };
            _minimizeToTray = new CheckBox();
            _minimizeToTray.IsChecked = _context.Settings.Startup.MinimizeToTrayOnClose;
            _minimizeToTray.Click += delegate
            {
                _context.Settings.Startup.MinimizeToTrayOnClose = _minimizeToTray.IsChecked == true;
                if (_context.Save != null) _context.Save();
            };

            StackPanel startup = new StackPanel();
            startup.Children.Add(Fluent.Row("开机自启", "本程序以管理员权限运行，自启走计划任务，不会再弹 UAC", _startWithWindows));
            startup.Children.Add(Fluent.Row("启动后最小化到托盘", string.Empty, _startMinimized));
            startup.Children.Add(Fluent.Row("关闭窗口时退到托盘", "关闭后仍可从托盘图标唤起", _minimizeToTray));
            root.Children.Add(Fluent.Card("启动行为", string.Empty, startup));

            // 外部工具
            _pythonStatus = Fluent.Caption(string.Empty);
            _ffprobeStatus = Fluent.Caption(string.Empty);
            _ffmpegStatus = Fluent.Caption(string.Empty);

            StackPanel tools = new StackPanel();
            tools.Children.Add(BuildToolRow("Python", _context.Python, _pythonStatus, delegate(string path)
            {
                _context.Settings.Tools.PythonPath = path;
            }));
            tools.Children.Add(BuildToolRow("ffprobe", _context.Ffprobe, _ffprobeStatus, delegate(string path)
            {
                _context.Settings.Tools.FfprobePath = path;
            }));
            tools.Children.Add(BuildToolRow("ffmpeg", _context.Ffmpeg, _ffmpegStatus, delegate(string path)
            {
                _context.Settings.Tools.FfmpegPath = path;
            }));
            root.Children.Add(Fluent.Card("外部工具", "缺失的功能会自动降级，不会崩溃", tools));

            // 关于
            Button openLog = Fluent.Button("打开日志目录", false, false, true);
            openLog.Click += delegate { TryOpen(AppPaths.LogFolder); };
            Button openSettings = Fluent.Button("打开", false, false, true);
            openSettings.Click += delegate { TryOpen(AppPaths.SettingsPath); };
            StackPanel about = new StackPanel();
            about.Children.Add(Fluent.Row("版本", "1.0.0 · " + AppPaths.DisplayName, openLog));
            about.Children.Add(Fluent.Row("设置文件", AppPaths.SettingsPath, openSettings));
            root.Children.Add(Fluent.Card("关于", string.Empty, about));

            scroll.Content = root;
            Content = scroll;

            RefreshToolStatus();
        }

        private static int ThemeIndex(string mode)
        {
            if (mode == "Light") return 1;
            if (mode == "Dark") return 2;
            return 0;
        }

        private Button BuildSwatch(string hex)
        {
            Button swatch = new Button();
            swatch.Width = 32;
            swatch.Height = 32;
            swatch.MinWidth = 32;
            swatch.Padding = new Thickness(0);
            swatch.Margin = new Thickness(0, 0, 8, 0);
            swatch.Background = ThemeManager.FromHex(hex);
            swatch.BorderBrush = ThemeManager.FromHex(hex);
            swatch.Click += delegate
            {
                _context.Settings.Appearance.CustomAccentColor = hex;
                _context.Settings.Appearance.FollowAccentColor = false;
                _followAccent.IsChecked = false;
                ThemeManager.Apply(_context.Settings.Appearance.ThemeMode);
                if (_context.Save != null) _context.Save();
            };
            return swatch;
        }

        private UIElement BuildToolRow(string name, ToolStatus status, TextBlock statusText, Action<string> onPicked)
        {
            Button pick = Fluent.Button("指定", false, false, true);
            pick.Click += delegate
            {
                Microsoft.Win32.OpenFileDialog dialog = new Microsoft.Win32.OpenFileDialog();
                dialog.Filter = "可执行文件|*.exe|所有文件|*.*";
                if (dialog.ShowDialog() == true)
                {
                    onPicked(dialog.FileName);
                    if (_context.Save != null) _context.Save();
                    if (_context.RefreshTools != null) _context.RefreshTools();
                    RefreshToolStatus();
                }
            };

            StackPanel text = new StackPanel();
            TextBlock title = Fluent.Text(name, 14, false, true);
            text.Children.Add(title);
            string detail = status == null || !status.Found
                ? (status == null ? "未探测" : status.Impact)
                : status.Path + (string.IsNullOrEmpty(status.Version) ? string.Empty : " · " + status.Version);
            TextBlock desc = Fluent.Caption(detail);
            desc.TextWrapping = TextWrapping.Wrap;
            desc.MaxWidth = 520;
            text.Children.Add(desc);

            Grid grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(text, 0);
            grid.Children.Add(text);

            Border pill = status == null || !status.Found
                ? Fluent.Pill("缺失", "warn")
                : Fluent.Pill("已就绪", "ok");
            pill.Margin = new Thickness(12, 0, 12, 0);
            Grid.SetColumn(pill, 1);
            grid.Children.Add(pill);

            Grid.SetColumn(pick, 2);
            grid.Children.Add(pick);

            Border wrap = new Border();
            wrap.Padding = new Thickness(0, 12, 0, 12);
            wrap.BorderThickness = new Thickness(0, 0, 0, 1);
            wrap.SetResourceReference(Border.BorderBrushProperty, ThemeKeys.DividerStroke);
            wrap.Child = grid;
            return wrap;
        }

        private void RefreshToolStatus()
        {
            _pythonStatus.Text = string.Empty;
            _ffprobeStatus.Text = string.Empty;
            _ffmpegStatus.Text = string.Empty;
        }

        private static void TryOpen(string target)
        {
            try
            {
                if (System.IO.Directory.Exists(target) || System.IO.File.Exists(target))
                {
                    Process.Start("explorer.exe", target);
                }
            }
            catch
            {
            }
        }
    }
}
