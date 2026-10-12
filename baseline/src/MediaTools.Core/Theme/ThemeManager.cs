using System;
using System.Windows;
using System.Windows.Media;
using MediaTools.Core.Logging;
using Microsoft.Win32;

namespace MediaTools.Core.Theme
{
    /// <summary>
    /// 主题与强调色。设计规范的落地：强调色默认跟随 Windows 个性化设置，
    /// 深色主题下按钮文字必须反转为深色（亮蓝底配白字对比度不足 3:1）。
    /// 所有颜色通过 DynamicResource 下发，切换主题时只替换画笔对象，控件自动刷新。
    /// </summary>
    public static class ThemeManager
    {
        private const string ModuleName = "Theme";

        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;

        public static bool IsDark { get; private set; }
        public static Color AccentColor { get; private set; }

        public static event EventHandler ThemeChanged;

        /// <summary>当前生效的主题模式：System / Light / Dark</summary>
        public static string CurrentMode { get; private set; }

        public static void Apply(string mode)
        {
            CurrentMode = string.IsNullOrEmpty(mode) ? "System" : mode;
            bool dark;
            if (CurrentMode == "Light") dark = false;
            else if (CurrentMode == "Dark") dark = true;
            else dark = !SystemUsesLightTheme();

            IsDark = dark;
            AccentColor = ReadAccentColor(dark);

            ResourceDictionary resources = Application.Current.Resources;
            SetBrush(resources, ThemeKeys.AppBackground, dark ? FromHex("#202020") : FromHex("#F3F3F3"));
            SetBrush(resources, ThemeKeys.MicaBackground, dark ? FromHex("#1C1C1C") : FromHex("#EFEFEF"));
            SetBrush(resources, ThemeKeys.LayerFillDefault, dark ? FromHex("#2B2B2B") : FromHex("#FFFFFF"));
            SetBrush(resources, ThemeKeys.LayerFillAlt, dark ? FromHex("#323232") : FromHex("#FAFAFA"));
            SetBrush(resources, ThemeKeys.CardStroke, dark ? FromHex("#3B3B3B") : FromHex("#E5E5E5"));
            SetBrush(resources, ThemeKeys.ControlStroke, dark ? FromHex("#4A4A4A") : FromHex("#D1D1D1"));
            SetBrush(resources, ThemeKeys.ControlFillDefault, dark ? FromHex("#323232") : FromHex("#FFFFFF"));
            SetBrush(resources, ThemeKeys.TextPrimary, dark ? FromHex("#FFFFFF") : FromHex("#1B1B1B"));
            SetBrush(resources, ThemeKeys.TextSecondary, dark ? FromHex("#C7C7C7") : FromHex("#5B5B5B"));
            SetBrush(resources, ThemeKeys.TextTertiary, dark ? FromHex("#9A9A9A") : FromHex("#8A8A8A"));
            SetBrush(resources, ThemeKeys.TextDisabled, dark ? FromHex("#6E6E6E") : FromHex("#BDBDBD"));
            SetBrush(resources, ThemeKeys.SubtleFill, dark ? FromHex("#33FFFFFF") : FromHex("#0F000000"));
            SetBrush(resources, ThemeKeys.SubtleFillTertiary, dark ? FromHex("#18FFFFFF") : FromHex("#0A000000"));
            SetBrush(resources, ThemeKeys.DividerStroke, dark ? FromHex("#17FFFFFF") : FromHex("#14000000"));

            // 强调色系：渐变底 + 文字色 + 次级底（选中态 / 光晕）
            Color accent = AccentColor;
            Color accentLight = Adjust(accent, 0.18);
            Color accentDark = Adjust(accent, -0.08);
            SetBrush(resources, ThemeKeys.AccentFill, new LinearGradientBrush(accentLight, accentDark, new Point(0, 0), new Point(1, 1)));
            SetBrush(resources, ThemeKeys.AccentFillSolid, new SolidColorBrush(accent));
            SetBrush(resources, ThemeKeys.AccentText, new SolidColorBrush(dark ? FromHex("#1B1B1B").Color : FromHex("#FFFFFF").Color));
            SetBrush(resources, ThemeKeys.AccentSubtle, new SolidColorBrush(
                Color.FromArgb((byte)(dark ? 0x28 : 0x1E), accent.R, accent.G, accent.B)));
            SetBrush(resources, ThemeKeys.ProgressFill, new LinearGradientBrush(Adjust(accent, 0.25), accent, new Point(0, 0), new Point(1, 0)));

            SetBrush(resources, ThemeKeys.SuccessFill, new SolidColorBrush(dark ? FromHex("#6CCB6C").Color : FromHex("#0F7B0F").Color));
            SetBrush(resources, ThemeKeys.WarningFill, new SolidColorBrush(dark ? FromHex("#FCE100").Color : FromHex("#9A6700").Color));
            SetBrush(resources, ThemeKeys.DangerFill, new SolidColorBrush(dark ? FromHex("#FF99A4").Color : FromHex("#C42B1C").Color));

            AppLog.Info(ModuleName, "主题已应用：" + CurrentMode + " / 深色=" + dark + " / 强调色=" + accent.ToString());
            if (ThemeChanged != null) ThemeChanged(null, EventArgs.Empty);
        }

