using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Threading;
using MediaTools.App.Dialogs;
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
                // 2026-10-19：这里是全项目最后一处非 Fluent 的用户可见提示，从 Win32
                // MessageBox 换成 FluentDialog（ContentDialog 形态）。
                //
                // 难点在于时机：Main 走到这里时 app.Run() 还没调用，Application.Current
                // 仍是 null，而 FluentDialog 的每个画刷/样式/阴影都是通过
                // Application.Current.Resources 查的 —— 直接调用只会拿到空资源。
                // 所以先手工补一个资源上下文：
                //   1. new App()：Application 构造函数里就会设置 Application.Current，
                //      不需要（也绝不能）调 Run()。它不会触发 OnStartup —— 这是预期行为，
                //      这里要的只是「资源宿主」，不是完整启动（托盘、单实例、窗口都不该出现）。
                //   2. ThemeLoader.Attach("System")：按 Tokens → Light|Dark → Controls →
                //      Layout → Icons 的顺序挂字典，顺序已封装在 Attach 内部。
                //      "System" 表示跟随系统深浅色（启动早期没有 settings 可读，也不需要）。
                //   3. FluentDialog.Notify：ShowDialog() 自带嵌套消息循环，宿主窗能正常
                //      模态显示并等用户点「确定」，因此不需要 app.Run()。
                //
                // 外面必须包 try/catch：字典 pack URI 解析失败、字体缺失、宿主窗构造失败
                // 都会抛异常，而这是进程退出前的最后一句提示 —— 宁可样式朴素，
                // 也不能因为自绘失败而让用户看不到任何反馈（双击图标后「什么都没发生」）。
                try
                {
                    // 只需构造副作用（设置 Application.Current），引用由框架静态字段持有。
                    new App();
                    ThemeLoader.Attach("System");
                    FluentDialog.Notify("素材工作台已经在运行",
                        "请双击系统托盘图标打开已运行的窗口。", DialogKind.Info);
                }
                catch (Exception ex)
                {
                    AppLog.Error("App", "显示单实例提示对话框失败，退回系统消息框。", ex);
                    System.Windows.MessageBox.Show("素材工作台已经在运行，请双击系统托盘图标打开。",
                        "素材工作台", MessageBoxButton.OK, MessageBoxImage.Information);
                }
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
                // 2026-10-19：改用 FluentDialog（ContentDialog 形态），不再弹 Win32 消息框。
                // 这里 Application 已存在、主题字典已挂载，所以能安全走自绘对话框；
                // 但对话框自身也可能在资源异常时抛（正是这种场景），所以外面再兜一层
                // MessageBox —— 错误提示本身绝不能再抛异常。
                try
                {
                    FluentDialog.Notify("发生未预期的错误",
                        "详情已写入日志目录：" + AppPaths.LogFolder, DialogKind.Error);
                }
                catch (Exception dialogError)
                {
                    // 不再退回 Win32 消息框（审计 A4 的收尾）：走到这里说明连自绘对话框都
                    // 构造不出来，此时再弹 MessageBox 也只是「用一个坏掉的 UI 去报另一个
                    // 坏掉的 UI」。日志里有完整堆栈，用户下次启动可在日志目录查到 ——
                    // 全仓用户可见提示至此只剩单实例分支的 catch 兜底一处。
                    AppLog.Error("App", "显示错误对话框失败，已写入日志。", dialogError);
                }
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

                // 资源字典只负责「画什么颜色」，标题栏深浅 / Mica / 圆角是 DWM 的事。
                // 2026-10-19 实测事故：设置页把主题从深色切成浅色后，内容全变浅了，
                // 但窗口标题栏还是黑的 —— 因为这条链路只换了字典，从没再碰过 DWM。
                // 这里补上重放；窗口还没创建时句柄为 0，安静跳过（启动期由
                // MainWindow.OnSourceInitialized 自己调一次）。
                global::MediaTools.App.MainWindow window = global::MediaTools.App.MainWindow.Instance;
                if (window != null) window.ReapplyWindowBackdrop();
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
                // Hide 不负责首次创建 HWND。先建句柄，让已有 SourceInitialized
                // 完成消息钩子、全局热键注册、绑定恢复和重绑定时器；不显示窗口。
                IntPtr handle = new WindowInteropHelper(window).EnsureHandle();
                AppLog.Info("App", "后台启动消息窗口已初始化，HWND=" + handle);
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
        /// 从当前设置<b>重放</b>主题。供 MainWindow 在收到系统
        /// WM_SETTINGCHANGE（用户在系统里切换深浅色 / 高对比度 / 强调色）时调用。
        ///
        /// 为什么必须是静态、且内部自己取设置：
        /// 调用方是 WndProc 的消息分支（M4 接线），那里拿不到「这次该用哪套参数」——
        /// 参数的真源只有启动时加载的那份 settings。所以由本方法经 <see cref="Instance"/>
        /// 取 _context.Settings，调用方不需要知道设置对象的存在。
        ///
        /// 为什么在 UI 线程调用是安全的：
        /// WM_SETTINGCHANGE 由 WPF 的 HwndSource 在 UI 线程派发，而 ThemeManager.Apply
        /// → ThemeChanged → ThemeLoader.SetTheme 只会碰 Application.Resources.
        /// MergedDictionaries 与已创建元素的 DynamicResource 刷新，ApplyToWindow 的
        /// DWM p/invoke 也只写窗口属性 —— 全部要求（且仅要求）UI 线程，没有跨线程问题。
        ///
        /// 容错策略：任何一步失败只记 AppLog.Warn，不向外抛。这是系统设置变更的兜底
        /// 路径，抛异常会把一次 WM_SETTINGCHANGE 升级成未处理异常 —— 用户只是
        /// 「换个系统主题」，却看到崩溃弹窗，收益与代价完全不成比例。
        ///
        /// null 防护覆盖三个中间态：OnStartup 早期（Instance 已赋值但 _context /
        /// Settings 尚未装配）、窗口未创建（MainWindow.Instance 为 null）、
        /// 窗口未 SourceInitialized（_windowHandle 还是 IntPtr.Zero，DWM 属性无从应用）。
        /// </summary>
        public static void ReapplySystemTheme()
        {
            try
            {
                App app = Instance;
                if (app == null || app._context == null) return;

                AppSettings settings = app._context.Settings;
                if (settings == null || settings.Appearance == null) return;

                // 与 OnStartup 首次 Apply 同一组参数。ThemeChanged 在启动时已订阅，
                // 所以这一步会自动完成：
                //   · ThemeLoader.SetTheme  换索引 1 字典（ThemeDictionaryFile 实时查
                //                           Fluent.HighContrastEnabled，高对比度优先）
                //   · ApplySystemAccent     重算强调色令牌（高对比度下自动跳过）
                ThemeManager.Apply(
                    settings.Appearance.ThemeMode,
                    settings.Appearance.FollowAccentColor,
                    settings.Appearance.CustomAccentColor);

                // 资源字典只刷新 XAML 层；Mica / 深色标题栏 / Win11 圆角走 DWM，
                // 必须对真实窗口句柄再放一次才跟着系统设置变。
                // 句柄为零说明窗口还没起来，安静跳过即可。
                // 必须全限定：App 继承自 Application，类内裸写 MainWindow 会被解析成
                // Application.MainWindow 实例属性（CS0120），而不是窗口类型。
                global::MediaTools.App.MainWindow window = global::MediaTools.App.MainWindow.Instance;
                IntPtr handle = window == null ? IntPtr.Zero : window.WindowHandle;
                if (handle != IntPtr.Zero)
                {
                    ThemeManager.ApplyToWindow(handle);
                }

                AppLog.Info("App", "系统主题已重放：" + ThemeManager.CurrentMode
                    + "，高对比度=" + ThemeLoader.IsHighContrast);
            }
            catch (Exception ex)
            {
                AppLog.Warn("App", "系统主题重放失败，保持当前主题。", ex);
            }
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

            // 2026-10-19：托盘右键从 WinForms ContextMenuStrip 换成 WPF ContextMenu。
            // ContextMenuStrip 是 Win7 的经典菜单（方角、灰底、22px 行高），在 Win11 的
            // 托盘区域里一眼就能看出不是系统菜单；WPF ContextMenu 由 Layout/Overlay.xaml
            // 的隐式样式统一成「亚克力面 + 8 圆角 + 32 行高」，和系统一致。
            //
            // 实现要点：NotifyIcon 没有「显示 WPF 菜单」的接口，只能自己接 MouseUp；
            // Placement=MousePoint 用的是 WPF 的鼠标位置（已是 DIP），不需要手动做 DPI 换算。
            _tray.ContextMenuStrip = null;
            _tray.MouseUp += delegate(object sender, System.Windows.Forms.MouseEventArgs e)
            {
                if (e.Button != System.Windows.Forms.MouseButtons.Right) return;
                ShowTrayMenu();
            };
            _tray.DoubleClick += delegate { ShowMainWindow(); };
        }

        /// <summary>
        /// 显示托盘右键菜单（WPF ContextMenu，样式来自 Layout/Overlay.xaml 的隐式样式）。
        /// 每次现造而不是复用同一个实例：菜单项的动作里会调 ExitApplication 结束进程，
        /// 复用实例时 IsOpen 状态与「上一次打开的位置」会残留，第二次弹出会闪一下。
        /// </summary>
        private void ShowTrayMenu()
        {
            ContextMenu menu = new ContextMenu();
            menu.Placement = PlacementMode.MousePoint;

            MenuItem show = new MenuItem();
            show.Header = "显示素材工作台";
            show.Click += delegate { ShowMainWindow(); };
            menu.Items.Add(show);

            MenuItem toggle = new MenuItem();
            toggle.Header = "隐藏 / 恢复绑定窗口";
            toggle.Click += delegate { _context.BossKey.HandleHotkey(); };
            menu.Items.Add(toggle);

            menu.Items.Add(new Separator());

            MenuItem exit = new MenuItem();
            exit.Header = "退出";
            exit.Click += delegate { ExitApplication(); };
            menu.Items.Add(exit);

            menu.IsOpen = true;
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
