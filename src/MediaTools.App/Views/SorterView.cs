using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using MediaTools.Core.Logging;
using MediaTools.Core.Theme;
using MediaTools.Core.Settings;
using MediaTools.Modules.Sorter;

namespace MediaTools.App.Views
{
    /// <summary>素材整理页。默认保留原素材，删除原件是显式开关且带风险说明。</summary>
    public class SorterView : UserControl
    {
        private readonly AppContext _context;
        private readonly TextBlock _pathText;
        private readonly ContentControl _drop;
        private readonly TextBlock _statTotal;
        private readonly TextBlock _statReview;
        private readonly TextBlock _statGroups;
        private readonly ListBox _mode;
        private readonly ComboBox _groupMode;
        private readonly TextBox _workers;
        private readonly ComboBox _samples;
        private readonly CheckBox _deleteOriginals;
        private readonly ListView _table;
        private readonly ProgressBar _progress;
        private readonly TextBlock _progressText;
        private readonly TextBox _log;
        private readonly Button _runButton;
        private readonly Button _scanButton;
        private readonly DispatcherTimer _saveDebounce;
        private bool _busy;
        private bool _cancelRequested;

        public SorterView(AppContext context)
        {
            _context = context;

            ScrollViewer scroll = new ScrollViewer();
            scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            scroll.Padding = new Thickness(0, 0, 24, 32);
            StackPanel root = new StackPanel();

            // 页头：标题 + 说明 + 三个操作（主按钮只有一个）
            // 页头：标题 + 说明 + 三个操作（主按钮只有一个）
            //
            // LastChildFill 必须显式设 false。DockPanel 默认是 true，
            // 含义是「最后一个子元素填满剩余空间」—— 它会**覆盖** Dock 属性。
            // 这里 actions 是最后一个子元素，所以 DockPanel.SetDock(actions, Dock.Right)
            // 被静默忽略，actions 铺满整行，按钮就贴在了标题右边而不是窗口右边
            // （截图里按钮离右边缘还有一大段空白就是这个原因）。
            DockPanel header = new DockPanel();
            header.LastChildFill = false;
            header.Margin = new Thickness(0, 16, 0, 20);
            StackPanel titles = new StackPanel();
            titles.Children.Add(Fluent.Title("素材整理"));
            titles.Children.Add(Fluent.Caption("按画面方向归类视频，按后缀归类图片，默认保留原素材"));
            header.Children.Add(titles);

            StackPanel actions = new StackPanel();
            actions.Orientation = Orientation.Horizontal;
            DockPanel.SetDock(actions, Dock.Right);
            _scanButton = Fluent.Button("扫描", false, false, false);
            _scanButton.Click += OnScan;
            Button previewButton = Fluent.Button("预览", false, false, false);
            previewButton.Click += OnPreview;
            _runButton = Fluent.Button("开始整理", true, false, false);
            _runButton.Click += OnRun;
            actions.Children.Add(_scanButton);
            actions.Children.Add(previewButton);
            actions.Children.Add(_runButton);
            header.Children.Add(actions);
            root.Children.Add(header);

            // 拖放区
            _drop = BuildDropArea();
            root.Children.Add(_drop);
            _pathText = Fluent.Mono(string.Empty);
            _pathText.Margin = new Thickness(0, 8, 0, 0);
            root.Children.Add(_pathText);

            // 统计
            Grid stats = new Grid();
            // 上下都留 16：下方必须有，否则统计卡会紧贴下一张卡片
            //（StatShell 自身无 Margin，而 CardShell 只有 Margin="0,0,0,16"，
            //  两者的下边距都不作用在这一段上，卡片之间会贴成 0 间距）。
            stats.Margin = new Thickness(0, 16, 0, 16);
            for (int i = 0; i < 3; i++)
            {
                stats.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            }
            Border totalCard = Fluent.Stat("已扫描", "0");
            Border reviewCard = Fluent.Stat("需人工确认", "0");
            Border groupCard = Fluent.Stat("分组", "0");
            _statTotal = (TextBlock)((StackPanel)totalCard.Child).Children[1];
            _statReview = (TextBlock)((StackPanel)reviewCard.Child).Children[1];
            _statGroups = (TextBlock)((StackPanel)groupCard.Child).Children[1];
            Grid.SetColumn(totalCard, 0); Grid.SetColumn(reviewCard, 1); Grid.SetColumn(groupCard, 2);
            totalCard.Margin = new Thickness(0, 0, 8, 0);
            reviewCard.Margin = new Thickness(8, 0, 8, 0);
            groupCard.Margin = new Thickness(8, 0, 0, 0);
            stats.Children.Add(totalCard);
            stats.Children.Add(reviewCard);
            stats.Children.Add(groupCard);
            root.Children.Add(stats);

            // 选项
            Grid options = new Grid();
            options.Margin = new Thickness(0, 8, 0, 0);
            options.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            options.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            StackPanel left = new StackPanel();
            left.Margin = new Thickness(0, 0, 16, 0);
            // 识别模式只有两个互斥选项且都很短 —— 用分段控件（轨 A 的 Segmented），
            // 不用下拉：原型就是这么画的，且平铺比下拉少一次点击、当前值一眼可见。
            // 样式（Segmented / SegmentItem）在 Controls.xaml 里本来就定义好了，
            // 之前这里是 new ComboBox()，等于这套样式一直没人用。
            _mode = Fluent.SegmentedListBox(new string[] { "快速（元数据）", "准确（抽帧）" }, 1);
            _mode.SelectionChanged += OnOptionChanged;
            left.Children.Add(Fluent.Row("识别模式", "准确模式需要 Python + OpenCV，未就绪时自动回退快速模式", _mode));
            _workers = new TextBox();
            _workers.Width = 80;
            _workers.TextChanged += OnWorkersChanged;
            left.Children.Add(Fluent.Row("并发数", "固态硬盘建议 16–32，机械硬盘建议 4–8", _workers));

            StackPanel right = new StackPanel();
            right.Margin = new Thickness(16, 0, 0, 0);
            _groupMode = BuildCombo(new string[] { "自动识别日期文件夹", "整个选中目录一组", "按日期分组" });
            _groupMode.SelectionChanged += OnOptionChanged;
            right.Children.Add(Fluent.Row("分组方式", "输出目录形如 2667横版素材，导入剪辑软件更好认", _groupMode));
            _samples = BuildCombo(new string[] { "3 帧", "5 帧", "8 帧", "10 帧" });
            _samples.SelectionChanged += OnOptionChanged;
            right.Children.Add(Fluent.Row("抽帧数", "仅准确模式生效", _samples));

            Grid.SetColumn(left, 0);
            Grid.SetColumn(right, 1);
            options.Children.Add(left);
            options.Children.Add(right);

            StackPanel optionBody = new StackPanel();
            optionBody.Children.Add(options);
            _deleteOriginals = new CheckBox();
            _deleteOriginals.Click += OnOptionChanged;
            optionBody.Children.Add(Fluent.Row("整理后删除原位置素材",
                "先复制并校验通过后才删除，且只作用於视频；图片原片不会被删除", _deleteOriginals));
            root.Children.Add(Fluent.Card("整理选项", "修改后立即生效", optionBody));

            // 结果表
            _table = BuildTable();
            StackPanel tableBody = new StackPanel();
            tableBody.Children.Add(_table);
            _progress = new ProgressBar();
            _progress.Margin = new Thickness(0, 12, 0, 6);
            _progress.Height = 4;
            _progress.Maximum = 100;
            tableBody.Children.Add(_progress);
            _progressText = Fluent.Caption("就绪");
            Fluent.Style(_progressText, Fluent.StyleProgressStatus);
            tableBody.Children.Add(_progressText);
            root.Children.Add(Fluent.Card("扫描结果", "按分组统计", tableBody));

            // 日志区：套轨 A 的 LogView（等宽、卡片描边、圆角、Auto 滚动）。
            // 保留 TextBox 而不是换 RichTextBox —— 这一页的日志不需要按级别着色，
            // TextBox 的 AppendText/ScrollToEnd 更省事。
            _log = new TextBox();
            Fluent.Style(_log, Fluent.StyleLogBox);
            _log.IsReadOnly = true;
            _log.AcceptsReturn = true;
            _log.Height = 132;
            _log.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            _log.TextWrapping = TextWrapping.Wrap;
            _log.Text = "等待任务…";
            root.Children.Add(Fluent.Card("运行日志", "同时写入 CSV 报告", _log));

            scroll.Content = root;
            Content = scroll;

            // 设置回写去抖。改造前：_workers.TextChanged 每次击键都直接 _context.Save()，
            // 实测单次落盘 29.62 ms，输入 "128" 要落盘 3 次 ≈ 89 ms 全卡在 UI 线程上，打字发涩。
            // 改造后：击键只重启这个 300 ms 的 timer，用户连续输入期间不落盘，停顿后才落盘一次。
            // 内存中的设置对象仍在事件里立即更新（见 OnWorkersChanged），行为不变、只是落盘延后。
            _saveDebounce = new DispatcherTimer();
            _saveDebounce.Interval = TimeSpan.FromMilliseconds(300);
            _saveDebounce.IsEnabled = false;
            _saveDebounce.Tick += OnSaveDebounceTick;
            // 视图卸载/窗口关闭时 flush 一次，保证去抖窗口内的最后一次改动不丢。
            Unloaded += OnUnloaded;

            LoadSettings();
        }

