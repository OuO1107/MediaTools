#nullable enable

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MediaTools.Windows.BossKey;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace MediaTools.WinUI;

internal interface IStudioShellHost
{
    StudioTaskHub Tasks { get; }
    StudioUpdateCoordinator Updates { get; }
    BossKeyController BossKey { get; }
    DispatcherQueue DispatcherQueue { get; }
    AppWindow AppWindow { get; }
    UIElement? Content { get; }
    event Action<string>? ThemeModeChanged;
    bool TryGetWindowHandle(out nint handle);
    bool NavigateTo(string page, object? parameter = null);
    void ShowToast(string message);
    void ShowToast(string message, ToastSeverity severity, string subtitle = "");
    void ReplaceCommands(string provider, IEnumerable<StudioCommand> commands);
    void RemoveCommands(string provider);
    void OpenShortcuts();
    void SetUpdateAvailable(bool available);
    void SetUpdateInstalling(bool value);
    Task<bool> RequestRestartAsync();
    void CloseForExit();
}

internal interface IStudioShellAware
{
    void SetShellHost(IStudioShellHost? host);
}

internal interface IStudioShortcutGuard
{
    bool BlocksShellShortcuts { get; }
}

internal interface IStudioRevealable
{
    void Reveal();
}

internal interface IStudioShellAction
{
    bool TryInvokeShellAction(string actionId);
}

internal static class StudioShellActions
{
    internal const string ToggleSlog3Base = "lut.toggle-slog3-base";
    internal const string RecordBossKey = "bosskey.record";
}

internal static class StudioShell
{
    internal static IStudioShellHost? Current { get; private set; }
    internal static void Attach(IStudioShellHost host) => Current = host;
    internal static void Detach(IStudioShellHost host)
    {
        if (ReferenceEquals(Current, host)) Current = null;
    }
}

internal static class StudioInputFocus
{
    internal static bool IsEditing(DependencyObject? element)
    {
        for (var current = element; current is not null; current = VisualTreeHelper.GetParent(current))
            if (current is TextBox or RichEditBox or PasswordBox or ComboBox or NumberBox or AutoSuggestBox) return true;
        return false;
    }
}
