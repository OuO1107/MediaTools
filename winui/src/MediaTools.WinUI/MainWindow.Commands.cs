#nullable enable

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using VirtualKey = global::Windows.System.VirtualKey;
using global::Windows.UI.Core;

namespace MediaTools.WinUI;

/// <summary>后续阶段可用真实发现结果替换自己的命令组，不放演示草稿。</summary>
internal sealed record StudioCommand(string Group, string Title, Action Execute, string Keywords = "") : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public string Icon => Group == "页面" ? "\uE80F" : Group.Contains("草稿", StringComparison.Ordinal) ? "\uE714" : "\uE768";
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
        CommandResults.PointerMoved += OnCommandPointerMoved;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAcceleratorKey(SearchTrigger, "Ctrl+K");
        var search = new KeyboardAccelerator { Key = VirtualKey.K, Modifiers = global::Windows.System.VirtualKeyModifiers.Control };
        search.Invoked += (_, args) =>
        {
            if (ContentFrame.Content is Pages.BossKeyPage { IsRecordingHotkey: true }) return;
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

    private static bool IsEditing(DependencyObject? element)
    {
        for (var current = element; current is not null; current = VisualTreeHelper.GetParent(current))
            if (current is TextBox or RichEditBox or PasswordBox or ComboBox or NumberBox or AutoSuggestBox) return true;
        return false;
    }

    private static bool KeyDown(VirtualKey key) => (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

    private void OnShellPreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (CommandOverlay.Visibility == Visibility.Visible)
        {
            if (args.Key == VirtualKey.Escape) { CloseCommands(); args.Handled = true; }
            return;
        }
        if (ContentFrame.Content is Pages.BossKeyPage { IsRecordingHotkey: true }) return;
        if (IsEditing(FocusManager.GetFocusedElement(ShellRoot.XamlRoot) as DependencyObject)) return;
        if (KeyDown(VirtualKey.Menu) && !KeyDown(VirtualKey.Control) && !KeyDown(VirtualKey.Shift)
            && args.Key >= VirtualKey.Number1 && args.Key <= VirtualKey.Number7)
        {
            NavigateTo(StudioPages.Order[(int)args.Key - (int)VirtualKey.Number1]); args.Handled = true;
        }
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
        if (ContentFrame.Content is Pages.BossKeyPage { IsRecordingHotkey: true }) return;
        _previousFocus = FocusManager.GetFocusedElement(ShellRoot.XamlRoot) as Control;
        Navigation.IsEnabled = false;
        CommandOverlay.Visibility = Visibility.Visible;
        CommandPanel.Margin = new Thickness(16, Math.Clamp(ShellRoot.ActualHeight * .11, 28, 110), 16, 24);
        AnimateCommandPanel();
        CommandQuery.Text = string.Empty;
        FilterCommands();
        UpdateTitleBarRegions();
        CommandQuery.Focus(FocusState.Programmatic);
    }
    private void CloseCommands()
    {
        CommandOverlay.Visibility = Visibility.Collapsed;
        Navigation.IsEnabled = true;
        UpdateTitleBarRegions();
        if (_previousFocus?.Focus(FocusState.Programmatic) != true) SearchTrigger.Focus(FocusState.Programmatic);
        _previousFocus = null;
    }
    private void OnCommandBackdropTapped(object sender, TappedRoutedEventArgs args)
    {
        if (ReferenceEquals(args.OriginalSource, CommandOverlay)) CloseCommands();
        args.Handled = true;
    }
    private void OnCommandQueryChanged(object sender, TextChangedEventArgs args)
    {
        if (CommandResults is not null) FilterCommands();
    }
    private void OnCommandPointerMoved(object sender, PointerRoutedEventArgs args)
    {
        for (DependencyObject? current = args.OriginalSource as DependencyObject; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is not ListViewItem item) continue;
            int index = CommandResults.IndexFromContainer(item);
            if (index >= 0 && index != CommandResults.SelectedIndex) CommandResults.SelectedIndex = index;
            return;
        }
    }
    private void OnCommandSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (CommandResults.ItemsSource is not IEnumerable<StudioCommand> commands) return;
        foreach (StudioCommand command in commands) command.ReturnVisibility = ReferenceEquals(command, CommandResults.SelectedItem) ? Visibility.Visible : Visibility.Collapsed;
    }
    private void FilterCommands()
    {
        var commands = StudioPages.Order.Select(page => new StudioCommand("页面", StudioPages.Title(page), () => NavigateTo(page), page)).ToList();
        commands.Add(new("操作", "切换深色 / 浅色", ToggleTheme, "theme"));
        commands.Add(new("操作", "录制新的老板键", () =>
        {
            if (NavigateTo("bosskey") && ContentFrame.Content is Pages.BossKeyPage boss) boss.RecordFromShell();
        }, "热键"));
        commands.AddRange(_commandProviders.Values.SelectMany(value => value));
        string query = CommandQuery.Text.Trim();
        var filtered = commands.Where(c => c.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) || c.Keywords.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        CommandResults.ItemsSource = filtered.Select((command, index) => command with { GroupVisibility = index == 0 || filtered[index - 1].Group != command.Group ? Visibility.Visible : Visibility.Collapsed }).ToArray();
        CommandResults.SelectedIndex = filtered.Length > 0 ? 0 : -1;
        CommandEmptyText.Visibility = filtered.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }
    private void ExecuteCommand(StudioCommand command)
    {
        CloseCommands();
        try { command.Execute(); }
        catch (Exception error) { Host.ReportRuntimeFailure("命令执行失败。", error); ShowToast("操作未完成：" + error.Message); }
    }
    private void OnCommandItemClick(object sender, ItemClickEventArgs args) { if (args.ClickedItem is StudioCommand command) ExecuteCommand(command); }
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
    private void OnCommandListKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Enter && CommandResults.SelectedItem is StudioCommand command) { ExecuteCommand(command); args.Handled = true; }
        else if (args.Key == VirtualKey.Escape) { CloseCommands(); args.Handled = true; }
    }
}
