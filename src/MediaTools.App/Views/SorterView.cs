using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using MediaTools.Core.Logging;
using MediaTools.Core.Theme;
using MediaTools.Core.Settings;
using MediaTools.Modules.Sorter;

namespace MediaTools.App.Views
{
    /// <summary>素材整理页。默认保留原素材，删除原件是显式开关且带风险说明。</summary>
    public partial class SorterView : UserControl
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
        private readonly TextBlock _emptyHint;
        private readonly TextBlock _modeHint;
        private readonly ProgressBar _progress;
        private readonly TextBlock _progressText;
        private readonly TextBox _log;
        private readonly Button _runButton;
        private readonly Button _scanButton;
        private readonly Button _cancelButton;
        private readonly DispatcherTimer _saveDebounce;
        private bool _busy;
        // 取消标志：UI 线程写、后台线程读，跨线程可见性靠 volatile。
        // 改造前这个字段只有 `= false` 赋值，从未被置 true —— 服务层的取消链路
        // （轮询 isCancelled + process.Kill()）完整却整条不可达，界面上也没有取消按钮。
        private volatile bool _cancelRequested;

        public SorterView(AppContext context)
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
            //
            // 用 Grid（星列 + Auto 列）而不是 DockPanel：DockPanel 先量左侧子元素、
            // 后量右侧，窄窗口（导航折叠成 64px 后内容区约 650px 起）下右侧按钮组
            // 按自身期望宽度从右边缘展开，会与左侧标题重叠。星列先收缩换行、
            // Auto 列始终贴右，宽度不够时是「标题换行」而不是「按钮压标题」。
            Grid header = new Grid();
            header.Margin = new Thickness(0, space16, 0, space20);
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            StackPanel titles = new StackPanel();
            titles.Children.Add(Fluent.Title("素材整理"));
            titles.Children.Add(Fluent.Caption("按画面方向归类视频，按后缀归类图片，默认保留原素材"));
            Grid.SetColumn(titles, 0);
            header.Children.Add(titles);

            StackPanel actions = new StackPanel();
            actions.Orientation = Orientation.Horizontal;
            actions.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(actions, 1);
            // 三个按钮的语义必须分离（B05）：改造前「扫描」的实现体只有一行
            // OnPreview(sender, e)，与「预览」完全等价 —— 两个按钮做同一件事。
            // 现在：扫描 = 只读枚举 + 分组统计（不写任何文件）；预览 = 扫描 + 生成 CSV
            // 报告（让用户看到「将要复制到哪里」），但不复制任何文件。
            _scanButton = Fluent.Button("扫描", false, false, false);
            _scanButton.Click += OnScan;
            AutomationProperties.SetName(_scanButton, "扫描素材目录");
            Button previewButton = Fluent.Button("预览", false, false, false);
            previewButton.Click += OnPreviewClick;
            AutomationProperties.SetName(previewButton, "预览分组结果");
            _runButton = Fluent.Button("开始整理", true, false, false);
            _runButton.Click += OnRun;
            AutomationProperties.SetName(_runButton, "开始整理素材");
            // 取消按钮：服务层的取消链路本来就是完整的（RunAccurate / Preview 轮询
            // isCancelled，RunNative 逐文件轮询），缺的只是 UI 侧从来没把
            // _cancelRequested 置 true，也没有入口。初始禁用，SetBusy(true) 时启用。
            _cancelButton = Fluent.Button("取消", false, true, false);
            _cancelButton.IsEnabled = false;
            _cancelButton.Click += OnCancel;
            AutomationProperties.SetName(_cancelButton, "取消当前任务");
            // 按钮间距读 Space.ControlGap：StackPanel 没有间距属性，除首个外逐个补
            // 左边距（契约 §4 控件间距 8）。高度不覆写——隐式 Button 样式已按
            // Size.ButtonHeight=32 设置，主操作（开始整理）是唯一 accent 按钮。
            previewButton.Margin = new Thickness(gapControl, 0, 0, 0);
            _runButton.Margin = new Thickness(gapControl, 0, 0, 0);
            _cancelButton.Margin = new Thickness(gapControl, 0, 0, 0);
            actions.Children.Add(_scanButton);
            actions.Children.Add(previewButton);
            actions.Children.Add(_runButton);
            actions.Children.Add(_cancelButton);
            header.Children.Add(actions);
            root.Children.Add(header);

