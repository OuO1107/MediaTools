#nullable enable

using System;
using System.Linq;
using System.Collections.Generic;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI;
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
        private readonly HashSet<string> _pickerSelection = new(StringComparer.Ordinal);
        private BossKeyBinding[] _pickerCandidates = Array.Empty<BossKeyBinding>();
        private BossKeyPreset[] _displayedPresets = Array.Empty<BossKeyPreset>();
        private string _displayedPresetId = "";
        private BossKeyChord? _displayedChord;
        private BossKeyChord? _displayedSavedChord;
        private bool _displayedRecording;
        private BossKeyBinding[]? _deskBindings;
        private bool _deskHidden;
        private bool _deskPauseMedia;
        private bool _updatingPicker;
        private readonly BossKeyRecordingGuard _recordingGuard = new();

        public BossKeyPage()
        {
            InitializeComponent();
            ActualThemeChanged += (_, _) => { _displayedChord = null; _deskBindings = null; UpdateControls(); };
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
            HeaderStatus.Text = state.Hidden ? "● 已隐藏" : state.Connected ? "● 守护中" : "● 未启动";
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
            ToggleButton.Content = state.Hidden ? "全部恢复" : "隐藏全部";
            StartButton.Style = (Style)Resources[state.Connected ? "BossKeySecondaryButtonStyle" : "BossKeyPrimaryButtonStyle"];
            ToggleButton.Style = (Style)Resources[state.Connected ? "BossKeyPrimaryButtonStyle" : "BossKeySecondaryButtonStyle"];
            StopButton.Style = (Style)Resources["BossKeySecondaryButtonStyle"];
            bool editable = !_busy && !_recording && !state.Hidden && _controller.Preferences.CanSave;
            PresetList.IsEnabled = PresetNameBox.IsEnabled = SavePresetButton.IsEnabled = editable;
            RenamePresetButton.IsEnabled = DeletePresetButton.IsEnabled = editable && _controller.Preferences.SelectedPresetId.Length != 0;
            BindForegroundButton.IsEnabled = ChooseWindowButton.IsEnabled = editable && state.Connected;
            RestoreOnExitSwitch.IsEnabled = HideSelfSwitch.IsEnabled = HideTraySwitch.IsEnabled = PauseAudioSwitch.IsEnabled = MatchProcessSwitch.IsEnabled = editable;
            _updatingOptions = true;
            BossKeyOptions options = _controller.Preferences.Options;
            RestoreOnExitSwitch.IsOn = options.RestoreOnExit;
            HideSelfSwitch.IsOn = options.HideSelf;
            HideTraySwitch.IsOn = options.HideTray;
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
                string? selected = (BoundWindowsList.SelectedItem as BossKeyBinding)?.Id;
                _displayedBindings = bindings;
                BoundWindowsList.ItemsSource = bindings;
                BoundWindowsList.SelectedItem = bindings.FirstOrDefault(b => b.Id == selected);
            }
            MatchProcessSwitch.IsEnabled = editable;
            RenderPresets(state.Connected ? state.Presets : _controller.Preferences.Presets,
                state.Connected ? state.SelectedPresetId : _controller.Preferences.SelectedPresetId);
            RenderKeyCaps();
            RenderDesk(bindings, state.Hidden);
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
            var claimed = new HashSet<long>();
            var matched = new Dictionary<long, BossKeyBinding>();
            foreach (BossKeyBinding binding in _controller.Preferences.Bindings)
            {
                BossKeyBinding? candidate = BossKeyTargets.Resolve(binding, result.Candidates.Where(window => !claimed.Contains(window.Handle)), _controller.Preferences.Options.MatchByProcessName);
                if (candidate is not null) { claimed.Add(candidate.Handle); matched[candidate.Handle] = candidate; }
            }
            _pickerCandidates = result.Candidates.Select(window => matched.TryGetValue(window.Handle, out BossKeyBinding? saved) ? saved : window).ToArray();
            _pickerSelection.Clear();
            foreach (BossKeyBinding binding in _controller.Preferences.Bindings) _pickerSelection.Add(binding.Id);
            WindowSearchBox.Text = "";
            RefreshPicker();
            if (await WindowPickerDialog.ShowAsync() == ContentDialogResult.Primary && _recordingGuard.CanComplete(generation))
            {
                var existing = _controller.Preferences.Bindings.ToDictionary(b => b.Id);
                BossKeyBinding[] selected = _pickerCandidates.Where(b => _pickerSelection.Contains(b.Id))
                    .Select(b => existing.TryGetValue(b.Id, out BossKeyBinding? current) ? current : b with { Id = Guid.NewGuid().ToString("N") }).ToArray();
                await _controller.SetBindingsAsync(selected);
                Notice($"目标窗口已更新 / 共绑定 {_pickerSelection.Count} 个窗口", InfoBarSeverity.Success);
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
            BossLayout.ColumnDefinitions[0].Width = stacked ? new GridLength(1, GridUnitType.Star) : new GridLength(1.2, GridUnitType.Star);
            BossLayout.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
            Grid.SetRow(ControlColumn, stacked ? 1 : 0);
            Grid.SetColumn(ControlColumn, stacked ? 0 : 1);
            KeyColumn.Visibility = ControlColumn.Visibility = Visibility.Visible;
            Margin = new Thickness(0);
            Grid pageGrid = (Grid)Content;
            pageGrid.Padding = width < 760 ? new Thickness(14, 18, 14, 0)
                : width < 1080 ? new Thickness(22, 24, 22, 0) : new Thickness(38, 30, 38, 0);
            BossLayout.RowDefinitions.Clear();
            if (stacked) BossLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            if (stacked) BossLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        private void RenderKeyCaps()
        {
            if (_displayedChord == _candidate && _displayedSavedChord == _controller.Preferences.Saved && _displayedRecording == _recording) return;
            _displayedChord = _candidate;
            _displayedSavedChord = _controller.Preferences.Saved;
            _displayedRecording = _recording;
            CapsPanel.Children.Clear();
            if (_recording)
            {
                CapsPanel.Children.Add(new TextBlock { Text = "请按下新组合键…", FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
                KeyStage.Background = (Brush)Application.Current.Resources["StudioAccentSubtleBrush"];
                KeyHint.Text = "正在录制 · 按 Esc 或点空白处取消";
                RecordDot.Fill = (Brush)Application.Current.Resources["StudioErrorBrush"];
                return;
            }
            KeyStage.Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"];
            RecordDot.Fill = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"];
            foreach (string key in ChordKeys(_candidate))
            {
                bool modifier = key is "Ctrl" or "Alt" or "Shift" or "Win";
                var face = new Grid();
                face.Children.Add(new TextBlock { Text = modifier ? "MOD" : "KEY", FontSize = 8.5, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(10, 8, 0, 0), Opacity = .65 });
                face.Children.Add(new TextBlock { Text = key, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                var transform = new CompositeTransform();
                var cap = new Grid { Width = 90, Height = 94, Margin = new Thickness(0, 0, 12, 0), Projection = new PlaneProjection { RotationX = 14 } };
                cap.Children.Add(new Border { Width = 78, Height = 78, CornerRadius = new CornerRadius(13), Margin = new Thickness(0, 8, 0, 0), Background = (Brush)Application.Current.Resources[modifier ? "StudioKeycapSideBrush" : "StudioAccentKeycapSideBrush"], Opacity = modifier ? 1 : .45 });
                var button = new Button { Content = face, Tag = key, Width = 78, Height = 78, Padding = new Thickness(0), RenderTransform = transform, Style = (Style)Resources[modifier ? "BossKeyModifierCapStyle" : "BossKeyPrimaryCapStyle"] };
                AutomationProperties.SetName(button, "录制热键 " + key);
                button.PointerPressed += (_, _) => AnimateCap(transform, 6);
                button.PointerReleased += (_, _) => AnimateCap(transform, 0);
                button.PointerCanceled += (_, _) => AnimateCap(transform, 0);
                button.Click += OnRecord;
                cap.Children.Add(button);
                CapsPanel.Children.Add(cap);
                CapsPanel.Children.Add(new TextBlock { Text = "+", VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"] });
            }
            if (CapsPanel.Children.Count > 0) CapsPanel.Children.RemoveAt(CapsPanel.Children.Count - 1);
            KeyHint.Text = _candidate == _controller.Preferences.Saved
                ? "点击键帽录制新热键 · 现在就按 " + _controller.Preferences.Saved + " 试试"
                : "候选未应用 · 确认后点「应用热键」生效";
            CandidateBadge.Text = "候选：" + _candidate;
            CandidateActions.Visibility = _candidate == _controller.Preferences.Saved ? Visibility.Collapsed : Visibility.Visible;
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
            if (!_recording) OnRecord(sender, new RoutedEventArgs());
        }

        private void OnDiscardCandidate(object sender, RoutedEventArgs args)
        {
            _candidate = _controller.Preferences.Saved;
            UpdateControls();
            Notice("已放弃更改 · 当前仍为 " + _candidate, InfoBarSeverity.Informational);
        }

        private void RenderDesk(BossKeyBinding[] bindings, bool hidden)
        {
            bool pauseMedia = _controller.Preferences.Options.PauseMedia;
            if (_deskBindings is not null && _deskBindings.SequenceEqual(bindings) && _deskHidden == hidden && _deskPauseMedia == pauseMedia) return;
            bool restoring = _deskHidden && !hidden;
            _deskBindings = bindings.ToArray(); _deskHidden = hidden; _deskPauseMedia = pauseMedia;
            DeskCanvas.Children.Clear();
            AddDeskWindow("● 文件资源管理器（不隐藏）", 0.05, 0.12, 0.34, 0.50, false, false, false);
            double[][] positions = { new[] { .26, .16, .46, .56 }, new[] { .44, .26, .44, .54 }, new[] { .18, .30, .42, .50 }, new[] { .36, .12, .42, .50 } };
            foreach (var item in bindings.Take(4).Select((binding, index) => (binding, index)))
                AddDeskWindow("● " + item.binding.Title, positions[item.index][0], positions[item.index][1], positions[item.index][2], positions[item.index][3], true, hidden, restoring);
            var taskbar = new Border { Width = DeskCanvas.ActualWidth, Height = 20, Background = (Brush)Application.Current.Resources["StudioOverlayBrush"] };
            Canvas.SetTop(taskbar, Math.Max(0, DeskCanvas.ActualHeight - 20)); DeskCanvas.Children.Add(taskbar);
            if (hidden && pauseMedia && bindings.Length != 0)
            {
                var mute = new Border { Background = (Brush)Application.Current.Resources["StudioOverlayBrush"], CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 4, 8, 4), Child = new TextBlock { Text = $"已静音 {bindings.Select(b => b.ProcessId).Distinct().Count()} 个程序", FontSize = 10 } };
                mute.Measure(new global::Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                Canvas.SetLeft(mute, Math.Max(0, DeskCanvas.ActualWidth - mute.DesiredSize.Width - 10)); Canvas.SetTop(mute, Math.Max(0, DeskCanvas.ActualHeight - mute.DesiredSize.Height - 26)); DeskCanvas.Children.Add(mute);
            }
        }

        private void OnDeskSizeChanged(object sender, SizeChangedEventArgs args)
        {
            _deskBindings = null;
            if (_controller is not null) UpdateControls();
        }

        private void AddDeskWindow(string title, double left, double top, double width, double height, bool target, bool hidden, bool restoring)
        {
            var transform = new CompositeTransform();
            var content = new StackPanel();
            content.Children.Add(new TextBlock { Text = title, FontSize = 8, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(6, 2, 6, 2) });
            if (target) content.Children.Add(new Border { Height = 42, Margin = new Thickness(6), CornerRadius = new CornerRadius(4), Background = (Brush)Application.Current.Resources["StudioAccentSubtleBrush"] });
            var window = new Border { Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"], BorderBrush = (Brush)Application.Current.Resources[target ? "StudioAccentBorderBrush" : "CardStrokeColorDefaultBrush"], BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Opacity = restoring ? 0 : 1, RenderTransform = transform, RenderTransformOrigin = new global::Windows.Foundation.Point(.5, .5), Child = content };
            if (restoring) { transform.ScaleX = transform.ScaleY = .84; transform.TranslateY = 28; }
            Canvas.SetLeft(window, DeskCanvas.ActualWidth * left);
            Canvas.SetTop(window, DeskCanvas.ActualHeight * top);
            window.Width = DeskCanvas.ActualWidth * width;
            window.Height = DeskCanvas.ActualHeight * height;
            DeskCanvas.Children.Add(window);
            if (hidden || restoring)
            {
                var storyboard = new Storyboard();
                var opacity = new DoubleAnimation { To = hidden ? 0 : 1, Duration = TimeSpan.FromMilliseconds(400) };
                var scaleX = new DoubleAnimation { To = hidden ? .84 : 1, Duration = TimeSpan.FromMilliseconds(400) };
                var scaleY = new DoubleAnimation { To = hidden ? .84 : 1, Duration = TimeSpan.FromMilliseconds(400) };
                var offset = new DoubleAnimation { To = hidden ? 28 : 0, Duration = TimeSpan.FromMilliseconds(400) };
                Storyboard.SetTarget(opacity, window); Storyboard.SetTargetProperty(opacity, "Opacity");
                Storyboard.SetTarget(scaleX, transform); Storyboard.SetTargetProperty(scaleX, "ScaleX");
                Storyboard.SetTarget(scaleY, transform); Storyboard.SetTargetProperty(scaleY, "ScaleY");
                Storyboard.SetTarget(offset, transform); Storyboard.SetTargetProperty(offset, "TranslateY");
                storyboard.Children.Add(opacity); storyboard.Children.Add(scaleX); storyboard.Children.Add(scaleY); storyboard.Children.Add(offset);
                storyboard.Begin();
            }
        }

        private void RenderPresets(BossKeyPreset[] presets, string selectedId)
        {
            if (_displayedPresets.Length == presets.Length && _displayedPresets.Zip(presets).All(pair => pair.First.Id == pair.Second.Id && pair.First.Name == pair.Second.Name && pair.First.TargetWindows.SequenceEqual(pair.Second.TargetWindows)) && _displayedPresetId == selectedId && PresetList.ItemsSource is not null) return;
            _displayedPresets = presets;
            _displayedPresetId = selectedId;
            PresetList.ItemsSource = presets.Select(p => new { p.Id, p.Name, IsSelected = p.Id == selectedId }).ToArray();
            PresetList.ItemTemplate = (DataTemplate)Resources["BossKeyPresetTemplate"];
        }

        private async void OnSelectPreset(object sender, RoutedEventArgs args)
        {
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
            string id = _controller.Preferences.SelectedPresetId;
            if (string.IsNullOrEmpty(id)) return;
            await RunAsync(async () => {
                BossKeyPreset[] presets = _controller.Preferences.Presets.Where(p => p.Id != id).ToArray();
                string selected = presets.FirstOrDefault()?.Id ?? "";
                BossKeyBinding[] bindings = presets.FirstOrDefault(p => p.Id == selected)?.TargetWindows ?? _controller.Preferences.Bindings;
                await _controller.SaveSceneConfigurationAsync(bindings, _controller.Preferences.Options, presets, selected);
            });
        }

        private void RefreshPicker()
        {
            string query = WindowSearchBox.Text.Trim();
            _updatingPicker = true;
            WindowPickerList.ItemsSource = _pickerCandidates.Where(b => query.Length == 0 || b.Title.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
            foreach (BossKeyBinding binding in (BossKeyBinding[])WindowPickerList.ItemsSource)
                if (_pickerSelection.Contains(binding.Id)) WindowPickerList.SelectedItems.Add(binding);
            WindowSelectionCount.Text = $"已选 {_pickerSelection.Count} 个窗口";
            _updatingPicker = false;
        }

        private void OnWindowSearchChanged(object sender, TextChangedEventArgs args) { if (!_updatingPicker) RefreshPicker(); }
        private void OnWindowPickerSelectionChanged(object sender, SelectionChangedEventArgs args)
        {
            if (_updatingPicker) return;
            foreach (BossKeyBinding binding in args.RemovedItems) _pickerSelection.Remove(binding.Id);
            foreach (BossKeyBinding binding in args.AddedItems) _pickerSelection.Add(binding.Id);
            WindowSelectionCount.Text = $"已选 {_pickerSelection.Count} 个窗口";
        }
        private void OnClearWindowSelection(object sender, RoutedEventArgs args) { _pickerSelection.Clear(); RefreshPicker(); }
        private void OnWindowPickerCompleted(ContentDialog sender, ContentDialogButtonClickEventArgs args) { }
        private void OnRemoveTarget(object sender, RoutedEventArgs args)
        {
            if (sender is Button { Tag: string id }) _ = RunAsync(async () => await _controller.RemoveBindingAsync(id));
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
            var storyboard = new Storyboard();
            var animation = new DoubleAnimation { To = offset, Duration = TimeSpan.FromMilliseconds(80) };
            Storyboard.SetTarget(animation, transform); Storyboard.SetTargetProperty(animation, "TranslateY");
            storyboard.Children.Add(animation); storyboard.Begin();
        }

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
