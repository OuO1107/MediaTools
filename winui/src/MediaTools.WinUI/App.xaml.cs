#nullable enable

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Windows.AppLifecycle;
using Microsoft.UI.Xaml;
using MediaTools.Core.Settings;
using MediaTools.Modules.Resolve;
using MediaTools.WinUI.Settings;
using global::Windows.UI.ViewManagement;

namespace MediaTools.WinUI
{
    public partial class App : Application
    {
        private MainWindow? _window;
        private AppInstance? _appInstance;
        private TrayApplicationIcon? _tray;
        private AccentResources? _accent;
        private int _activationPending;
        private EventWaitHandle? _installExitEvent;
        private int _installExitRequested;
        private readonly UISettings _uiSettings = StartupTrace.Create("App.UISettings", () => new UISettings());
        private bool _systemColorsSubscribed, _systemColorsWanted, _appearanceReady, _startupLogged;
        internal SettingsService Settings { get; }
        internal bool TrayAvailable => _tray?.IsAvailable == true;
        internal string CurrentAccentColor => _accent?.CurrentColor ?? Settings.Snapshot.CustomAccentColor;
        internal string? RuntimeWarning { get; private set; }
        internal string LogDirectory => MediaTools.Core.AppPaths.LogFolder;

        static App() => StartupTrace.Install();

