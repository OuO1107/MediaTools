using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
            // 页面左右留白读轨 A 的 Padding.Page 令牌：改造前这里写死 Thickness(0, 0, 24, 32)，
            // 而 Tokens.xaml 里的 Padding.Page 是另一个值 —— 同一件事两处定义，
            // 「令牌是唯一来源」只对 XAML 成立。现在两边读同一份值（取不到才回落）。
            scroll.Padding = Fluent.TokenThickness("Padding.Page", new Thickness(0, 0, 24, 32));
            StackPanel root = new StackPanel();

            DockPanel header = new DockPanel();
            // LastChildFill=false 才能让 Dock.Right 生效，否则最后一个子元素
            // （actions）会填满整行，按钮贴不到窗口右边。详见 SorterView 同处注释。
            header.LastChildFill = false;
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
                // UI-04（Win11 Fluent 审计 🔴 项）：规范 §3.3 要求「不静默降级」——
                // 提示条右侧必须带「以管理员重启」操作，而不是只告诉用户「你权限不够」。
                // 改造前第三个参数传 null，用户除了读一段文字之外无事可做。
                StackPanel elevateActions = new StackPanel();
                elevateActions.Orientation = Orientation.Horizontal;

                Button restartElevated = Fluent.Button("以管理员重启", false, false, false);
                restartElevated.MinWidth = 96;
                restartElevated.MinHeight = 28;
                System.Windows.Automation.AutomationProperties.SetName(
                    restartElevated, "以管理员权限重启本程序");
                restartElevated.Click += OnRestartElevatedClick;
                elevateActions.Children.Add(restartElevated);

                root.Children.Add(Fluent.InfoBar("warn",
                    "当前以标准权限运行，无法隐藏管理员级窗口，也无法隐藏其他程序的托盘图标。",
                    elevateActions));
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
            // 不用 DisplayMemberPath：它生成隐式 Binding，路径解析失败时
            // 静默变成空 TextBlock（这个坑本类已经踩过一次，见 WindowRecord 注释）。
            // 显式 ItemTemplate 把路径写死，解析不了当场就能看出来。
            _bound.ItemTemplate = BuildBoundRowTemplate();
            StackPanel bindBody = new StackPanel();
            bindBody.Children.Add(_bound);
            bindBody.Children.Add(Fluent.Spacer(12));
            StackPanel bindActions = new StackPanel();
            bindActions.Orientation = Orientation.Horizontal;
            Button bindForeground = Fluent.Button("绑定当前前台窗口", false, false, false);
            bindForeground.Click += delegate
            {
                if (service.BindForegroundWindow())
                {
                    SaveBossKeyState();
                    RefreshBound();
                }
            };
            Button bindList = Fluent.Button("从窗口列表选择", false, false, false);
            bindList.Click += OnPickWindow;
            Button remove = Fluent.Button("移除选中", false, true, false);
            remove.Click += delegate
            {
                WindowRecord record = _bound.SelectedItem as WindowRecord;
                if (record != null)
                {
                    service.RemoveBound(record);
                    SaveBossKeyState();
                }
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

            // 页面常驻模型下切页只改 Visibility，不会触发 Unloaded，
            // 所以必须用 IsVisibleChanged 来兜住「录制中切页」这条路径（缺陷 B08）。
            // 不这么兜的话：录制态会把 OnCaptureKey 挂在 MainWindow.PreviewKeyDown 上，
            // 而它第一行就是 e.Handled = true —— 切页后没人解除订阅，
            // 主窗口层从此吞掉所有按键（Enter / Tab / 空格），用户会以为键盘坏了。
            //
            // 只处理「变为不可见」这一个方向：变回可见不需要做任何事，
            // 而且不能在变可见时误调 StopRecording（那会把正常的录制态清掉）。
            IsVisibleChanged += delegate(object s, DependencyPropertyChangedEventArgs e2)
            {
                if (e2.NewValue is bool && !(bool)e2.NewValue) StopRecording();
            };

            RenderKeys();
            RefreshBound();
            RefreshState();
        }

        /// <summary>
        /// UI-04：以管理员身份重启本程序。
        ///
        /// 为什么要重启而不是「就地提权」：进程的完整性级别在创建时就定了，
        /// 运行中无法提升（Windows 没有这个 API）。所以正确做法就是带
        /// <c>runas</c> verb 拉一个新的自己，再退出当前实例。
        ///
        /// 三个不能省的步骤：① 先保存设置（否则这次改的主题/选项会丢）；
        /// ② 先释放隐藏窗口（否则新实例起来后，原先被隐藏的窗口仍然是隐藏的）；
        /// ③ 再启动新进程并退出。
        /// </summary>
        private void OnRestartElevatedClick(object sender, RoutedEventArgs e)
        {
            try
            {
                // 1) 把当前改动落盘：重启是用户主动触发的，「顺带丢设置」最招骂
                if (_context.Save != null) _context.Save();

                // 2) 释放所有被隐藏的窗口。若跳过这一步，隐藏的窗口会一直藏着，
                //    而用户看到的是「重启后窗口全没了」。
                if (_context.BossKey != null) _context.BossKey.ReleaseAll("elevating restart");

                // 3) 用 runas verb 拉起新的自己。UseShellExecute 必须为 true
                //    （runas 走的是 ShellExecute 通道，UseShellExecute=false 会抛
                //    Win32Exception：拒绝访问）。
                string exe = System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;
                System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo(exe);
                psi.UseShellExecute = true;
                psi.Verb = "runas";
                System.Diagnostics.Process.Start(psi);

                // 4) 只有新进程成功拉起后才退出自己 —— 否则用户会发现程序直接没了
                //    （UAC 被取消是常见情况）。
                System.Windows.Application.Current.Shutdown();
            }
            catch (Exception ex)
            {
                // 最常见的一种：用户在 UAC 弹窗上点了「否」。这不是错误，
                // 给它一条日志就够了，不要弹第二个对话框叠加在 UAC 之上。
                AppLog.Warn("BossKey", "以管理员重启未完成（多半是 UAC 被取消）。", ex);
            }
        }

        /// <summary>
        /// 结束录制并解除键盘捕获。点按钮、按 Esc、切页/隐藏 三条路径共用。
        ///
        /// 为什么必须收敛成一处：录制态会在 MainWindow 层挂一个
        /// PreviewKeyDown 处理器，而它的第一行是 e.Handled = true —— 只要忘了解除，
        /// 之后所有按键（Enter / Tab / 空格）都会被主窗口吞掉，用户会以为键盘坏了。
        /// 以前只有「再次点按钮」会解除，切页这条路没人管，于是就有了 B08。
        /// </summary>
        private void StopRecording()
        {
            if (!_recording) return;
            _recording = false;
            _recordButton.Content = "录制快捷键";
            _recordHint.Text = "点击后按下新组合键，Esc 取消";
            MainWindow.Instance.PreviewKeyDown -= OnCaptureKey;
        }

        private void OnRecord(object sender, RoutedEventArgs e)
        {
            if (_recording)
            {
                StopRecording();
                return;
            }

            _recording = true;
            _recordButton.Content = "停止录制";
            _recordHint.Text = "按下新组合键，Esc 取消";
            MainWindow.Instance.PreviewKeyDown += OnCaptureKey;
            MainWindow.Instance.Focus();
        }

        private void OnCaptureKey(object sender, KeyEventArgs e)
        {
            e.Handled = true;
            if (e.Key == Key.Escape)
            {
                StopRecording();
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

            if (_recording) StopRecording();
            _context.BossKey.SetHotkey(win32Modifiers, vk, display, MainWindow.Instance.WindowHandle);
            SaveBossKeyState();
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

            Window picker = new Window();
            picker.Title = "选择要绑定的窗口";
            picker.Width = 720;
            picker.Height = 520;
            picker.MinWidth = 520;
            picker.MinHeight = 360;
            picker.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            picker.Owner = MainWindow.Instance;
            picker.SetResourceReference(BackgroundProperty, "Brush.Bg.App");
            picker.FontFamily = new System.Windows.Media.FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI");
            picker.FontSize = 14;

            ListBox list = new ListBox();
            Fluent.Style(list, Fluent.StyleListBox);
            foreach (WindowSnapshot snapshot in windows)
            {
                // 直接塞构造好的 UIElement，而不是塞对象 + ItemTemplate。
                // 原因见 BuildPickerRow 的注释（历史上这里踩过坑）。
                list.Items.Add(BuildPickerRow(snapshot));
            }
            list.SelectedIndex = windows.Count > 0 ? 0 : -1;   // 默认选第一项，回车即可确认

            // 没有任何窗口时给出明确提示，而不是留一个空列表让人对着空白发呆。
            TextBlock emptyHint = Fluent.Caption("没有枚举到可绑定的窗口。请确认目标窗口已打开，且未最小化到任务栏。");
            emptyHint.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text.Tertiary");
            emptyHint.HorizontalAlignment = HorizontalAlignment.Center;
            emptyHint.Visibility = windows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            TextBlock hint = Fluent.Caption("双击一行或按回车即可绑定");
            hint.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text.Tertiary");
            hint.Margin = new Thickness(16, 10, 16, 0);
            hint.Visibility = windows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

            // 确认动作抽成方法：按钮点击、双击、回车三条路径共用一套逻辑。
            Action commit = delegate
            {
                Grid row = list.SelectedItem as Grid;
                if (row == null || !(row.Tag is WindowSnapshot)) return;
                WindowSnapshot target = (WindowSnapshot)row.Tag;
                _context.BossKey.BindSnapshot(target);
                SaveBossKeyState();
                AppLog.Info("BossKey", "已绑定窗口：" + target.Title
                    + "（pid=" + target.ProcessId + " " + target.ProcessName + "）");
                picker.Close();
                RefreshBound();
            };

            Button ok = Fluent.Button("绑定选中窗口", true, false, false);
            ok.IsEnabled = windows.Count > 0;
            ok.Click += delegate { commit(); };

            Button cancel = Fluent.Button("取消", false, false, true);
            cancel.Margin = new Thickness(0, 0, 8, 0);
            cancel.Click += delegate { picker.Close(); };

            // 双击确认：ListBox 的 MouseDoubleClick 冒泡到行容器上，
            // 这里统一处理而不是给每行挂事件（行是构造出来的 UIElement，不是控件）。
            list.MouseDoubleClick += delegate
            {
                if (list.SelectedItem != null) commit();
            };

            StackPanel actions = new StackPanel();
            actions.Orientation = Orientation.Horizontal;
            actions.HorizontalAlignment = HorizontalAlignment.Right;
            actions.Children.Add(cancel);
            actions.Children.Add(ok);

            // 布局用 Grid 而不是 StackPanel：StackPanel 会让 ListBox 按内容撑开
            // （15 项 × 32px = 480px），把底部按钮直接顶出可视区 ——
            // 表现是「整窗都是列表，根本找不到确认按钮」。
            // Grid 的行高 Star/Star/Auto 让列表吃掉剩余空间、按钮始终贴在底部。
            Grid panel = new Grid();
            panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            Grid.SetRow(emptyHint, 0);
            emptyHint.Margin = new Thickness(16, 24, 16, 0);
            panel.Children.Add(emptyHint);

            Grid.SetRow(hint, 1);
            panel.Children.Add(hint);

            Grid.SetRow(list, 2);
            list.Margin = new Thickness(16, 8, 16, 0);
            panel.Children.Add(list);

            Grid.SetRow(actions, 3);
            actions.Margin = new Thickness(16, 12, 16, 16);
            panel.Children.Add(actions);

            picker.Content = panel;

            // 回车 = 确认，Esc = 取消。
            // 焦点先给列表：ShowDialog 之后焦点在按钮上，
            // 按键事件挂在 picker 上靠冒泡收到，但列表需要先拿到焦点才有键盘导航。
            picker.ContentRendered += delegate
            {
                list.Focus();
                picker.KeyDown += delegate(object s, System.Windows.Input.KeyEventArgs e2)
                {
                    if (e2.Key == Key.Enter)
                    {
                        e2.Handled = true;
                        if (list.SelectedItem != null) commit();
                    }
                    else if (e2.Key == Key.Escape)
                    {
                        e2.Handled = true;
                        picker.Close();
                    }
                };
            };

            picker.ShowDialog();
        }

        /// <summary>
        /// 构造选窗列表的一行：左标题 + 右「进程名 / 状态」两行。
        /// 两列都有内容才有诊断价值 —— 只显示标题时，
        /// 多个同名窗口（比如三个 JianyingPro）根本分不清是哪个。
        ///
        /// <b>为什么不用 ItemTemplate + Binding</b>（历史 bug 的根）：
        /// 原实现是 <c>list.DisplayMemberPath = "Title"</c> + 塞 WindowSnapshot 对象。
        /// DisplayMemberPath 背后生成的是隐式 Binding，而 <b>WPF 的绑定引擎
        /// 只走属性反射、不读公有字段</b>；当时的 WindowSnapshot 七项全是
        /// <c>public string Title;</c> 这样的字段，路径解析失败后
        /// <b>静默回退到 ToString()</b>，列表里每行显示的都是
        /// "MediaTools.Modules.BossKey.WindowSnapshot" —— 浅色主题下与卡片底色
        /// 几乎同色，看起来就是「一条灰带，什么都看不到」。
        ///
        /// 现在直接把构造好的 UIElement 塞进 Items，绑定环节整个消失，
        /// 不依赖任何反射。快照本身挂在行的 <c>Tag</c> 上供回取。
        /// </summary>
        private static Grid BuildPickerRow(WindowSnapshot snapshot)
        {
            Grid row = new Grid();
            row.Tag = snapshot;
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            TextBlock title = Fluent.Text(
                string.IsNullOrEmpty(snapshot.Title) ? "(无标题)" : snapshot.Title, 14, false, false);
            title.VerticalAlignment = VerticalAlignment.Center;
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            Grid.SetColumn(title, 0);
            row.Children.Add(title);

            StackPanel meta = new StackPanel();
            meta.Orientation = Orientation.Vertical;
            meta.HorizontalAlignment = HorizontalAlignment.Right;
            meta.VerticalAlignment = VerticalAlignment.Center;
            meta.Margin = new Thickness(12, 0, 0, 0);

            TextBlock proc = Fluent.Text(snapshot.ProcessName, 13, true, false);
            proc.HorizontalAlignment = HorizontalAlignment.Right;
            meta.Children.Add(proc);

            TextBlock status = Fluent.Text(snapshot.Status, 12, true, false);
            status.HorizontalAlignment = HorizontalAlignment.Right;
            status.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text.Tertiary");
            meta.Children.Add(status);

            Grid.SetColumn(meta, 1);
            row.Children.Add(meta);
            return row;
        }

        /// <summary>
        /// 已绑定窗口列表的行模板：左「标题 + 进程名」，右「句柄 + 绑定时间」。
        ///
        /// 用 XAML 字符串而不是 FrameworkElementFactory：后者在 .NET Core 里
        /// 已废弃（Attach 事件移除、Grid.ColumnDefinitions 不是依赖属性），
        /// 且取不到 DynamicResource，拿不到切主题自动刷新的能力。
        ///
        /// 颜色一律用 <c>{DynamicResource}</c>，跟主题走。
        /// </summary>
        private static DataTemplate BuildBoundRowTemplate()
        {
            const string xaml =
                "<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'>" +
                "  <Grid>" +
                "    <Grid.ColumnDefinitions>" +
                "      <ColumnDefinition Width='*'/>" +
                "      <ColumnDefinition Width='Auto'/>" +
                "    </Grid.ColumnDefinitions>" +
                "    <Grid Margin='0,6,0,6'>" +
                "      <Grid.ColumnDefinitions>" +
                "        <ColumnDefinition Width='*'/>" +
                "        <ColumnDefinition Width='Auto'/>" +
                "      </Grid.ColumnDefinitions>" +
                "      <StackPanel Grid.Column='0' VerticalAlignment='Center'>" +
                "        <TextBlock Text='{Binding Title}' FontSize='14'" +
                "                   Foreground='{DynamicResource Brush.Text.Primary}'" +
                "                   TextTrimming='CharacterEllipsis'/>" +
                "        <TextBlock Text='{Binding ProcessName}' FontSize='12'" +
                "                   Foreground='{DynamicResource Brush.Text.Tertiary}'/>" +
                "      </StackPanel>" +
                "      <StackPanel Grid.Column='1' VerticalAlignment='Center'" +
                "                  HorizontalAlignment='Right' Margin='12,0,0,0'>" +
                "        <TextBlock Text='{Binding HandleText}' FontSize='12'" +
                "                   FontFamily='{DynamicResource Font.Mono}'" +
                "                   Foreground='{DynamicResource Brush.Text.Secondary}'" +
                "                   HorizontalAlignment='Right'/>" +
                "        <TextBlock Text='{Binding BoundAtLocal}' FontSize='12'" +
                "                   Foreground='{DynamicResource Brush.Text.Tertiary}'" +
                "                   HorizontalAlignment='Right'/>" +
                "      </StackPanel>" +
                "    </Grid>" +
                "  </Grid>" +
                "</DataTemplate>";

            return (DataTemplate)System.Windows.Markup.XamlReader.Parse(xaml);
        }

        private void RefreshBound()
        {
            _bound.ItemsSource = null;
            _bound.ItemsSource = _context.BossKey.State.BoundWindows;
        }

        /// <summary>
        /// 落盘老板键状态。
        ///
        /// 所有改动老板键状态的地方（绑定、移除绑定、改快捷键）都必须调一次，
        /// 否则改动只存在于内存里，重启就没了。
        /// 走 _context.Save()（App.SaveAll）：它会先把 BossKeyService 的状态
        /// 序列化进 settings.BossKeyRaw，再写 settings.json。
        /// </summary>
        private void SaveBossKeyState()
        {
            if (_context.Save != null) _context.Save();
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
