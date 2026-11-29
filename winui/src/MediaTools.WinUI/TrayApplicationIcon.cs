#nullable enable

using System;
using System.Drawing;
using System.IO;
using System.Windows.Input;
using H.NotifyIcon;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;

namespace MediaTools.WinUI
{
    /// <summary>只适配成熟托盘库；消息窗、Explorer 重建、菜单与 DPI 由库负责。</summary>
    internal sealed class TrayApplicationIcon : IDisposable
    {
        private readonly TaskbarIcon _tray;
        private readonly Icon _image;
        internal bool IsAvailable => !_tray.IsDisposed && _tray.IsCreated;

        internal TrayApplicationIcon(DispatcherQueue queue, Action show, Action exit)
        {
            var showCommand = new TrayCommand(() => queue.TryEnqueue(() => show()));
            var exitCommand = new TrayCommand(() => queue.TryEnqueue(() => exit()));
            var menu = new MenuFlyout();
            // PopupMenu 模式按 Command 转接，不能只挂 Click 事件。
            menu.Items.Add(new MenuFlyoutItem { Text = "显示主窗口", Command = showCommand });
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(new MenuFlyoutItem { Text = "退出", Command = exitCommand });
            _image = new Icon(Path.Combine(AppContext.BaseDirectory, "Assets", "MediaTools.ico"));
            _tray = new TaskbarIcon
            {
                Id = new Guid("36676754-123C-4A4A-B0B0-3A8BEE33E66B"),
                ToolTipText = "素材工作台",
                Icon = _image,
                ContextMenuMode = ContextMenuMode.PopupMenu,
                ContextFlyout = menu,
                DoubleClickCommand = showCommand
            };
            try
            {
                _tray.ForceCreate(enablesEfficiencyMode: false);
                if (!IsAvailable) throw new InvalidOperationException("系统托盘图标未创建，主窗口将保持显示。");
            }
            catch
            {
                _tray.Dispose();
                _image.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            _tray.Dispose();
            _image.Dispose();
        }

        private sealed class TrayCommand : ICommand
        {
            private readonly Action _execute;
            internal TrayCommand(Action execute) => _execute = execute;
            public bool CanExecute(object? parameter) => true;
            public void Execute(object? parameter) => _execute();
            public event EventHandler? CanExecuteChanged { add { } remove { } }
        }
    }
}
