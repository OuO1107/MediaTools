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
                !area.IsPrimary && rect.X >= area.WorkArea.X && rect.Y >= area.WorkArea.Y &&
                (long)rect.X + rect.Width <= (long)area.WorkArea.X + area.WorkArea.Width &&
                (long)rect.Y + rect.Height <= (long)area.WorkArea.Y + area.WorkArea.Height;
            if (!inside) throw new ArgumentException("验收窗口必须完整位于已核验的非主屏工作区内。");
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
        else Activate();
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
}
