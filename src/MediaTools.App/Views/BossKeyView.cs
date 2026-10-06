using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using MediaTools.Core.Logging;
using MediaTools.Core.Theme;
using MediaTools.Modules.BossKey;

namespace MediaTools.App.Views
{
    /// <summary>老板键。快捷键可实时录制；隐藏前会暂停媒体播放。</summary>
    public class BossKeyView : UserControl
    {
        private readonly AppContext _context;
        private readonly WrapPanel _keys;
        private readonly Button _recordButton;
        private readonly TextBlock _recordHint;
        private readonly ListView _bound;
        private readonly Button _hideButton;
        private readonly Button _restoreButton;
        private readonly CheckBox _restoreOnExit;
        private readonly CheckBox _hideSelf;
        private readonly CheckBox _hideTray;
        private bool _recording;

        public BossKeyView(AppContext context)
        {
            _context = context;
            BossKeyService service = context.BossKey;

            ScrollViewer scroll = new ScrollViewer();
            scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            scroll.Padding = new Thickness(0, 0, 24, 32);
            StackPanel root = new StackPanel();

            DockPanel header = new DockPanel();
            header.Margin = new Thickness(0, 16, 0, 20);
            StackPanel titles = new StackPanel();
            titles.Children.Add(Fluent.Title("老板键"));
            titles.Children.Add(Fluent.Caption("一键隐藏已绑定窗口，再按一次恢复原状"));
            header.Children.Add(titles);
            StackPanel actions = new StackPanel();
            actions.Orientation = Orientation.Horizontal;
            DockPanel.SetDock(actions, Dock.Right);
            _hideButton = Fluent.Button("隐藏绑定窗口", false, false, false);
            _hideButton.Click += delegate { service.HandleHotkey(); };
            _restoreButton = Fluent.Button("恢复本次隐藏", true, false, false);
            _restoreButton.Click += delegate { service.HandleHotkey(); };
            actions.Children.Add(_hideButton);
            actions.Children.Add(_restoreButton);
            header.Children.Add(actions);
            root.Children.Add(header);

            if (!service.IsElevated)
            {
                root.Children.Add(Fluent.InfoBar("info",
                    "当前以标准权限运行，无法隐藏管理员级窗口，也无法隐藏其他程序的托盘图标。", null));
            }

            // 快捷键
            StackPanel hotkeyBody = new StackPanel();
            hotkeyBody.Orientation = Orientation.Horizontal;
            _keys = new WrapPanel();
            _keys.VerticalAlignment = VerticalAlignment.Center;
            hotkeyBody.Children.Add(_keys);
            _recordButton = Fluent.Button("录制快捷键", false, false, false);
            _recordButton.Margin = new Thickness(16, 0, 0, 0);
            _recordButton.Click += OnRecord;
            hotkeyBody.Children.Add(_recordButton);
            _recordHint = Fluent.Caption("点击后按下新组合键，Esc 取消");
            _recordHint.Margin = new Thickness(16, 0, 0, 0);
            _recordHint.VerticalAlignment = VerticalAlignment.Center;
            hotkeyBody.Children.Add(_recordHint);
            StackPanel hotkeyWrap = new StackPanel();
            hotkeyWrap.Children.Add(hotkeyBody);
            hotkeyWrap.Children.Add(Fluent.Spacer(10));
            hotkeyWrap.Children.Add(Fluent.Caption("快捷键全局生效，即使本窗口最小化到托盘也能响应。"));
            root.Children.Add(Fluent.Card("全局快捷键", "隐藏前会自动暂停媒体播放", hotkeyWrap));

            // 绑定列表：套轨 A 的 TableList（无表头，hover 只换背景）
            _bound = new ListView();
            Fluent.Style(_bound, Fluent.StyleTableList);
            _bound.Height = 160;
            _bound.DisplayMemberPath = "Title";
            StackPanel bindBody = new StackPanel();
            bindBody.Children.Add(_bound);
            bindBody.Children.Add(Fluent.Spacer(12));
            StackPanel bindActions = new StackPanel();
            bindActions.Orientation = Orientation.Horizontal;
            Button bindForeground = Fluent.Button("绑定当前前台窗口", false, false, false);
            bindForeground.Click += delegate
            {
                if (service.BindForegroundWindow()) RefreshBound();
            };
            Button bindList = Fluent.Button("从窗口列表选择", false, false, false);
            bindList.Click += OnPickWindow;
            Button remove = Fluent.Button("移除选中", false, true, false);
            remove.Click += delegate
            {
                WindowRecord record = _bound.SelectedItem as WindowRecord;
                if (record != null) service.RemoveBound(record);
                RefreshBound();
            };
            bindActions.Children.Add(bindForeground);
            bindActions.Children.Add(bindList);
            bindActions.Children.Add(remove);
            bindBody.Children.Add(bindActions);
            root.Children.Add(Fluent.Card("已绑定窗口", "按进程路径与启动时间识别，重启后自动重新定位", bindBody));

            // 退出保护（Bug 2 的修复点）
            //
            // 改造前这三个 CheckBox 建完就丢进容器：没有 Click 事件、
            // restoreOnExit 硬写 IsChecked = true 不读设置、三个都不写任何字段 ——
            // 纯装饰，勾了没反应。现在每个都有初值绑定 + Click 写盘 + 重启保持。
            //
            // hideTray 默认关（DESIGN-SPEC §3.3）：它依赖 Explorer 内部结构，
            // Win11 24H2 起可能失效，杀软也常误报，所以把风险写进副说明而不是默认开。
            StackPanel guard = new StackPanel();
            _restoreOnExit = new CheckBox();
            _restoreOnExit.IsChecked = _context.Settings.BossKeyGuard.RestoreOnExit;
            _restoreOnExit.Click += delegate
            {
                _context.Settings.BossKeyGuard.RestoreOnExit = _restoreOnExit.IsChecked == true;
                if (_context.Save != null) _context.Save();
            };
            guard.Children.Add(Fluent.Row("退出时自动恢复所有隐藏窗口",
                "关窗口、托盘退出、系统注销、进程被杀都会先恢复", _restoreOnExit));

            _hideSelf = new CheckBox();
            _hideSelf.IsChecked = _context.Settings.BossKeyGuard.HideSelf;
            _hideSelf.Click += delegate
            {
                _context.Settings.BossKeyGuard.HideSelf = _hideSelf.IsChecked == true;
                if (_context.Save != null) _context.Save();
            };
            guard.Children.Add(Fluent.Row("隐藏时同时隐藏本程序窗口",
                "连托盘图标一起隐藏，恢复时一起回来", _hideSelf));

            _hideTray = new CheckBox();
            _hideTray.IsChecked = _context.Settings.BossKeyGuard.HideTray;
            _hideTray.Click += delegate
            {
                _context.Settings.BossKeyGuard.HideTray = _hideTray.IsChecked == true;
                if (_context.Save != null) _context.Save();
            };
            guard.Children.Add(Fluent.Row("隐藏其他程序的托盘图标",
                "默认关闭：依赖 Explorer 内部结构，Win11 24H2 起可能失效，杀软也可能误报", _hideTray));
            root.Children.Add(Fluent.Card("退出保护", string.Empty, guard));

            scroll.Content = root;
            Content = scroll;

            service.Changed += delegate { Dispatcher.BeginInvoke(new Action(RefreshState)); };
            RenderKeys();
            RefreshBound();
            RefreshState();
        }

