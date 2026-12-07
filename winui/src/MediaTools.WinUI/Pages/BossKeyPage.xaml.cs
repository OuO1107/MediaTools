#nullable enable

using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using MediaTools.Windows.BossKey;
using VirtualKey = global::Windows.System.VirtualKey;
using global::Windows.UI.Core;

namespace MediaTools.WinUI.Pages
{
    public sealed partial class BossKeyPage : Page
    {
        private readonly BossKeyController _controller;
        private readonly DispatcherQueueTimer _timer;
        private BossKeyChord _candidate;
        private bool _recording;
        internal bool IsRecordingHotkey => _recording;
        internal void RecordFromShell() { if (RecordButton.IsEnabled) OnRecord(RecordButton, new RoutedEventArgs()); }
        private bool _busy;
        private bool _visible;
        private bool _updatingOptions = true;
        private BossKeyBinding[] _displayedBindings = Array.Empty<BossKeyBinding>();
        private readonly BossKeyRecordingGuard _recordingGuard = new();

        public BossKeyPage()
        {
            InitializeComponent();
            NavigationCacheMode = NavigationCacheMode.Required;
            _controller = MainWindow.ActiveShell?.BossKey ?? throw new InvalidOperationException("主窗口老板键宿主尚未就绪。");
            _candidate = _controller.Preferences.Saved;
            _timer = DispatcherQueue.CreateTimer();
            _timer.Interval = TimeSpan.FromMilliseconds(400);
            _timer.Tick += (_, _) => UpdateControls();
            if (_controller.Preferences.LoadError is string error) Notice(error, InfoBarSeverity.Error);
            UpdateControls();
        }

        protected override void OnNavigatedTo(NavigationEventArgs args)
        {
            base.OnNavigatedTo(args);
            _visible = true; _recordingGuard.Navigate(true); _timer.Start(); UpdateControls();
        }
        protected override void OnNavigatedFrom(NavigationEventArgs args)
        {
            _visible = false; _recordingGuard.Navigate(false); _timer.Stop();
            if (_recording) _ = CancelRecordingAsync();
            base.OnNavigatedFrom(args);
        }