        public App()
        {
            StartupTrace.Mark("App.ctor.begin");
            StartupTrace.Mark("Studio.SafeMode " + SafeMode.Describe);
            MediaTools.Core.Logging.AppLog.Info("WinUI", "安全模式：" + SafeMode.Describe);
            // 仅静默落盘，不设 Handled；保留原来的失败结果，不能用吞异常制造启动成功。
            UnhandledException += (_, args) =>
            {
                StartupTrace.Failure("Application.UnhandledException", args.Exception, args.Message);
                MediaTools.Core.Logging.AppLog.FatalCrash("WinUI.Unhandled", "Application.UnhandledException", args.Exception, args.Message);
                UiErrorBlackBox.RecordUnhandled(args.Exception, args.Message);
            };
            StartupTrace.Run("App.InitializeComponent", InitializeComponent);
            try
            {
                StartupTrace.Mark("App.Settings.begin");
                string settingsPath;
                if (MediaTools.Core.AppPaths.IsTestIsolationEnabled)
                {
                    settingsPath = Path.Combine(MediaTools.Core.AppPaths.TestRoot, "Local", "MediaTools.WinUI");
                    Directory.CreateDirectory(settingsPath);
                    string settingsFile = Path.Combine(settingsPath, "settings.json");
                    if (!File.Exists(settingsFile) || new FileInfo(settingsFile).Length == 0)
                    {
                        var defaults = new WinUiSettings
                        {
                            ThemeMode = "Light",
                            FollowAccentColor = false,
                            CustomAccentColor = AccentColorSettings.DefaultColor,
                            Startup = new StartupOptions { StartWithWindows = false, StartMinimized = false, MinimizeToTrayOnClose = false },
                            Updates = new UpdateOptions { AutoCheckUpdates = false, Channel = "Stable", SkippedVersion = string.Empty },
                            Tools = new ToolOptions { PythonPath = string.Empty, FfmpegPath = string.Empty, FfprobePath = string.Empty },
                            Shell = new StudioShellOptions
                            {
                                NarrowPaneOpen = string.Equals(Environment.GetEnvironmentVariable("MEDIATOOLS_UI_CAPTURE_PAGE"), "home-sidebar", StringComparison.Ordinal)
                            },
                            Workspace = new WorkspaceOptions
                            {
                                DraftRoot = Path.Combine(MediaTools.Core.AppPaths.TestRoot, "Drafts"),
                                IngestDestinationRoot = Path.Combine(MediaTools.Core.AppPaths.TestRoot, "CardDestination")
                            },
                            Resolve = new ResolveOptions
                            {
                                DraftRoot = Path.Combine(MediaTools.Core.AppPaths.TestRoot, "Drafts"),
                                OutputDirectory = Path.Combine(MediaTools.Core.AppPaths.TestRoot, "TimelineOutput"),
                                OpenOutputAfterConvert = false
                            }
                        };
                        new JsonSettingsStore(settingsPath).Save(defaults);
                        StartupTrace.Mark("Studio.TestIsolation.seededEmptySettings");
                    }
                    StartupTrace.Mark("Studio.TestIsolation enabled");
                    StartupTrace.Mark("Studio.TestIsolation.BossKeyAutoStartSkipped");
                    Environment.SetEnvironmentVariable("MEDIATOOLS_DIAGNOSTICS_DIRECTORY",
                        Path.Combine(MediaTools.Core.AppPaths.TestRoot, "StartupDiagnostics"));
                }
                else
                {
                    string preferredPath = MediaTools.Core.AppPaths.AppFolder;
                    string? legacyWinUiPath = null;
                    try
                    {
                        var data = Microsoft.Windows.Storage.ApplicationData.GetForUnpackaged("MediaTools", "MediaTools.WinUI");
                        legacyWinUiPath = data.LocalPath;
                    }
                    catch (Exception error)
                    {
                        MediaTools.Core.Logging.AppLog.Warn("WinUI", "读取旧版 WinUI 数据目录失败，已跳过旧位置探测。", error);
                    }

                    if (MediaTools.Core.AppPaths.ProbeDirectoryWritable(preferredPath, out Exception? preferredError))
                    {
                        string? notice = ConfigHomeMigration.Consolidate(preferredPath, legacyWinUiPath, guardLegacyInstance: true);
                        if (!string.IsNullOrWhiteSpace(notice)) RuntimeWarning = notice;
                        settingsPath = preferredPath;
                    }
                    else
                    {
                        string? resolvedFallback = null;
                        foreach (string root in MediaTools.Core.AppPaths.GetDataFolderCandidates())
                        {
                            if (string.Equals(root, preferredPath, StringComparison.OrdinalIgnoreCase)) continue;
                            if (MediaTools.Core.AppPaths.ProbeDirectoryWritable(root, out _))
                            {
                                resolvedFallback = root;
                                break;
                            }
                        }
                        settingsPath = resolvedFallback ?? preferredPath;
                        if (resolvedFallback is not null)
                        {
                            try
                            {
                                ConfigHomeMigration.Consolidate(resolvedFallback, legacyWinUiPath, guardLegacyInstance: true);
                            }
                            catch (Exception error)
                            {
                                MediaTools.Core.Logging.AppLog.Warn("WinUI", $"向备用配置目录迁移旧设置失败：{resolvedFallback}", error);
                            }
                            RuntimeWarning = MediaTools.Core.AppPaths.FormatStorageError("写入默认配置目录", preferredPath, preferredError)
                                + $" 已自动切换至备用目录：{resolvedFallback}";
                            MediaTools.Core.Logging.AppLog.Warn("WinUI", RuntimeWarning);
                        }
                    }
                }
                if (MediaTools.Core.AppPaths.IsTestIsolationEnabled)
                {
                    MediaTools.Windows.BossKey.BossKeyController.TestIsolationProbe = () => MediaTools.Core.AppPaths.IsTestIsolationEnabled;
                    string testRoot = MediaTools.Core.AppPaths.TestRoot;
                    Environment.SetEnvironmentVariable("MEDIATOOLS_SORTER_STATE", Path.Combine(testRoot, "sorter-state"));
                    Environment.SetEnvironmentVariable("MEDIA_TOOLS_DRAFT_ROOT", Path.Combine(testRoot, "Drafts"));
                    Environment.SetEnvironmentVariable("MEDIATOOLS_DIAGNOSTICS_DIRECTORY", Path.Combine(testRoot, "StartupDiagnostics"));
                    Environment.SetEnvironmentVariable("MEDIA_TOOLS_DISABLE_UPDATES", "1");
                    Environment.SetEnvironmentVariable("MEDIA_TOOLS_TEST_NO_BOSSKEY", "1");
                }
                Settings = new SettingsService(new JsonSettingsStore(settingsPath));
                global::MediaTools.Services.Gpu.OnnxOrientationClassifier.ConfigureRuntimePath(Settings.Snapshot.OnnxRuntimePath);
                StartupTrace.Mark("App.Settings.end CanSave=" + Settings.CanSave);
            }
            catch (Exception error)
            {
                StartupTrace.Failure("App.Settings.read-only", error);
                Debug.WriteLine("[WinUI.Settings.Load] " + error);
                Settings = SettingsService.ReadOnly(error is InvalidDataException ? error.Message :
                    $"设置读取失败（0x{error.HResult:X8}）。请检查本地设置文件及目录权限，修复后重启。原文件未改动。");
            }
            StartupTrace.Mark("App.ctor.end");
        }