        /// <summary>
        /// 拖放区。套轨 A 的 DropZone 样式（TargetType=ContentControl）：
        /// 虚线 1.5px 描边、hover 描边变强调色并抬升 -2px、拖入时切到
        /// DropZoneDragOver（抬升 -3px + 强调色投影）。
        ///
        /// <b>为什么用 ContentControl 而不是 Border</b>（Bug 3 的修复点）：
        /// 改造前这里是手写的 Border，描边色硬编码 Color.FromRgb(0xD1,0xD1,0xD1)
        /// —— 那是浅色主题的控制描边值，深色主题下会变成一条突兀的浅灰亮线。
        /// 而且 WPF 的 Border 根本不支持虚线描边（只有实线），轨 A 的 DropZone
        /// 是用 Rectangle 的 StrokeDashArray 实现的，手写 Border 用不上。
        /// WPF 没有 :dragover 伪类，拖入态由视图在 DragEnter / DragLeave 时
        /// 主动切换 Style 实现。
        /// </summary>
        private ContentControl BuildDropArea()
        {
            ContentControl drop = new ContentControl();
            Fluent.Style(drop, Fluent.StyleDropZone);
            drop.AllowDrop = true;
            drop.Visibility = Visibility.Visible;

            StackPanel content = new StackPanel();
            // 上传箭头（原型 .drop svg，28px 三级色）。几何叠两层：主箭头 + 底部托盘。
            Grid iconBox = new Grid();
            iconBox.HorizontalAlignment = HorizontalAlignment.Center;
            iconBox.Margin = new Thickness(0, 0, 0, 8);
            iconBox.Children.Add(Fluent.Icon("Geo.Icon.Upload", Fluent.StyleIconLarge));
            iconBox.Children.Add(Fluent.Icon("Geo.Icon.UploadTray", Fluent.StyleIconLarge));
            content.Children.Add(iconBox);

            TextBlock main = Fluent.Text("把素材文件夹拖到这里", 14, false, true);
            main.HorizontalAlignment = HorizontalAlignment.Center;
            TextBlock sub = Fluent.Caption("或点击选择目录 · 支持视频与 20 种图片 / RAW 格式");
            sub.HorizontalAlignment = HorizontalAlignment.Center;
            content.Children.Add(main);
            content.Children.Add(sub);
            drop.Content = content;

            drop.MouseLeftButtonUp += delegate { BrowseFolder(); };
            drop.DragEnter += delegate(object sender, DragEventArgs e)
            {
                bool hasFiles = e.Data.GetDataPresent(DataFormats.FileDrop);
                e.Effects = hasFiles ? DragDropEffects.Copy : DragDropEffects.None;
                // 只在真的拖着文件进来时才切拖入态：拖一个文本进来也变橙是噪声
                if (hasFiles) SetDropDragOver(drop, true);
                e.Handled = true;
            };
            drop.DragLeave += delegate(object sender, DragEventArgs e)
            {
                SetDropDragOver(drop, false);
            };
            drop.Drop += delegate(object sender, DragEventArgs e)
            {
                SetDropDragOver(drop, false);
                if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
                string[] files = (string[])e.Data.GetData(DataFormats.FileDrop);
                if (files == null || files.Length == 0) return;
                string path = files[0];
                if (File.Exists(path)) path = Path.GetDirectoryName(path);
                SetRoot(path);
                e.Handled = true;
            };
            return drop;
        }

