using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MediaTools.Core;
using MediaTools.Core.Logging;
using MediaTools.Core.Platform;
using MediaTools.Core.Theme;

namespace MediaTools.App.Views
{
    /// <summary>设置。缺失的外部工具不阻断使用，但副说明必须写清"缺了会怎样"。</summary>
    public class SettingsView : UserControl
    {
        private readonly AppContext _context;
        private readonly ListBox _theme;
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
        private Button _customSwatch;

        public SettingsView(AppContext context)
        {
            _context = context;

            ScrollViewer scroll = new ScrollViewer();
            scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            // 页面左右留白读轨 A 的 Padding.Page 令牌：改造前这里写死 Thickness(0, 0, 24, 32)，
            // 而 Tokens.xaml 里的 Padding.Page 是另一个值 —— 同一件事两处定义，
            // 「令牌是唯一来源」只对 XAML 成立。现在两边读同一份值（取不到才回落）。
            scroll.Padding = Fluent.TokenThickness("Padding.Page", new Thickness(0, 0, 24, 32));
            StackPanel root = new StackPanel();
            // 页面间距统一读轨 A 令牌（Tokens.xaml 的 Space.*）：不写魔法数，
            // 调间距只改令牌一处。取不到时回落与令牌现值一致，行为不退化。
            double gapRow = Fluent.TokenDouble("Space.RowGap", 12);        // 行间距
            double gapControl = Fluent.TokenDouble("Space.ControlGap", 8); // 控件间距
            double space16 = Fluent.TokenDouble("Space.16", 16);           // 页头顶留白
            double space20 = Fluent.TokenDouble("Space.20", 20);           // 页头与内容间距

            // 页头与其余三页同构（H1 + 一句 Caption、上 16 下 20）：本页没有页头操作，
            // 所以不用 Grid 双列，只把留白换成同一组令牌。
            StackPanel header = new StackPanel();
            header.Margin = new Thickness(0, space16, 0, space20);
            header.Children.Add(Fluent.Title("设置"));
            header.Children.Add(Fluent.Caption("外观、启动行为与外部环境"));
            root.Children.Add(header);

            // 外观
            // 主题三选一 → 轨 A 的 Segmented（原型用的就是分段控件）。
            // 不用下拉的原因同 SorterView 的识别模式：三个选项都很短，
            // 平铺比下拉少一次点击，且当前生效的主题一眼可见。
            _theme = Fluent.SegmentedListBox(
                new string[] { "跟随系统", "浅色", "深色" },
                ThemeIndex(_context.Settings.Appearance.ThemeMode));
            // 无障碍：分段控件没有可见 label，读屏软件只能靠 Name 识别（UI-08）。
            System.Windows.Automation.AutomationProperties.SetName(_theme, "主题");
            _theme.SelectionChanged += delegate
            {
                string mode = _theme.SelectedIndex == 1 ? "Light" : _theme.SelectedIndex == 2 ? "Dark" : "System";
                _context.Settings.Appearance.ThemeMode = mode;
                // 主题与强调色一起交给 ThemeManager 解析，它会发 ThemeChanged，
                // 由 ThemeLoader 统一切字典 + 重算强调色令牌。
                ApplyTheme();
            };

            _followAccent = new CheckBox();
            System.Windows.Automation.AutomationProperties.SetName(_followAccent, "跟随系统强调色");
            _followAccent.IsChecked = _context.Settings.Appearance.FollowAccentColor;
            _followAccent.Click += delegate
            {
                _context.Settings.Appearance.FollowAccentColor = _followAccent.IsChecked == true;
                ApplyTheme();
            };

            StackPanel accents = new StackPanel();
            accents.Orientation = Orientation.Horizontal;
            accents.VerticalAlignment = VerticalAlignment.Center;
            // 三个预设强调色是产品有意选定的常量（约定 10 的唯一例外），
            // 不是主题违规 —— 主题令牌管的是「跟随主题的那一套」，
            // 而这里恰恰是要脱离系统、钉死一个具体颜色。
            _swatch1 = BuildSwatch("#0067C0");
            _swatch2 = BuildSwatch("#0F7B6C");
            _swatch3 = BuildSwatch("#8E562E");
            accents.Children.Add(_swatch1);
            accents.Children.Add(_swatch2);
            accents.Children.Add(_swatch3);
            if (!string.IsNullOrEmpty(_context.Settings.Appearance.CustomAccentColor))
            {
                _customSwatch = BuildSwatch(_context.Settings.Appearance.CustomAccentColor);
                accents.Children.Add(_customSwatch);
            }

            // UI-02：改造前「强调色」的副说明写着「或在下方输入 #RRGGBB」，但界面里
            // 根本没有任何输入框 —— 文案承诺了一个不存在的控件。这里补上真正的输入框，
            // 让「自定义强调色」第一次真正可用（否则用户只能从三个预设里挑）。
            TextBox accentInput = new TextBox();
            accentInput.Width = 120;
            accentInput.Text = _context.Settings.Appearance.FollowAccentColor
                ? string.Empty
                : (_context.Settings.Appearance.CustomAccentColor ?? string.Empty);
            // 无障碍：输入框没有可见 label 与之关联，读屏软件只能靠 Name 识别（UI-08）。
            System.Windows.Automation.AutomationProperties.SetName(accentInput, "自定义强调色");

            Action<bool> commitAccent = delegate(bool showError)
            {
                string raw = (accentInput.Text ?? string.Empty).Trim();
                Color parsed;
                if (ThemeManager.TryParseHex(raw, out parsed))
                {
                    accentInput.ClearValue(Control.BorderBrushProperty);
                    _context.Settings.Appearance.CustomAccentColor = raw;
                    _context.Settings.Appearance.FollowAccentColor = false;
                    _followAccent.IsChecked = false;
                    _context.Settings.Appearance.ThemeMode =
                        _theme.SelectedIndex == 1 ? "Light" : _theme.SelectedIndex == 2 ? "Dark" : "System";
                    ApplyTheme();
                    return;
                }
                // 非法值：不写设置，强调色回落到当前生效值。
                // 只在「回车 / 失焦」时把描边染成危险色；打字过程中不报错 ——
                // 否则输到一半（如 "#00"）就被判非法，体验很糟。
                if (showError && raw.Length > 0)
                {
                    // Fluent.cs 没有暴露 TextBoxError 常量，按约定不擅自新增，直接用资源引用。
                    // 注意用 Control.BorderBrushProperty（TextBox 模板渲染的是它），
                    // 而不是 Border.BorderBrushProperty —— 后者是 Border 自己的 DP，设在 TextBox 上不会显示。
                    accentInput.SetResourceReference(Control.BorderBrushProperty, "Brush.Danger");
                }
                else
                {
                    accentInput.ClearValue(Control.BorderBrushProperty);
                }
            };
            // 内容变化时即时解析（合法就立刻生效，做所见即所得的预览）。
            accentInput.TextChanged += delegate { commitAccent(false); };
            accentInput.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.Key == Key.Enter)
                {
                    commitAccent(true);
                    e.Handled = true;
                }
            };
            accentInput.LostFocus += delegate { commitAccent(true); };

