#nullable enable

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using VirtualKey = global::Windows.System.VirtualKey;
using global::Windows.UI.Core;

namespace MediaTools.WinUI;

/// <summary>后续阶段可用真实发现结果替换自己的命令组，不放演示草稿。</summary>
internal sealed record StudioCommand(string Group, string Title, Action Execute, string Keywords = "", string AutomationKey = "", string AutomationId = "", string AutomationName = "") : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public string Icon => Group == "页面" ? "\uE80F" : Group.Contains("草稿", StringComparison.Ordinal) ? "\uE714" : Group == "快捷目录" ? "\uE8B7" : "\uE768";
    public Visibility GroupVisibility { get; init; } = Visibility.Collapsed;
    private Visibility _returnVisibility = Visibility.Collapsed;
    public Visibility ReturnVisibility
    {
        get => _returnVisibility;
        set { if (_returnVisibility == value) return; _returnVisibility = value; PropertyChanged?.Invoke(this, new(nameof(ReturnVisibility))); }
    }
    public override string ToString() => Title;
}

public sealed partial class MainWindow
{
    private readonly Dictionary<string, StudioCommand[]> _commandProviders = new();
    private Control? _previousFocus;

    private void InstallKeyboard()
    {
        CommandResults.SelectionChanged += OnCommandSelectionChanged;
        // 不依赖 ListView 的 ItemClick：容器一旦被重建，tap 手势就作废（鼠标点了既不开也不关的根因）。
        // 直接在最外层拿 Tapped（handledEventsToo），从命中元素向上找 ListViewItem 自己执行。
        CommandResults.AddHandler(UIElement.TappedEvent, new TappedEventHandler(OnCommandTapped), true);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAcceleratorKey(SearchTrigger, "Ctrl+K");
        var search = new KeyboardAccelerator { Key = VirtualKey.K, Modifiers = global::Windows.System.VirtualKeyModifiers.Control };
        search.Invoked += (_, args) =>
        {
            if (ContentFrame.Content is IStudioShortcutGuard { BlocksShellShortcuts: true }) return;
            if (IsEditing(FocusManager.GetFocusedElement(ShellRoot.XamlRoot) as DependencyObject)) return;
            OpenCommands(); args.Handled = true;
        };
        ShellRoot.KeyboardAccelerators.Add(search);
        ShellRoot.PreviewKeyDown += OnShellPreviewKeyDown;
        ShellRoot.GettingFocus += (_, args) =>
        {
            if (CommandOverlay.Visibility == Visibility.Visible && args.NewFocusedElement is DependencyObject target && !IsWithin(target, CommandOverlay))
                args.TrySetNewFocusedElement(CommandQuery);
        };
    }

    private static bool IsWithin(DependencyObject element, DependencyObject ancestor)
    {
        for (DependencyObject? current = element; current is not null; current = VisualTreeHelper.GetParent(current))
            if (current == ancestor) return true;
        return false;
    }

    internal static bool IsEditing(DependencyObject? element) => StudioInputFocus.IsEditing(element);