        private void UpdateControls()
        {
            BossKeyViewState state = _controller.Snapshot;
            ConnectionInfo.Title = state.Lifecycle;
            ConnectionInfo.Message = string.Empty;
            StateDetailText.Text = state.Lifecycle == "未启动" ? string.Empty
                : state.Detail + (state.Error != 0 ? $" Windows错误：{state.Error}。" : "");
            ConnectionInfo.Severity = state.Connected && state.Registered ? InfoBarSeverity.Success
                : state.Lifecycle is "提权被拒" or "连接中断" ? InfoBarSeverity.Warning : InfoBarSeverity.Informational;
            SavedKeyText.Text = _controller.Preferences.LoadError is not null
                ? "已保存：读取失败，无法确认；临时默认：" + _controller.Preferences.Saved
                : (_controller.Preferences.HasSaved ? "已保存：" : "默认热键（尚未保存）：") + _controller.Preferences.Saved;
            ActualKeyText.Text = state.Connected && state.Registered
                ? "实际注册：" + state.ActualChord
                : state.Connected && state.Suspended ? "实际注册：已暂停（原键 " + state.ActualChord + "）" : "实际注册：无";
            CandidateKeyText.Text = _recording ? "请按新组合……Esc取消，旧键暂不响应。" : "候选热键：" + _candidate;
            CandidateKeyText.Visibility = _recording || _candidate != _controller.Preferences.Saved
                ? Visibility.Visible : Visibility.Collapsed;
            StartingRing.IsActive = state.Lifecycle == "启动中";
            StartingRing.Visibility = StartingRing.IsActive ? Visibility.Visible : Visibility.Collapsed;
            StartButton.IsEnabled = !_busy && !_recording && state.CanStart && _controller.Preferences.LoadError is null;
            StopButton.IsEnabled = !_busy && !_recording && state.Connected;
            RecordButton.IsEnabled = !_busy && state.Lifecycle != "启动中" && _controller.Preferences.CanSave;
            RecordButton.Content = _recording ? "取消录制" : "录制新热键";
            ApplyButton.IsEnabled = !_busy && !_recording && _candidate.IsValid && _controller.Preferences.CanSave
                && state.Lifecycle != "启动中" && state.Lifecycle != "连接中断";
            RestoreButton.IsEnabled = !_busy && !_recording && state.Connected;
            ToggleButton.IsEnabled = !_busy && !_recording && state.Connected;
            ToggleButton.Content = state.Hidden ? $"恢复本次隐藏（{state.HiddenCount}）" : "隐藏全部绑定窗口";
            StartButton.Style = (Style)Resources[state.Connected ? "BossKeySecondaryButtonStyle" : "BossKeyPrimaryButtonStyle"];
            ToggleButton.Style = (Style)Resources[state.Connected ? "BossKeyPrimaryButtonStyle" : "BossKeySecondaryButtonStyle"];
            StopButton.Style = (Style)Resources["BossKeySecondaryButtonStyle"];
            bool editable = !_busy && !_recording && !state.Hidden && _controller.Preferences.CanSave;
            BindForegroundButton.IsEnabled = ChooseWindowButton.IsEnabled = editable && state.Connected;
            RemoveBindingButton.IsEnabled = editable && BoundWindowsList.SelectedItem is BossKeyBinding;
            RestoreOnExitSwitch.IsEnabled = HideSelfSwitch.IsEnabled = HideTraySwitch.IsEnabled = editable;
            _updatingOptions = true;
            BossKeyOptions options = _controller.Preferences.Options;
            RestoreOnExitSwitch.IsOn = options.RestoreOnExit;
            HideSelfSwitch.IsOn = options.HideSelf;
            HideTraySwitch.IsOn = options.HideTray;
            _updatingOptions = false;
            BossKeyBinding[] bindings = state.Connected ? state.Bindings : _controller.Preferences.Bindings;
            BindingsTitle.Text = $"已绑定窗口（{bindings.Length}）";
            EmptyBindingsText.Visibility = bindings.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            BoundWindowsList.Visibility = bindings.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (!_displayedBindings.SequenceEqual(bindings))
            {
                string? selected = (BoundWindowsList.SelectedItem as BossKeyBinding)?.Id;
                _displayedBindings = bindings;
                BoundWindowsList.ItemsSource = bindings;
                BoundWindowsList.SelectedItem = bindings.FirstOrDefault(b => b.Id == selected);
            }
        }