            StackPanel appearance = new StackPanel();
            appearance.Children.Add(Fluent.Row("主题", "跟随 Windows 个性化设置", _theme));
            appearance.Children.Add(Fluent.Row("跟随系统强调色", "关闭后可指定固定强调色", _followAccent));
            appearance.Children.Add(Fluent.Row("强调色", "选择预设，或在下方输入 #RRGGBB", accents));
            appearance.Children.Add(Fluent.Row("自定义强调色", "输入 #RRGGBB 后按回车生效；非法值会回落到当前强调色", accentInput));
            root.Children.Add(Fluent.Card("外观", string.Empty, appearance));

            // 启动行为
            _startWithWindows = new CheckBox();
            System.Windows.Automation.AutomationProperties.SetName(_startWithWindows, "开机自启");
            _startWithWindows.IsChecked = _context.Settings.Startup.StartWithWindows;
            _startWithWindows.Click += delegate
            {
                _context.Settings.Startup.StartWithWindows = _startWithWindows.IsChecked == true;
                // 同 App.cs：elevated 传真实提权状态，不再写死 true。
                // 写死 true 时若将来改为按需提权（普通权限启动），自启会错误地走计划任务分支
                // 而创建失败，表现为「勾了自启但不生效」。
                MediaTools.Core.Shell.StartupService.Apply(_startWithWindows.IsChecked == true, _context.BossKey.IsElevated);
                if (_context.Save != null) _context.Save();
            };
            _startMinimized = new CheckBox();
            System.Windows.Automation.AutomationProperties.SetName(_startMinimized, "启动后最小化到托盘");
            _startMinimized.IsChecked = _context.Settings.Startup.StartMinimized;
            _startMinimized.Click += delegate
            {
                _context.Settings.Startup.StartMinimized = _startMinimized.IsChecked == true;
                if (_context.Save != null) _context.Save();
            };
            _minimizeToTray = new CheckBox();
            System.Windows.Automation.AutomationProperties.SetName(_minimizeToTray, "关闭窗口时退到托盘");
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
            _pythonStatus = BuildToolStatus();
            _ffprobeStatus = BuildToolStatus();
            _ffmpegStatus = BuildToolStatus();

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
            System.Windows.Automation.AutomationProperties.SetName(openLog, "打开日志目录");
            openLog.Click += delegate { TryOpen(AppPaths.LogFolder); };
            Button openSettings = Fluent.Button("打开", false, false, true);
            System.Windows.Automation.AutomationProperties.SetName(openSettings, "打开设置文件");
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

