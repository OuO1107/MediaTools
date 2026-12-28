#nullable enable

using System;
using System.Collections.Generic;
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
            _image = LoadIcon();
            _tray = new TaskbarIcon
            {
                Id = TrayRegistrationId.FromExecutable(Environment.ProcessPath
                    ?? throw new InvalidOperationException("无法确定主程序路径，不能创建托盘标识。")),
                ToolTipText = "MediaTools",
                Icon = _image,
                ContextMenuMode = ContextMenuMode.PopupMenu,
                ContextFlyout = menu,
                LeftClickCommand = showCommand,
                NoLeftClickDelay = true,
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

        /// <summary>图标多重兜底：程序目录 → 上级目录 → 主程序 exe 自带图标，绝不依赖某个固定 .ico 是否随包发出。</summary>
        private static Icon LoadIcon()
        {
            foreach (string path in Candidates())
            {
                try
                {
                    if (!File.Exists(path)) continue;
                    return new Icon(path);
                }
                catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or OutOfMemoryException or NotSupportedException)
                { /* 坏图标文件不能让托盘整个不可用，继续下一个兜底。 */ }
            }
            // 最后一道：直接从本进程可执行文件的图标资源取，干净安装缺 Assets 目录时也能出图标。
            foreach (string? executable in new[] { Environment.ProcessPath, Path.ChangeExtension(Environment.ProcessPath, ".exe") })
            {
                try
                {
                    if (string.IsNullOrEmpty(executable) || !File.Exists(executable)) continue;
                    if (Icon.ExtractAssociatedIcon(executable) is Icon associated) return (Icon)associated.Clone();
                }
                catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
                { }
            }
            throw new InvalidOperationException("没有可用的托盘图标资源（程序目录与主程序 exe 图标均不可读）。");
        }

        private static IEnumerable<string> Candidates()
        {
            string baseDirectory = AppContext.BaseDirectory;
            yield return Path.Combine(baseDirectory, "Assets", "MediaTools.ico");
            yield return Path.Combine(baseDirectory, "MediaTools.ico");
            string? parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(baseDirectory));
            if (!string.IsNullOrEmpty(parent))
            {
                yield return Path.Combine(parent, "Assets", "MediaTools.ico");
                yield return Path.Combine(parent, "MediaTools.ico");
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
