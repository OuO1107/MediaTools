using System;
using System.Windows;
using MediaTools.Core.Settings;

namespace MediaTools.Core.Shell
{
    /// <summary>
    /// 窗口几何记忆。旧仓库里三个应用各写一份，且没有多屏校验，
    /// 拔掉显示器后窗口会落在屏幕外。这里统一加 IsOnAnyScreen 判断。
    /// </summary>
    public static class WindowStateService
    {
        public static void Restore(Window window, WindowStateSettings settings)
        {
            if (window == null || settings == null) return;
            if (settings.Width <= 0 || settings.Height <= 0) return;

            window.Width = settings.Width;
            window.Height = settings.Height;

            if (settings.Left != int.MinValue && settings.Top != int.MinValue &&
                IsOnAnyScreen(settings.Left, settings.Top, settings.Width, settings.Height))
            {
                window.Left = settings.Left;
                window.Top = settings.Top;
                window.WindowStartupLocation = WindowStartupLocation.Manual;
            }
            else
            {
                window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }

            if (settings.Maximized) window.WindowState = WindowState.Maximized;
        }

        public static void Capture(Window window, WindowStateSettings settings)
        {
            if (window == null || settings == null) return;
            if (window.WindowState == WindowState.Maximized)
            {
                settings.Maximized = true;
                return;
            }
            settings.Maximized = false;
            settings.Left = (int)Math.Round(window.Left);
            settings.Top = (int)Math.Round(window.Top);
            settings.Width = (int)Math.Round(window.Width);
            settings.Height = (int)Math.Round(window.Height);
        }

        private static bool IsOnAnyScreen(int left, int top, int width, int height)
        {
            Rect target = new Rect(left, top, width, height);
            foreach (System.Windows.Forms.Screen screen in System.Windows.Forms.Screen.AllScreens)
            {
                Rect area = new Rect(
                    screen.WorkingArea.Left, screen.WorkingArea.Top,
                    screen.WorkingArea.Width, screen.WorkingArea.Height);
                // 至少 1/4 面积可见才算"在屏幕上"
                Rect intersection = Rect.Intersect(target, area);
                if (!intersection.IsEmpty && intersection.Width * intersection.Height > width * height * 0.25)
                {
                    return true;
                }
            }
            return false;
        }
    }
}
