#nullable enable

using System;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Hosting;

namespace MediaTools.WinUI;

/// <summary>
/// 首显呈现守卫。干净虚拟机（无独显）上出现过“进程在、UI 树在、窗口始终空白”：
/// 内容岛没有出帧。这里先 cloak 再显示，首个真实帧到达后 uncloak；2.5 秒仍无帧时
/// 只做一次隐藏/显示重挂。正常机器首帧在几十毫秒内到达，走不到重挂路径。
/// </summary>
internal sealed class FirstFramePresenter : IDisposable
{
    private const int DwmwaCloak = 13;
    private const int DwmwaCloaked = 14;
    private const uint SwHide = 0;
    private const uint SwShowNoActivate = 4;
    private const uint RdwInvalidate = 0x0001;
    private const uint RdwErase = 0x0004;
    private const uint RdwFrame = 0x0400;
    private const int SmRemoteSession = 0x1000;
    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;
    private const uint GwOwner = 4;
    private const uint GaRoot = 2;

    private readonly Window _window;
    private readonly nint _hwnd;
    private readonly DispatcherQueueTimer _timeout;
    private readonly DispatcherQueueTimer _reattach;
    private readonly DispatcherQueueTimer _stateTimer;
    private bool _cloaked, _frameSeen, _recovered, _armed, _disposed;
    private bool _contentReady, _releasing;

    internal FirstFramePresenter(Window window, DispatcherQueue queue)
    {
        _window = window;
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        _timeout = queue.CreateTimer();
        _timeout.Interval = TimeSpan.FromMilliseconds(2500);
        _timeout.IsRepeating = false;
        _timeout.Tick += (_, _) => OnTimeout();
        _reattach = queue.CreateTimer();
        _reattach.Interval = TimeSpan.FromMilliseconds(120);
        _reattach.IsRepeating = false;
        _reattach.Tick += (_, _) => Reattach();
        _stateTimer = queue.CreateTimer();
        _stateTimer.Interval = TimeSpan.FromSeconds(1);
        _stateTimer.IsRepeating = false;
        _stateTimer.Tick += (_, _) => { _stateTimer.Stop(); LogWindowState("first-frame+1s"); };
    }

    internal static bool IsRemoteSession => GetSystemMetrics(SmRemoteSession) != 0;

    internal void BeforeShow()
    {
        if (_disposed) return;
        if (!SetCloak(true)) return;
        _cloaked = true;
        StartupTrace.Mark("Studio.Present.cloak");
    }

    internal void AfterShow()
    {
        if (_disposed || _armed) return;
        _armed = true;
        CompositionTarget.Rendered += OnRendered;
        _timeout.Start();
    }

    internal void ContentReady()
    {
        if (_disposed) return;
        _contentReady = true;
        StartupTrace.Mark("Studio.Present.content-ready");
    }

    private async void OnRendered(object? sender, RenderedEventArgs args)
    {
        if (_disposed || _frameSeen || _releasing || !_contentReady || !IsWindowVisible(_hwnd)) return;
        _releasing = true;
        try
        {
            if (Application.Current is App && _window.Content is UIElement content)
                await ElementCompositionPreview.GetElementVisual(content).Compositor.RequestCommitAsync();
            if (_disposed) return;
            DwmFlush();
        }
        catch (Exception error)
        {
            StartupTrace.Failure("Studio.Present.commit-failed", error);
            _releasing = false;
            return;
        }
        _frameSeen = true;
        StopWatching();
        bool uncloaked = SetCloak(false);
        _cloaked = !uncloaked;
        int cloaked = GetCloakState();
        StartupTrace.Mark("Studio.Present.first-frame");
        MediaTools.Core.Logging.AppLog.Info("WinUI",
            $"首帧已显示：解除cloak={(uncloaked ? "ok" : "failed")} DWM_CLOAKED={cloaked}");
        LogWindowState("first-frame");
        _stateTimer.Start();
    }