        private void OnRecord(object sender, RoutedEventArgs e)
        {
            _recording = !_recording;
            _recordButton.Content = _recording ? "停止录制" : "录制快捷键";
            _recordHint.Text = _recording ? "按下新组合键，Esc 取消" : "点击后按下新组合键，Esc 取消";
            if (_recording)
            {
                MainWindow.Instance.PreviewKeyDown += OnCaptureKey;
                MainWindow.Instance.Focus();
            }
            else
            {
                MainWindow.Instance.PreviewKeyDown -= OnCaptureKey;
            }
        }

        private void OnCaptureKey(object sender, KeyEventArgs e)
        {
            e.Handled = true;
            if (e.Key == Key.Escape)
            {
                if (_recording) OnRecord(null, null);
                return;
            }
            if (e.Key == Key.System || e.Key == Key.LeftCtrl || e.Key == Key.RightCtrl ||
                e.Key == Key.LeftAlt || e.Key == Key.RightAlt || e.Key == Key.LeftShift ||
                e.Key == Key.RightShift || e.Key == Key.LWin || e.Key == Key.RWin)
            {
                return;
            }

            ModifierKeys modifiers = Keyboard.Modifiers;
            if (modifiers == ModifierKeys.None && !IsFunctionKey(e.Key)) return;

            uint win32Modifiers = 0;
            if ((modifiers & ModifierKeys.Control) != 0) win32Modifiers |= 0x0002;
            if ((modifiers & ModifierKeys.Alt) != 0) win32Modifiers |= 0x0001;
            if ((modifiers & ModifierKeys.Shift) != 0) win32Modifiers |= 0x0004;
            if ((modifiers & ModifierKeys.Windows) != 0) win32Modifiers |= 0x0008;

            uint vk = (uint)KeyInterop.VirtualKeyFromKey(e.Key);
            string display = BuildDisplay(modifiers, e.Key);

            if (_recording) OnRecord(null, null);
            _context.BossKey.SetHotkey(win32Modifiers, vk, display, MainWindow.Instance.WindowHandle);
            _context.Save();
            RenderKeys();
            AppLog.Info("BossKey", "快捷键已更新：" + display);
        }

