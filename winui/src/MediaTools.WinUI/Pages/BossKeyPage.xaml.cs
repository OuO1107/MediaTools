#nullable enable

using System;
using System.Linq;
using System.Collections.Generic;
using System.ComponentModel;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using MediaTools.Windows.BossKey;
using MediaTools.WinUI.Settings;
using VirtualKey = global::Windows.System.VirtualKey;
using global::Windows.UI.Core;

namespace MediaTools.WinUI.Pages
{
    public sealed partial class BossKeyPage : Page, IStudioShortcutGuard, IStudioShellAction, IStudioShellAware
    {
        private IStudioShellHost? _shell;
        private IStudioShellHost? Shell => _shell ?? StudioShell.Current;
        void IStudioShellAware.SetShellHost(IStudioShellHost? host) => _shell = host;
        bool IStudioShortcutGuard.BlocksShellShortcuts => _recording;
        bool IStudioShellAction.TryInvokeShellAction(string actionId)
        {
            if (actionId != StudioShellActions.RecordBossKey) return false;
            RecordFromShell();
            return true;
        }
        private readonly BossKeyController _controller;
        private readonly SettingsService _settings = ((App)Application.Current).Settings;
        private readonly DispatcherQueueTimer _timer;
        private BossKeyChord _candidate;
        private bool _recording;
        internal bool IsRecordingHotkey => _recording;
        internal void RecordFromShell() { if (RecordButton.IsEnabled) OnRecord(RecordButton, new RoutedEventArgs()); }
        private bool _busy;
        private bool _visible;
        private bool _updatingOptions = true;
        private BossKeyBinding[] _displayedBindings = Array.Empty<BossKeyBinding>();
        private readonly HashSet<string> _pickerSelection = new(StringComparer.Ordinal);
        private readonly HashSet<string> _pickerPinnedIds = new(StringComparer.Ordinal);
        private WindowPickerItem[] _pickerItems = Array.Empty<WindowPickerItem>();
        private string _pickerSortMode = "selected";
        private BossKeyBinding[] _pickerCandidates = Array.Empty<BossKeyBinding>();
        private BossKeyBinding[] _pickerOffline = Array.Empty<BossKeyBinding>();
        private const int IconCapacity = 128;
        private const int IconRetryMilliseconds = 3000;
        private readonly Dictionary<string, (ImageSource? Icon, long RetryAt)> _iconCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<string> _iconOrder = new();
        private readonly Dictionary<string, Task<ImageSource?>> _iconPending = new(StringComparer.OrdinalIgnoreCase);
        private BossKeyPreset[] _displayedPresets = Array.Empty<BossKeyPreset>();
        private string _displayedPresetId = "";
        private BossKeyChord? _displayedChord;
        private BossKeyChord? _displayedSavedChord;
        private bool _displayedRecording;
        private double _displayedCapSize;
        private BossKeyBinding[]? _deskBindings;
        private bool _deskHidden;
        private bool _deskPauseMedia;
        private bool _updatingPicker;
        private bool _pickerAccepted;
        private bool _pickerDialogOpen;
        private ContentDialog? _legacyDialog;
        private readonly List<UIElement> _pickerRoots = new();
        private readonly HashSet<Popup> _existingPopups = new();
        private int _filterVersion;
        private readonly BossKeyRecordingGuard _recordingGuard = new();

        public BossKeyPage()
        {
            InitializeComponent();
            UiErrorBlackBox.Attach(this, "老板键");
            ActualThemeChanged += (_, _) =>
            {
                _displayedChord = null;
                _deskBindings = null;
                RefreshInfoBarTheme(CompatibilityInfo);
                RefreshInfoBarTheme(ActionInfo);
                RefreshInfoBarTheme(ConnectionInfo);
                UpdateControls();
            };
            NavigationCacheMode = NavigationCacheMode.Required;
            _controller = Shell?.BossKey ?? throw new InvalidOperationException("主窗口老板键宿主尚未就绪。");
            _candidate = _controller.Preferences.Saved;
            _timer = DispatcherQueue.CreateTimer();
            _timer.Interval = TimeSpan.FromMilliseconds(400);
            _timer.Tick += (_, _) => { if (!_pickerDialogOpen) UpdateControls(); };
            Unloaded += (_, _) => { CancelPicker(); _legacyDialog?.Hide(); ClearDeskVisuals(); _deskBindings = null; };
            if (_controller.Preferences.LoadError is string error)
                Notice(error, _controller.Preferences.IsIsolatedReadOnly ? InfoBarSeverity.Informational : InfoBarSeverity.Error);
            RefreshPendingWindows();
            UpdateControls();
            WindowPickerDialog.PreviewKeyDown += OnPickerKeyDown;
        }

