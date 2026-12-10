#nullable enable
using System;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using global::Windows.Graphics;

namespace MediaTools.WinUI;

public sealed partial class MainWindow
{
    // 仅验收启动链设置此变量；在第一次显示之前定位，普通启动不改变位置。
    internal void ShowAtStartup()
    {
        bool cloakDisabled = SafeMode.Has("no-cloak");
        if (!cloakDisabled) _firstFrame?.BeforeShow();
        string? initial = Environment.GetEnvironmentVariable("MEDIATOOLS_INITIAL_RECT");
        // Cua 常驻驱动不会继承调用者的新环境；等价参数让它直接拥有测试进程。
        const string prefix = "--studio-initial-rect=";
        initial ??= Environment.GetCommandLineArgs().FirstOrDefault(a => a.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..];
        if (!string.IsNullOrEmpty(initial))
        {
            string[] parts = initial.Split(',');
            if (parts.Length != 4 || !parts.All(p => int.TryParse(p, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)))
                throw new ArgumentException("验收窗口坐标必须为 x,y,width,height。");
            int[] values = parts.Select(p => int.Parse(p, CultureInfo.InvariantCulture)).ToArray();
            var rect = new RectInt32(values[0], values[1], values[2], values[3]);
            var area = DisplayArea.GetFromRect(rect, DisplayAreaFallback.None);
            bool inside = rect.Width > 0 && rect.Height > 0 && area is not null &&
                IsVirtualDisplay(rect) && rect.X >= area.WorkArea.X && rect.Y >= area.WorkArea.Y &&
                (long)rect.X + rect.Width <= (long)area.WorkArea.X + area.WorkArea.Width &&
                (long)rect.Y + rect.Height <= (long)area.WorkArea.Y + area.WorkArea.Height;
            if (!inside) throw new ArgumentException("验收窗口必须完整位于已核验的 VDD 虚拟屏工作区内。");
            AppWindow.MoveAndResize(rect);
            StartupTrace.Mark("Studio.InitialRect.before-show " + initial);
        }
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
        GetStartupInfoW(ref startup);
        if ((startup.Flags & 1) != 0 && startup.ShowWindow is 2 or 6 or 7)
        {
            if (AppWindow.Presenter is OverlappedPresenter presenter) presenter.Minimize(false);
            AppWindow.Show(false);
            StartupTrace.Mark("Studio.StartMinimized.no-activate");
        }
        else if (!string.IsNullOrEmpty(initial)) AppWindow.Show(false);
        else Activate();
        if (cloakDisabled)
        {
            StartupTrace.Mark("Studio.Present.cloak-disabled");
            MediaTools.Core.Logging.AppLog.Info("WinUI", "首帧守卫：已禁用 cloak");
        }
        else _firstFrame?.AfterShow();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public ushort ShowWindow, Reserved2;
        public nint ReservedPointer, StdInput, StdOutput, StdError;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern void GetStartupInfoW(ref StartupInfo startup);

    private static bool IsVirtualDisplay(RectInt32 rect)
    {
        var native = new NativeRect { Left = rect.X, Top = rect.Y, Right = rect.X + rect.Width, Bottom = rect.Y + rect.Height };
        nint monitor = MonitorFromRect(ref native, 0);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>(), Device = string.Empty };
        if (monitor == 0 || !GetMonitorInfoW(monitor, ref info)) return false;
        for (uint index = 0; ; index++)
        {
            var device = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>(), Name = string.Empty, Description = string.Empty, Id = string.Empty, Key = string.Empty };
            if (!EnumDisplayDevicesW(null, index, ref device, 0)) return false;
            if (device.Name != info.Device) continue;
            return device.Id.StartsWith("Root\\MttVDD", StringComparison.OrdinalIgnoreCase)
                || device.Id.StartsWith("ROOT\\DISPLAY\\0002", StringComparison.OrdinalIgnoreCase);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor, Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Key;
    }
    [DllImport("user32.dll")] private static extern nint MonitorFromRect(ref NativeRect rect, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayDevicesW(string? device, uint index, ref DisplayDevice info, uint flags);
}
