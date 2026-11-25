using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using MediaTools.Core.Logging;
using MediaTools.Core.Theme;
using MediaTools.Modules.Resolve;

namespace MediaTools.App.Views
{
    /// <summary>剪映 → 达芬奇时间线转换。主动告知已知限制，避免用户转换后才发现内容丢失。</summary>
    public class ResolveView : UserControl
    {
        private readonly AppContext _context;
        private readonly TextBlock _rootText;
        private readonly ListView _drafts;
        private readonly TextBlock _draftsEmpty;
        private readonly ComboBox _timecode;
        private readonly CheckBox _openAfter;
        private readonly TextBlock _outputText;
        private readonly ProgressBar _progress;
        private readonly TextBlock _progressText;
        private readonly TextBox _log;
        private readonly Button _convertButton;
        private readonly Button _scanButton;
        // 本次会话内是否已手动关掉 ffprobe 提示条。ResolveView 现在是常驻实例
        // （切页只改 Visibility，不重建），所以实例字段就足以表达设计规范 §3.2 的
        // 「可关闭，本次会话内不再出现」—— 改造前提示条不可关闭，每次进页都横在页头。
        private bool _ffprobeBarDismissed;
        private bool _busy;
        private bool _cancelRequested;

        public ResolveView(AppContext context)
        {
            _context = context;

            ScrollViewer scroll = new ScrollViewer();
            scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            // 页面左右留白读轨 A 的 Padding.Page 令牌：改造前这里写死 Thickness(0, 0, 24, 32)，
            // 而 Tokens.xaml 里的 Padding.Page 是另一个值 —— 同一件事两处定义，
            // 「令牌是唯一来源」只对 XAML 成立。现在两边读同一份值（取不到才回落）。
            scroll.Padding = Fluent.TokenThickness("Padding.Page", new Thickness(0, 0, 24, 32));
            StackPanel root = new StackPanel();
            // 页面间距统一读轨 A 令牌（Tokens.xaml 的 Space.*）：不写魔法数，
            // 调间距只改令牌一处。取不到时回落与令牌现值一致，行为不退化。
            double gapCard = Fluent.TokenDouble("Space.CardGap", 16);       // 卡片间距
            double gapRow = Fluent.TokenDouble("Space.RowGap", 12);        // 行间距
            double gapControl = Fluent.TokenDouble("Space.ControlGap", 8); // 控件间距
            double space16 = Fluent.TokenDouble("Space.16", 16);           // 页头顶留白
            double space20 = Fluent.TokenDouble("Space.20", 20);           // 页头与内容间距

            // 页头：左「标题 + 说明」右「操作」，与其余三页同构（H1 + 一句 Caption）。
            // Grid（星列 + Auto 列）而不是 DockPanel：窄窗口（导航折叠成 64px 后
            // 内容区约 650px 起）下 DockPanel 的右侧按钮组会按期望宽度从右边缘
            // 展开、与左侧标题重叠；星列先收缩换行，Auto 列始终贴右。
            // 详见 SorterView 同处注释。
            Grid header = new Grid();
            header.Margin = new Thickness(0, space16, 0, space20);
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            StackPanel titles = new StackPanel();
            titles.Children.Add(Fluent.Title("时间线转换"));
            titles.Children.Add(Fluent.Caption("扫描剪映草稿，输出达芬奇可导入的 XML"));
            Grid.SetColumn(titles, 0);
            header.Children.Add(titles);
            StackPanel actions = new StackPanel();
            actions.Orientation = Orientation.Horizontal;
            actions.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(actions, 1);
            _scanButton = Fluent.Button("重新扫描", false, false, false);
            // 无障碍：按钮文案与动作语义不完全一致时补 Name（设计规范 §5.3）。
            System.Windows.Automation.AutomationProperties.SetName(_scanButton, "重新扫描草稿");
            _scanButton.Click += OnRescan;
            _convertButton = Fluent.Button("转换所选时间线", true, false, false);
            System.Windows.Automation.AutomationProperties.SetName(_convertButton, "转换所选时间线");
            _convertButton.Click += OnConvert;
            // 按钮间距读 Space.ControlGap：StackPanel 没有间距属性，除首个外逐个补
            // 左边距；主操作（转换所选时间线）是唯一 accent 按钮。
            _convertButton.Margin = new Thickness(gapControl, 0, 0, 0);
            actions.Children.Add(_scanButton);
            actions.Children.Add(_convertButton);
            header.Children.Add(actions);
            root.Children.Add(header);

            // 环境提示：缺什么就说会怎样。
            // ffprobe 这条设计规范 §3.2 要求「可关闭，本次会话内不再出现」，所以带关闭按钮。
            if ((_context.Ffprobe == null || !_context.Ffprobe.Found) && !_ffprobeBarDismissed)
            {
                Button goSettings = Fluent.Button("去设置", false, false, true);
                goSettings.Click += delegate { MainWindow.Instance.Navigate("settings"); };

                // Fluent.InfoBar 的 action 只收单个 UIElement，而这里要放「去设置」+「×」两个，
                // 所以自己拼一个右侧横向 StackPanel 作为 action 传入。
                // 不能改 Fluent.cs（他人文件），只能在调用侧组装。
                Button closeBar = Fluent.Button("×", false, false, true);
                // 图标按钮命中区读 Size.HitMinDense（28）：只收窄不压低 —— 高度仍由
                // 隐式 Button 样式的 Size.ButtonHeight=32 负责（契约 §4），不覆写 MinHeight。
                closeBar.MinWidth = Fluent.TokenDouble("Size.HitMinDense", 28);
                System.Windows.Automation.AutomationProperties.SetName(closeBar, "关闭提示");

                StackPanel barActions = new StackPanel();
                barActions.Orientation = Orientation.Horizontal;
                barActions.Children.Add(goSettings);
                // 按钮间距读 Space.ControlGap：StackPanel 没有间距属性，除首个外补左边距。
                closeBar.Margin = new Thickness(gapControl, 0, 0, 0);
                barActions.Children.Add(closeBar);

                Border ffprobeBar = Fluent.InfoBar("warn",
                    "环境缺失：ffprobe 未找到。素材时间码将留空，达芬奇里可能显示 00:00:00:00。", barActions);

                closeBar.Click += delegate
                {
                    // 从父容器摘除，并记「本次会话内不再出现」。
                    Panel parent = ffprobeBar.Parent as Panel;
                    if (parent != null) parent.Children.Remove(ffprobeBar);
                    _ffprobeBarDismissed = true;
                };

                root.Children.Add(ffprobeBar);
            }
            if (_context.Python == null || !_context.Python.Found)
            {
                root.Children.Add(Fluent.InfoBar("warn", "环境缺失：Python 未找到，时间线转换不可用。", null));
            }

            // 草稿根目录 + 列表
            Button browse = Fluent.Button("浏览…", false, false, true);
            System.Windows.Automation.AutomationProperties.SetName(browse, "选择草稿根目录");
            browse.Click += OnBrowse;
            _rootText = Fluent.Mono(string.Empty);
            StackPanel scanBody = new StackPanel();
            StackPanel rootLine = new StackPanel();
            rootLine.Orientation = Orientation.Horizontal;
            rootLine.Children.Add(_rootText);
            scanBody.Children.Add(Fluent.Row("草稿根目录", "最大扫描深度 4 层", browse));
            scanBody.Children.Add(rootLine);
            _drafts = new ListView();
            Fluent.Style(_drafts, Fluent.StyleTableList);
            // 用 MinHeight 而不是 Height：设计规范 §5.3 要求文本缩放到 200% 不截断（禁固定高度）。
            // Height=240 把列表锁死，放大字号后行会被裁切；MinHeight 只保底、不封顶。
            _drafts.MinHeight = 240;
            _drafts.Margin = new Thickness(0, gapRow, 0, 0);
            _drafts.SelectionChanged += delegate { UpdateActions(); };
            // 空状态（DESIGN-SPEC §3.1）：草稿列表没有数据时不能是一片空白。
            // 表格与空态文案叠在同一个 Grid 里，ItemsSource 变化的地方同步切换
            // 可见性（见 UpdateDraftsEmpty），做法与 SorterView 的结果表一致。
            _draftsEmpty = Fluent.Caption("尚未扫描。点击「重新扫描」发现剪映草稿");
            _draftsEmpty.HorizontalAlignment = HorizontalAlignment.Center;
            _draftsEmpty.VerticalAlignment = VerticalAlignment.Center;
            _draftsEmpty.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text.Tertiary");
            Grid draftsArea = new Grid();
            draftsArea.Children.Add(_drafts);
            draftsArea.Children.Add(_draftsEmpty);
            scanBody.Children.Add(draftsArea);
            root.Children.Add(Fluent.Card("剪映草稿", "点击工程展开时间线", scanBody));

            // 输出设置 + 已知限制
            Grid columns = new Grid();
            columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            StackPanel output = new StackPanel();
            _timecode = new ComboBox();
            _timecode.MinWidth = 200;
            _timecode.Items.Add("音频丢帧（59.94 DF）");
            _timecode.Items.Add("音频补偿（NDF）");
            _timecode.SelectedIndex = 0;
            _timecode.SelectionChanged += delegate
            {
                _context.Settings.Resolve.TimecodeMode = _timecode.SelectedIndex;
                if (_context.Save != null) _context.Save();
            };
            output.Children.Add(Fluent.Row("时间码模式", "相机 59.94 素材选第一项，达芬奇不会整体偏移", _timecode));
            _outputText = Fluent.Mono(string.Empty);
            output.Children.Add(_outputText);
            _openAfter = new CheckBox();
            _openAfter.IsChecked = _context.Settings.Resolve.OpenOutputAfterConvert;
            _openAfter.Click += delegate
            {
                _context.Settings.Resolve.OpenOutputAfterConvert = _openAfter.IsChecked == true;
                if (_context.Save != null) _context.Save();
            };
            output.Children.Add(Fluent.Row("转换后打开输出目录", string.Empty, _openAfter));
            Border outputCard = Fluent.Card("输出设置", string.Empty, output);

            StackPanel limits = new StackPanel();
            limits.Children.Add(Fluent.Caption("以下剪映内容无法转成 XML，会以标记形式保留在原位置，需要你在达芬奇里手工还原："));
            limits.Children.Add(Fluent.Spacer(Fluent.TokenDouble("Space.8", 8)));
            limits.Children.Add(Fluent.Text("变速 · 转场 · 蒙版 · 滤镜 · 贴纸 · 文字样式 · 剪映模板", 13, true, false));
            Border limitCard = Fluent.Card("已知限制", string.Empty, limits);

            Grid.SetColumn(outputCard, 0);
            Grid.SetColumn(limitCard, 1);
            // 两张并排卡片之间的缝隙读 Space.ControlGap（8）：Star 列不含间距，
            // Grid 也没有间距属性，只能在 Margin 上补。
            outputCard.Margin = new Thickness(0, 0, gapControl, 0);
            limitCard.Margin = new Thickness(gapControl, 0, 0, 0);
            columns.Children.Add(outputCard);
            columns.Children.Add(limitCard);
            root.Children.Add(columns);

            _progress = new ProgressBar();
            // 进度条高度读 Size.ProgressHeight 令牌（4，Win11 基线：4px 圆角槽）。
            _progress.Height = Fluent.TokenDouble("Size.ProgressHeight", 4);
            _progress.Maximum = 100;
            // 与上方卡片区的间隔读 Space.CardGap（16）；底部 6 无对应令牌，保留字面值。
            _progress.Margin = new Thickness(0, gapCard, 0, 6);
            root.Children.Add(_progress);
            _progressText = Fluent.Caption("就绪");
            Fluent.Style(_progressText, Fluent.StyleProgressStatus);
            root.Children.Add(_progressText);

            // 转换日志：套轨 A 的 LogBox（TextBox 版日志区）
            _log = new TextBox();
            Fluent.Style(_log, Fluent.StyleLogBox);
            _log.IsReadOnly = true;
            _log.AcceptsReturn = true;
            // 用 MinHeight 而不是固定 Height（DESIGN-SPEC §5.3：文本缩放到 200% 不截断，
            // 禁固定高度）—— 改造前这里写死 Height=132，放大字号后日志内容会被裁掉；
            // 高度值读 Size.LogHeight 令牌，取不到才回落 132（与 SorterView 一致）。
            _log.MinHeight = Fluent.TokenDouble("Size.LogHeight", 132);
            _log.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            _log.TextWrapping = TextWrapping.Wrap;
            _log.Text = "等待任务…";
            root.Children.Add(Fluent.Card("转换日志", string.Empty, _log));

            scroll.Content = root;
            Content = scroll;

            _rootText.Text = _context.Settings.Resolve.DraftRoot;
            UpdateActions();
            // 初始无数据，草稿区显示空态文案。
            UpdateDraftsEmpty();
        }