            // 拖放区
            _drop = BuildDropArea();
            AutomationProperties.SetName(_drop, "选择或拖入素材目录");
            root.Children.Add(_drop);
            _pathText = Fluent.Mono(string.Empty);
            _pathText.Margin = new Thickness(0, gapControl, 0, 0);
            root.Children.Add(_pathText);

            // 统计
            Grid stats = new Grid();
            // 上下都留 Space.CardGap：下方必须有，否则统计卡会紧贴下一张卡片
            //（StatShell 自身无 Margin，而 CardShell 只有 Margin="0,0,0,16"，
            //  两者的下边距都不作用在这一段上，卡片之间会贴成 0 间距）。
            stats.Margin = new Thickness(0, gapCard, 0, gapCard);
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
            // 三张统计卡之间的缝隙读 Space.ControlGap（8）：Star 列本身不含间距，
            // 容器又是 Grid 没有间距属性，只能在卡片的 Margin 上补。
            totalCard.Margin = new Thickness(0, 0, gapControl, 0);
            reviewCard.Margin = new Thickness(gapControl, 0, gapControl, 0);
            groupCard.Margin = new Thickness(gapControl, 0, 0, 0);
            stats.Children.Add(totalCard);
            stats.Children.Add(reviewCard);
            stats.Children.Add(groupCard);
            root.Children.Add(stats);

            // 选项
            Grid options = new Grid();
            options.Margin = new Thickness(0, gapControl, 0, 0);
            options.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            options.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            StackPanel left = new StackPanel();
            left.Margin = new Thickness(0, 0, gapCard, 0);
            // 识别模式只有两个互斥选项且都很短 —— 用分段控件（轨 A 的 Segmented），
            // 不用下拉：原型就是这么画的，且平铺比下拉少一次点击、当前值一眼可见。
            // 样式（Segmented / SegmentItem）在 Controls.xaml 里本来就定义好了，
            // 之前这里是 new ComboBox()，等于这套样式一直没人用。
            _mode = Fluent.SegmentedListBox(new string[] { "快速", "准确" }, 1);
            _mode.SelectionChanged += OnOptionChanged;
            AutomationProperties.SetName(_mode, "识别模式");
            // 说明按当前模式与依赖动态更新。
            // Fluent.Row 的说明只收字符串，所以按与 Fluent.Stat 相同的结构化契约取出
            // 它内部的说明 TextBlock（Border.Child = Grid，Grid.Children[0] = 文本 StackPanel，
            // Children[1] = 说明 TextBlock），在 LoadSettings 里按探测结果改写文案。
            Border modeRow = Fluent.Row("识别模式", "准确模式全量核查；快速模式按元数据归类", _mode);
            _modeHint = (TextBlock)((StackPanel)((Grid)modeRow.Child).Children[0]).Children[1];
            left.Children.Add(modeRow);
            _workers = new TextBox();
            _workers.Width = 80;
            _workers.TextChanged += OnWorkersChanged;
            AutomationProperties.SetName(_workers, "并发数");
            left.Children.Add(Fluent.Row("并发数", "范围 1–32；机械硬盘建议 4–8", _workers));

            StackPanel right = new StackPanel();
            right.Margin = new Thickness(gapCard, 0, 0, 0);
            _groupMode = BuildCombo(new string[] { "自动识别日期文件夹", "整个选中目录一组", "按日期分组" });
            _groupMode.SelectionChanged += OnOptionChanged;
            AutomationProperties.SetName(_groupMode, "分组方式");
            right.Children.Add(Fluent.Row("分组方式", "输出目录形如 2667横版素材，导入剪辑软件更好认", _groupMode));
            _samples = BuildCombo(new string[] { "3 帧", "5 帧", "8 帧", "10 帧" });
            _samples.SelectionChanged += OnOptionChanged;
            AutomationProperties.SetName(_samples, "抽帧数");
            right.Children.Add(Fluent.Row("抽帧数", "准确模式对每条视频抽帧；快速模式不抽帧", _samples));

            Grid.SetColumn(left, 0);
            Grid.SetColumn(right, 1);
            options.Children.Add(left);
            options.Children.Add(right);