        /// <summary>
        /// 强调色色块。套轨 A 的 ButtonSwatch（32×32、圆角 4、1px 描边）。
        ///
        /// <b>这是 Bug 1 的修复点</b>：改造前这里写完
        /// CustomAccentColor + FollowAccentColor=false 就调 ThemeManager.Apply(mode)，
        /// 而 ThemeManager.ReadAccentColor 只读注册表、Apply 里的 AccentColor 也无视
        /// FollowAccentColor —— 于是点色块、保存了、开关也关了，界面颜色一点不变。
        /// 现在 ApplyTheme 把三个值一起交给 ThemeManager，由它决定读系统还是读自定义色。
        /// </summary>
        private Button BuildSwatch(string hex)
        {
            Button swatch = new Button();
            Fluent.Style(swatch, "ButtonSwatch");
            // 色块之间的间距读 Space.ControlGap（8）：本方法是静态的，拿不到构造函数
            // 里的局部令牌变量，直接内联读取，语义不变。
            swatch.Margin = new Thickness(0, 0, Fluent.TokenDouble("Space.ControlGap", 8), 0);
            // 改造前这里直接调 ThemeManager.FromHex(hex)，而 FromHex 解析失败会 throw
            // FormatException。settings.json 按设计是人手可编辑的（ThemeManager 的注释
            // 亲口要求「容错要宽一些」），一旦 CustomAccentColor 被写成 "red" / "#12"
            // / "#0067C0 "（带空格）这类非法值，异常会在 MainWindow 构造期间抛出 ——
            // 那时 DispatcherUnhandledException 还没订阅，异常直接逃逸、进程闪退。
            // 现在改走容错路径：解析失败回落到当前生效的强调色并写日志，永不抛。
            Color color;
            if (!ThemeManager.TryParseHex(hex, out color))
            {
                color = ThemeManager.AccentColor;   // 回落当前生效的强调色
                AppLog.Warn("Settings", "强调色格式非法（" + hex + "），色块已回落到当前强调色。");
            }
            swatch.Background = new SolidColorBrush(color);
            swatch.BorderBrush = new SolidColorBrush(color);
            // 无障碍：色块只有颜色没有文字，读屏软件必须靠 Name 才知道这是什么（约定 11）
            System.Windows.Automation.AutomationProperties.SetName(swatch, "强调色 " + hex);
            swatch.Click += delegate
            {
                _context.Settings.Appearance.CustomAccentColor = hex;
                _context.Settings.Appearance.FollowAccentColor = false;
                _followAccent.IsChecked = false;
                _context.Settings.Appearance.ThemeMode =
                    _theme.SelectedIndex == 1 ? "Light" : _theme.SelectedIndex == 2 ? "Dark" : "System";
                ApplyTheme();
            };
            return swatch;
        }

        /// <summary>
        /// 重新解析主题并落盘。改主题模式、开关跟随系统、点预设色块 —— 三件事
        /// 都收敛到这里，保证「设置写入 → 状态解析 → 令牌重算 → 保存」是一条路径，
        /// 不会出现某一条漏了 ThemeManager.Apply 的情况（那正是 Bug 1 的成因）。
        /// </summary>
        private void ApplyTheme()
        {
            ThemeManager.Apply(
                _context.Settings.Appearance.ThemeMode,
                _context.Settings.Appearance.FollowAccentColor,
                _context.Settings.Appearance.CustomAccentColor);
            if (_context.Save != null) _context.Save();
        }

        /// <summary>
        /// 工具状态行里的状态标签。
        ///
        /// 改造前这里存了三个 TextBlock 字段，RefreshToolStatus 把它们清空却从不填内容，
        /// 是三个死字段（BuildToolRow 的副说明里已经带了状态文字，标签位就空了）。
        /// 现在只留一个字段，由 RefreshToolStatus 按探测结果填「已就绪 / 缺失 / 未探测」，
        /// 挂在 pill 旁边做颜色之外的第二重提示 —— 颜色不是唯一的信息载体（可访问性）。
        /// </summary>
        private static TextBlock BuildToolStatus()
        {
            TextBlock status = Fluent.Caption(string.Empty);
            // 字号走令牌（FontSize.Pill=11），不再写字面值：11 是状态徽标的档位，
            // 散落在代码里就成了第二套真相。
            status.FontSize = Fluent.TokenDouble("FontSize.Pill", 11);
            status.TextWrapping = TextWrapping.NoWrap;
            return status;
        }

