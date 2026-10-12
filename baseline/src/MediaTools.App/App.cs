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

            // 主题资源字典：Tokens → Light|Dark → Controls → Layout。
            // 必须最先执行 —— 后面的 ThemeManager / Fluent 都要往同一个资源字典里写东西。
            ThemeLoader.Attach(settings.Appearance.ThemeMode);
            ThemeLoader.ApplySystemAccent();

            ThemeManager.Apply(settings.Appearance.ThemeMode);
            // useXamlLayer: true = Button / TextBox / CheckBox / ComboBox / ProgressBar
            // 的隐式样式交给 Themes/Controls.xaml，Fluent 只补它独有的具名样式。
            // 四个 View 目前还是纯代码构造，不能只留一套，所以是「让位」不是「替换」。
            Fluent.EnsureStyles(true);

            // 设置页改主题 / 改强调色时，ThemeManager 会先发 ThemeChanged，
            // 这里把 XAML 层同步过去，避免两套主题各说各话。
            ThemeManager.ThemeChanged += delegate
            {
                ThemeLoader.SetTheme(ThemeManager.CurrentMode);
                ThemeLoader.ApplySystemAccent();
            };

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