            StackPanel optionBody = new StackPanel();
            optionBody.Children.Add(options);
            _deleteOriginals = new CheckBox();
            _deleteOriginals.Click += OnOptionChanged;
            AutomationProperties.SetName(_deleteOriginals, "整理后删除原位置素材");
            optionBody.Children.Add(Fluent.Row("整理后删除原位置素材",
                "未勾选：分类副本成功后原件移入批次“原素材”；勾选则沿用现有删除流程，需人工确认的原件始终原地保留", _deleteOriginals));
            root.Children.Add(Fluent.Card("整理选项", "修改后立即生效", optionBody));

            // 结果表
            _table = BuildTable();
            // 空状态（DESIGN-SPEC §3.1）：表格区在没有数据时不能是一片空白，
            // 要显示「尚未扫描。选择目录后点击「扫描」」，且不使用插画。
            // 做法是把表格与空态文案叠在同一个 Grid 里，设置 ItemsSource 的地方
            // 同步切换可见性（见 UpdateEmptyState）。
            _emptyHint = Fluent.Caption("尚未扫描。选择目录后点击「扫描」");
            _emptyHint.HorizontalAlignment = HorizontalAlignment.Center;
            _emptyHint.VerticalAlignment = VerticalAlignment.Center;
            _emptyHint.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text.Tertiary");
            Grid tableArea = new Grid();
            tableArea.Children.Add(_table);
            tableArea.Children.Add(_emptyHint);
            StackPanel tableBody = new StackPanel();
            tableBody.Children.Add(tableArea);
            _progress = new ProgressBar();
            // 与表格之间的行距读 Space.RowGap（12）；底部 6 无对应令牌，保留字面值。
            _progress.Margin = new Thickness(0, gapRow, 0, 6);
            // 进度条高度读 Size.ProgressHeight 令牌（4，Win11 基线：4px 圆角槽）。
            _progress.Height = Fluent.TokenDouble("Size.ProgressHeight", 4);
            _progress.Maximum = 100;
            tableBody.Children.Add(_progress);
            _progressText = Fluent.Caption("就绪");
            Fluent.Style(_progressText, Fluent.StyleProgressStatus);
            tableBody.Children.Add(_progressText);
            tableBody.Children.Add(BuildUndoButton());
            root.Children.Add(Fluent.Card("扫描结果", "按分组统计", tableBody));

