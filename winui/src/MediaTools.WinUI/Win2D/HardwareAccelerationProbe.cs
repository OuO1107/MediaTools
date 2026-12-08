#nullable enable

using System;
using System.Runtime.InteropServices;
using Microsoft.Graphics.Canvas;

namespace MediaTools.WinUI.Settings;

internal static class HardwareAccelerationProbe
{
    private const uint D3D11SdkVersion = 7;
    private const int D3DDriverTypeHardware = 1;

    internal static bool IsReady()
    {
        try
        {
            _ = CanvasDevice.GetSharedDevice();
            return CanCreateHardwareDevice();
        }
        catch (Exception error) when (error is COMException or DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    private static bool CanCreateHardwareDevice()
    {
        IntPtr device = IntPtr.Zero;
        IntPtr context = IntPtr.Zero;
        try
        {
            int result = D3D11CreateDevice(IntPtr.Zero, D3DDriverTypeHardware, IntPtr.Zero, 0,
                IntPtr.Zero, 0, D3D11SdkVersion, out device, out _, out context);
            return result >= 0 && device != IntPtr.Zero && context != IntPtr.Zero;
        }
        finally
        {
            if (context != IntPtr.Zero) Marshal.Release(context);
            if (device != IntPtr.Zero) Marshal.Release(device);
        }
    }

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int D3D11CreateDevice(
        IntPtr adapter,
        int driverType,
        IntPtr software,
        uint flags,
        IntPtr featureLevels,
        uint featureLevelCount,
        uint sdkVersion,
        out IntPtr device,
        out uint featureLevel,
        out IntPtr immediateContext);
}