        /// <summary>把主题应用到具体窗口：深色标题栏 + Mica + Win11 圆角。</summary>
        public static void ApplyToWindow(IntPtr hwnd)
        {
            try
            {
                SetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, IsDark ? 1 : 0);
                SetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, 2);
                SetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, 2);
            }
            catch (Exception ex)
            {
                AppLog.Warn(ModuleName, "窗口 DWM 外观设置失败（低于 Win11 22523 时 Mica 不可用）。", ex);
            }
        }

        private static void SetBrush(ResourceDictionary resources, string key, Brush brush)
        {
            if (brush != null && brush.CanFreeze) brush.Freeze();
            resources[key] = brush;
        }

        public static SolidColorBrush FromHex(string hex)
        {
            Color color = (Color)ColorConverter.ConvertFromString(hex);
            return new SolidColorBrush(color);
        }

        /// <summary>明度调整：amount &gt; 0 变亮，&lt; 0 变暗。</summary>
        public static Color Adjust(Color color, double amount)
        {
            Func<byte, byte> mix = delegate(byte channel)
            {
                double value = channel;
                value = amount >= 0 ? value + (255 - value) * amount : value * (1 + amount);
                if (value < 0) value = 0;
                if (value > 255) value = 255;
                return (byte)Math.Round(value);
            };
            return Color.FromRgb(mix(color.R), mix(color.G), mix(color.B));
        }

        public static bool SystemUsesLightTheme()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    if (key != null)
                    {
                        object value = key.GetValue("AppsUseLightTheme");
                        if (value is int) return ((int)value) != 0;
                    }
                }
            }
            catch
            {
            }
            return true;
        }

        /// <summary>读取 Windows 强调色。AccentColor 为 ABGR，ColorizationColor 为 AARRGGBB。</summary>
        public static Color ReadAccentColor(bool dark)
        {
            Color fallback = dark ? FromHex("#4CC2FF").Color : FromHex("#0067C0").Color;
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM"))
                {
                    if (key != null)
                    {
                        object raw = key.GetValue("AccentColor");
                        if (raw is int)
                        {
                            int abgr = (int)raw;
                            byte a = (byte)((abgr >> 24) & 0xFF);
                            byte b = (byte)((abgr >> 16) & 0xFF);
                            byte g = (byte)((abgr >> 8) & 0xFF);
                            byte r = (byte)(abgr & 0xFF);
                            if (a == 0 && r == 0 && g == 0 && b == 0) return fallback;
                            return EnsureContrast(Color.FromRgb(r, g, b), dark);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn(ModuleName, "读取系统强调色失败，使用回退色。", ex);
            }
            return fallback;
        }

        /// <summary>系统强调色可能过暗或过亮，拉到可用区间。</summary>
        private static Color EnsureContrast(Color color, bool dark)
        {
            double luminance = 0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B;
            if (dark && luminance < 150) return Adjust(color, 0.35);
            if (!dark && luminance > 170) return Adjust(color, -0.25);
            return color;
        }

        [System.Runtime.InteropServices.DllImport("dwmapi.dll", PreserveSig = false)]
        private static extern void DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        private static void SetWindowAttribute(IntPtr hwnd, int attr, int value)
        {
            int v = value;
            DwmSetWindowAttribute(hwnd, attr, ref v, sizeof(int));
        }
    }

    /// <summary>资源键。所有画笔都通过 DynamicResource 引用这些键，切换主题时整体替换。</summary>
    public static class ThemeKeys
    {
        public const string AppBackground = "AppBackgroundBrush";
        public const string MicaBackground = "MicaBackgroundBrush";
        public const string LayerFillDefault = "LayerFillDefaultBrush";
        public const string LayerFillAlt = "LayerFillAltBrush";
        public const string CardStroke = "CardStrokeBrush";
        public const string ControlStroke = "ControlStrokeBrush";
        public const string ControlFillDefault = "ControlFillDefaultBrush";
        public const string TextPrimary = "TextPrimaryBrush";
        public const string TextSecondary = "TextSecondaryBrush";
        public const string TextTertiary = "TextTertiaryBrush";
        public const string TextDisabled = "TextDisabledBrush";
        public const string SubtleFill = "SubtleFillBrush";
        public const string SubtleFillTertiary = "SubtleFillTertiaryBrush";
        public const string DividerStroke = "DividerStrokeBrush";
        public const string AccentFill = "AccentFillBrush";
        public const string AccentFillSolid = "AccentFillSolidBrush";
        public const string AccentText = "AccentTextBrush";
        public const string AccentSubtle = "AccentSubtleBrush";
        public const string ProgressFill = "ProgressFillBrush";
        public const string SuccessFill = "SuccessFillBrush";
        public const string WarningFill = "WarningFillBrush";
        public const string DangerFill = "DangerFillBrush";
    }
}