        private UIElement BuildToolRow(string name, ToolStatus status, TextBlock statusText, Action<string> onPicked)
        {
            // 本方法与构造函数不共享局部变量：间距令牌在此就地读取，来源单一（Tokens.xaml）。
            double gapRow = Fluent.TokenDouble("Space.RowGap", 12);        // 行间距
            double gapControl = Fluent.TokenDouble("Space.ControlGap", 8); // 控件间距

            Button pick = Fluent.Button("指定", false, false, true);
            // 无障碍：三个工具行的按钮文字都是「指定」，读屏软件无法区分（UI-08），
            // 用工具名把它唯一化。
            System.Windows.Automation.AutomationProperties.SetName(pick, "指定 " + name + " 路径");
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

            // 改造前这里只声明了 3 列，且 pill 与 statusText 都被 Grid.SetColumn(..., 1)，
            // 即使补上 Add 也会重叠。现在扩成 4 列并各归其位：
            //   0 = 左侧 Star 文本块（占满剩余宽度）
            //   1 = 状态 pill（已就绪 / 缺失）
            //   2 = statusText（颜色之外的第二重文字提示）
            //   3 = 「指定」按钮
            Grid grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(text, 0);
            grid.Children.Add(text);

            Border pill = status == null || !status.Found
                ? Fluent.Pill("缺失", "warn")
                : Fluent.Pill("已就绪", "ok");
            // pill 与状态文字的左右间距读 Space.12（行间距档）：四列 Grid 没有
            // 间距属性，只能在各列元素的 Margin 上补。
            pill.Margin = new Thickness(gapRow, 0, gapControl, 0);
            Grid.SetColumn(pill, 1);
            grid.Children.Add(pill);

            // 状态文字紧跟 pill，缺依赖时明确说「缺了会怎样」而不是只给一个色块。
            // 改造前漏了 grid.Children.Add(statusText)：这个 TextBlock 从未进入视觉树，
            // 所以 RefreshToolStatus 再勤快地写 Text、写 Foreground 也不显示 ——
            // 这类缺陷代码审查看不出来（SetColumn 看着像已经挂上了），只有目视才能发现。
            if (statusText != null)
            {
                statusText.Margin = new Thickness(0, 0, gapRow, 0);
                statusText.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(statusText, 2);
                grid.Children.Add(statusText);
            }

            Grid.SetColumn(pick, 3);
            grid.Children.Add(pick);

            Border wrap = new Border();
            // 行的上下内边距读 Padding.Row 令牌（0,12）：与 Fluent.Row 的行距同源。
            // 写成 4 参显式形式：本仓 Thickness 统一用 1 参/4 参构造，2 参形式在
            // net10.0-windows 参考程序集上无法解析（CS7036），避免留下不可复现的坑。
            Thickness rowPad = new Thickness(0, 12, 0, 12);
            wrap.Padding = Fluent.TokenThickness("Padding.Row", rowPad);
            // 底部分隔线读 Thickness.Divider 令牌（0,0,0,1）：与 Fluent.Row 同一规格，
            // 不在这里手写一份。
            wrap.BorderThickness = Fluent.TokenThickness("Thickness.Divider", new Thickness(0, 0, 0, 1));
            wrap.SetResourceReference(Border.BorderBrushProperty, "Brush.Stroke.Divider");
            wrap.Child = grid;
            return wrap;
        }

        /// <summary>
        /// 刷新三个工具的状态文字。
        /// 改造前这里是三行 <c>_xxxStatus.Text = string.Empty</c> —— 清空但从不填内容，
        /// 三个字段因此完全是死的。现在按实际探测结果填，缺失时把影响写出来。
        /// </summary>
        private void RefreshToolStatus()
        {
            SetToolStatus(_pythonStatus, _context.Python);
            SetToolStatus(_ffprobeStatus, _context.Ffprobe);
            SetToolStatus(_ffmpegStatus, _context.Ffmpeg);
        }

        private static void SetToolStatus(TextBlock target, ToolStatus status)
        {
            if (target == null) return;
            if (status == null)
            {
                target.Text = "未探测";
                target.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text.Tertiary");
                return;
            }
            if (status.Found)
            {
                target.Text = string.IsNullOrEmpty(status.Version) ? "可用" : status.Version;
                target.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Success");
                return;
            }
            target.Text = "缺失 · 缺了会降级";
            target.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Warning");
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