        /// <summary>切换拖放区的拖入态样式。拖入时用 DropZoneDragOver，离开恢复 DropZone。</summary>
        private static void SetDropDragOver(ContentControl drop, bool active)
        {
            string key = active ? Fluent.StyleDropZoneDragOver : Fluent.StyleDropZone;
            Style style = Fluent.LookupStyle(key);
            if (style != null) drop.Style = style;
        }

        private static ComboBox BuildCombo(string[] items)
        {
            ComboBox combo = new ComboBox();
            combo.MinWidth = 180;
            foreach (string item in items) combo.Items.Add(item);
            combo.SelectedIndex = 0;
            return combo;
        }

        /// <summary>
        /// 分组统计表。套轨 A 的 TableList + TableGridView + TableHeaderCell。
        ///
        /// 列宽全部写死（不用 GridView 的 Auto 列宽）：分组名长度不可控，
        /// 自动列宽会随数据跳动，表格在刷新时左右晃。DESIGN-SPEC §4 要求
        /// 表头 12px 次级色、行 hover 只换背景、数字右对齐 —— 前两项由样式负责，
        /// 数字右对齐靠每列各自的 HeaderStyle（TableHeaderCellNum）。
        /// </summary>
        private static ListView BuildTable()
        {
            ListView list = new ListView();
            Fluent.Style(list, Fluent.StyleTableList);

            GridView view = new GridView();
            // GridView 只能接 ColumnHeaderContainerStyle（它不是 FrameworkElement），
            // 表头视觉由 Controls.xaml 的 TableHeaderCell 负责。
            Fluent.StyleGridView(view, Fluent.StyleTableHeaderCell);
            view.Columns.Add(Column("分组", 140, "Name", false));
            view.Columns.Add(Column("视频", 60, "VideoCount", true));
            view.Columns.Add(Column("横版", 60, "Horizontal", true));
            view.Columns.Add(Column("竖版", 60, "Vertical", true));
            view.Columns.Add(Column("方版", 60, "Square", true));
            view.Columns.Add(Column("图片", 60, "ImageCount", true));
            view.Columns.Add(Column("无法识别", 80, "Unknown", true));
            view.Columns.Add(Column("状态", 100, "Status", false));
            list.View = view;
            list.Height = 180;
            return list;
        }