        /// <summary>
        /// 按当前草稿数据切换空态文案的可见性（DESIGN-SPEC §3.1）。
        /// ItemsSource 为空或没有行时显示「尚未扫描…」，否则折叠。
        /// </summary>
        private void UpdateDraftsEmpty()
        {
            _draftsEmpty.Visibility = _drafts.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void OnBrowse(object sender, RoutedEventArgs e)
        {
            // 同 SorterView：改用系统通用文件对话框（FOS_PICKFOLDERS），
            // 不再弹 WinForms 的旧式树形选择器。
            string picked = Dialogs.FolderPicker.Pick("选择剪映草稿根目录",
                _context.Settings.Resolve.DraftRoot);
            if (string.IsNullOrEmpty(picked)) return;
            TryAcceptRoot(picked, true);
        }

        public bool CanAcceptRoot(string path, out string reason)
        {
            reason = "当前任务尚未结束，请稍后拖入草稿目录。";
            if (_busy) return false;
            reason = "请拖入草稿目录，或名称为 draft_content.json 的草稿文件。";
            try
            {
                if (string.IsNullOrWhiteSpace(path)) return false;
                string full = Path.GetFullPath(path);
                if (!Directory.Exists(full) && !(File.Exists(full) &&
                    string.Equals(Path.GetFileName(full), "draft_content.json", StringComparison.OrdinalIgnoreCase))) return false;
            }
            catch (Exception) { return false; }
            reason = string.Empty;
            return true;
        }

        /// <summary>只发现草稿，不自动调用转换。</summary>
        public bool TryAcceptRoot(string path, bool startScan)
        {
            string reason;
            if (!CanAcceptRoot(path, out reason))
            {
                AppendLog(reason);
                MainWindow.Instance.ShowToast(reason);
                return false;
            }
            string full = Path.GetFullPath(path);
            _context.Settings.Resolve.DraftRoot = full;
            _rootText.Text = full;
            _drafts.ItemsSource = null;
            UpdateDraftsEmpty();
            UpdateActions();
            if (_context.Save != null) _context.Save();
            if (startScan) OnRescan(null, null);
            return true;
        }

        private void OnRescan(object sender, RoutedEventArgs e)
        {
            string root = _context.Settings.Resolve.DraftRoot;
            if (string.IsNullOrEmpty(root)) return;
            // 补 _busy 保护：改造前这里没有守卫，快速连点「重新扫描」会并发启动多个扫描任务，
            // 它们各自回写同一批 UI —— 先启动的旧任务若后返回，会用过期结果覆盖新结果。
            // OnConvert 一直有同样的守卫，这里补齐保持一致。
            if (_busy) return;
            _busy = true;
            // 立即同步按钮态：只禁扫描按钮的话，「转换所选时间线」要等 finally 的
            // UpdateActions 才禁用，期间的点击被 OnConvert 的 _busy 守卫静默吞掉、无任何反馈。
            UpdateActions();
            _scanButton.IsEnabled = false;
            // 不确定态：扫描只是枚举目录，没有可预估的总量，确定态进度条会一直停在 0%，
            // 看起来像卡死。Controls.xaml 的 ProgressBar 模板在 IsIndeterminate=True 时
            // 切到 Scan 层播循环动画（与 SorterView 的扫描/预览同一机制）。
            _progress.IsIndeterminate = true;
            Task.Factory.StartNew(delegate
            {
                // 未观察的 Task 异常不会冒泡到 DispatcherUnhandledException：委托体里不套
                // try/catch 的话，Scan 一旦抛（目录被删 / 无权限时 new DirectoryInfo(root).Name、
                // Parallel.For 的 AggregateException 等），恢复 UI 的代码就永远执行不到 ——
                // 按钮永久灰掉、进度条停在原地，而日志里一个字都不会有。必须在这里兜住。
                try
                {
                    List<ProjectEntry> projects = _context.DraftDiscovery.Scan(root);
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        if (!string.Equals(root, _context.Settings.Resolve.DraftRoot, StringComparison.OrdinalIgnoreCase)) return;
                        List<DraftEntry> flat = new List<DraftEntry>();
                        foreach (ProjectEntry project in projects)
                        {
                            foreach (DraftEntry draft in project.Drafts)
                            {
                                // 改造前这里写的是 draft.Title = "  └ " + draft.Title —— 在渲染时
                                // 原地改领域对象；只要同一批 DraftEntry 实例被后续扫描复用，
                                // 每扫一次就多叠一层「  └ 」。现在只负责收平，缩进前缀交给
                                // DraftEntry.DisplayTitle 在展示层派生，扫多少次都只加一层。
                                flat.Add(draft);
                            }
                        }
                        _drafts.ItemsSource = flat;
                        _drafts.DisplayMemberPath = "DisplayTitle";
                        UpdateDraftsEmpty();
                        _progressText.Text = "发现 " + projects.Count + " 个工程";
                    }));
                }
                catch (Exception ex)
                {
                    AppLog.Error("Resolve", "重新扫描失败。", ex);
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        AppendLog("扫描失败：" + ex.Message);
                        _progressText.Text = "扫描失败";
                    }));
                }
                finally
                {
                    // 无条件恢复 UI：成功、失败、取消三条路径都要经过这里。
                    // 恢复动作放在 finally 而不是成功回调里，是本次修复的关键 ——
                    // 放成功回调里意味着只有成功才解锁，异常时按钮就永久灰掉了。
                    // 进度条同步退出不确定态并归零：否则扫描结束后循环动画一直转。
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        _busy = false;
                        _scanButton.IsEnabled = true;
                        _progress.IsIndeterminate = false;
                        _progress.Value = 0;
                        UpdateActions();
                    }));
                }
            });
        }

        private void OnConvert(object sender, RoutedEventArgs e)
        {
            DraftEntry draft = _drafts.SelectedItem as DraftEntry;
            if (draft == null)
            {
                AppendLog("请先选择一条时间线。");
                return;
            }
            if (_busy) return;
            _busy = true;
            _cancelRequested = false;
            _convertButton.IsEnabled = false;

            Task.Factory.StartNew(delegate
            {
                // 未观察的 Task 异常不会冒泡到 DispatcherUnhandledException：委托体里不套
                // try/catch 的话，Convert 一旦抛（Python 进程启动失败、Directory.CreateDirectory、
                // 输出目录不可写等文件 IO 异常），恢复 UI 的代码就永远执行不到 ——
                // 「转换所选时间线」按钮永久灰掉，日志里也一个字都不会有。必须在这里兜住。
                try
                {
                    ConvertResult result = _context.Resolve.Convert(
                        draft, _context.Settings.Resolve, _context.Python,
                        delegate(ConvertProgress p)
                        {
                            Dispatcher.BeginInvoke(new Action(delegate
                            {
                                _progress.Value = p.Percent;
                                if (!string.IsNullOrEmpty(p.Message)) _progressText.Text = p.Message;
                            }));
                        },
                        delegate(string line)
                        {
                            Dispatcher.BeginInvoke(new Action(delegate { AppendLog(line); }));
                        },
                        delegate { return _cancelRequested; });

                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        AppendLog(result.Message);
                        _progressText.Text = result.Message;
                        _outputText.Text = result.OutputDirectory;
                        if (result.Success && _context.Settings.Resolve.OpenOutputAfterConvert &&
                            !string.IsNullOrEmpty(result.OutputDirectory) && Directory.Exists(result.OutputDirectory))
                        {
                            try { System.Diagnostics.Process.Start("explorer.exe", result.OutputDirectory); }
                            catch { }
                        }
                    }));
                }
                catch (Exception ex)
                {
                    AppLog.Error("Resolve", "转换失败。", ex);
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        AppendLog("转换失败：" + ex.Message);
                        _progressText.Text = "转换失败";
                    }));
                }
                finally
                {
                    // 无条件恢复 UI：成功、失败、取消三条路径都要经过这里。
                    // 改造前 _busy=false / _convertButton.IsEnabled=true 只写在成功回调里，
                    // 异常时根本走不到，按钮就永久灰掉。放 finally 才能保证三条路径都解锁。
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        _busy = false;
                        _convertButton.IsEnabled = true;
                        UpdateActions();
                    }));
                }
            });
        }

        private void UpdateActions()
        {
            _convertButton.IsEnabled = _drafts.SelectedItem is DraftEntry && !_busy;
        }

        private void AppendLog(string line)
        {
            if (string.IsNullOrEmpty(line)) return;
            if (_log.Text == "等待任务…") _log.Text = string.Empty;
            _log.AppendText(line + Environment.NewLine);
            _log.ScrollToEnd();
        }
    }
}
