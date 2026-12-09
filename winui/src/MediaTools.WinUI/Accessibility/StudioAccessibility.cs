#nullable enable

using System;
using System.Runtime.InteropServices;

namespace MediaTools.WinUI;

/// <summary>
/// 系统外观单一入口：只读 Win32 SPI，不创建 WinRT 事件源
/// （<c>AccessibilitySettings.HighContrastChanged</c> 在无宿主窗口的 WinUI 应用里
/// 会返回 0x80070490 ELEMENT_NOT_FOUND，这是本次返工的根因）。
///
/// 独立成文件的原因：它是「高对比度/系统动画开关」的唯一事实来源，被外壳的
/// 噪点层、Mica 背景、动效开关多处引用，与「小窗视觉工具函数」不是一件事，放一起不好审。
/// </summary>
internal static class StudioAccessibility
{
    private const uint SpiGetHighContrast = 0x0042;
    private const uint SpiGetClientAreaAnimation = 0x1042;
    private const uint HcfHighContrastOn = 0x00000001;
    private static bool _contrast, _animations = true;

    internal static bool HighContrast => _contrast;
    internal static bool AnimationsEnabled => _animations;

    static StudioAccessibility() => Refresh();

    /// <summary>重新读取一次系统设置；返回高对比度开关是否发生变化（供 UI 线程轮询）。</summary>
    internal static bool Refresh()
    {
        bool contrast = ReadHighContrast();
        bool animations = ReadAnimations();
        bool changed = contrast != _contrast;
        _contrast = contrast; _animations = animations;
        return changed;
    }

    // 非打包环境里 AccessibilitySettings 没有宿主窗口可挂，add_HighContrastChanged 会返回 ELEMENT_NOT_FOUND；
    // SPI 读取不依赖任何 WinRT 宿主，随系统设置即时变化。
    private static bool ReadHighContrast()
    {
        try
        {
            var info = new HighContrastInfo { Size = (uint)Marshal.SizeOf<HighContrastInfo>() };
            return SystemParametersInfo(SpiGetHighContrast, info.Size, ref info, 0) && (info.Flags & HcfHighContrastOn) != 0;
        }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException or MarshalDirectiveException) { return false; }
    }

    private static bool ReadAnimations()
    {
        try { return !SystemParametersInfo(SpiGetClientAreaAnimation, 0, out bool enabled, 0) || enabled; }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException or MarshalDirectiveException) { return true; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HighContrastInfo { public uint Size; public uint Flags; public nint DefaultScheme; }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint action, uint parameter, ref HighContrastInfo info, uint winIni);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint action, uint parameter, [MarshalAs(UnmanagedType.Bool)] out bool enabled, uint winIni);
}