        /// <summary>建一列。numeric=true 时用轨 A 的数字单元格模板（右对齐 + 等宽数字）。</summary>
        private static GridViewColumn Column(string header, double width, string path, bool numeric)
        {
            return new GridViewColumn
            {
                Header = header,
                Width = width,
                DisplayMemberBinding = new System.Windows.Data.Binding(path),
                // 单元格模板取自轨 A（Layout.xaml 的 TableCellNumTemplate / TableCellTemplate）。
                // GridViewCell 是 WPF 内部类型没法写样式，所以「数字右对齐」只能靠模板实现 ——
                // 但模板本身属于轨 A 的职责，视图只负责挑一个，不在这里手搓。
                CellTemplate = Fluent.LookupDataTemplate(numeric
                    ? Fluent.StyleTableCellNumTemplate
                    : Fluent.StyleTableCellTemplate)
            };
        }

        private void LoadSettings()
        {
            SorterOptions options = _context.Settings.Sorter;
            _workers.Text = options.Workers.ToString();
            _mode.SelectedIndex = options.OrientationMode == 1 ? 1 : 0;
            _groupMode.SelectedIndex = options.GroupMode;
            _samples.SelectedIndex = options.AccurateSamples == 3 ? 0 : options.AccurateSamples == 8 ? 2 : options.AccurateSamples == 10 ? 3 : 1;
            _deleteOriginals.IsChecked = options.DeleteOriginalsAfterVerify;
            SetRoot(options.LastRoot);
        }

