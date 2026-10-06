using System;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using MediaTools.Core;
using MediaTools.Core.Logging;
using MediaTools.Core.Platform;
using MediaTools.Core.Settings;
using MediaTools.Core.Shell;
using MediaTools.Core.Theme;
using MediaTools.Modules.BossKey;
using MediaTools.Modules.Resolve;
using MediaTools.Modules.Sorter;

namespace MediaTools.App
{
    /// <summary>
    /// 应用入口与生命周期。合并后只有这里拥有：单实例、托盘、开机自启、
    /// 隐藏窗口释放、全局异常处理。模块一律不得再各自注册这些。
    /// </summary>
    public class App : Application
    {
        public static App Instance { get; private set; }
        public static bool IsExiting { get; private set; }

        private const string MutexName = "Local\\MediaTools-SingleInstance";
        private static Mutex _mutex;

        private AppContext _context;
        private System.Windows.Forms.NotifyIcon _tray;
        private bool _trayHintShown;

        [STAThread]
        public static void Main(string[] args)
        {
            bool createdNew;
            _mutex = new Mutex(true, MutexName, out createdNew);
            if (!createdNew)
            {
                System.Windows.MessageBox.Show("素材工作台已经在运行，请双击系统托盘图标打开。",
                    "素材工作台", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            App app = new App();
            app.Run();
            GC.KeepAlive(_mutex);
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            Instance = this;

            string[] args = Environment.GetCommandLineArgs();
            bool startMinimized = Array.IndexOf(args, "--minimized") >= 0
                || Array.IndexOf(args, "--startup") >= 0;

            AppSettings settings = SettingsStore.Load();
            _context = new AppContext();
            _context.Settings = settings;
            _context.Sorter = new SorterService();
            _context.DraftDiscovery = new DraftDiscoveryService();
            _context.Resolve = new ResolveConversionService();
            _context.BossKey = new BossKeyService();
            _context.BossKey.Load(settings);
            _context.Save = delegate { SettingsStore.Save(_context.Settings); };
            _context.Notify = delegate(string message) { AppLog.Info("App", message); };
            _context.RefreshTools = RefreshTools;
            RefreshTools();

            // 主题层单轨化之后的启动顺序（三步，顺序不可颠倒）：
//   1. ThemeLoader.Attach        把 Tokens → Light|Dark → Controls → Layout 四个字典
//                                挂进 Application.Resources.MergedDictionaries。
//                                必须在创建任何窗口/控件之前 —— 控件构造时就要
//                                按 Key 查样式，字典没挂上会直接抛。
//   2. ThemeManager.Apply        只解析「深浅 + 强调色」这两个状态值并发 ThemeChanged，
//                                不写任何资源字典。
//   3. 下面的 ThemeChanged 回调  由 ThemeLoader 落地：切字典 + 重算强调色令牌。
// 订阅必须早于第一次 Apply，否则启动时那一次 ThemeChanged 没人接，
// 强调色令牌会停留在 Light/Dark 里的写死默认值（表现为「第一次启动颜色不对，
// 进设置页动一下才对」）。
// 主题字典：Tokens → Light|Dark → Controls → Layout。
            ThemeLoader.Attach(settings.Appearance.ThemeMode);

            // 先订阅，再解析 —— 顺序反了会漏掉启动时的第一次主题落地。
            ThemeManager.ThemeChanged += delegate
            {
                ThemeLoader.SetTheme(ThemeManager.CurrentMode);
                ThemeLoader.ApplySystemAccent();
            };

            // 解析主题状态（含强调色：跟随系统 or 用户自定义），并发 ThemeChanged。
            ThemeManager.Apply(
                settings.Appearance.ThemeMode,
                settings.Appearance.FollowAccentColor,
                settings.Appearance.CustomAccentColor);

            // 轨 A 是样式的唯一来源：Fluent 只做自检，不再注册任何样式。
            // 隐式样式（Button / TextBox / CheckBox / ComboBox / ProgressBar / ScrollBar）
            // 全部来自 Controls.xaml，具名样式来自 Layout.xaml。
            Fluent.EnsureStyles(true);

            // 启动清理：上次异常退出遗留的隐藏窗口，进来就恢复
            _context.BossKey.ReleaseAll("startup cleanup");

            MainWindow window = new MainWindow(_context);
            MainWindow = window;
            ShutdownMode = ShutdownMode.OnExplicitShutdown;

            BuildTray();
            StartupService.Apply(settings.Startup.StartWithWindows, true);

            SessionEnding += delegate(object sender, SessionEndingCancelEventArgs args2)
            {
                IsExiting = true;
                _context.BossKey.ReleaseAll("Windows logoff/shutdown");
                SettingsStore.Save(_context.Settings);
            };

            // 旧实现缺这一条：进程被杀时隐藏窗口无法释放
            AppDomain.CurrentDomain.ProcessExit += delegate
            {
                _context.BossKey.ReleaseAll("process exit");
            };

            DispatcherUnhandledException += delegate(object sender, DispatcherUnhandledExceptionEventArgs args2)
            {
                AppLog.Error("App", "未处理的 UI 异常。", args2.Exception);
                args2.Handled = true;
                System.Windows.MessageBox.Show(
                    "发生未预期的错误，详情已写入日志目录：\n" + AppPaths.LogFolder,
                    "素材工作台", MessageBoxButton.OK, MessageBoxImage.Error);
            };

            if (startMinimized || settings.Startup.StartMinimized)
            {
                window.WindowState = WindowState.Minimized;
                window.Hide();
                ShowTrayHint();
            }
            else
            {
                window.Show();
            }

            AppLog.Info("App", "启动完成。主题=" + ThemeManager.CurrentMode + "，提权=" + _context.BossKey.IsElevated);
        }

        private void RefreshTools()
        {
            _context.Python = ToolLocator.LocatePython(_context.Settings.Tools);
            _context.Ffprobe = ToolLocator.LocateFfprobe(_context.Settings.Tools);
            _context.Ffmpeg = ToolLocator.LocateFfmpeg(_context.Settings.Tools);
            AppLog.Info("App", "Python=" + (_context.Python.Found ? _context.Python.Path : "未找到")
                + "；ffprobe=" + (_context.Ffprobe.Found ? _context.Ffprobe.Path : "未找到"));
        }

        private void BuildTray()
        {
            _tray = new System.Windows.Forms.NotifyIcon();
            try
            {
                string exe = System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;
                _tray.Icon = System.Drawing.Icon.ExtractAssociatedIcon(exe);
            }
            catch
            {
                _tray.Icon = System.Drawing.SystemIcons.Application;
            }
            _tray.Text = AppPaths.DisplayName;
            _tray.Visible = true;

            System.Windows.Forms.ContextMenuStrip menu = new System.Windows.Forms.ContextMenuStrip();
            menu.Items.Add("显示素材工作台", null, delegate { ShowMainWindow(); });
            menu.Items.Add("隐藏 / 恢复绑定窗口", null, delegate { _context.BossKey.HandleHotkey(); });
            menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            menu.Items.Add("退出", null, delegate { ExitApplication(); });
            _tray.ContextMenuStrip = menu;
            _tray.DoubleClick += delegate { ShowMainWindow(); };
        }

        public void ShowMainWindow()
        {
            Dispatcher.BeginInvoke(new Action(delegate
            {
                if (MainWindow == null) return;
                MainWindow.Show();
                if (MainWindow.WindowState == WindowState.Minimized) MainWindow.WindowState = WindowState.Normal;
                MainWindow.Activate();
            }));
        }

        public void ShowTrayHint()
        {
            if (_trayHintShown || _tray == null) return;
            _trayHintShown = true;
            _tray.ShowBalloonTip(3000, AppPaths.DisplayName, "素材工作台仍在后台运行。", System.Windows.Forms.ToolTipIcon.Info);
        }

        public void ExitApplication()
        {
            IsExiting = true;
            try
            {
                Core.Shell.WindowStateService.Capture(MainWindow, _context.Settings.WindowState);
                _context.BossKey.ReleaseAll("application exit");
                SettingsStore.Save(_context.Settings);
                if (_tray != null)
                {
                    _tray.Visible = false;
                    _tray.Dispose();
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("App", "退出清理失败。", ex);
            }
            Shutdown();
        }
    }
}