    private static bool KeyDown(VirtualKey key) => (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

    private const VirtualKey SlashKey = (VirtualKey)191;

    private void OnShellPreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        bool commandShortcut = args.Key == VirtualKey.K && KeyDown(VirtualKey.Control);
        bool helpShortcut = args.Key == SlashKey && KeyDown(VirtualKey.Control);
        if ((commandShortcut || helpShortcut) && args.KeyStatus.WasKeyDown) { args.Handled = true; return; }
        if (ShortcutOverlay.Visibility == Visibility.Visible)
        {
            if (args.Key == VirtualKey.Escape || helpShortcut) { CloseShortcuts(); args.Handled = true; }
            else if (commandShortcut) { CloseShortcuts(restoreFocus: false); OpenCommands(); args.Handled = true; }
            return;
        }
        if (CommandOverlay.Visibility == Visibility.Visible)
        {
            if (args.Key == VirtualKey.Escape || commandShortcut) { CloseCommands(); args.Handled = true; }
            return;
        }
        if (ContentFrame.Content is IStudioShortcutGuard { BlocksShellShortcuts: true }) return;
        if (IsEditing(FocusManager.GetFocusedElement(ShellRoot.XamlRoot) as DependencyObject)) return;
        if (helpShortcut || (args.Key == SlashKey && KeyDown(VirtualKey.Shift) && !KeyDown(VirtualKey.Control) && !KeyDown(VirtualKey.Menu)))
        {
            OpenShortcuts();
            args.Handled = true;
            return;
        }
        if (KeyDown(VirtualKey.Menu) && !KeyDown(VirtualKey.Control) && !KeyDown(VirtualKey.Shift))
        {
            int pageIndex = -1;
            if (args.Key >= VirtualKey.Number1 && args.Key <= VirtualKey.Number9)
                pageIndex = (int)args.Key - (int)VirtualKey.Number1;
            else if (args.Key == VirtualKey.Number0)
                pageIndex = 9;
            else if (args.Key == (VirtualKey)189)
                pageIndex = 10;
            if (pageIndex >= 0 && pageIndex < StudioPages.Order.Length)
            {
                NavigateTo(StudioPages.Order[pageIndex]); args.Handled = true;
            }
        }
    }

    internal void OpenShortcuts()
    {
        if (ShortcutOverlay.Visibility == Visibility.Visible) return;
        if (CommandOverlay.Visibility == Visibility.Visible) CloseCommands(restoreFocus: false);
        if (ContentFrame.Content is IStudioShortcutGuard { BlocksShellShortcuts: true }) return;
        _previousFocus = FocusManager.GetFocusedElement(ShellRoot.XamlRoot) as Control;
        Navigation.IsEnabled = false;
        ShortcutOverlay.Visibility = Visibility.Visible;
        double titleHeight = ShellRoot.RowDefinitions[0].Height.Value > 0 ? ShellRoot.RowDefinitions[0].Height.Value : 56;
        ShortcutPanel.Margin = new Thickness(20, Math.Max(titleHeight + 16, Math.Clamp(ShellRoot.ActualHeight * .09, 28, 96)), 20, 28);
        UpdateTitleBarRegions();
    }

    private void OnShortcutCloseClick(object sender, RoutedEventArgs args) => CloseShortcuts();

    private void OnShortcutBackdropTapped(object sender, TappedRoutedEventArgs args)
    {
        if (args.OriginalSource is DependencyObject target && !IsWithin(target, ShortcutPanel)) CloseShortcuts();
        args.Handled = true;
    }

    private void CloseShortcuts(bool restoreFocus = true)
    {
        if (ShortcutOverlay.Visibility != Visibility.Visible) return;
        ShortcutOverlay.Visibility = Visibility.Collapsed;
        Navigation.IsEnabled = true;
        UpdateTitleBarRegions();
        if (restoreFocus) _previousFocus?.Focus(FocusState.Programmatic);
        _previousFocus = null;
    }

    internal void ReplaceCommands(string provider, IEnumerable<StudioCommand> commands)
    {
        // 调用方在 UI 线程注册；执行前自行验证原业务页的忙碌/安全边界。
        _commandProviders[provider] = commands.ToArray();
        if (CommandOverlay.Visibility == Visibility.Visible) FilterCommands();
    }
    internal void RemoveCommands(string provider) { _commandProviders.Remove(provider); if (CommandOverlay.Visibility == Visibility.Visible) FilterCommands(); }