        private void SaveOptions()
        {
            SorterOptions options = _context.Settings.Sorter;
            options.OrientationMode = _mode.SelectedIndex == 1 ? 1 : 0;
            options.GroupMode = _groupMode.SelectedIndex;
            options.AccurateSamples = _samples.SelectedIndex == 0 ? 3 : _samples.SelectedIndex == 2 ? 8 : _samples.SelectedIndex == 3 ? 10 : 5;
            options.DeleteOriginalsAfterVerify = _deleteOriginals.IsChecked == true;
            RestartSaveDebounce();
        }

        private void OnOptionChanged(object sender, EventArgs e)
        {
            SaveOptions();
        }

        private void OnWorkersChanged(object sender, TextChangedEventArgs e)
        {
            int value;
            if (int.TryParse(_workers.Text, out value) && value >= 1 && value <= 128)
            {
                // 内存值必须立即写入：点「开始整理」时要读到最新并发数，不能等去抖。
                _context.Settings.Sorter.Workers = value;
                RestartSaveDebounce();
            }
        }

        /// <summary>
        /// 重启落盘去抖计时器。改动只立即写内存中的设置对象，落盘推迟到用户停止操作 300 ms 后。
        /// </summary>
        private void RestartSaveDebounce()
        {
            _saveDebounce.Stop();
            _saveDebounce.Start();
        }

        private void OnSaveDebounceTick(object sender, EventArgs e)
        {
            _saveDebounce.Stop();
            if (_context.Save != null) _context.Save();
        }

        /// <summary>
        /// 视图卸载时 flush 待落盘的改动，否则去抖窗口（300 ms 以内）的最后一次修改会被丢掉。
        /// </summary>
        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            if (!_saveDebounce.IsEnabled) return;
            _saveDebounce.Stop();
            if (_context.Save != null) _context.Save();
        }

        private void BrowseFolder()
        {
            using (System.Windows.Forms.FolderBrowserDialog dialog = new System.Windows.Forms.FolderBrowserDialog())
            {
                if (!string.IsNullOrEmpty(_context.Settings.Sorter.LastRoot))
                {
                    dialog.SelectedPath = _context.Settings.Sorter.LastRoot;
                }
                dialog.Description = "选择要整理的素材文件夹";
                if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                {
                    SetRoot(dialog.SelectedPath);
                }
            }
        }

        private void SetRoot(string path)
        {
            if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
            {
                _pathText.Text = string.Empty;
                return;
            }
            _context.Settings.Sorter.LastRoot = path;
            _pathText.Text = path;
            if (_context.Save != null) _context.Save();
        }

        private void OnScan(object sender, RoutedEventArgs e)
        {
            OnPreview(sender, e);
        }