        private void Notice(string message, InfoBarSeverity severity)
        {
            ActionInfo.Message = message; ActionInfo.Severity = severity; ActionInfo.IsOpen = true;
        }
        private async Task RunAsync(Func<Task> action)
        {
            if (_busy) return;
            _busy = true; UpdateControls();
            try { await action(); }
            catch (Exception error) { Notice($"操作失败（0x{error.HResult:X8}）：{error.Message}", InfoBarSeverity.Error); }
            finally { _busy = false; UpdateControls(); }
        }
        private async void OnStart(object sender, RoutedEventArgs args) => await RunAsync(_controller.StartAsync);
        private async void OnStop(object sender, RoutedEventArgs args) => await RunAsync(async () => {
            BossKeyPacket? result = await _controller.CommandAsync("stop");
            ShowCommand(result);
        });
        private async void OnRestore(object sender, RoutedEventArgs args) => await RunAsync(async () => {
            ShowCommand(await _controller.CommandAsync("restore"));
        });
        private async void OnToggle(object sender, RoutedEventArgs args) => await RunAsync(async () => {
            ShowCommand(await _controller.CommandAsync("toggle"));
        });
        private void OnBoundSelectionChanged(object sender, SelectionChangedEventArgs args)
        {
            if (_controller is not null) UpdateControls();
        }
        private async void OnBindForeground(object sender, RoutedEventArgs args) => await RunAsync(async () => {
            long generation = _recordingGuard.Generation;
            for (int seconds = 3; seconds > 0; seconds--)
            {
                Notice($"请在 {seconds} 秒内切换到要绑定的窗口。", InfoBarSeverity.Informational);
                await Task.Delay(1000);
                if (!_recordingGuard.CanComplete(generation)) return;
            }
            BossKeyPacket? result = await _controller.CommandAsync("foreground");
            if (!_recordingGuard.CanComplete(generation)) return;
            if (result?.Ok != true || result.Candidates.Length != 1) { ShowCommand(result); return; }
            await _controller.AddBindingAsync(result.Candidates[0]);
            Notice("窗口已绑定并保存。", InfoBarSeverity.Success);
        });
        private async void OnChooseWindow(object sender, RoutedEventArgs args) => await RunAsync(async () => {
            long generation = _recordingGuard.Generation;
            BossKeyPacket? result = await _controller.CommandAsync("enumerate");
            if (!_recordingGuard.CanComplete(generation)) return;
            if (result is null) { ShowCommand(result); return; }
            if (result.Candidates.Length == 0)
            {
                Notice("没有可绑定的窗口。请先打开目标程序，再重试。", InfoBarSeverity.Warning);
                return;
            }
            var list = new ListView {
                ItemsSource = result.Candidates, SelectionMode = ListViewSelectionMode.Single,
                ItemTemplate = (DataTemplate)Resources["BossKeyWindowTemplate"],
                HorizontalContentAlignment = HorizontalAlignment.Stretch, MinHeight = 160, MaxHeight = 360
            };
            AutomationProperties.SetName(list, "选择要绑定的程序窗口");
            var dialog = new ContentDialog {
                XamlRoot = XamlRoot, Title = "选择要绑定的窗口", Content = list,
                PrimaryButtonText = "绑定选中", CloseButtonText = "取消", IsPrimaryButtonEnabled = false,
                DefaultButton = ContentDialogButton.Primary
            };
            list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedItem is BossKeyBinding;
            if (await dialog.ShowAsync() == ContentDialogResult.Primary && list.SelectedItem is BossKeyBinding selected
                && _recordingGuard.CanComplete(generation))
            {
                await _controller.AddBindingAsync(selected);
                Notice("窗口已绑定并保存。", InfoBarSeverity.Success);
            }
        });
        private async void OnRemoveBinding(object sender, RoutedEventArgs args)
        {
            if (BoundWindowsList.SelectedItem is not BossKeyBinding selected) return;
            await RunAsync(async () => {
                await _controller.RemoveBindingAsync(selected.Id);
                Notice("已解除绑定并保存。", InfoBarSeverity.Success);
            });
        }
        private async void OnProtectionChanged(object sender, RoutedEventArgs args)
        {
            if (_updatingOptions || _controller is null) return;
            var options = new BossKeyOptions {
                RestoreOnExit = RestoreOnExitSwitch.IsOn, HideSelf = HideSelfSwitch.IsOn, HideTray = HideTraySwitch.IsOn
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

        private async void OnRecord(object sender, RoutedEventArgs args)
        {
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
                RecordButton.Focus(FocusState.Programmatic);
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

        private async void OnApply(object sender, RoutedEventArgs args) => await RunAsync(async () => {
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
                Notice(online ? "热键已注册并保存。" : "热键已保存，但小进程未启动，尚未注册。", InfoBarSeverity.Success);
            }
            catch (Exception error)
            {
                Notice((online ? "本次热键已生效，但未保存；重启可能回到旧键。" : "热键未保存，原设置未改变。")
                    + $" 写入错误：0x{error.HResult:X8}。", InfoBarSeverity.Error);
            }
        });
    }
}