    private void OnSearchClick(object sender, RoutedEventArgs args) => OpenCommands();
    private void OpenCommands()
    {
        if (CommandOverlay.Visibility == Visibility.Visible) { CommandQuery.Focus(FocusState.Programmatic); return; }
        if (ContentFrame.Content is IStudioShortcutGuard { BlocksShellShortcuts: true }) return;
        _previousFocus = FocusManager.GetFocusedElement(ShellRoot.XamlRoot) as Control;
        Navigation.IsEnabled = false;
        CommandOverlay.Visibility = Visibility.Visible;
        MediaTools.Core.Logging.AppLog.Info("命令面板", "Ctrl+K / 搜索入口打开，原页=" + _currentPage);
        // 下限抬高到标题栏高度 + 16：面板首行结果不能被系统非客户区吃掉点击。
        double titleHeight = ShellRoot.RowDefinitions[0].Height.Value > 0 ? ShellRoot.RowDefinitions[0].Height.Value : 44;
        CommandPanel.Margin = new Thickness(16, Math.Max(titleHeight + 16, Math.Clamp(ShellRoot.ActualHeight * .11, 28, 110)), 16, 24);
        AnimateCommandPanel();
        CommandQuery.Text = string.Empty;
        FilterCommands();
        UpdateTitleBarRegions();
        CommandQuery.Focus(FocusState.Programmatic);
    }
    private void OnCommandCloseClick(object sender, RoutedEventArgs args) => CloseCommands();
    private void CloseCommands(bool restoreFocus = true)
    {
        if (_commandsClosing) return;
        _commandsClosing = true;
        try
        {
            CommandOverlay.Visibility = Visibility.Collapsed;
            Navigation.IsEnabled = true;
            UpdateTitleBarRegions();
            if (restoreFocus && _previousFocus?.Focus(FocusState.Programmatic) != true) SearchTrigger.Focus(FocusState.Programmatic);
            _previousFocus = null;
        }
        finally { _commandsClosing = false; }
    }
    private void OnCommandBackdropTapped(object sender, TappedRoutedEventArgs args)
    {
        if (args.OriginalSource is DependencyObject target && !IsWithin(target, CommandPanel)) CloseCommands();
        args.Handled = true;
    }
    private void OnCommandQueryChanged(object sender, TextChangedEventArgs args)
    {
        if (CommandResults is not null) FilterCommands();
    }
    private void OnCommandTapped(object sender, TappedRoutedEventArgs args)
    {
        if (CommandOverlay.Visibility != Visibility.Visible) return;
        for (DependencyObject? current = args.OriginalSource as DependencyObject; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is not ListViewItem item) continue;
            int index = CommandResults.IndexFromContainer(item);
            // 命中条目即执行；滚动条、空白留白都不在 ListViewItem 内，不会被误当成命令。
            if (index >= 0 && index < CommandResults.Items.Count && CommandResults.Items[index] is StudioCommand command)
            {
                args.Handled = true;
                ExecuteCommand(command, "mouse/click");
            }
            return;
        }
    }
    private void OnCommandSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        // 只改当前行的 ↵ 标志；绝不重建 ItemsSource，否则 press/release 之间条目被换掉会吃掉鼠标点击。
        if (CommandResults.ItemsSource is not IEnumerable<StudioCommand> commands) return;
        int selected = CommandResults.SelectedIndex;
        int index = 0;
        foreach (StudioCommand command in commands)
            command.ReturnVisibility = index++ == selected ? Visibility.Visible : Visibility.Collapsed;
    }
    private void FilterCommands()
    {
        var commands = StudioPages.Order.Select(page => new StudioCommand("页面", StudioPages.Title(page), () => NavigateTo(page), page,
            "page:" + page)).ToList();
        commands.Add(new("操作", "切换深色 / 浅色", ToggleTheme, "theme dark light 外观 主题"));
        commands.Add(new("操作", "查看快捷键速查 (Ctrl+/)", OpenShortcuts, "shortcut help ? 快捷键 帮助"));
        commands.Add(new("操作", "切换 S-Log3 官方还原预览", () =>
        {
            if (NavigateTo("lut") && ContentFrame.Content is IStudioShellAction lut) lut.TryInvokeShellAction(StudioShellActions.ToggleSlog3Base);
        }, "slog3 lut 还原 灰片 rec709"));
        commands.Add(new("操作", "录制新的老板键", () =>
        {
            if (NavigateTo("bosskey") && ContentFrame.Content is IStudioShellAction boss) boss.TryInvokeShellAction(StudioShellActions.RecordBossKey);
        }, "热键 bosskey"));
        if (!global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
        {
            var snap = Host.Settings.Snapshot;
            void AddFolderCmd(string title, string path, string kw, string key)
            {
                if (!string.IsNullOrWhiteSpace(path) && System.IO.Directory.Exists(path))
                    commands.Add(new("快捷目录", title, () => OpenWorkspaceFolder(path), kw + " " + path, key));
            }
            AddFolderCmd("打开素材整理上次目录", snap.Sorter.LastRoot, "sorter folder 整理 目录", "dir:sorter");
            AddFolderCmd("打开剪映草稿目录", snap.Workspace.DraftRoot, "draft jianying timeline 草稿", "dir:draft");
            AddFolderCmd("打开 LUT 文件夹库", snap.Workspace.LutFolder, "lut cube 调色 目录", "dir:lut");
            AddFolderCmd("打开收卡目的地根目录", snap.Workspace.IngestDestinationRoot, "ingest card 收卡 目录", "dir:ingest");
            AddFolderCmd("打开格式转换输出目录", snap.FormatConvert.OutputDirectory, "convert format 格式 转换 输出 目录", "dir:convert");
        }
        commands.AddRange(_commandProviders.Values.SelectMany(value => value));
        string query = CommandQuery.Text.Trim();
        var filtered = commands.Where(c => c.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)
            || c.Keywords.Contains(query, StringComparison.OrdinalIgnoreCase)
            || c.AutomationKey.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        var visible = filtered.Select((command, index) => command with { GroupVisibility = index == 0 || filtered[index - 1].Group != command.Group ? Visibility.Visible : Visibility.Collapsed }).ToArray();
        for (int index = 0; index < visible.Length; index++)
        {
            string key = visible[index].AutomationKey.Length == 0
                ? string.Join("\n", visible[index].Group, visible[index].Title, visible[index].Keywords) : visible[index].AutomationKey;
            visible[index] = visible[index] with
            {
                AutomationId = Pages.StudioAutomationIds.ForStableKey("StudioCommandItem", key),
                AutomationName = visible[index].Title
            };
        }
        CommandResults.ItemsSource = visible;
        CommandResults.SelectedIndex = filtered.Length > 0 ? 0 : -1;
        CommandEmptyText.Visibility = filtered.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (CommandOverlay.Visibility == Visibility.Visible)
            MediaTools.Core.Logging.AppLog.Info("命令面板", $"搜索关键词={query} 命中数={filtered.Length}");
    }
    private void ExecuteCommand(StudioCommand command, string source)
    {
        if (CommandOverlay.Visibility != Visibility.Visible) return;
        MediaTools.Core.Logging.AppLog.Info("命令面板", $"执行来源={source} 目标={command.Title} 原页={_currentPage}");
        CloseCommands();
        try { command.Execute(); }
        catch (Exception error) { Host.ReportRuntimeFailure("命令执行失败。", error); ShowToast("操作未完成：" + error.Message); }
    }
    private void OnCommandQueryKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is VirtualKey.Down or VirtualKey.Up)
        {
            int count = CommandResults.Items.Count;
            if (count > 0)
            {
                CommandResults.SelectedIndex = (CommandResults.SelectedIndex + (args.Key == VirtualKey.Down ? 1 : count - 1)) % count;
                CommandResults.ScrollIntoView(CommandResults.SelectedItem);
            }
            args.Handled = true;
        }
        else OnCommandListKeyDown(sender, args);
    }
    private void OpenWorkspaceFolder(string path)
    {
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo(
                System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
            {
                UseShellExecute = false
            };
            start.ArgumentList.Add(path);
            System.Diagnostics.Process.Start(start)?.Dispose();
        }
        catch (Exception error)
        {
            ShowToast("无法打开目录：" + error.Message, ToastSeverity.Error);
        }
    }

    private void OnCommandListKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Enter && CommandResults.SelectedItem is StudioCommand command) { ExecuteCommand(command, "keyboard/enter"); args.Handled = true; }
        else if (args.Key == VirtualKey.Escape) { CloseCommands(); args.Handled = true; }
    }
}
