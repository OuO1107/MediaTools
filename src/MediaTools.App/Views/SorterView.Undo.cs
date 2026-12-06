using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MediaTools.App.Dialogs;
using MediaTools.Core.Logging;
using MediaTools.Core.Theme;
using MediaTools.Modules.Sorter;

namespace MediaTools.App.Views
{
    public partial class SorterView
    {
        private Button _undoButton;

        // 仅接一个普通按钮，不为即将弃用的 WPF 页面另做布局或视觉施工。
        private Button BuildUndoButton()
        {
            _undoButton = Fluent.Button("撤销上次整理", false, false, false);
            _undoButton.HorizontalAlignment = HorizontalAlignment.Left;
            _undoButton.Margin = new Thickness(0, Fluent.TokenDouble("Space.ControlGap", 8), 0, 0);
            _undoButton.ToolTip = "先检查最近批次的全部记录；文件缺失、内容变化或原位置冲突时停止，不覆盖文件";
            AutomationProperties.SetName(_undoButton, "撤销上次整理");
            _undoButton.Click += OnUndo;
            UpdateUndoButton();
            return _undoButton;
        }

        private void UpdateUndoButton()
        {
            if (_undoButton != null)
                _undoButton.IsEnabled = !_busy && !string.IsNullOrWhiteSpace(_context.Settings.Sorter.LastManifestPath);
        }

        private void RememberLastSortManifest()
        {
            string manifest = _context.Sorter.LastManifestPath;
            if (string.IsNullOrWhiteSpace(manifest)) return;
            _context.Settings.Sorter.LastManifestPath = manifest;
            _context.Save();
            AppendLog("整理记录：" + manifest);
        }

        private void OnUndo(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            string manifest = _context.Settings.Sorter.LastManifestPath;
            if (string.IsNullOrWhiteSpace(manifest)) return;
            if (!FluentDialog.Confirm("撤销上次整理",
                "将按最近一份整理记录恢复素材原路径，并清理本批次新建的分类副本。\n"
                + "会先检查全部记录；文件缺失、内容变化或原位置重名时停止，不覆盖任何文件。\n\n"
                + "记录：" + manifest, "撤销整理", "取消", DialogKind.Warning)) return;

            SetBusy(true);
            _cancelRequested = false;
            _progress.IsIndeterminate = true;
            _progressText.Text = "正在检查整理记录…";
            Task.Run(delegate
            {
                try
                {
                    SortUndoResult result = new SortUndoService().Undo(manifest,
                        delegate(string line)
                        {
                            Dispatcher.BeginInvoke(new Action(delegate { AppendLog(line); }));
                        }, delegate { return _cancelRequested; });
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        _progressText.Text = result.Message;
                        AppendLog(result.Message);
                        if (result.Success)
                        {
                            // 旧分组结果不再代表磁盘现状，交回空态等下一次扫描。
                            _table.ItemsSource = null;
                            _statTotal.Text = "0";
                            _statReview.Text = "0";
                            _statGroups.Text = "0";
                            UpdateEmptyState();
                        }
                        if (MainWindow.Instance != null)
                            MainWindow.Instance.ShowToast(ToastBrief(result.Message, 28));
                    }));
                }
                catch (Exception ex)
                {
                    AppLog.Error("Sorter", "撤销整理失败。", ex);
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        _progressText.Text = "撤销已停止：" + ex.Message;
                        AppendLog(_progressText.Text);
                    }));
                }
                finally
                {
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        _progress.IsIndeterminate = false;
                        _progress.Value = 0;
                        SetBusy(false);
                    }));
                }
            });
        }
    }
}