        private static bool IsFunctionKey(Key key)
        {
            return key >= Key.F1 && key <= Key.F24;
        }

        private static string BuildDisplay(ModifierKeys modifiers, Key key)
        {
            string text = string.Empty;
            if ((modifiers & ModifierKeys.Control) != 0) text += "Ctrl + ";
            if ((modifiers & ModifierKeys.Alt) != 0) text += "Alt + ";
            if ((modifiers & ModifierKeys.Shift) != 0) text += "Shift + ";
            if ((modifiers & ModifierKeys.Windows) != 0) text += "Win + ";
            return text + KeyName(key);
        }

        private static string KeyName(Key key)
        {
            if (IsFunctionKey(key)) return key.ToString();
            string name = key.ToString();
            if (name.StartsWith("D") && name.Length == 2 && char.IsDigit(name[1])) return name.Substring(1);
            if (name.StartsWith("NumPad") && name.Length > 6) return "Num " + name.Substring(6);
            return name;
        }

        private void RenderKeys()
        {
            _keys.Children.Clear();
            string display = _context.BossKey.State.Hotkey.Display;
            if (string.IsNullOrEmpty(display)) display = "Ctrl + Alt + H";
            string[] parts = display.Split(new string[] { " + " }, StringSplitOptions.None);
            for (int i = 0; i < parts.Length; i++)
            {
                if (i > 0)
                {
                    // 分隔符用轨 A 的 HotkeyKeyJoin 的排版规格（次级色、正文字号）
                    TextBlock plus = Fluent.Text("+", 14, true, false);
                    plus.Margin = new Thickness(4, 0, 4, 0);
                    plus.VerticalAlignment = VerticalAlignment.Center;
                    _keys.Children.Add(plus);
                }
                // 键帽套轨 A 的 HotkeyKeyShell（34px 方块 / 圆角 4 / 2px 下边框）
                _keys.Children.Add(Fluent.KeyCap(parts[i]));
            }
        }

        private void OnPickWindow(object sender, RoutedEventArgs e)
        {
            System.Collections.Generic.List<WindowSnapshot> windows = _context.BossKey.GetTopLevelWindows();
            // 选窗弹层本身也要跟主题：改造前这个 Window 全是 WPF 默认外观，
            // 在深色主题里会弹出一个亮白框。ListBox 套轨 A 的 ListOptions。
            Window picker = new Window();
            picker.Title = "选择要绑定的窗口";
            picker.Width = 640;
            picker.Height = 420;
            picker.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            picker.Owner = MainWindow.Instance;
            picker.SetResourceReference(BackgroundProperty, "Brush.Bg.App");
            picker.FontFamily = new System.Windows.Media.FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI");
            picker.FontSize = 14;

            ListBox list = new ListBox();
            Fluent.Style(list, Fluent.StyleListBox);
            list.Margin = new Thickness(16);
            foreach (WindowSnapshot snapshot in windows)
            {
                list.Items.Add(snapshot);
            }
            list.DisplayMemberPath = "Title";

            Button ok = Fluent.Button("绑定", true, false, false);
            ok.Margin = new Thickness(16, 0, 16, 16);
            ok.HorizontalAlignment = HorizontalAlignment.Right;
            ok.Click += delegate
            {
                WindowSnapshot selected = list.SelectedItem as WindowSnapshot;
                if (selected != null) _context.BossKey.BindSnapshot(selected);
                picker.Close();
                RefreshBound();
            };

            StackPanel panel = new StackPanel();
            panel.Children.Add(list);
            panel.Children.Add(ok);
            picker.Content = panel;
            picker.ShowDialog();
        }

        private void RefreshBound()
        {
            _bound.ItemsSource = null;
            _bound.ItemsSource = _context.BossKey.State.BoundWindows;
        }

        private void RefreshState()
        {
            int hidden = _context.BossKey.HiddenCount;
            _restoreButton.Content = hidden > 0 ? "恢复本次隐藏（" + hidden + "）" : "恢复本次隐藏";
            _restoreButton.IsEnabled = hidden > 0;
            _hideButton.IsEnabled = hidden == 0;
        }
    }
}