            // 日志区：套轨 A 的 LogView（等宽、卡片描边、圆角、Auto 滚动）。
            // 保留 TextBox 而不是换 RichTextBox —— 这一页的日志不需要按级别着色，
            // TextBox 的 AppendText/ScrollToEnd 更省事。
            _log = new TextBox();
            Fluent.Style(_log, Fluent.StyleLogBox);
            _log.IsReadOnly = true;
            _log.AcceptsReturn = true;
            // 用 MinHeight 而不是固定 Height（DESIGN-SPEC §5.3：文本缩放到 200% 不截断，
            // 禁固定高度）；高度直接读 Size.LogHeight 令牌，取不到才回落 132。
            _log.MinHeight = Fluent.TokenDouble("Size.LogHeight", 132);
            _log.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            _log.TextWrapping = TextWrapping.Wrap;
            _log.Text = "等待任务…";
            AutomationProperties.SetName(_log, "运行日志");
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
            // 初始无数据，表格区显示空态文案。
            UpdateEmptyState();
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
            // 图标与文案的间距读 Space.8（8）：本方法是静态的，拿不到构造函数里
            // 的局部令牌变量，直接内联读取，语义不变。
            iconBox.Margin = new Thickness(0, 0, 0, Fluent.TokenDouble("Space.8", 8));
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
                e.Handled = true;
                string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files == null || files.Length != 1)
                {
                    AppendLog("每次只能拖入一个目录。");
                    return;
                }
                TryAcceptRoot(files[0], true);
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
            // MinHeight 而非固定 Height（DESIGN-SPEC §5.3：文本缩放到 200% 不截断，禁固定高度）。
            // 固定 180 在大字号下会把表格内容裁掉。
            list.MinHeight = 180;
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
            _workers.Text = Math.Max(1, Math.Min(options.Workers, 32)).ToString();
            _mode.SelectedIndex = options.OrientationMode == 1 ? 1 : 0;
            _groupMode.SelectedIndex = options.GroupMode;
            _samples.SelectedIndex = options.AccurateSamples == 3 ? 0 : options.AccurateSamples == 8 ? 2 : options.AccurateSamples == 10 ? 3 : 1;
            _deleteOriginals.IsChecked = options.DeleteOriginalsAfterVerify;
            SetRoot(options.LastRoot);
            UpdateModeHint();
        }

        private void UpdateModeHint()
        {
            if (_modeHint == null) return;
            bool accurateReady = _context.Python != null && _context.Python.Found
                && _context.Ffprobe != null && _context.Ffprobe.Found;
            _modeHint.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text.Secondary");
            if (_mode.SelectedIndex != 1)
            {
                _modeHint.Text = "按元数据直接归类，不核查内容；画面与元数据矛盾时可能分错";
            }
            else if (accurateReady)
            {
                _modeHint.Text = "全部视频抽帧核查；内容明确且与元数据一致才归类，否则原位待确认；核查不可用时回退全人工";
            }
            else
            {
                _modeHint.Text = "准确模式内容核查不可用，回退为视频全人工确认，原位保留；缺少 Python 或 ffprobe";
                _modeHint.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Warning");
            }
        }

        /// <summary>
        /// 按当前表格数据切换空态文案的可见性（DESIGN-SPEC §3.1）。
        /// ItemsSource 为空或没有行时显示「尚未扫描…」，否则折叠。
        /// </summary>
        private void UpdateEmptyState()
        {
            bool empty = _table.Items.Count == 0;
            _emptyHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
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
            UpdateModeHint();
        }

        private void OnWorkersChanged(object sender, TextChangedEventArgs e)
        {
            int value;
            if (int.TryParse(_workers.Text, out value) && value >= 1 && value <= 32)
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
            // 2026-10-19：改用系统「通用文件对话框」(IFileOpenDialog + FOS_PICKFOLDERS)。
            // 原来的 WinForms FolderBrowserDialog 在 Win11 上会弹出 XP/7 那套树形选择器，
            // 地址栏、搜索、深色模式全都没有 —— 是整页最不像 Win11 的一处。
            string picked = Dialogs.FolderPicker.Pick("选择要整理的素材文件夹",
                _context.Settings.Sorter.LastRoot);
            if (!string.IsNullOrEmpty(picked)) TryAcceptRoot(picked, false);
        }

        public bool CanAcceptRoot(string path, out string reason)
        {
            reason = "当前任务尚未结束，请稍后拖入目录。";
            if (_busy) return false;
            reason = "请拖入一个存在且可访问的素材目录。";
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(Path.GetFullPath(path))) return false;
            }
            catch (Exception) { return false; }
            reason = string.Empty;
            return true;
        }

        /// <summary>选根与拖放共用入口；自动动作仅为只读扫描。</summary>
        public bool TryAcceptRoot(string path, bool startScan)
        {
            string reason;
            if (!CanAcceptRoot(path, out reason))
            {
                AppendLog(reason);
                MainWindow.Instance.ShowToast(reason);
                return false;
            }
            SetRoot(Path.GetFullPath(path));
            _table.ItemsSource = null;
            _statTotal.Text = _statReview.Text = _statGroups.Text = "0";
            UpdateEmptyState();
            if (startScan) OnScan(null, null);
            return true;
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

        /// <summary>
        /// 扫描：只读枚举 + 分组统计，<b>不写任何文件</b>（就是 SorterService.Scan）。
        /// 改造前它与「预览」是同一个实现体（OnScan 只有一行 OnPreview(sender, e)），
        /// 两个按钮行为完全一致；现在按语义分开。
        /// </summary>
        private void OnScan(object sender, RoutedEventArgs e)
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
            SorterOptions options = Snapshot(_context.Settings.Sorter);
            var ffprobe = _context.Ffprobe;

            // 不确定态：模板（Controls.xaml 的 ProgressBar）早就有这个能力
            // —— IsIndeterminate=True 时切到 Scan 层播三档 GradientStop 动画，
            // 只是视图从未启用过，扫描阶段一直显示停在 0% 的确定态进度条。
            // 扫描是枚举 + 探测，没有可预估的总量，所以用不确定态。
            _progress.IsIndeterminate = true;

            Task.Factory.StartNew(delegate
            {
                // 未观察的 Task 异常不会冒泡到 DispatcherUnhandledException：委托体里不套
                // try/catch 的话，Scan 一旦抛（目录被删 / 无权限、Parallel.For 的
                // AggregateException、文件枚举 IO 异常等），SetBusy(false) 就永远执行不到 ——
                // 「扫描 / 开始整理」按钮永久灰掉，而日志里一个字都不会有。必须在这里兜住。
                try
                {
                    ScanSummary summary = _context.Sorter.Scan(root, options, _context.Python, ffprobe,
                        delegate(string line)
                        {
                            Dispatcher.BeginInvoke(new Action(delegate { AppendLog(line); }));
                        },
                        delegate(SortProgress p)
                        {
                            Dispatcher.BeginInvoke(new Action(delegate
                            {
                                if (!string.Equals(root, _context.Settings.Sorter.LastRoot, StringComparison.OrdinalIgnoreCase)) return;
                                _progressText.Text = p.Message;
                            }));
                        },
                        delegate { return _cancelRequested; });
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        if (!string.Equals(root, _context.Settings.Sorter.LastRoot, StringComparison.OrdinalIgnoreCase)) return;
                        _table.ItemsSource = summary.Groups;
                        UpdateEmptyState();
                        _statTotal.Text = summary.TotalFiles.ToString();
                        _statReview.Text = summary.ReviewCount.ToString();
                        _statGroups.Text = summary.Groups.Count.ToString();
                        _progress.IsIndeterminate = false;
                        _progress.Value = 0;
                        _progressText.Text = string.IsNullOrEmpty(summary.Message)
                            ? "扫描完成：" + summary.TotalFiles + " 个文件"
                            : summary.Message;
                        AppendLog("扫描完成：" + summary.TotalFiles + " 个文件，" + summary.Groups.Count + " 个分组。");
                        MainWindow.Instance.ShowToast("扫描完成 · " + summary.TotalFiles + " 个文件");
                    }));
                }
                catch (OperationCanceledException)
                {
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        AppendLog("扫描已取消。");
                        _progress.IsIndeterminate = false;
                        _progressText.Text = "已取消";
                    }));
                }
                catch (Exception ex)
                {
                    AppLog.Error("Sorter", "扫描失败。", ex);
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        AppendLog("扫描失败：" + ex.Message);
                        _progress.IsIndeterminate = false;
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

        /// <summary>
        /// 预览：扫描 + 生成 CSV 报告（让用户在执行前看到「将要复制到哪里」），
        /// 但<b>不复制任何文件</b>。与「扫描」的区别就是多了这份报告。
        /// </summary>
        private void OnPreviewClick(object sender, RoutedEventArgs e)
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
            SorterOptions options = Snapshot(_context.Settings.Sorter);
            var ffprobe = _context.Ffprobe;

            // 与扫描同理：预览也是枚举 + 探测，没有可预估的总量，用不确定态。
            _progress.IsIndeterminate = true;

            Task.Factory.StartNew(delegate
            {
                // 与 OnScan 同理：委托体必须自带 try/catch，否则异常会让 SetBusy(false)
                // 永远执行不到，按钮永久灰掉且日志里没有任何线索。
                try
                {
                    SortResult result = _context.Sorter.Preview(
                        root, options, _context.Python, ffprobe,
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
                        if (!string.Equals(root, _context.Settings.Sorter.LastRoot, StringComparison.OrdinalIgnoreCase)) return;
                        _progress.IsIndeterminate = false;
                        _progress.Value = 0;
                        _progressText.Text = result.Message;
                        AppendLog(result.Message);
                        if (!string.IsNullOrEmpty(result.ReportPath))
                        {
                            AppendLog("报告：" + result.ReportPath);
                            MainWindow.Instance.ShowToast("预览完成 · 报告：" + result.ReportPath);
                        }
                        else
                        {
                            MainWindow.Instance.ShowToast("预览完成");
                        }
                    }));
                }
                catch (OperationCanceledException)
                {
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        AppendLog("预览已取消。");
                        _progress.IsIndeterminate = false;
                        _progressText.Text = "已取消";
                    }));
                }
                catch (Exception ex)
                {
                    AppLog.Error("Sorter", "预览失败。", ex);
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        AppendLog("预览失败：" + ex.Message);
                        _progress.IsIndeterminate = false;
                        _progressText.Text = "预览失败";
                    }));
                }
                finally
                {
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
            SorterOptions options = Snapshot(_context.Settings.Sorter);

            // 整理有明确的总文件数，用确定态进度条（与扫描/预览的不确定态相对）。
            _progress.IsIndeterminate = false;

            Task.Factory.StartNew(delegate
            {
                // 未观察的 Task 异常不会冒泡到 DispatcherUnhandledException：委托体里不套
                // try/catch 的话，Run 一旦抛（复制 / 校验 / 删除原件时的文件 IO 异常、
                // Directory.CreateDirectory、Parallel.For 的 AggregateException 等），
                // SetBusy(false) 就永远执行不到 —— 按钮永久灰掉，日志里一个字都不会有。
                // 必须在这里兜住（注意：这里是「整理」，与扫描/预览是两处独立的任务）。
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
                        if (!string.Equals(root, _context.Settings.Sorter.LastRoot, StringComparison.OrdinalIgnoreCase)) return;
                        AppendLog(result.Message);
                        if (!string.IsNullOrEmpty(result.ReportPath)) AppendLog("报告：" + result.ReportPath);
                        _progressText.Text = result.Message;
                        // Toast 宽度有限（Size.ToastMinWidth 260 / MaxWidth 420），
                        // 完整结果已经在进度文案和日志里，这里只给一句结论
                        MainWindow.Instance.ShowToast(ToastBrief(result.Message, 28));
                    }));
                }
                catch (OperationCanceledException)
                {
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        AppendLog("整理已取消。");
                        _progressText.Text = "已取消";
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
                    // 取消和异常也可能已经搬过部分素材，最近记录不能只在成功时保存。
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        RememberLastSortManifest();
                        SetBusy(false);
                    }));
                }
            });
        }

        /// <summary>
        /// 取消当前任务。改造前服务层的取消链路是完整的（RunAccurate / Preview 轮询
        /// isCancelled 并 process.Kill()，RunNative 逐文件轮询），但 UI 层从未把
        /// _cancelRequested 置 true，也没有入口 —— 整条链路不可达。这里补上入口：
        /// 服务层返回 Message = "已取消。"，finally 里照常恢复 UI（B06），无需额外处理。
        /// </summary>
        private void OnCancel(object sender, RoutedEventArgs e)
        {
            // UI 线程写、后台线程读。字段是 volatile，保证后台能立刻看到这次写入。
            _cancelRequested = true;
            _progressText.Text = "正在取消…";
            AppendLog("已请求取消，等待当前文件处理结束…");
        }

        /// <summary>
        /// 进后台前做值快照：options 是 _context.Settings.Sorter 的引用，
        /// 而 UI 线程仍可能在后台任务运行期间改它（OnOptionChanged / OnWorkersChanged），
        /// 那样后台会读到半新半旧的配置。
        ///
        /// SorterOptions 定义在 Core\Settings\AppSettings.cs（不属于本页），
        /// 不能给它加 Clone()，所以在这里逐字段拷一份新的。
        /// </summary>
        private static SorterOptions Snapshot(SorterOptions options)
        {
            SorterOptions snapshot = new SorterOptions();
            snapshot.OrientationMode = options.OrientationMode;
            snapshot.GroupMode = options.GroupMode;
            snapshot.Workers = Math.Max(1, Math.Min(options.Workers, 32));
            snapshot.AccurateSamples = options.AccurateSamples;
            snapshot.DeleteOriginalsAfterVerify = options.DeleteOriginalsAfterVerify;
            snapshot.LastRoot = options.LastRoot;
            return snapshot;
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
            UpdateUndoButton();
            // 忙碌时启用取消；空闲时禁用并复位取消标志，避免上一轮的取消请求
            // 泄漏到下一次任务（否则新一轮一启动就会被立刻取消）。
            _cancelButton.IsEnabled = busy;
            if (!busy) _cancelRequested = false;
        }

        private void AppendLog(string line)
        {
            if (string.IsNullOrEmpty(line)) return;
            if (_mode.SelectedIndex == 1 && (line.Contains("accurate_unavailable_review")
                || line.Contains("准确模式内容核查不可用")))
            {
                _modeHint.Text = "准确模式内容核查不可用，已回退人工确认；受影响视频原位保留，原因见日志";
                _modeHint.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Warning");
            }
            if (_log.Text == "等待任务…") _log.Text = string.Empty;
            _log.AppendText(line + Environment.NewLine);
            _log.ScrollToEnd();
        }
    }
}
