using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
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
        private readonly Border _drop;
        private readonly TextBlock _statTotal;
        private readonly TextBlock _statReview;
        private readonly TextBlock _statGroups;
        private readonly ComboBox _mode;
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
            DockPanel header = new DockPanel();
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
            _pathText = Fluent.Caption(string.Empty);
            _pathText.Margin = new Thickness(0, 8, 0, 0);
            root.Children.Add(_pathText);

            // 统计
            Grid stats = new Grid();
            stats.Margin = new Thickness(0, 16, 0, 0);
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
            _mode = BuildCombo(new string[] { "快速（元数据）", "准确（抽帧）" });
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
            tableBody.Children.Add(_progressText);
            root.Children.Add(Fluent.Card("扫描结果", "按分组统计", tableBody));

            // 日志
            _log = new TextBox();
            _log.IsReadOnly = true;
            _log.AcceptsReturn = true;
            _log.Height = 132;
            _log.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            _log.FontFamily = new System.Windows.Media.FontFamily("Cascadia Mono, Consolas");
            _log.FontSize = 12;
            _log.Text = "等待任务…";
            root.Children.Add(Fluent.Card("运行日志", "同时写入 CSV 报告", _log));

            scroll.Content = root;
            Content = scroll;

            LoadSettings();
        }

        private Border BuildDropArea()
        {
            Border drop = new Border();
            drop.CornerRadius = new CornerRadius(Fluent.RadiusCard);
            drop.BorderThickness = new Thickness(1.5);
            drop.BorderBrush = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0xD1, 0xD1, 0xD1));
            drop.Padding = new Thickness(24, 32, 24, 32);
            drop.AllowDrop = true;
            drop.Cursor = System.Windows.Input.Cursors.Hand;

            StackPanel content = new StackPanel();
            TextBlock main = Fluent.Text("把素材文件夹拖到这里", 14, false, true);
            main.HorizontalAlignment = HorizontalAlignment.Center;
            TextBlock sub = Fluent.Caption("或点击选择目录 · 支持视频与 20 种图片 / RAW 格式");
            sub.HorizontalAlignment = HorizontalAlignment.Center;
            content.Children.Add(main);
            content.Children.Add(sub);
            drop.Child = content;

            drop.MouseLeftButtonUp += delegate { BrowseFolder(); };
            drop.DragEnter += delegate(object sender, DragEventArgs e)
            {
                e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
                drop.SetResourceReference(Border.BorderBrushProperty, ThemeKeys.AccentFillSolid);
                e.Handled = true;
            };
            drop.Drop += delegate(object sender, DragEventArgs e)
            {
                drop.SetResourceReference(Border.BorderBrushProperty, ThemeKeys.ControlStroke);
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

        private static ComboBox BuildCombo(string[] items)
        {
            ComboBox combo = new ComboBox();
            combo.MinWidth = 180;
            foreach (string item in items) combo.Items.Add(item);
            combo.SelectedIndex = 0;
            return combo;
        }

        private static ListView BuildTable()
        {
            ListView list = new ListView();
            GridView view = new GridView();
            view.Columns.Add(new GridViewColumn { Header = "分组", Width = 140, DisplayMemberBinding = new System.Windows.Data.Binding("Name") });
            view.Columns.Add(new GridViewColumn { Header = "视频", Width = 60, DisplayMemberBinding = new System.Windows.Data.Binding("VideoCount") });
            view.Columns.Add(new GridViewColumn { Header = "横版", Width = 60, DisplayMemberBinding = new System.Windows.Data.Binding("Horizontal") });
            view.Columns.Add(new GridViewColumn { Header = "竖版", Width = 60, DisplayMemberBinding = new System.Windows.Data.Binding("Vertical") });
            view.Columns.Add(new GridViewColumn { Header = "方版", Width = 60, DisplayMemberBinding = new System.Windows.Data.Binding("Square") });
            view.Columns.Add(new GridViewColumn { Header = "图片", Width = 60, DisplayMemberBinding = new System.Windows.Data.Binding("ImageCount") });
            view.Columns.Add(new GridViewColumn { Header = "无法识别", Width = 80, DisplayMemberBinding = new System.Windows.Data.Binding("Unknown") });
            view.Columns.Add(new GridViewColumn { Header = "状态", Width = 100, DisplayMemberBinding = new System.Windows.Data.Binding("Status") });
            list.View = view;
            list.Height = 180;
            return list;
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
            if (_context.Save != null) _context.Save();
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
                _context.Settings.Sorter.Workers = value;
                if (_context.Save != null) _context.Save();
            }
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
                    SetBusy(false);
                }));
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
                    SetBusy(false);
                }));
            });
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
