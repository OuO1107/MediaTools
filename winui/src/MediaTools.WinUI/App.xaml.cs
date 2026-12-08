#nullable enable

using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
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
        private readonly UISettings _uiSettings = StartupTrace.Create("App.UISettings", () => new UISettings());
        private readonly AccessibilitySettings _accessibility = StartupTrace.Create("App.AccessibilitySettings", () => new AccessibilitySettings());
        private bool _highContrastSubscribed;
        private bool _systemColorsSubscribed;
        internal SettingsService Settings { get; }
        internal bool TrayAvailable => _tray?.IsAvailable == true;
        internal string CurrentAccentColor => _accent?.CurrentColor ?? Settings.Snapshot.CustomAccentColor;
        internal string? RuntimeWarning { get; private set; }
        // 与整理/转换已复用的 AppLog 保持同一日志目录；不读取旧设置文件。
        internal string LogDirectory => MediaTools.Core.AppPaths.LogFolder;

        static App() => StartupTrace.Install();

        public App()
        {
            StartupTrace.Mark("App.ctor.begin");
            // 仅落盘，不设 Handled；保留原来的失败结果，不能用吞异常制造启动成功。
            UnhandledException += (_, args) => StartupTrace.Failure("Application.UnhandledException", args.Exception, args.Message);
            StartupTrace.Run("App.InitializeComponent", InitializeComponent);
            try
            {
                StartupTrace.Mark("App.Settings.begin");
                var data = Microsoft.Windows.Storage.ApplicationData.GetForUnpackaged("MediaTools", "MediaTools.WinUI");
                Settings = new SettingsService(new JsonSettingsStore(data.LocalPath));
                StartupTrace.Mark("App.Settings.end");
            }
            catch (Exception error)
            {
                StartupTrace.Failure("App.Settings.read-only", error);
                Debug.WriteLine("[WinUI.Settings.Load] " + error);
                Settings = SettingsService.ReadOnly(
                    $"设置读取失败（0x{error.HResult:X8}）。请检查本地设置文件及目录权限，修复后重启。原文件未改动。");
            }
            StartupTrace.Mark("App.ctor.end");
        }

        internal void ApplyTheme()
        {
            var saved = Settings.Snapshot;
            _accent?.Apply(saved);
            UpdateSystemColorSubscription(saved.FollowAccentColor);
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

        internal void ApplyAccentPreview(string color)
        {
            if (_accent is null || !AccentColorSettings.TryNormalize(color, out string normalized)) return;
            var preview = Settings.Snapshot;
            preview.FollowAccentColor = false;
            preview.CustomAccentColor = normalized;
            _accent.Apply(preview);
        }

        protected override void OnLaunched(LaunchActivatedEventArgs args)
        {
            StartupTrace.Mark("App.OnLaunched.begin");
            try
            {
                // 在任何页面创建前发布原生强调色画刷，后续更新同一画刷使主按钮即时变色。
                _accent = StartupTrace.Create("App.AccentResources", () => new AccentResources(Resources));
                StartupTrace.Run("App.ApplyTheme.before-window", ApplyTheme);
                _window = StartupTrace.Create("App.MainWindow", () => new MainWindow());
                StartupTrace.Run("App.SetIcon", () => _window.AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "MediaTools.ico")));
                _window.Closed += OnWindowClosed;
                try
                {
                    _accessibility.HighContrastChanged += OnHighContrastChanged;
                    _highContrastSubscribed = true;
                }
                catch (Exception error)
                {
                    // 外观跟随是可选功能，订阅失败不能中断启动。
                    ReportRuntimeFailure("高对比度变化监听失败；应用继续启动，自动跟随可能不可用。", error);
                }
                StartupTrace.Mark("App.AppearanceEvents.end");
                try
                {
                    _tray = StartupTrace.Create("App.TrayApplicationIcon", () => new TrayApplicationIcon(_window.DispatcherQueue,
                        () => _window?.ShowFromTray(), () => _window?.CloseForExit()));
                }
                catch (Exception error)
                {
                    ReportRuntimeFailure("托盘图标创建失败；窗口不会隐藏，关闭窗口将正常退出。", error);
                }
                StartupTrace.Run("App.ApplyTheme.before-activate", ApplyTheme);
                if (ShellBehavior.StartHidden(Settings.Snapshot.Startup, TrayAvailable, Environment.GetCommandLineArgs()))
                    StartupTrace.Run("App.StartHidden", () => _window.AppWindow.Hide());
                else StartupTrace.Run("App.Activate", () => _window.ShowAtStartup());
                StartupTrace.Run("App.StartupAppLog", () => WriteLog("应用启动；托盘=" + TrayAvailable));
                StartupTrace.Mark("App.OnLaunched.end");
            }
            catch (Exception error)
            {
                StartupTrace.Failure("App.OnLaunched.throw", error);
                throw;
            }
        }

        private void OnSystemColorsChanged(UISettings sender, object args) => QueueAppearanceUpdate();
        private void OnHighContrastChanged(AccessibilitySettings sender, object args) => QueueAppearanceUpdate();

        private void UpdateSystemColorSubscription(bool enabled)
        {
            if (enabled == _systemColorsSubscribed) return;
            if (enabled) _uiSettings.ColorValuesChanged += OnSystemColorsChanged;
            else _uiSettings.ColorValuesChanged -= OnSystemColorsChanged;
            _systemColorsSubscribed = enabled;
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
            if (_highContrastSubscribed)
            {
                _accessibility.HighContrastChanged -= OnHighContrastChanged;
                _highContrastSubscribed = false;
            }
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

        private void WriteLog(string message) => MediaTools.Core.Logging.AppLog.Info("WinUI", message);
    }

    // 临时启动探针：定位完成后按此前缀清理；不依赖设置、WinUI 资源或 AppLog。
    internal static class StartupTrace
    {
        private const string Prefix = "[DEBUG-tid-xc-winui-startcrash-1129]";
        private static readonly object Gate = new();
        private static string? _fileName;

        internal static void Install()
        {
            Mark("App.static.begin");
            AppDomain.CurrentDomain.UnhandledException += (_, args) =>
                Failure("AppDomain.UnhandledException", args.ExceptionObject as Exception,
                    "IsTerminating=" + args.IsTerminating);
            TaskScheduler.UnobservedTaskException += (_, args) =>
                Failure("TaskScheduler.UnobservedTaskException", args.Exception);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Mark("ProcessExit code=" + Environment.ExitCode);
            Mark("App.static.handlers-ready");
        }

        internal static void Mark(string stage) => Write(stage, null, null);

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
                    text += Environment.NewLine;
                    string? diagnostics = Environment.GetEnvironmentVariable("MEDIATOOLS_DIAGNOSTICS_DIRECTORY");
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