        private void RefreshPendingWindows()
        {
            var pending = _settings.Snapshot.LegacyMigration?.PendingBindings
                .Where(item => string.IsNullOrEmpty(item.ResolvedBindingId)).ToArray() ?? Array.Empty<LegacyPendingBinding>();
            PendingWindows.ItemsSource = pending;
            PendingWindows.SelectedIndex = pending.Length > 0 ? 0 : -1;
            LegacyPanel.Visibility = pending.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private async void OnRebindLegacy(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
            {
                Notice("隔离测试期间禁止窗口绑定迁移。", InfoBarSeverity.Informational);
                return;
            }
            if (PendingWindows.SelectedItem is not LegacyPendingBinding pending) return;
            await RunAsync(async () =>
            {
                long generation = _recordingGuard.Generation;
                var result = await _controller.CommandAsync("enumerate");
                if (!_recordingGuard.CanComplete(generation)) return;
                if (result?.Ok != true) { ShowCommand(result); return; }
                var list = new ListView { ItemsSource = result.Candidates, DisplayMemberPath = "Display", MaxHeight = 320 };
                var dialog = new ContentDialog { XamlRoot = XamlRoot, Content = list, Title = "选择要重新绑定的窗口",
                    PrimaryButtonText = "绑定", CloseButtonText = "取消", IsPrimaryButtonEnabled = false };
                list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedItem is BossKeyBinding;
                _legacyDialog = dialog;
                ContentDialogResult action;
                try { action = await dialog.ShowAsync(); }
                finally { _legacyDialog = null; }
                if (action != ContentDialogResult.Primary || list.SelectedItem is not BossKeyBinding chosen
                    || !_recordingGuard.CanComplete(generation)) return;
                BossKeyBinding? FindBinding() => _controller.Preferences.Bindings.FirstOrDefault(item =>
                    item.Handle == chosen.Handle && item.ProcessId == chosen.ProcessId && item.ProcessStartTicks == chosen.ProcessStartTicks);
                if (FindBinding() is null) await _controller.AddBindingAsync(chosen);
                var saved = _settings.Snapshot;
                saved.LegacyMigration!.PendingBindings.First(item => item.Index == pending.Index).ResolvedBindingId =
                    FindBinding()?.Id ?? throw new InvalidOperationException("绑定未保存，请重试。");
                _settings.Save(saved);
                RefreshPendingWindows();
            });
        }

        protected override void OnNavigatedTo(NavigationEventArgs args)
        {
            base.OnNavigatedTo(args);
            _visible = true; _recordingGuard.Navigate(true); _timer.Start(); UpdateControls();
        }
        protected override void OnNavigatedFrom(NavigationEventArgs args)
        {
            _visible = false; _recordingGuard.Navigate(false); _timer.Stop();
            StudioMotion.Pulse(RecordDot, false, 1000);
            DetailsFlyout.Hide();
            _legacyDialog?.Hide();
            CancelPicker();
            if (_recording) _ = CancelRecordingAsync();
            base.OnNavigatedFrom(args);
        }

        private void UpdateControls()
        {
            BossKeyViewState state = _controller.Snapshot;
            ConnectionInfo.Message = string.Empty;
            bool testIsolation = global::MediaTools.Core.AppPaths.IsTestIsolationEnabled;
            if (testIsolation && _recording) { _recording = false; _candidate = _controller.Preferences.Saved; }
            if (testIsolation) state = new BossKeyViewState("隔离模式", "老板键控制与热键已禁用；不会读取或恢复正式窗口。", false, false,
                _controller.Preferences.Saved, false, false, false, true, 0);
            ConnectionInfo.Title = state.Summary;
            StateDetailText.Text = state.Lifecycle == "未启动" ? string.Empty
                : state.Detail + (state.Error != 0 ? $" Windows错误：{state.Error}。" : "");
            if (state.Hidden) StateDetailText.Text += $"待恢复 {state.HiddenCount} 个窗口。";
            ConnectionInfo.Severity = state.IsArmed && state.Ok ? InfoBarSeverity.Success
                : (state.Connected && !state.Ok) || state.Lifecycle is "提权被拒" or "连接中断" ? InfoBarSeverity.Warning : InfoBarSeverity.Informational;
            SavedKeyText.Text = _controller.Preferences.IsIsolatedReadOnly ? "隔离模式下未读取已保存的热键"
                : _controller.Preferences.RequiresHotkeyRebind ? "旧热键待重录：" + _controller.Preferences.Saved
                : _controller.Preferences.LoadError is not null
                ? "已保存：读取失败，无法确认；临时默认：" + _controller.Preferences.Saved
                : (_controller.Preferences.HasSaved ? "已保存：" : "默认热键（尚未保存）：") + _controller.Preferences.Saved;
            ActualKeyText.Text = state.Connected && state.Registered
                ? "实际注册：" + state.ActualChord
                : state.Connected && state.Suspended ? "实际注册：已暂停（原键 " + state.ActualChord + "）" : "实际注册：无";
            CandidateKeyText.Text = _recording ? "请按新组合……Esc取消，旧键暂不响应。" : "候选热键：" + _candidate;
            CandidateKeyText.Visibility = _recording || _candidate != _controller.Preferences.Saved
                ? Visibility.Visible : Visibility.Collapsed;
            HeaderStatus.Text = state.Summary;
            HeaderStatus.Foreground = HeaderStatusDot.Fill = StudioMotion.Brush(this, state.SummaryBrush);
            HeaderStatusPill.BorderBrush = new SolidColorBrush(ThemeColor(state.SummaryBrush)) { Opacity = .25 };
            HeaderStatusPill.Background = new SolidColorBrush(ThemeColor(state.SummaryBrush)) { Opacity = .08 };
            StartingRing.IsActive = state.Lifecycle == "启动中";
            StartingRing.Visibility = StartingRing.IsActive ? Visibility.Visible : Visibility.Collapsed;
            // 如果当前仍处于冷启动静默探测且尚未连接，直接允许用户一键抢占手动提权，无需干等 20s 超时。
            StartButton.IsEnabled = !testIsolation && !_busy && !_recording
                && (state.CanStart || (!state.Connected && state.Lifecycle == "启动中"))
                && _controller.Preferences.LoadError is null;
            if (testIsolation) AutomationProperties.SetName(StartButton, "自动化隔离模式已禁用老板键提权启动");
            StopButton.IsEnabled = !testIsolation && !_busy && !_recording && state.Connected;
            StartButton.Visibility = state.Connected ? Visibility.Collapsed : Visibility.Visible;
            StopButton.Visibility = state.Connected ? Visibility.Visible : Visibility.Collapsed;
            if (testIsolation) StopButton.Visibility = Visibility.Collapsed;
            RecordButton.IsEnabled = !testIsolation && !_busy && (_recording || (state.Lifecycle != "启动中" && _controller.Preferences.CanSave));
            if (testIsolation) AutomationProperties.SetName(RecordButton, "自动化隔离模式已禁用热键录制");
            RecordButton.Content = _recording ? "取消录制" : "录制新热键";
            ApplyCandidateButton.IsEnabled = ApplyButton.IsEnabled = !testIsolation && !_busy && !_recording && _candidate.IsValid && _controller.Preferences.CanSave
                && state.Lifecycle != "启动中" && state.Lifecycle != "连接中断";
            DiscardCandidateButton.IsEnabled = !testIsolation && !_busy && !_recording;
            RestoreButton.Visibility = state.Connected && state.Hidden ? Visibility.Visible : Visibility.Collapsed;
            ToggleButton.Visibility = state.Connected && !state.Hidden ? Visibility.Visible : Visibility.Collapsed;
            if (testIsolation) ToggleButton.Visibility = Visibility.Collapsed;
            RestoreButton.IsEnabled = !_busy && !_recording && state.Connected && state.Hidden;
            ToggleButton.IsEnabled = !_busy && !_recording && state.Connected && !state.Hidden;
            bool editable = !_busy && !_recording && !state.Hidden && _controller.Preferences.CanSave && !_controller.Preferences.RequiresHotkeyRebind;
            RebindLegacyButton.IsEnabled = editable && state.Connected && !testIsolation;
            BoundWindowsList.IsEnabled = editable && !testIsolation;
            PresetList.IsEnabled = editable && !testIsolation;
            PresetNameBox.IsEnabled = SavePresetButton.IsEnabled = !testIsolation && editable;
            RenamePresetButton.IsEnabled = DeletePresetButton.IsEnabled = !testIsolation && editable && _controller.Preferences.SelectedPresetId.Length != 0;
            // 守护未连接时也允许用普通权限本地枚举提前选择并保存目标窗口，启动守护后自动同步生效。
            BindForegroundButton.IsEnabled = ChooseWindowButton.IsEnabled = editable && !testIsolation;
            RestoreOnExitSwitch.IsEnabled = HideSelfSwitch.IsEnabled = HideTraySwitch.IsEnabled = PauseAudioSwitch.IsEnabled = editable && !testIsolation;
            MatchProcessSwitch.IsEnabled = editable && !testIsolation;
            _updatingOptions = true;
            BossKeyOptions options = _controller.Preferences.Options;
            RestoreOnExitSwitch.IsOn = options.RestoreOnExit;
            HideSelfSwitch.IsOn = options.HideSelf;
            HideTraySwitch.IsOn = options.HideTray;
            CompatibilityInfo.IsOpen = options.HideTray;
            RefreshInfoBarTheme(CompatibilityInfo);
            RefreshInfoBarTheme(ActionInfo);
            RefreshInfoBarTheme(ConnectionInfo);
            MatchProcessSwitch.IsOn = options.MatchByProcessName;
            PauseAudioSwitch.IsOn = options.PauseMedia;
            _updatingOptions = false;
            BossKeyBinding[] bindings = state.Connected ? state.Bindings : _controller.Preferences.Bindings;
            BindingsTitle.Text = "目标窗口（支持多选）";
            BindingCount.Text = $"{bindings.Length} 个窗口";
            EmptyBindingsBorder.Visibility = bindings.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            BoundWindowsList.Visibility = bindings.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (!_displayedBindings.SequenceEqual(bindings))
            {
                _displayedBindings = bindings;
                BoundWindowsList.ItemsSource = bindings.Select(binding => new
                {
                    Binding = binding,
                    binding.Id, Title = string.IsNullOrWhiteSpace(binding.Title) ? binding.ProcessName : binding.Title,
                    Initial = binding.ProcessName.Length > 0 ? System.Globalization.StringInfo.GetNextTextElement(binding.ProcessName) : "窗",
                    AutomationId = StudioAutomationIds.ForStableKey("BossBinding", binding.Id),
                    RemoveAutomationId = StudioAutomationIds.ForStableKey("BossBindingRemove", binding.Id),
                    AccentBrush = StudioMotion.Brush(this, "StudioAccentBrush"),
                    ProcessDetail = binding.ProcessName + (binding.NeedsReselection ? " · 冲突，请重选" : binding.Handle == 0 ? " · 待定位" : $" · PID {binding.ProcessId}")
                }).ToArray();
                StudioAutomationIds.Hook(BoundWindowsList, "BossBinding",
                    item => item.GetType().GetProperty("Binding")?.GetValue(item) is BossKeyBinding binding
                        ? binding.Id : null,
                    item => item.GetType().GetProperty("Title")?.GetValue(item) as string);
            }
            MatchProcessSwitch.IsEnabled = editable && !global::MediaTools.Core.AppPaths.IsTestIsolationEnabled;
            RestoreOnExitSwitch.IsEnabled &= !global::MediaTools.Core.AppPaths.IsTestIsolationEnabled;
            HideSelfSwitch.IsEnabled &= !global::MediaTools.Core.AppPaths.IsTestIsolationEnabled;
            HideTraySwitch.IsEnabled &= !global::MediaTools.Core.AppPaths.IsTestIsolationEnabled;
            PauseAudioSwitch.IsEnabled &= !global::MediaTools.Core.AppPaths.IsTestIsolationEnabled;
            RenderPresets(state.Connected ? state.Presets : _controller.Preferences.Presets,
                state.Connected ? state.SelectedPresetId : _controller.Preferences.SelectedPresetId);
            BossKeyChord display = _candidate != _controller.Preferences.Saved ? _candidate
                : state.Connected && (state.Registered || state.Suspended) ? state.ActualChord : _controller.Preferences.Saved;
            CapsPanel.Opacity = state.Connected || _recording ? 1 : .7;
            RenderKeyCaps(display);
            if (!_recording && _candidate == _controller.Preferences.Saved)
                KeyHint.Text = state.Connected && state.Registered ? $"点击键帽录制新热键 · 当前 {state.ActualChord}"
                    : state.Suspended ? "点击键帽录制新热键 · 已暂停" : "点击键帽录制新热键 · 尚未注册";
            RenderDesk(bindings, state.Hidden);
        }

        private void RefreshInfoBarTheme(InfoBar bar)
        {
            // WinUI InfoBar 在运行时切主题时可能保留旧 ThemeDictionary 缓存的底色，显式按当前主题刷新。
            var theme = ActualTheme;
            bar.RequestedTheme = theme;
            string bgKey = bar.Severity switch
            {
                InfoBarSeverity.Warning => "InfoBarWarningSeverityBackgroundBrush",
                InfoBarSeverity.Error => "InfoBarErrorSeverityBackgroundBrush",
                InfoBarSeverity.Success => "InfoBarSuccessSeverityBackgroundBrush",
                _ => "InfoBarInformationalSeverityBackgroundBrush"
            };
            bar.Background = StudioMotion.Brush(this, bgKey, theme);
            bar.Foreground = StudioMotion.Brush(this, "StudioTextPrimaryBrush", theme);
            bar.BorderBrush = StudioMotion.Brush(this, "InfoBarBorderBrush", theme);
        }

        private void Notice(string message, InfoBarSeverity severity)
        {
            ActionInfo.Message = message; ActionInfo.Severity = severity; ActionInfo.IsOpen = true;
            RefreshInfoBarTheme(ActionInfo);
        }
        private async Task RunAsync(Func<Task> action)
        {
            if (_busy) return;
            _busy = true; UpdateControls();
            try { await action(); }
            catch (Exception error) { Notice($"操作失败（0x{error.HResult:X8}）：{error.Message}", InfoBarSeverity.Error); }
            finally { _busy = false; UpdateControls(); }
        }
        private async void OnStart(object sender, RoutedEventArgs args)
        {
            await RunAsync(async () =>
            {
                await _controller.StartAsync();
                BossKeyViewState snap = _controller.Snapshot;
                if (!snap.Connected)
                {
                    if (!string.IsNullOrWhiteSpace(snap.Detail))
                        Notice(snap.Detail, snap.Lifecycle is "提权被拒" or "连接中断" ? InfoBarSeverity.Warning : InfoBarSeverity.Error);
                    return;
                }
                if (snap.StartWarning(_controller.Preferences.Saved, _controller.Preferences.Bindings) is string warning)
                    Notice("守护已连接。" + warning, InfoBarSeverity.Warning);
                else if (snap.Bindings.Length == 0)
                    Notice($"热键 {snap.ActualChord} 已注册，尚未绑定目标窗口。", InfoBarSeverity.Informational);
                else
                    Notice($"热键 {snap.ActualChord} 已注册，已定位 {snap.Bindings.Length} 个目标窗口。", InfoBarSeverity.Success);
            });
        }

        private void OnStatusDetailsTapped(object sender, RoutedEventArgs args)
            => FlyoutBase.ShowAttachedFlyout(HeaderStatusPill);
        private async void OnStop(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) return;
            await RunAsync(async () => {
            BossKeyPacket? result = await _controller.CommandAsync("stop");
            ShowCommand(result);
            });
        }
        private async void OnRestore(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) return;
            await RunAsync(async () => { ShowCommand(await _controller.CommandAsync("restore")); });
        }
        private async void OnToggle(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) return;
            await RunAsync(async () => { ShowCommand(await _controller.CommandAsync("toggle")); });
        }
        private async void OnBindForeground(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) { Notice("隔离测试期间已停用前台窗口绑定。", InfoBarSeverity.Informational); return; }
            await RunAsync(async () => {
            long generation = _recordingGuard.Generation;
            for (int seconds = 3; seconds > 0; seconds--)
            {
                Notice($"请在 {seconds} 秒内切换到要绑定的窗口。", InfoBarSeverity.Informational);
                await Task.Delay(1000);
                if (!_recordingGuard.CanComplete(generation)) return;
            }
            BossKeyBinding? picked;
            if (_controller.Snapshot.Connected)
            {
                BossKeyPacket? result = await _controller.CommandAsync("foreground");
                if (!_recordingGuard.CanComplete(generation)) return;
                if (result?.Ok != true || result.Candidates.Length != 1) { ShowCommand(result); return; }
                picked = result.Candidates[0];
            }
            else
            {
                nint ownHwnd = Shell is { } shell && shell.TryGetWindowHandle(out nint hwnd) ? hwnd : 0;
                picked = await Task.Run(() => BossKeyNative.GetLocalForegroundWindow(ownHwnd));
                if (!_recordingGuard.CanComplete(generation)) return;
                if (picked is null)
                {
                    Notice("未能识别前台窗口（若为管理员权限程序，请先点右上角「启动守护」）。", InfoBarSeverity.Warning);
                    return;
                }
            }
            await _controller.AddBindingAsync(picked);
            Notice(_controller.Snapshot.Connected ? "窗口已绑定并保存。" : "窗口已保存，点右上角「启动守护」后热键生效。", InfoBarSeverity.Success);
            });
        }
        private async void OnChooseWindow(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) { Notice("隔离测试期间已停用真实窗口枚举。", InfoBarSeverity.Informational); return; }
            await RunAsync(async () => {
            long generation = _recordingGuard.Generation;
            BossKeyPacket? result;
            bool localFallback = false;
            if (_controller.Snapshot.Connected)
            {
                result = await _controller.CommandAsync("enumerate");
                if (!_recordingGuard.CanComplete(generation)) return;
                if (result?.Ok != true) { ShowCommand(result); return; }
                if (result.Hidden) { Notice("请先恢复本次隐藏，再修改绑定。", InfoBarSeverity.Warning); return; }
            }
            else
            {
                localFallback = true;
                nint ownHwnd = Shell is { } shell && shell.TryGetWindowHandle(out nint hwnd) ? hwnd : 0;
                BossKeyBinding[] candidates = await Task.Run(() => BossKeyNative.EnumerateLocalWindows(ownHwnd));
                if (!_recordingGuard.CanComplete(generation)) return;
                result = new BossKeyPacket
                {
                    Ok = true,
                    Bindings = _controller.Preferences.Bindings,
                    Candidates = candidates
                };
            }
            if (result.Candidates.Length == 0 && _controller.Preferences.Bindings.Length == 0)
            {
                Notice("没有可绑定的窗口。请先打开目标程序，再重试。", InfoBarSeverity.Warning);
                return;
            }
            BossKeyBinding[] selected;
            try
            {
                OpenPicker(result);
                foreach (Popup popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot)) _existingPopups.Add(popup);
                await WindowPickerDialog.ShowAsync();
                if (!_pickerAccepted || !_recordingGuard.CanComplete(generation)) return;
                selected = SelectedBindings();
                BossKeyPacket.ValidateBindings(selected);
            }
            finally
            {
                _pickerDialogOpen = false;
                _filterVersion++;
                foreach (var root in _pickerRoots)
                    root.RemoveHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPickerOverlayPressed));
                _pickerRoots.Clear();
                _existingPopups.Clear();
                _pickerSelection.Clear();
                _pickerItems = Array.Empty<WindowPickerItem>();
                _pickerCandidates = _pickerOffline = Array.Empty<BossKeyBinding>();
                WindowPickerList.ItemsSource = null;
            }
            await _controller.SetBindingsAsync(selected);
            Notice(localFallback
                ? $"目标窗口已保存（共 {selected.Length} 个），点右上角「启动守护」后立即生效。"
                : $"目标窗口已更新 / 共绑定 {selected.Length} 个窗口", InfoBarSeverity.Success);
            });
        }

        private void OpenPicker(BossKeyPacket result)
        {
            var live = result.Bindings.Where(b => b.Handle != 0).ToDictionary(b => b.Id);
            var saved = _controller.Preferences.Bindings.Select(b => live.GetValueOrDefault(b.Id, b)).ToArray();
            var resolved = BossKeyTargets.ResolveAll(saved, result.Candidates, _controller.Preferences.Options.MatchByProcessName);
            var matched = resolved.Where(w => w.Handle != 0).ToDictionary(w => w.Handle);
            _pickerOffline = resolved.Where(w => w.Handle == 0).ToArray();
            _pickerCandidates = result.Candidates.Select(w => matched.GetValueOrDefault(w.Handle, w)).ToArray();
            _pickerSelection.Clear();
            _pickerPinnedIds.Clear();
            foreach (var binding in saved)
            {
                _pickerSelection.Add(binding.Id);
                _pickerPinnedIds.Add(binding.Id);
            }
            _pickerSortMode = "selected";
            PickerSortSelectedButton.IsChecked = true;
            PickerSortProcessButton.IsChecked = false;
            _filterVersion++;
            WindowSearchBox.Text = "";
            _pickerAccepted = false;
            _pickerDialogOpen = true;
            RefreshPicker();
        }

        private BossKeyBinding[] SelectedBindings() => _pickerCandidates.Concat(_pickerOffline)
            .Where(b => _pickerSelection.Contains(b.Id)).ToArray();

        private async void OnProtectionChanged(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
            {
                UpdateControls();
                return;
            }
            if (_updatingOptions || _controller is null) return;
            var options = new BossKeyOptions {
                RestoreOnExit = RestoreOnExitSwitch.IsOn, HideSelf = HideSelfSwitch.IsOn, HideTray = HideTraySwitch.IsOn,
                MatchByProcessName = MatchProcessSwitch.IsOn, PauseMedia = PauseAudioSwitch.IsOn
            };
            await RunAsync(async () => {
                await _controller.SaveConfigurationAsync(_controller.Preferences.Bindings, options);
                Notice(_controller.Snapshot.Connected ? "保护设置已应用并保存。" : "保护设置已保存，启动小进程后应用。", InfoBarSeverity.Success);
            });
        }
        private void ShowCommand(BossKeyPacket? result)
        {
            Notice(result is null ? _controller.Snapshot.Detail : result.Detail + (result.Error == 0 ? "" : $" Windows错误：{result.Error}。"),
                result?.Ok == true ? InfoBarSeverity.Success : InfoBarSeverity.Error);
        }

        private void OnPageSizeChanged(object sender, SizeChangedEventArgs args)
        {
            double width = args.NewSize.Width;
            bool stacked = width < 1080;
            bool headerWrapped = width < 900;
            PageHeader.WrapActions = headerWrapped;
            BossLayout.ColumnDefinitions[0].Width = stacked ? new GridLength(1, GridUnitType.Star) : new GridLength(1.2, GridUnitType.Star);
            BossLayout.ColumnDefinitions[1].Width = stacked ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            Grid.SetRow(ControlColumn, stacked ? 1 : 0);
            Grid.SetColumn(ControlColumn, stacked ? 0 : 1);
            KeyColumn.Visibility = ControlColumn.Visibility = Visibility.Visible;
            Margin = new Thickness(0);
            double sidePad = width < 760 ? 14 : width < 1080 ? 20 : 28;
            double topPad = width < 760 ? 14 : 16;
            double bottomPad = width < 760 ? 24 : width < 1080 ? 28 : 32;
            PageHeader.Margin = new Thickness(sidePad, topPad, sidePad, 16);
            BossWorkspaceContent.Padding = new Thickness(sidePad, 0, sidePad, bottomPad);
            BossLayout.RowDefinitions.Clear();
            if (stacked) BossLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            if (stacked) BossLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        private void RenderKeyCaps(BossKeyChord display)
        {
            double viewportHeight = XamlRoot?.Size.Height ?? 800;
            int keyCount = ChordKeys(display).Count();
            double available = KeyStage.ActualWidth > 0 ? KeyStage.ActualWidth - 36 : 400;
            double capSize = Math.Clamp(Math.Min(viewportHeight * .085, (available - 22 * (keyCount - 1)) / keyCount), 36, 78);
            CapsPanel.Spacing = 5;
            CandidateActions.Visibility = !_recording && _candidate != _controller.Preferences.Saved ? Visibility.Visible : Visibility.Collapsed;
            if (_displayedChord == display && _displayedSavedChord == _controller.Preferences.Saved && _displayedRecording == _recording && Math.Abs(_displayedCapSize - capSize) < .01) return;
            _displayedCapSize = capSize;
            _displayedChord = display;
            _displayedSavedChord = _controller.Preferences.Saved;
            _displayedRecording = _recording;
            CapsPanel.Children.Clear();
            if (_recording)
            {
                var cancel = new Button { Content = "取消录制", Style = (Style)Application.Current.Resources["StudioCompactButtonStyle"] };
                cancel.Click += OnRecord;
                AutomationProperties.SetAutomationId(cancel, "CancelRecording");
                CapsPanel.Children.Add(cancel);
                KeyStageGlow.Opacity = .28;
                KeyHint.Text = "请按新组合键 · Esc 取消";
                var recordBrush = StudioMotion.Brush(this, "StudioErrorBrush");
                RecordDot.Fill = recordBrush;
                StudioMotion.Pulse(RecordDot, true, 1000);
                StudioMotion.Glow(RecordDot, ThemeColor("StudioErrorBrush"), 10);
                return;
            }
            KeyStageGlow.Opacity = .14;
            StudioMotion.Pulse(RecordDot, false, 1000);
            StudioMotion.Glow(RecordDot, Microsoft.UI.Colors.Transparent, 10, false);
            RecordDot.Fill = StudioMotion.Brush(this, "StudioTextTertiaryBrush");
            foreach (string key in ChordKeys(display))
            {
                bool modifier = key is "Ctrl" or "Alt" or "Shift" or "Win";
                var face = new Grid { Width = capSize, Height = capSize };
                face.Children.Add(new TextBlock { Text = modifier ? "MOD" : "KEY", FontSize = 8.5, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(10, 8, 0, 0), Opacity = .65 });
                face.Children.Add(new TextBlock { Text = key, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontSize = Math.Clamp(viewportHeight * .019, 14, 18), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                var transform = new CompositeTransform();
                // 预留 8px 给键帽底座厚度，避免旋转投影或按下位移时底边被容器裁切。
                var cap = new Grid { Width = capSize, Height = capSize + 8, Margin = new Thickness(0), Projection = new PlaneProjection { RotationX = 14 } };
                var side = (Border)((DataTemplate)Resources["BossKeyCapSideTemplate"]).LoadContent();
                side.Width = side.Height = capSize;
                side.VerticalAlignment = VerticalAlignment.Top;
                cap.Children.Add(side);
                var button = new Button { Content = face, Tag = key, Width = capSize, Height = capSize, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Top, RenderTransform = transform, Style = (Style)Resources[modifier ? "BossKeyModifierCapStyle" : "BossKeyPrimaryCapStyle"] };
                AutomationProperties.SetName(button, "录制热键 " + key);
                AutomationProperties.SetAutomationId(button, "HotkeyCapButton_" + key);
                button.PointerPressed += (_, _) => AnimateCap(transform, 6);
                button.PointerReleased += (_, _) => AnimateCap(transform, 0);
                button.PointerCanceled += (_, _) => AnimateCap(transform, 0);
                button.Click += OnRecord;
                cap.Children.Add(button);
                CapsPanel.Children.Add(cap);
                CapsPanel.Children.Add(new TextBlock { Text = "+", FontSize = 18, VerticalAlignment = VerticalAlignment.Center, Foreground = StudioMotion.Brush(this, "StudioTextSecondaryBrush") });
            }
            if (CapsPanel.Children.Count > 0) CapsPanel.Children.RemoveAt(CapsPanel.Children.Count - 1);
            KeyHint.Text = "候选未应用 · 确认后点「应用热键」生效";
            CandidateBadge.Text = "候选：" + _candidate;
        }

        private static IEnumerable<string> ChordKeys(BossKeyChord chord)
        {
            if ((chord.Modifiers & 2) != 0) yield return "Ctrl";
            if ((chord.Modifiers & 1) != 0) yield return "Alt";
            if ((chord.Modifiers & 4) != 0) yield return "Shift";
            if ((chord.Modifiers & 8) != 0) yield return "Win";
            yield return chord.ToString().Split(" + ").Last();
        }

        private void OnKeyStageTapped(object sender, TappedRoutedEventArgs args)
        {
            DependencyObject? element = args.OriginalSource as DependencyObject;
            while (element is not null && element != KeyStage)
            {
                if (element is Button) return;
                element = VisualTreeHelper.GetParent(element);
            }
            if (RecordButton.IsEnabled) OnRecord(sender, new RoutedEventArgs());
        }

        private void OnDiscardCandidate(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) return;
            _candidate = _controller.Preferences.Saved;
            UpdateControls();
            Notice("已放弃更改 · 当前仍为 " + _candidate, InfoBarSeverity.Informational);
        }

        private void RenderDesk(BossKeyBinding[] bindings, bool hidden)
        {
            if (DeskCanvas.ActualWidth <= 0 || DeskCanvas.ActualHeight <= 0) return;
            bool pauseMedia = _controller.Preferences.Options.PauseMedia;
            if (_deskBindings is not null && _deskBindings.SequenceEqual(bindings) && _deskHidden == hidden && _deskPauseMedia == pauseMedia) return;
            bool restoring = _deskHidden && !hidden;
            _deskBindings = bindings.ToArray(); _deskHidden = hidden; _deskPauseMedia = pauseMedia;
            ClearDeskVisuals();
            DeskCanvas.Children.Clear();
            DeskCanvas.Clip = new RectangleGeometry { Rect = new global::Windows.Foundation.Rect(0, 0, DeskCanvas.ActualWidth, DeskCanvas.ActualHeight) };
            AddDeskWindow("● 文件资源管理器（不隐藏）", 0.05, 0.12, 0.34, 0.50, false, false, false);
            double[][] positions = { new[] { .26, .16, .46, .56 }, new[] { .44, .26, .44, .54 }, new[] { .18, .30, .42, .50 }, new[] { .36, .12, .42, .50 } };
            foreach (var item in bindings.Take(4).Select((binding, index) => (binding, index)))
                AddDeskWindow("● " + item.binding.Title, positions[item.index][0], positions[item.index][1], positions[item.index][2], positions[item.index][3], true, hidden, restoring);
            var taskbar = new Border
            {
                Width = DeskCanvas.ActualWidth,
                Height = 20,
                CornerRadius = new CornerRadius(0, 0, 9, 9),
                Background = StudioMotion.Brush(this, "StudioSurfaceControlBrush"),
                BorderBrush = StudioMotion.Brush(this, "StudioBorderBrush"),
                BorderThickness = new Thickness(0, 1, 0, 0)
            };
            Canvas.SetTop(taskbar, Math.Max(0, DeskCanvas.ActualHeight - 20)); DeskCanvas.Children.Add(taskbar);
            if (hidden && pauseMedia && bindings.Length != 0)
            {
                var mute = new Border { Background = StudioMotion.Brush(this, "StudioSurfaceCardBrush"), BorderBrush = StudioMotion.Brush(this, "StudioBorderBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 4, 8, 4), Child = new TextBlock { Text = $"已静音 {bindings.Select(b => b.ProcessId).Distinct().Count()} 个程序", FontSize = 10.5, Foreground = StudioMotion.Brush(this, "StudioTextPrimaryBrush") } };
                mute.Measure(new global::Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                Canvas.SetLeft(mute, Math.Max(0, DeskCanvas.ActualWidth - mute.DesiredSize.Width - 10)); Canvas.SetTop(mute, Math.Max(0, DeskCanvas.ActualHeight - mute.DesiredSize.Height - 26)); DeskCanvas.Children.Add(mute);
            }
        }

        private void OnDeskSizeChanged(object sender, SizeChangedEventArgs args)
        {
            _deskBindings = null;
            if (_controller is not null) UpdateControls();
        }

        private void RenderPresets(BossKeyPreset[] presets, string selectedId)
        {
            if (_displayedPresets.Length == presets.Length && _displayedPresets.Zip(presets).All(pair => pair.First.Id == pair.Second.Id && pair.First.Name == pair.Second.Name && pair.First.TargetWindows.SequenceEqual(pair.Second.TargetWindows)) && _displayedPresetId == selectedId && PresetList.ItemsSource is not null) return;
            _displayedPresets = presets;
            _displayedPresetId = selectedId;
            if (PresetCountHint is not null) PresetCountHint.Text = $"{presets.Length} 个场景";
            PresetList.Visibility = presets.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            PresetList.ItemsSource = presets.Select(p => new
            {
                p.Id, p.Name, IsSelected = p.Id == selectedId,
                AutomationId = StudioAutomationIds.ForStableKey("BossPreset", p.Id)
            }).ToArray();
            PresetList.ItemTemplate = (DataTemplate)Resources["BossKeyPresetTemplate"];
        }

        private async void OnSelectPreset(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) return;
            if (sender is not FrameworkElement { Tag: string id }) return;
            BossKeyPreset? preset = _controller.Preferences.Presets.FirstOrDefault(p => p.Id == id);
            if (preset is null) return;
            _displayedPresets = Array.Empty<BossKeyPreset>();
            await RunAsync(async () => {
                await _controller.SaveSceneConfigurationAsync(preset.TargetWindows, _controller.Preferences.Options,
                    _controller.Preferences.Presets, id);
                Notice("已切换老板键场景", InfoBarSeverity.Success);
            });
        }

        private async void OnSavePreset(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) { Notice("隔离测试期间禁止新增场景。", InfoBarSeverity.Informational); return; }
            string name = PresetNameBox.Text.Trim();
            if (name.Length == 0) { Notice("请先填写场景名称。", InfoBarSeverity.Warning); return; }
            await RunAsync(async () => {
                var presets = _controller.Preferences.Presets.Append(new BossKeyPreset { Name = name, TargetWindows = _controller.Preferences.Bindings }).ToArray();
                string id = presets[^1].Id;
                await _controller.SaveSceneConfigurationAsync(_controller.Preferences.Bindings, _controller.Preferences.Options, presets, id);
                PresetNameBox.Text = "";
                Notice("已保存场景预设。", InfoBarSeverity.Success);
            });
        }

        private async void OnRenamePreset(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) { Notice("隔离测试期间禁止修改场景。", InfoBarSeverity.Informational); return; }
            string id = _controller.Preferences.SelectedPresetId;
            string name = PresetNameBox.Text.Trim();
            if (name.Length == 0) return;
            await RunAsync(async () => {
                BossKeyPreset[] presets = _controller.Preferences.Presets.Select(p => p.Id == id ? p with { Name = name } : p).ToArray();
                await _controller.SaveSceneConfigurationAsync(_controller.Preferences.Bindings, _controller.Preferences.Options, presets, id);
                PresetNameBox.Text = "";
            });
        }

        private async void OnDeletePreset(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) { Notice("隔离测试期间禁止改动场景。", InfoBarSeverity.Informational); return; }
            string id = _controller.Preferences.SelectedPresetId;
            if (string.IsNullOrEmpty(id)) return;
            await RunAsync(async () => {
                BossKeyPreset[] presets = _controller.Preferences.Presets.Where(p => p.Id != id).ToArray();
                string selected = presets.FirstOrDefault()?.Id ?? "";
                BossKeyBinding[] bindings = presets.FirstOrDefault(p => p.Id == selected)?.TargetWindows ?? _controller.Preferences.Bindings;
                await _controller.SaveSceneConfigurationAsync(bindings, _controller.Preferences.Options, presets, selected);
            });
        }

        private void OnPickerSortModeClick(object sender, RoutedEventArgs args)
        {
            if (sender is not ToggleButton { Tag: string mode }) return;
            _pickerSortMode = mode;
            PickerSortSelectedButton.IsChecked = mode == "selected";
            PickerSortProcessButton.IsChecked = mode == "process";
            // 用户显式切换排序方式时，按当前实时勾选集合重排置顶顺序。
            _pickerPinnedIds.Clear();
            foreach (string id in _pickerSelection) _pickerPinnedIds.Add(id);
            RefreshPicker();
        }

        private void RefreshPicker()
        {
            string query = WindowSearchBox.Text.Trim();
            _updatingPicker = true;
            try
            {
                IEnumerable<BossKeyBinding> filtered = _pickerCandidates.Where(b => query.Length == 0 || b.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || b.ProcessName.Contains(query, StringComparison.OrdinalIgnoreCase));
                BossKeyBinding[] visible = _pickerSortMode == "process"
                    ? filtered
                        .OrderBy(b => b.ProcessName, StringComparer.OrdinalIgnoreCase)
                        .ThenByDescending(b => _pickerPinnedIds.Contains(b.Id))
                        .ThenBy(b => b.Title, StringComparer.OrdinalIgnoreCase)
                        .ToArray()
                    : filtered
                        .OrderByDescending(b => _pickerPinnedIds.Contains(b.Id))
                        .ThenBy(b => b.ProcessName, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(b => b.Title, StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                if (_pickerItems.Select(item => item.Binding).SequenceEqual(visible))
                {
                    UpdatePickerCount();
                    return;
                }
                _pickerItems = visible.Select(binding => new WindowPickerItem(binding, _pickerSelection.Contains(binding.Id))).ToArray();
                WindowPickerList.ItemsSource = _pickerItems;
                StudioAutomationIds.Hook(WindowPickerList, "BossCandidate",
                    item => item is WindowPickerItem candidate ? StudioAutomationIds.ForWindow("Window", candidate.Binding) : null,
                    item => item is WindowPickerItem candidate ? candidate.Title : null);
                UpdatePickerCount();
            }
            finally { _updatingPicker = false; }
        }

        private void OnWindowIconChanged(FrameworkElement sender, DataContextChangedEventArgs args)
            => OnWindowIconLoaded(sender, new RoutedEventArgs());

        private async void OnWindowIconLoaded(object sender, RoutedEventArgs args)
        {
            if (sender is not Image image) return;
            image.Source = null;
            FrameworkElement? placeholder = (image.Parent as Grid)?.Children.FirstOrDefault() as FrameworkElement;
            if (placeholder != null) placeholder.Visibility = Visibility.Visible;
            if (image.DataContext is not BossKeyBinding binding) return;
            string path = binding.ProcessPath;
            if (string.IsNullOrWhiteSpace(path)) return;

            ImageSource? icon;
            if (_iconCache.TryGetValue(path, out var cached) && (cached.Icon != null || cached.RetryAt > Environment.TickCount64))
                icon = cached.Icon;
            else if (_iconPending.TryGetValue(path, out var loading)) icon = await loading;
            else
            {
                _iconPending[path] = loading = LoadWindowIconAsync(path);
                try { icon = await loading; }
                finally { _iconPending.Remove(path); }
                if (!_iconCache.ContainsKey(path))
                {
                    if (_iconOrder.Count == IconCapacity) _iconCache.Remove(_iconOrder.Dequeue());
                    _iconOrder.Enqueue(path);
                }
                _iconCache[path] = (icon, Environment.TickCount64 + IconRetryMilliseconds);
            }

            if (icon is null || image.DataContext is not BossKeyBinding current
                || !string.Equals(current.ProcessPath, path, StringComparison.OrdinalIgnoreCase)) return;
            image.Source = icon;
            if (placeholder != null)
                placeholder.Visibility = Visibility.Collapsed;
        }

        private static async Task<ImageSource?> LoadWindowIconAsync(string path)
        {
            try
            {
                StorageFile file = await StorageFile.GetFileFromPathAsync(path);
                using StorageItemThumbnail thumbnail = await file.GetThumbnailAsync(ThumbnailMode.SingleItem, 64, ThumbnailOptions.ResizeThumbnail);
                if (thumbnail is null || thumbnail.Size == 0) return null;
                var bitmap = new BitmapImage();
                await bitmap.SetSourceAsync(thumbnail);
                return bitmap;
            }
            catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.COMException)
            {
                MediaTools.Core.Logging.AppLog.Warn("BossKey", $"读取窗口图标失败：{path}（{error.GetType().Name}）");
                return null;
            }
        }

        private async void OnWindowSearchChanged(object sender, TextChangedEventArgs args)
        {
            if (_updatingPicker || !_pickerDialogOpen) return;
            int version = ++_filterVersion;
            await Task.Delay(90);
            if (_pickerDialogOpen && version == _filterVersion) RefreshPicker();
        }
        private void OnWindowPickerItemClick(object sender, ItemClickEventArgs args)
        {
            if (!_pickerDialogOpen || args.ClickedItem is not WindowPickerItem item) return;
            bool selected = !_pickerSelection.Contains(item.Id);
            if (selected && _pickerSelection.Count >= BossKeyPacket.MaximumBindings)
            {
                item.IsSelected = false;
                UpdatePickerCount();
                return;
            }
            if (selected) _pickerSelection.Add(item.Id);
            else _pickerSelection.Remove(item.Id);
            item.IsSelected = selected;
            UpdatePickerCount();
        }
        private void UpdatePickerCount()
        {
            int offline = _pickerOffline.Count(b => _pickerSelection.Contains(b.Id));
            int conflicts = _pickerOffline.Count(b => b.NeedsReselection && _pickerSelection.Contains(b.Id));
            ClearOfflineButton.Visibility = offline > 0 ? Visibility.Visible : Visibility.Collapsed;
            PickerDoneButton.IsEnabled = _pickerSelection.Count <= BossKeyPacket.MaximumBindings;
            WindowSelectionCount.Text = $"已选 {_pickerSelection.Count}/{BossKeyPacket.MaximumBindings} · 离线 {offline}"
                + (conflicts > 0 ? $"（冲突 {conflicts}，请清除后重选）" : "")
                + (_pickerSelection.Count >= BossKeyPacket.MaximumBindings ? " · 已达上限" : "");
        }
        private void OnClearOffline(object sender, RoutedEventArgs args)
        {
            foreach (var item in _pickerOffline) _pickerSelection.Remove(item.Id);
            foreach (WindowPickerItem item in _pickerItems)
                item.IsSelected = _pickerSelection.Contains(item.Id);
            UpdatePickerCount();
        }
        private void OnClearWindowSelection(object sender, RoutedEventArgs args)
        {
            _pickerSelection.Clear();
            foreach (WindowPickerItem item in _pickerItems) item.IsSelected = false;
            UpdatePickerCount();
        }
        private void OnWindowPickerCompleted(object sender, RoutedEventArgs args)
        {
            if (!_pickerDialogOpen || _pickerSelection.Count > BossKeyPacket.MaximumBindings) return;
            _pickerAccepted = true;
            _pickerDialogOpen = false;
            WindowPickerDialog.Hide();
        }
        private void OnWindowPickerCancelled(object sender, RoutedEventArgs args) => CancelPicker();
        private void CancelPicker()
        {
            if (!_pickerDialogOpen) return;
            _pickerAccepted = false;
            _pickerDialogOpen = false;
            _filterVersion++;
            WindowPickerDialog.Hide();
        }
        private void OnPickerKeyDown(object sender, KeyRoutedEventArgs args)
        {
            if (args.Key != VirtualKey.Escape || !_pickerDialogOpen) return;
            args.Handled = true;
            CancelPicker();
        }

        private void OnPickerOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
        {
            // WinUI 的烟幕与对话框可能在两个独立 Popup 树内，页面收不到它们的冒泡事件。
            foreach (Popup popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot))
            {
                if (_existingPopups.Contains(popup) || popup.Child is not UIElement root || _pickerRoots.Contains(root)) continue;
                root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPickerOverlayPressed), true);
                _pickerRoots.Add(root);
            }
            WindowSearchBox.Focus(FocusState.Programmatic);
        }

        private void OnPickerOverlayPressed(object sender, PointerRoutedEventArgs args)
        {
            if (!_pickerDialogOpen || PickerContent.ActualWidth <= 0) return;
            var point = args.GetCurrentPoint(PickerContent).Position;
            if (point.X >= 0 && point.Y >= 0 && point.X < PickerContent.ActualWidth && point.Y < PickerContent.ActualHeight) return;
            args.Handled = true;
            CancelPicker();
        }
        private void OnRemoveTarget(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) { Notice("隔离测试期间禁止修改老板键绑定。", InfoBarSeverity.Informational); return; }
            if (sender is Button { Tag: string id }) _ = RunAsync(async () => await _controller.RemoveBindingAsync(id));
        }

        private async void OnRecord(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
            {
                _recording = false;
                _candidate = _controller.Preferences.Saved;
                Notice("隔离测试期间禁止录制或修改老板键。", InfoBarSeverity.Informational);
                return;
            }
            if (!RecordButton.IsEnabled) return;
            if (_recording) { await CancelRecordingAsync(); return; }
            await RunAsync(async () => {
                long navigationGeneration = _recordingGuard.Generation;
                if (_controller.Snapshot.Connected)
                {
                    BossKeyPacket? suspended = await _controller.CommandAsync("suspend");
                    if (suspended?.Ok != true || !suspended.Suspended) { ShowCommand(suspended); return; }
                    // 等待暂停期间若已切页，不能留下无人恢复的注册空窗。
                    if (!_recordingGuard.CanComplete(navigationGeneration))
                    { ShowCommand(await _controller.CommandAsync("resume")); return; }
                }
                if (!_recordingGuard.CanComplete(navigationGeneration)) return;
                _recording = true;
                DetailsFlyout.Hide();
                Focus(FocusState.Programmatic);
            });
        }
        private async Task CancelRecordingAsync()
        {
            _recording = false;
            await RunAsync(async () => {
                if (_controller.Snapshot.Connected) ShowCommand(await _controller.CommandAsync("resume"));
                else Notice("录制已取消；小进程未连接，热键未布防。", InfoBarSeverity.Informational);
            });
        }
        private async void OnPreviewKeyDown(object sender, KeyRoutedEventArgs args)
        {
            UpdatePressedCaps();
            if (!_recording || !_visible || _busy) return;
            args.Handled = true;
            if (args.Key == VirtualKey.Escape) { await CancelRecordingAsync(); return; }
            uint modifiers = (Down(VirtualKey.Menu) ? 1u : 0u) | (Down(VirtualKey.Control) ? 2u : 0u)
                | (Down(VirtualKey.Shift) ? 4u : 0u) | (Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows) ? 8u : 0u);
            var chord = new BossKeyChord(modifiers, (uint)args.Key);
            if (!chord.IsValid)
            {
                Notice("该组合不可用：请带修饰键，或使用F功能键；F12保留，Esc取消。", InfoBarSeverity.Warning);
                return;
            }
            _candidate = chord;
            await CancelRecordingAsync();
            Notice("已录到候选 " + chord + "；尚未应用。原注册已请求恢复，请核对上方状态。", InfoBarSeverity.Informational);
        }
        private static bool Down(VirtualKey key) => (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

        private void OnPreviewKeyUp(object sender, KeyRoutedEventArgs args) => UpdatePressedCaps();
        private void UpdatePressedCaps()
        {
            foreach (Grid cap in CapsPanel.Children.OfType<Grid>())
            {
                Button? button = cap.Children.OfType<Button>().FirstOrDefault();
                if (button?.RenderTransform is not CompositeTransform transform || button.Tag is not string key) continue;
                bool pressed = key switch { "Ctrl" => Down(VirtualKey.Control), "Alt" => Down(VirtualKey.Menu), "Shift" => Down(VirtualKey.Shift), "Win" => Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows), _ => Down((VirtualKey)_candidate.Key) };
                AnimateCap(transform, pressed ? 6 : 0);
            }
        }
        private static void AnimateCap(CompositeTransform transform, double offset)
        {
            StudioMotion.DoubleTo(transform, "TranslateY", offset, 80);
        }

        private async void OnApply(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
            {
                Notice("隔离测试期间禁止应用或保存老板键。", InfoBarSeverity.Informational);
                return;
            }
            await RunAsync(async () => {
            BossKeyChord candidate = _candidate;
            bool online = _controller.Snapshot.Connected;
            if (online)
            {
                BossKeyPacket? result = await _controller.CommandAsync("apply", candidate);
                if (result?.Ok != true || !result.Registered || result.Chord != candidate) { ShowCommand(result); return; }
            }
            try
            {
                _controller.Preferences.Save(candidate);
                if (_settings.Snapshot is { LegacyMigration.HotkeyNeedsRebind: true } saved)
                {
                    saved.LegacyMigration.HotkeyNeedsRebind = false;
                    _settings.Save(saved);
                }
                Notice(online ? "热键已注册并保存。" : "热键已保存，但小进程未启动，尚未注册。", InfoBarSeverity.Success);
            }
            catch (Exception error)
            {
                Notice((online ? "本次热键已生效，但未保存；重启可能回到旧键。" : "热键未保存，原设置未改变。")
                    + $" 写入错误：0x{error.HResult:X8}。", InfoBarSeverity.Error);
            }
            });
        }

        private sealed class WindowPickerItem : INotifyPropertyChanged
        {
            private bool _isSelected;

            public WindowPickerItem(BossKeyBinding binding, bool isSelected)
            {
                Binding = binding;
                _isSelected = isSelected;
            }

            public BossKeyBinding Binding { get; }
            public string Id => Binding.Id;
            public string Title => Binding.Title;
            public string ProcessName => Binding.ProcessName;

            public bool IsSelected
            {
                get => _isSelected;
                set
                {
                    if (_isSelected == value) return;
                    _isSelected = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
                }
            }

            public event PropertyChangedEventHandler? PropertyChanged;
        }
    }
}
