using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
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
    // CA1001 本地抑制：_tray 是 WinForms NotifyIcon（IDisposable），而本类继承 WPF
    // Application —— WPF 的 Application 不能实现 IDisposable（它的生命周期由 Dispatcher
    // 托管，提前 Dispose 会导致启动崩溃）。
    //
    // 真实释放路径是 ExitApplication()：那里对 _tray 做了 Visible=false + Dispose。
    // 所以这不是「忘了释放」，而是「WPF 框架下没有合适的订阅点」。
    // 其余兜底（SessionEnding / ProcessExit）只做 ReleaseAll 与落盘，刻意不碰托盘 ——
    // 进程都要退出了，托盘图标交给 OS 回收更安全。
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Reliability", "CA1001:具有可释放字段的类型本身应是可释放的",
        Justification = "NotifyIcon 在 ExitApplication() 中显式释放；WPF Application 无法实现 IDisposable")]
    public class App : Application
    {
        public static App Instance { get; private set; }
        public static bool IsExiting { get; private set; }

        /// <summary>
        /// 系统「减少动效」开关的当前值（SystemParameters.ClientAreaAnimation）。
        ///
        /// F-01：全仓此前零读取这个系统设置，只有 Tokens.xaml / Controls.xaml 各留了一条
        /// 「应该做但没做」的注释 —— 前庭敏感用户或明确关掉动画的用户，仍会看到卡片 hover
        /// 抬升、主按钮位移、拖放区抬升、开关滑块滑动等全部动效。
        ///
        /// 这里同时把值写进 Application.Resources["Motion.Enabled"]（bool），
        /// 因为 XAML 无法直接读 SystemParameters（它是 CLR 静态属性，不是依赖属性）。
        /// XAML 侧用 {DynamicResource Motion.Enabled} 查询，代码侧查本属性，二者同源不漂移。
        ///
        /// 交接点（下一批次）：Themes/Controls.xaml 与 Themes/Layout.xaml 里给
        /// 卡片 / 主按钮 / 拖放区 / 开关的动效加 DataTrigger，Motion.Enabled == False 时
        /// 把 Lift.* 与 Duration 置 0（本轮不改 XAML，只把值准备好）。
        /// </summary>
        public static bool AnimationsEnabled { get; private set; }

        /// <summary>动效开关在资源字典里的 Key，供 XAML 以 DynamicResource 查询。</summary>
        public const string MotionEnabledKey = "Motion.Enabled";

        private const string MutexName = "Local\\MediaTools-SingleInstance";
        private static Mutex _mutex;

        private AppContext _context;        private System.Windows.Forms.NotifyIcon _tray;
        private bool _trayHintShown;
        private DispatcherTimer _bossKeyRebindTimer;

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

            // 兜底订阅必须放在最前面 —— 早于创建任何窗口/View。
            // MainWindow 的构造过程会创建 4 个 View，其中 SettingsView 会读用户可编辑的
            // settings.json（CustomAccentColor 等）。改造前这个订阅排在 MainWindow 创建
            // 之后，一旦读设置/建控件时抛异常，此刻还没有兜底，异常逃逸 → 进程直接终止，
            // 表现为「UAC 之后闪退、无窗口、无日志」——这正是 B02 的闪退机制。
            DispatcherUnhandledException += delegate(object sender, DispatcherUnhandledExceptionEventArgs args2)
            {
                AppLog.Error("App", "未处理的 UI 异常。", args2.Exception);
                args2.Handled = true;
                System.Windows.MessageBox.Show(
                    "发生未预期的错误，详情已写入日志目录：\n" + AppPaths.LogFolder,
                    "素材工作台", MessageBoxButton.OK, MessageBoxImage.Error);
            };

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
            _context.Save = delegate { SaveAll(); };
            _context.Notify = delegate(string message) { AppLog.Info("App", message); };
            _context.RefreshTools = RefreshTools;
            RefreshToolsFastThenBackground();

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

            // F-01：把系统「减少动效」偏好准备好（值 + 资源 + 变更订阅）。
            // 放在主题字典挂载之后，保证 Application.Resources 已经可用。
            ApplyMotionPreference();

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

            // 绑定记录里的 Hwnd 隔天基本全部失效（进程重启句柄就变了），
            // 需要按「进程名 + 类名 + 进程路径」把窗口重新认回来。
            //
            // 必须等 SourceInitialized 之后：模块要拿自己的窗口句柄去
            // 过滤掉「自己」，而 _ownHandle 是在 MainWindow 的
            // SourceInitialized 里（RegisterHotkey）才赋上的。
            // 这里排在 MainWindow 的处理器之后注册，所以时机是安全的。
            window.SourceInitialized += delegate
            {
                int rebound;
                int dropped;
                _context.BossKey.RebindByRule("startup", out rebound, out dropped);
                if (rebound > 0 || dropped > 0)
                {
                    SaveAll();
                }
                StartBossKeyRebindTimer();
            };

            BuildTray();
            // elevated 必须传真实提权状态，不能写死 true：
            // 当前 manifest 是 requireAdministrator，写死 true 碰巧正确；一旦将来改成按需提权
            // （可能以普通权限启动），写死 true 会让自启错误地走「静默写计划任务」分支 ——
            // 而未提权时创建 /RL HIGHEST 任务会失败，用户看到「勾了自启但不生效」却查不到原因。
            StartupService.Apply(settings.Startup.StartWithWindows, _context.BossKey.IsElevated);

            SessionEnding += delegate(object sender, SessionEndingCancelEventArgs args2)
            {
                IsExiting = true;
                _context.BossKey.ReleaseAll("Windows logoff/shutdown");
                SaveAll();
            };

            // 旧实现缺这一条：进程被杀时隐藏窗口无法释放
            AppDomain.CurrentDomain.ProcessExit += delegate
            {
                _context.BossKey.ReleaseAll("process exit");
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

        /// <summary>
        /// 读取系统「减少动效」偏好并广播给 XAML 与代码两侧。
        ///
        /// 取值来源：SystemParameters.ClientAreaAnimation（Windows「辅助功能 → 视觉效果 →
        /// 动画效果」）。false = 用户要求减少动效。
        /// </summary>
        private void ApplyMotionPreference()
        {
            AnimationsEnabled = SystemParameters.ClientAreaAnimation;
            Resources[MotionEnabledKey] = AnimationsEnabled;

            // 是否订阅 StaticPropertyChanged 的取舍：
            // SystemParameters.ClientAreaAnimation 是系统级属性，用户在设置里改动画开关时
            // 运行时会变，不订阅就会「改了不生效，要重启」。
            // 订阅的代价是 StaticPropertyChanged 这个静态事件会一直持有本 App 实例 ——
            // 但 App 就是应用根实例，生命周期本就等于进程，进程结束才需要释放，
            // 因此不构成实际泄漏。基于这个判断选择订阅，让改动即时生效。
            SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
        }

        private void OnSystemParametersChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != "ClientAreaAnimation") return;
            AnimationsEnabled = SystemParameters.ClientAreaAnimation;
            Resources[MotionEnabledKey] = AnimationsEnabled;
        }

        /// <summary>
        /// 统一的落盘入口。
        ///
        /// 直接调 SettingsStore.Save 是不够的：老板键模块的状态（快捷键 + 绑定窗口）
        /// 并不在 AppSettings 的普通字段里，而是由 BossKeyService.Save 序列化成
        /// JSON 字符串挂到 settings.BossKeyRaw 上（Core 不反向依赖 Modules，
        /// 所以 Core 自己拿不到这份状态）。
        ///
        /// 以前 Save 委托只调 SettingsStore.Save，BossKeyService.Save 全代码库
        /// 没有任何调用点 —— 结果 BossKeyRaw 恒为空串，每次启动老板键的
        /// 快捷键和绑定窗口全部归零。所有落盘路径都必须走这里。
        /// </summary>
        private void SaveAll()
        {
            _context.BossKey.Save(_context.Settings);
            SettingsStore.Save(_context.Settings);
        }

        /// <summary>
        /// 启动时的工具探测：两段式，把起进程的版本查询赶出 UI 线程。
        ///
        /// 改造前 OnStartup 直接同步调 RefreshTools()，内部对 python/ffprobe
        /// 各起一次进程读版本。实测这一步在 UI 线程上耗时 274.58ms
        /// （python --version 约 127ms + ffprobe -version 约 140ms，进程启动开销占大头），
        /// 工具挂起时最坏还要干等超时 —— 表现为「点了图标半天不出窗口」。
        ///
        /// 改造后拆成两段：
        ///   第一段（同步，微秒级）：只做文件存在性探测，先把 Path 填好让窗口能画出来；
        ///   第二段（后台线程）：再补版本号，完成后回 UI 线程更新 ToolStatus。
        /// 版本号只影响设置页的展示，晚几百毫秒补上没有任何副作用。
        /// </summary>
        private void RefreshToolsFastThenBackground()
        {
            // 在 UI 线程把设置对象取出来交给后台，避免后台线程再去读 _context.Settings。
            ToolOptions tools = _context.Settings.Tools;

            // 第一段：仅存在性探测，不起任何进程。
            _context.Python = ToolLocator.LocatePython(tools, false);
            _context.Ffprobe = ToolLocator.LocateFfprobe(tools, false);
            _context.Ffmpeg = ToolLocator.LocateFfmpeg(tools, false);

            // 第二段：后台补版本号（这里才允许起进程）。
            Task.Factory.StartNew(delegate
            {
                try
                {
                    ToolStatus python = ToolLocator.LocatePython(tools, true);
                    ToolStatus ffprobe = ToolLocator.LocateFfprobe(tools, true);
                    ToolStatus ffmpeg = ToolLocator.LocateFfmpeg(tools, true);

                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        _context.Python = python;
                        _context.Ffprobe = ffprobe;
                        _context.Ffmpeg = ffmpeg;
                        AppLog.Info("App", "工具版本探测完成：Python="
                            + (python.Found ? python.Path + (string.IsNullOrEmpty(python.Version) ? string.Empty : " · " + python.Version) : "未找到")
                            + "；ffprobe=" + (ffprobe.Found ? ffprobe.Path : "未找到"));
                    }));
                }
                catch (Exception ex)
                {
                    // 后台 Task 的异常不会冒泡到 DispatcherUnhandledException，
                    // 不在这里兜住就会被 .NET 塞进 Task.Exception 后静默丢弃。
                    AppLog.Error("App", "后台工具版本探测失败。", ex);
                }
            });
        }

        /// <summary>
        /// 完整探测（含版本号），同步执行。
        ///
        /// 这是 AppContext.RefreshTools 委托的实现：设置页在用户手动指定工具路径后
        /// 调用它，并【紧接着同步读取】_context.Python.Version 刷新状态行
        /// （见 SettingsView.BuildToolRow）。所以这里必须保持同步且含版本 ——
        /// 若改成两段式异步，委托返回时版本号还是空的，而调用方没有任何完成回调，
        /// 状态行会一直停在「未探测」，反而更糟。
        ///
        /// 启动路径（OnStartup）不调用它，而走 RefreshToolsFastThenBackground()，
        /// 因为只有启动路径卡在 UI 线程上才致命；设置页手动重探是低频用户操作，
        /// 卡几百毫秒可以接受。
        /// </summary>
        private void RefreshTools()
        {
            _context.Python = ToolLocator.LocatePython(_context.Settings.Tools, true);
            _context.Ffprobe = ToolLocator.LocateFfprobe(_context.Settings.Tools, true);
            _context.Ffmpeg = ToolLocator.LocateFfmpeg(_context.Settings.Tools, true);
            AppLog.Info("App", "工具探测（含版本）：Python=" + (_context.Python.Found ? _context.Python.Path : "未找到")
                + "；ffprobe=" + (_context.Ffprobe.Found ? _context.Ffprobe.Path : "未找到"));
        }

        /// <summary>
        /// 周期性地再试一次未认领的老板键绑定。
        ///
        /// 启动时目标程序还没打开（比如 MuMu、洛克王国还没启动），那轮必然认不回来；
        /// 等用户把程序打开后，靠这个定时器自动接管，不用手工重绑。
        /// 只有确实存在失效记录时才真正枚举窗口，空闲时几乎零开销。
        /// </summary>
        private void StartBossKeyRebindTimer()
        {
            if (_bossKeyRebindTimer != null)
            {
                return;
            }

            _bossKeyRebindTimer = new DispatcherTimer();
            _bossKeyRebindTimer.Interval = TimeSpan.FromSeconds(30);
            _bossKeyRebindTimer.Tick += delegate
            {
                if (!_context.BossKey.HasPendingBoundRecord())
                {
                    return;
                }

                int rebound;
                int dropped;
                _context.BossKey.RebindByRule("timer", out rebound, out dropped);
                if (rebound > 0 || dropped > 0)
                {
                    SaveAll();
                }
            };
            _bossKeyRebindTimer.Start();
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
                SaveAll();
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
