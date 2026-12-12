#nullable enable

using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using MediaTools.Windows.BossKey;

namespace MediaTools.WinUI.Pages;

/// <summary>为虚拟列表的可见容器生成确定且不含业务序号的自动化标识。</summary>
internal static class StudioAutomationIds
{
    private sealed class HookState(ListView list)
    {
        private string _prefix = string.Empty;
        private Func<object, string?> _keySelector = _ => null;
        private Func<object, string?>? _nameSelector;

        internal void Configure(string prefix, Func<object, string?> keySelector,
            Func<object, string?>? nameSelector)
        {
            _prefix = prefix;
            _keySelector = keySelector;
            _nameSelector = nameSelector;
            foreach (object item in list.Items)
                if (list.ContainerFromItem(item) is SelectorItem container) Update(container, item);
        }

        internal void Attach() => list.ContainerContentChanging += OnContainerContentChanging;

        private void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
        {
            if (!args.InRecycleQueue && args.ItemContainer is ListViewItem container)
                Update(container, args.Item);
        }

        private void Update(SelectorItem container, object? item)
        {
            string? key = item is null ? null : _keySelector(item);
            if (string.IsNullOrWhiteSpace(key) || item is null) return;
            AutomationProperties.SetAutomationId(container, ForStableKey(_prefix, key));
            if (_nameSelector?.Invoke(item) is string name) AutomationProperties.SetName(container, name);
        }
    }

    private static readonly ConditionalWeakTable<ListView, HookState> Hooks = new();

    internal static string ForStableKey(string prefix, string key)
    {
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return prefix + "_" + Convert.ToHexString(digest);
    }

    internal static string ForPath(string prefix, string path)
    {
        string fullPath = System.IO.Path.GetFullPath(path.Trim());
        string canonical = fullPath.Replace('/', '\\').ToUpperInvariant();
        if (canonical.Length > 3) canonical = canonical.TrimEnd('\\');
        return ForStableKey(prefix, canonical);
    }

    internal static string ForWindow(string prefix, BossKeyBinding binding)
        => string.Create(CultureInfo.InvariantCulture,
            $"{prefix}_{binding.ProcessId:X8}_{binding.ProcessStartTicks:X16}_{unchecked((ulong)binding.Handle):X16}");

    internal static void Hook(ListView list, string prefix, Func<object, string?> keySelector,
        Func<object, string?>? nameSelector = null)
    {
        HookState state = Hooks.GetValue(list, static view =>
        {
            var created = new HookState(view);
            created.Attach();
            return created;
        });
        state.Configure(prefix, keySelector, nameSelector);
    }
}