    private void OnTimeout()
    {
        if (_disposed || _frameSeen) return;
        StopWatching();
        bool uncloaked = SetCloak(false);
        _cloaked = !uncloaked;
        StartupTrace.Mark("Studio.Present.timeout");
        MediaTools.Core.Logging.AppLog.Info("WinUI",
            $"首帧超时：解除cloak={(uncloaked ? "ok" : "failed")} DWM_CLOAKED={GetCloakState()}");
        LogWindowState("timeout");
        // 启动即隐藏（托盘）或最小化（--minimized）的窗口不做重挂，只把 cloak 摘掉。
        // 最小化窗口的 IsWindowVisible 仍为真，必须单独用 IsIconic 排除。
        if (_recovered || !IsWindowVisible(_hwnd) || IsIconic(_hwnd)) return;
        _recovered = true;
        _reattach.Start();
    }

    private void Reattach()
    {
        if (_disposed) return;
        ShowWindow(_hwnd, SwHide);
        ShowWindow(_hwnd, SwShowNoActivate);
        RedrawWindow(_hwnd, IntPtr.Zero, IntPtr.Zero, RdwInvalidate | RdwErase | RdwFrame);
        StartupTrace.Mark("Studio.Present.reattach");
        MediaTools.Core.Logging.AppLog.Info("WinUI", "首帧超时：已执行一次隐藏/显示重挂。");
        LogWindowState("reattach");
    }

    private void StopWatching()
    {
        _timeout.Stop();
        if (_armed) { CompositionTarget.Rendered -= OnRendered; _armed = false; }
    }

    private bool SetCloak(bool cloak)
    {
        int value = cloak ? 1 : 0;
        try { return DwmSetWindowAttribute(_hwnd, DwmwaCloak, ref value, sizeof(int)) == 0; }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException) { return false; }
    }

    private int GetCloakState()
    {
        try { return DwmGetWindowAttribute(_hwnd, DwmwaCloaked, out int value, sizeof(int)) == 0 ? value : -1; }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException) { return -2; }
    }

    private void LogWindowState(string stage)
    {
        try
        {
            bool visible = IsWindowVisible(_hwnd);
            bool iconic = IsIconic(_hwnd);
            long style = GetWindowLongPtr(_hwnd, GwlStyle).ToInt64();
            long exStyle = GetWindowLongPtr(_hwnd, GwlExStyle).ToInt64();
            nint owner = GetWindow(_hwnd, GwOwner);
            nint root = GetAncestor(_hwnd, GaRoot);
            bool rectOk = GetWindowRect(_hwnd, out NativeRect rect);
            bool clientOk = GetClientRect(_hwnd, out NativeRect client);
            int width = clientOk ? client.Right - client.Left : -1;
            int height = clientOk ? client.Bottom - client.Top : -1;
            string bounds = rectOk ? $"{rect.Left},{rect.Top},{rect.Right},{rect.Bottom}" : "none";
            MediaTools.Core.Logging.AppLog.Info("WinUI",
                $"窗口状态[{stage}] hwnd=0x{_hwnd:X} root=0x{root:X} owner=0x{owner:X} visible={visible} iconic={iconic} cloaked={GetCloakState()} style=0x{style:X} ex=0x{exStyle:X} rect={bounds} client={width}x{height}");
        }
        catch (Exception error)
        {
            MediaTools.Core.Logging.AppLog.Info("WinUI",
                $"窗口状态[{stage}] 读取失败：{error.GetType().Name} 0x{error.HResult:X8}");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopWatching();
        _reattach.Stop();
        _stateTimer.Stop();
        if (_cloaked) { SetCloak(false); _cloaked = false; }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);
    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint hwnd, uint command);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RedrawWindow(nint hwnd, IntPtr update, IntPtr region, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint hwnd, uint command);
    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(nint hwnd, out NativeRect rect);
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
}