        private string? _loggedTheme;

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
                // RequestedTheme 只下发子树；承载它的元素自身解析期定值的 ThemeResource 不会重解析，
                // 所以外壳底色、导航轨、标题栏必须显式重打一次（#2 拼花的根因）。
                _window.ApplyShellSurfaces();
                string theme = saved.ThemeMode + "/" + root.ActualTheme;
                if (_loggedTheme != theme)
                {
                    _loggedTheme = theme;
                    StartupTrace.Mark("Studio.ThemeChanged requested=" + saved.ThemeMode + " actual=" + root.ActualTheme);
                    MediaTools.Core.Logging.AppLog.Info("WinUI", "主题切换：" + theme);
                }
            }
            UpdateSystemColorSubscription(saved.FollowAccentColor);
        }

        internal void ApplyAccentPreview(string color)
        {
            if (_accent is null || !AccentColorSettings.TryNormalize(color, out string normalized)) return;
            var preview = Settings.Snapshot;
            preview.FollowAccentColor = false;
            preview.CustomAccentColor = normalized;
            _accent.Apply(preview);
        }

        private async Task<bool> RegisterAppInstanceAsync()
        {
            // 使用专用数据目录的验收窗口独立运行，避免激活正式实例。
            if (MediaTools.Core.AppPaths.IsTestIsolationEnabled)
            {
                StartupTrace.Mark("App.SingleInstance.testIsolation");
                return true;
            }
            AppInstance current;
            AppInstance primary;
            try
            {
                current = AppInstance.GetCurrent();
                primary = AppInstance.FindOrRegisterForKey("OuO1107.MediaTools.WinUI");
            }
            catch (Exception error)
            {
                StartupTrace.Failure("App.SingleInstance.register", error);
                return true;
            }

            if (!primary.IsCurrent)
            {
                try
                {
                    AppActivationArguments activation = current.GetActivatedEventArgs()
                        ?? throw new InvalidOperationException("系统未提供本次应用启动参数。");
                    // 把本次由用户点击带来的前台权限转交主实例，托盘隐藏时才能真正置前。
                    AllowSetForegroundWindow(primary.ProcessId);
                    await primary.RedirectActivationToAsync(activation);
                    StartupTrace.Mark("App.SingleInstance.redirected");
                }
                catch (Exception error)
                {
                    StartupTrace.Failure("App.SingleInstance.redirect", error);
                }
                return false;
            }

            _appInstance = primary;
            primary.Activated += (_, _) => ActivatePrimaryWindow();
            StartupTrace.Mark("App.SingleInstance.primary");
            return true;
        }

        internal static string BuildInstallExitEventName(string directory)
        {
            string normalized = Path.GetFullPath(directory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .ToUpperInvariant();
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
            return @"Local\MediaTools.ExitForInstall." + Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();
        }

        private void RegisterInstallExitListener()
        {
            try
            {
                string name = BuildInstallExitEventName(AppContext.BaseDirectory);
                var signal = new EventWaitHandle(false, EventResetMode.ManualReset, name);
                _installExitEvent = signal;
                var thread = new Thread(() =>
                {
                    try
                    {
                        if (!signal.WaitOne()) return;
                        if (Interlocked.Exchange(ref _installExitRequested, 1) != 0) return;
                        StartupTrace.Mark("App.InstallExit.requested");
                        MainWindow? window = _window;
                        if (window is not null)
                            window.DispatcherQueue.TryEnqueue(() => window.CloseForExit());
                    }
                    catch (ObjectDisposedException) { }
                })
                {
                    IsBackground = true,
                    Name = "MediaTools.InstallExit"
                };
                thread.Start();
                StartupTrace.Mark("App.InstallExit.listening name=" + name);
            }
            catch (Exception error)
            {
                StartupTrace.Failure("App.InstallExit.listen", error);
            }
        }

        private void ActivatePrimaryWindow()
        {
            _startHiddenPending = false;
            if (_window is not MainWindow window)
            {
                Interlocked.Exchange(ref _activationPending, 1);
                return;
            }

            bool queued = window.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, () =>
            {
                StartupTrace.Mark("App.SingleInstance.activated");
                window.ShowFromTray();
            });
            if (!queued)
                StartupTrace.Failure("App.SingleInstance.activate", new InvalidOperationException("主窗口调度队列已关闭。"));
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool AllowSetForegroundWindow(uint processId);

        protected override async void OnLaunched(LaunchActivatedEventArgs args)
        {
            StartupTrace.Mark("App.OnLaunched.begin");
            try
            {
                // 资源管理器通常以普通权限运行。若应用被管理员父进程继承为高完整性，
                // Windows 会在 OLE 拖放前拦截跨完整性消息，两个页面都会表现为“拖不进去”。
                // 通过现有普通权限 Explorer 重新启动，选择器与拖放都使用同一个普通窗口句柄。
                if (TryRelaunchUnelevated())
                {
                    Exit();
                    return;
                }
                if (!await RegisterAppInstanceAsync())
                {
                    Exit();
                    return;
                }
                RegisterInstallExitListener();
                // 在任何页面创建前发布原生强调色画刷与已保存界面字体；稍后重启期间不会二次改写。
                StartupTrace.Run("App.UiFont.apply", () => UiFontRuntime.ApplyStartupFont(Resources, Settings.Snapshot.UiFontFamily));
                if (UiFontRuntime.ActiveFallbackNotice is string fontNotice)
                {
                    RuntimeWarning = string.IsNullOrEmpty(RuntimeWarning) ? fontNotice : RuntimeWarning + " " + fontNotice;
                    WriteLog(fontNotice);
                }
                else
                {
                    StartupTrace.Mark("Studio.UiFont.active=" + (UiFontRuntime.HasCustomFont ? UiFontRuntime.ActiveFontFamily : "SystemDefault"));
                    WriteLog("界面字体：" + UiFontRuntime.ActiveSummary());
                }
                _accent = StartupTrace.Create("App.AccentResources", () => new AccentResources(Resources));
                StartupTrace.Run("App.ApplyTheme.before-window", ApplyTheme);
                _window = StartupTrace.Create("App.MainWindow", () => new MainWindow());
                StartupTrace.Run("App.SetIcon", () => _window.AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "MediaTools.ico")));
                _window.Closed += OnWindowClosed;
                if (Volatile.Read(ref _installExitRequested) != 0)
                {
                    StartupTrace.Mark("App.InstallExit.before-show");
                    _window.CloseForExit();
                    return;
                }
                // 高对比度监听不再订阅 WinRT AccessibilitySettings（无宿主窗口时必抛 0x80070490）；
                // 改由主窗 UI 线程按 Win32 SPI 轮询，见 MainWindow.OnAppearanceTick。
                StartupTrace.Run("App.ApplyTheme.before-activate", ApplyTheme);
                StartupTrace.Run("App.Activate", () => _window.ShowAtStartup());
                // 托盘在主窗 Show/Activate 之后创建：此前消息窗/通知区宿主都没就绪；失败按退避重试。
                if (SafeMode.Has("no-tray"))
                {
                    StartupTrace.Mark("Studio.Tray.disabled");
                    MediaTools.Core.Logging.AppLog.Info("WinUI", "托盘：已禁用（安全模式）");
                }
                else StartupTrace.Run("App.TrayApplicationIcon", () => CreateTray());
                string[] launchArguments = Environment.GetCommandLineArgs();
                bool noStartHidden = launchArguments.Any(a => string.Equals(a, "--no-start-hidden", StringComparison.OrdinalIgnoreCase));
                _startHiddenPending = !noStartHidden && ShellBehavior.StartHidden(Settings.Snapshot.Startup, true, launchArguments);
                ApplyStartHidden();
                if (Interlocked.Exchange(ref _activationPending, 0) != 0) ActivatePrimaryWindow();
                LogStartup();
                StartupTrace.Mark("App.OnLaunched.end");
            }
            catch (Exception error)
            {
                StartupTrace.Failure("App.OnLaunched.throw", error);
                throw;
            }
        }

        private static bool TryRelaunchUnelevated()
        {
            if (MediaTools.Core.AppPaths.IsTestIsolationEnabled
                || !MediaTools.Windows.BossKey.BossKeyNative.IsElevated()
                || Environment.GetCommandLineArgs().Any(item => string.Equals(item, "--unelevated-relaunch", StringComparison.OrdinalIgnoreCase)))
                return false;
            string? executable = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable)) return false;
            try
            {
                string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                var start = new ProcessStartInfo
                {
                    FileName = explorer,
                    WorkingDirectory = Path.GetDirectoryName(executable) ?? AppContext.BaseDirectory,
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                start.ArgumentList.Add(executable);
                foreach (string argument in Environment.GetCommandLineArgs().Skip(1)) start.ArgumentList.Add(argument);
                start.ArgumentList.Add("--unelevated-relaunch");
                Process.Start(start);
                StartupTrace.Mark("App.UnelevatedRelaunch.requested");
                return true;
            }
            catch (Exception error)
            {
                StartupTrace.Failure("App.UnelevatedRelaunch.failed", error);
                return false;
            }
        }

        /// <summary>外壳首次 Loaded 后回调：此时才允许订阅系统配色事件（事件源需要有宿主窗口）。</summary>
        internal void OnShellReady(MainWindow window)
        {
            if (!ReferenceEquals(window, _window)) return;
            _appearanceReady = true;
            UpdateSystemColorSubscription(_systemColorsWanted);
        }

        // 通知区宿主可能在首帧还没就绪（Explorer 刚重启/多壳会话）：给足多次机会再判定失败。
        private static readonly TimeSpan[] TrayRetryDelays = { TimeSpan.FromMilliseconds(600), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5) };
        private int _trayAttempt;
        // 开机登录时通知区可能尚未就绪；自启隐藏意图保留到托盘重试成功，期间有手动唤起则作废。
        private volatile bool _startHiddenPending;

        private void ApplyStartHidden()
        {
            if (!_startHiddenPending || _window is null) return;
            if (!ShellBehavior.StartHidden(Settings.Snapshot.Startup, TrayAvailable, Environment.GetCommandLineArgs())) return;
            _startHiddenPending = false;
            StartupTrace.Run("App.StartHidden", () => _window.AppWindow.Hide());
            _window.ScheduleTrayMemoryTrim("start-hidden");
        }

        private void CreateTray()
        {
            if (_tray is not null || _window is null) { LogStartup(); return; }
            try
            {
                _tray = new TrayApplicationIcon(_window.DispatcherQueue,
                    () => _window?.ShowFromTray(), () => _window?.CloseForExit());
                StartupTrace.Mark("App.TrayAvailable=" + TrayAvailable);
                LogStartup();
                ApplyStartHidden();
            }
            catch (Exception error)
            {
                int next = _trayAttempt + 1;
                if (next <= TrayRetryDelays.Length) { _trayAttempt = next; ScheduleTrayRetry(next - 1); return; }
                LogStartup();
                ReportRuntimeFailure("托盘图标创建失败；窗口不会隐藏，关闭窗口将正常退出。", error);
            }
        }

        private void ScheduleTrayRetry(int delayIndex)
        {
            Window? window = _window;
            if (window is null || delayIndex < 0 || delayIndex >= TrayRetryDelays.Length) return;
            _ = RetryTrayAsync(window.DispatcherQueue, TrayRetryDelays[delayIndex]);
        }

        private async Task RetryTrayAsync(Microsoft.UI.Dispatching.DispatcherQueue queue, TimeSpan delay)
        {
            // Task.Delay(delay) 没有取消令牌，结构上不会抛 OperationCanceledException；
            // 原来的 try/catch(OperationCanceledException) 只会掩盖“以后有人加了 token 却忘了处理”。
            await Task.Delay(delay).ConfigureAwait(false);
            queue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, CreateTray);
        }

        private void LogStartup()
        {
            if (_startupLogged) return;
            _startupLogged = true;
            WriteLog("应用启动；托盘=" + TrayAvailable);
        }

        private void OnSystemColorsChanged(UISettings sender, object args) => QueueAppearanceUpdate();

        private void UpdateSystemColorSubscription(bool enabled)
        {
            _systemColorsWanted = enabled;
            // 未拿到宿主窗口前不订阅：WinRT 事件源此时没有 XamlRoot 可挂。
            if (!_appearanceReady || enabled == _systemColorsSubscribed) return;
            try
            {
                if (enabled) _uiSettings.ColorValuesChanged += OnSystemColorsChanged;
                else _uiSettings.ColorValuesChanged -= OnSystemColorsChanged;
                _systemColorsSubscribed = enabled;
            }
            catch (Exception error)
            {
                // 强调色跟随是可选增强；失败降级为"仅在下次主题应用时刷新"，不写运行失败日志。
                _systemColorsSubscribed = false;
                StartupTrace.Mark("App.SystemColors.degrade " + error.GetType().Name);
            }
        }

        private void QueueAppearanceUpdate()
        {
            _window?.DispatcherQueue.TryEnqueue(() =>
            {
                if (_window is not null) ApplyTheme();
            });
        }

        private void OnWindowClosed(object sender, WindowEventArgs args)
        {
            StartupTrace.Mark("App.WindowClosed.begin");
            UpdateSystemColorSubscription(false);
            try { MediaTools.Services.Resolve.Stage4DraftReader.ShutdownDecryptWorker(); }
            catch (Exception error) { MediaTools.Core.Logging.AppLog.Warn("WinUI", "退出时关闭解密子进程失败。", error); }
            try { MediaTools.Modules.Sorter.OrientationSortService.ReleaseIdleSharedSession(); }
            catch (Exception error) { MediaTools.Core.Logging.AppLog.Warn("WinUI", "退出时释放共享方向会话失败。", error); }
            try { _installExitEvent?.Dispose(); } catch (ObjectDisposedException) { }
            _installExitEvent = null;
            _tray?.Dispose();
            _tray = null;
            _window = null;
            WriteLog("应用正常退出");
            StartupTrace.Mark("App.WindowClosed.Exit");
            Exit();
        }

        internal void ReportRuntimeFailure(string message, Exception error)
        {
            StartupTrace.Failure("App.RuntimeFailure", error, message);
            RuntimeWarning = message + $"（0x{error.HResult:X8}）";
            Debug.WriteLine("[WinUI] " + message + " " + error);
            WriteLog(RuntimeWarning);
        }

        /// <summary>老板键生命周期只在状态跃迁时落一条，验收按“握手成功 / 热键注册成功”两条检索。</summary>
        internal void LogBossKey(string message) => WriteLog("老板键" + message);

        private void WriteLog(string message) => MediaTools.Core.Logging.AppLog.Info("WinUI", message);
    }

    // 收敛版启动诊断探针：日常启动不再每次新落一份 startup-*.log；
    // 仅在显式开启（MEDIATOOLS_STARTUP_TRACE=1 / MEDIATOOLS_DIAGNOSTICS_DIRECTORY / 测试隔离）或发生故障时落盘。
    internal static class StartupTrace
    {
        private const string Prefix = "[StartupTrace]";
        private static readonly object Gate = new();
        private static string? _fileName;

        private static bool ShouldWriteFile(bool isFailure)
            => isFailure
                || MediaTools.Core.AppPaths.IsTestIsolationEnabled
                || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MEDIATOOLS_DIAGNOSTICS_DIRECTORY"))
                || string.Equals(Environment.GetEnvironmentVariable("MEDIATOOLS_STARTUP_TRACE"), "1", StringComparison.Ordinal);

        internal static void Install()
        {
            Mark("App.static.begin");
            AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            {
                Exception? error = args.ExceptionObject as Exception;
                string detail = "IsTerminating=" + args.IsTerminating;
                Failure("AppDomain.UnhandledException", error, detail);
                MediaTools.Core.Logging.AppLog.FatalCrash("AppDomain.Unhandled", "AppDomain.UnhandledException", error, detail);
                UiErrorBlackBox.RecordUnhandled(error, detail);
            };
            TaskScheduler.UnobservedTaskException += (_, args) =>
            {
                Failure("TaskScheduler.UnobservedTaskException", args.Exception);
                MediaTools.Core.Logging.AppLog.FatalCrash("Task.Unobserved", "TaskScheduler.UnobservedTaskException", args.Exception, "IsTerminating=False");
                UiErrorBlackBox.RecordUnhandled(args.Exception, "TaskScheduler.UnobservedTaskException");
            };
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                Mark("ProcessExit code=" + Environment.ExitCode);
                MediaTools.Core.Logging.AppLog.Flush();
            };
            Mark("App.static.handlers-ready");
        }

        internal static void Mark(string stage)
        {
            if (ShouldWriteFile(isFailure: false)) Write(stage, null, null);
        }

        internal static void Failure(string stage, Exception? error, string? detail = null) => Write(stage, error, detail);

        internal static T Create<T>(string stage, Func<T> create)
        {
            Mark(stage + ".begin");
            try
            {
                T result = create();
                Mark(stage + ".end");
                return result;
            }
            catch (Exception error)
            {
                Failure(stage + ".throw", error);
                throw;
            }
        }

        internal static void Run(string stage, Action action) => Create(stage, () => { action(); return true; });

        private static void Write(string stage, Exception? error, string? detail)
        {
            // 日志器必须失败隔离；首选不可写则退临时目录，两处都失败只报 Debug。
            try
            {
                lock (Gate)
                {
                    _fileName ??= $"startup-{DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)):yyyyMMdd-HHmmss.fffffff}-p{Environment.ProcessId}.log";
                    string text = $"{Prefix} {DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)):O} pid={Environment.ProcessId} thread={Environment.CurrentManagedThreadId} {stage}";
                    if (detail is not null) text += Environment.NewLine + detail;
                    if (error is not null)
                        text += Environment.NewLine + $"{error.GetType().FullName} HRESULT=0x{error.HResult:X8}" + Environment.NewLine + error;
                    if (error is Microsoft.UI.Xaml.Markup.XamlParseException xamlError)
                    {
                        object? line = xamlError.GetType().GetProperty("LineNumber")?.GetValue(xamlError);
                        object? position = xamlError.GetType().GetProperty("LinePosition")?.GetValue(xamlError);
                        text += Environment.NewLine + $"XAML source line={line ?? "?"} position={position ?? "?"}";
                    }
                    text += Environment.NewLine;
                    string? diagnostics = Environment.GetEnvironmentVariable("MEDIATOOLS_DIAGNOSTICS_DIRECTORY");
                    if (MediaTools.Core.AppPaths.IsTestIsolationEnabled)
                    {
                        string isolatedDiagnostics = Path.Combine(MediaTools.Core.AppPaths.TestRoot, "StartupDiagnostics");
                        if (!string.IsNullOrWhiteSpace(diagnostics)
                            && !Path.GetFullPath(diagnostics).Equals(Path.GetFullPath(isolatedDiagnostics), StringComparison.OrdinalIgnoreCase))
                            throw new IOException("隔离模式诊断目录必须位于本轮 TestRoot。");
                        Append(isolatedDiagnostics, text);
                        return;
                    }
                    if (!string.IsNullOrWhiteSpace(diagnostics))
                    {
                        Append(diagnostics, text);
                        return;
                    }
                    try
                    {
                        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                        if (string.IsNullOrWhiteSpace(local)) throw new IOException("LocalApplicationData 为空。");
                        Append(Path.Combine(local, "MediaTools.WinUI", "StartupDiagnostics"), text);
                    }
                    catch (Exception fileError)
                    {
                        string fallback = $"{Prefix} primary-sink-failed HRESULT=0x{fileError.HResult:X8}" + Environment.NewLine;
                        Append(Path.Combine(Path.GetTempPath(), "MediaTools.WinUI-StartupDiagnostics"), fallback + text);
                    }
                }
            }
            catch (Exception fileError)
            {
                Debug.WriteLine(Prefix + " 两处启动日志均未写入：" + stage + " " + detail + " " + error + " 日志错误：" + fileError);
            }
        }

        private static void Append(string directory, string text)
        {
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, _fileName!), text, Encoding.UTF8);
        }
    }
}