        private void OnPreview(object sender, RoutedEventArgs e)
        {
            string root = _context.Settings.Sorter.LastRoot;
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            {
                AppendLog("请先选择素材目录。");
                return;
            }
            if (_busy) return;

            SetBusy(true);
            _cancelRequested = false;
            SorterOptions options = _context.Settings.Sorter;
            var ffprobe = _context.Ffprobe;

            Task.Factory.StartNew(delegate
            {
                // 未观察的 Task 异常不会冒泡到 DispatcherUnhandledException：委托体里不套
                // try/catch 的话，Scan 一旦抛（目录被删 / 无权限、Parallel.For 的
                // AggregateException、文件枚举 IO 异常等），SetBusy(false) 就永远执行不到 ——
                // 「扫描 / 开始整理」按钮永久灰掉，而日志里一个字都不会有。必须在这里兜住。
                try
                {
                    ScanSummary summary = _context.Sorter.Scan(root, options, ffprobe, null);
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        _table.ItemsSource = summary.Groups;
                        _statTotal.Text = summary.TotalFiles.ToString();
                        _statReview.Text = summary.ReviewCount.ToString();
                        _statGroups.Text = summary.Groups.Count.ToString();
                        _progress.Value = 0;
                        _progressText.Text = string.IsNullOrEmpty(summary.Message)
                            ? "扫描完成：" + summary.TotalFiles + " 个文件"
                            : summary.Message;
                        AppendLog("扫描完成：" + summary.TotalFiles + " 个文件，" + summary.Groups.Count + " 个分组。");
                        MainWindow.Instance.ShowToast("扫描完成 · " + summary.TotalFiles + " 个文件");
                    }));
                }
                catch (Exception ex)
                {
                    AppLog.Error("Sorter", "扫描失败。", ex);
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        AppendLog("扫描失败：" + ex.Message);
                        _progressText.Text = "扫描失败";
                    }));
                }
                finally
                {
                    // 无条件恢复 UI：成功、失败、取消三条路径都要经过这里。
                    // 改造前 SetBusy(false) 只写在成功回调里，异常时按钮就永久灰掉了。
                    Dispatcher.BeginInvoke(new Action(delegate { SetBusy(false); }));
                }
            });
        }

        private void OnRun(object sender, RoutedEventArgs e)
        {
            string root = _context.Settings.Sorter.LastRoot;
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            {
                AppendLog("请先选择素材目录。");
                return;
            }
            if (_busy) return;

            SetBusy(true);
            _cancelRequested = false;
            SorterOptions options = _context.Settings.Sorter;

            Task.Factory.StartNew(delegate
            {
                // 未观察的 Task 异常不会冒泡到 DispatcherUnhandledException：委托体里不套
                // try/catch 的话，Run 一旦抛（复制 / 校验 / 删除原件时的文件 IO 异常、
                // Directory.CreateDirectory、Parallel.For 的 AggregateException 等），
                // SetBusy(false) 就永远执行不到 —— 按钮永久灰掉，日志里一个字都不会有。
                // 必须在这里兜住（注意：这里是「整理」，与 OnPreview 的扫描是两处独立的任务）。
                try
                {
                    SortResult result = _context.Sorter.Run(
                        root, options, _context.Python, _context.Ffprobe,
                        delegate(SortProgress p)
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
                        if (!string.IsNullOrEmpty(result.ReportPath)) AppendLog("报告：" + result.ReportPath);
                        _progressText.Text = result.Message;
                        // Toast 宽度有限（Size.ToastMinWidth 260 / MaxWidth 420），
                        // 完整结果已经在进度文案和日志里，这里只给一句结论
                        MainWindow.Instance.ShowToast(ToastBrief(result.Message, 28));
                    }));
                }
                catch (Exception ex)
                {
                    AppLog.Error("Sorter", "整理失败。", ex);
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        AppendLog("整理失败：" + ex.Message);
                        _progressText.Text = "整理失败";
                    }));
                }
                finally
                {
                    // 无条件恢复 UI：成功、失败、取消三条路径都要经过这里。
                    // 改造前 SetBusy(false) 只写在成功回调里，异常时按钮就永久灰掉了。
                    Dispatcher.BeginInvoke(new Action(delegate { SetBusy(false); }));
                }
            });
        }

        /// <summary>Toast 文案截断。完整结果在进度文案与日志里，Toast 只给一句结论。</summary>
        private static string ToastBrief(string message, int maxLength)
        {
            if (string.IsNullOrEmpty(message)) return "完成";
            string oneLine = message.Replace("\r", " ").Replace("\n", " ").Trim();
            return oneLine.Length <= maxLength ? oneLine : oneLine.Substring(0, maxLength) + "…";
        }

        private void SetBusy(bool busy)
        {
            _busy = busy;
            _runButton.IsEnabled = !busy;
            _scanButton.IsEnabled = !busy;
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
