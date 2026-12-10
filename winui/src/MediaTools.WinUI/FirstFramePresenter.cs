#nullable enable

using System;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace MediaTools.WinUI;

/// <summary>
/// 首显呈现守卫。干净虚拟机（无独显）上出现过“进程在、UI 树在、窗口始终空白”：
/// 内容岛没有出帧。这里先 cloak 再显示，首个真实帧到达后 uncloak；2.5 秒仍无帧时
/// 只做一次隐藏/显示重挂。正常机器首帧在几十毫秒内到达，走不到重挂路径。
/// </summary>
internal sealed class FirstFramePresenter : IDisposable
{
    private const int DwmwaCloak = 13;
    private const uint SwHide = 0;
    private const uint SwShowNoActivate = 4;
    private const uint RdwInvalidate = 0x0001;
    private const uint RdwErase = 0x0004;
    private const uint RdwFrame = 0x0400;
    private const int SmRemoteSession = 0x1000;

    private readonly nint _hwnd;
    private readonly DispatcherQueueTimer _timeout;
    private readonly DispatcherQueueTimer _reattach;
    private bool _cloaked, _frameSeen, _recovered, _armed, _disposed;

    internal FirstFramePresenter(Window window, DispatcherQueue queue)
    {
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        _timeout = queue.CreateTimer();
        _timeout.Interval = TimeSpan.FromMilliseconds(2500);
        _timeout.IsRepeating = false;
        _timeout.Tick += (_, _) => OnTimeout();
        _reattach = queue.CreateTimer();
        _reattach.Interval = TimeSpan.FromMilliseconds(120);
        _reattach.IsRepeating = false;
        _reattach.Tick += (_, _) => Reattach();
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
        CompositionTarget.Rendering += OnRendering;
        _timeout.Start();
    }

    private void OnRendering(object? sender, object args)
    {
        // cloak 期间窗口依然 WS_VISIBLE；还没真正显示时先不认帧。
        if (_disposed || _frameSeen || !IsWindowVisible(_hwnd)) return;
        _frameSeen = true;
        StopWatching();
        SetCloak(false);
        _cloaked = false;
        StartupTrace.Mark("Studio.Present.first-frame");
        MediaTools.Core.Logging.AppLog.Info("WinUI", "首帧已显示：窗口已解除 cloak。");
    }

    private void OnTimeout()
    {
        if (_disposed || _frameSeen) return;
        StopWatching();
        SetCloak(false);
        _cloaked = false;
        StartupTrace.Mark("Studio.Present.timeout");
        MediaTools.Core.Logging.AppLog.Info("WinUI", "首帧超时：已解除 cloak。");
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
    }

    private void StopWatching()
    {
        _timeout.Stop();
        if (_armed) { CompositionTarget.Rendering -= OnRendering; _armed = false; }
    }

    private bool SetCloak(bool cloak)
    {
        int value = cloak ? 1 : 0;
        try { return DwmSetWindowAttribute(_hwnd, DwmwaCloak, ref value, sizeof(int)) == 0; }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException) { return false; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopWatching();
        _reattach.Stop();
        if (_cloaked) { SetCloak(false); _cloaked = false; }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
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
}
