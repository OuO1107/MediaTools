#nullable enable

using System;
using System.Runtime.InteropServices;

namespace MediaTools.WinUI.Pages;

/// <summary>监听窗口收到的 WM_DEVICECHANGE，提示收卡页刷新可移动盘。</summary>
internal sealed class RemovableDeviceWatcher : IDisposable
{
    private const uint WM_DEVICECHANGE = 0x0219;
    private const uint DBT_DEVICEARRIVAL = 0x8000;
    private const uint DBT_DEVICEREMOVECOMPLETE = 0x8004;
    private const int GWLP_WNDPROC = -4;
    private readonly IntPtr _hwnd;
    private readonly Action _changed;
    private readonly IntPtr _oldProc;
    private readonly WndProc _proc;
    private bool _disposed;

    public RemovableDeviceWatcher(IntPtr hwnd, Action changed)
    {
        _hwnd = hwnd;
        _changed = changed;
        _proc = WindowProc;
        _oldProc = SetWindowLongPtr(hwnd, GWLP_WNDPROC, Marshal.GetFunctionPointerForDelegate(_proc));
    }

    private IntPtr WindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (message == WM_DEVICECHANGE && (wParam.ToInt64() == DBT_DEVICEARRIVAL || wParam.ToInt64() == DBT_DEVICEREMOVECOMPLETE))
            _changed();
        return CallWindowProc(_oldProc, hwnd, message, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SetWindowLongPtr(_hwnd, GWLP_WNDPROC, _oldProc);
        GC.KeepAlive(_proc);
    }

    private delegate IntPtr WndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern IntPtr SetWindowLong32(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    private static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr value)
        => IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, value) : SetWindowLong32(hWnd, nIndex, value);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CallWindowProc(IntPtr previous, IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
}
