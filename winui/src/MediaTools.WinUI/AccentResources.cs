#nullable enable

using System;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using MediaTools.WinUI.Settings;
using global::Windows.UI;
using global::Windows.UI.ViewManagement;

namespace MediaTools.WinUI
{
    /// <summary>原生强调色资源的唯一写入口；复用画刷实例，让已经显示的控件即时更新。</summary>
    internal sealed class AccentResources
    {
        /// <summary>通知 Win2D 等自绘控件重新读取当前主题和强调色资源。</summary>
        internal static event EventHandler? ResourcesChanged;

        private readonly ResourceDictionary _light;
        private readonly ResourceDictionary _dark;
        private readonly UISettings _system = new UISettings();
        internal string CurrentColor { get; private set; } = string.Empty;

        internal AccentResources(ResourceDictionary resources)
        {
            // 写入已合入的 Studio 字典；保留其 HighContrast 系统色映射，绝不覆盖它。
            var studio = resources.MergedDictionaries.First(dictionary =>
                dictionary.ThemeDictionaries.TryGetValue("Light", out var value)
                && value is ResourceDictionary theme && theme.ContainsKey("StudioAccentBrush"));
            _light = (ResourceDictionary)studio.ThemeDictionaries["Light"];
            _dark = (ResourceDictionary)studio.ThemeDictionaries["Default"];
        }

        internal void Apply(WinUiSettings settings)
        {
            Color accent = settings.FollowAccentColor
                ? _system.GetColorValue(UIColorType.Accent)
                : ParseColor(settings.CustomAccentColor);
            CurrentColor = $"#{accent.R:X2}{accent.G:X2}{accent.B:X2}";
            ApplyDictionary(_light, accent, dark: false, followSystem: settings.FollowAccentColor);
            ApplyDictionary(_dark, accent, dark: true, followSystem: settings.FollowAccentColor);
            ResourcesChanged?.Invoke(this, EventArgs.Empty);
        }

        private void ApplyDictionary(ResourceDictionary dictionary, Color accent, bool dark, bool followSystem)
        {
            dictionary["SystemAccentColor"] = accent;
            for (int index = 1; index <= 3; index++)
            {
                Color lighter = followSystem
                    ? _system.GetColorValue(index == 1 ? UIColorType.AccentLight1
                        : index == 2 ? UIColorType.AccentLight2 : UIColorType.AccentLight3)
                    : Mix(accent, Microsoft.UI.Colors.White, index * 0.18);
                Color darker = followSystem
                    ? _system.GetColorValue(index == 1 ? UIColorType.AccentDark1
                        : index == 2 ? UIColorType.AccentDark2 : UIColorType.AccentDark3)
                    : Mix(accent, Microsoft.UI.Colors.Black, index * 0.12);
                dictionary["SystemAccentColorLight" + index] = lighter;
                dictionary["SystemAccentColorDark" + index] = darker;
            }

            // 主按钮、切换、复选、进度和文本强调面采用同一色源。
            Brush(dictionary, "AccentFillColorDefaultBrush", accent);
            Brush(dictionary, "AccentFillColorSecondaryBrush", accent, 0.9);
            Brush(dictionary, "AccentFillColorTertiaryBrush", accent, 0.8);
            Brush(dictionary, "SystemControlHighlightAccentBrush", accent);
            Brush(dictionary, "SystemControlBackgroundAccentBrush", accent);
            Brush(dictionary, "SystemControlForegroundAccentBrush", accent);
            Brush(dictionary, "SystemControlHighlightListAccentLowBrush", accent, 0.4);
            Brush(dictionary, "SystemControlHighlightListAccentMediumBrush", accent, 0.6);
            Brush(dictionary, "SystemControlHighlightListAccentHighBrush", accent, 0.7);
            Color textAccent = (Color)dictionary[dark ? "SystemAccentColorLight3" : "SystemAccentColorDark2"];
            Brush(dictionary, "AccentTextFillColorPrimaryBrush", textAccent);
            Brush(dictionary, "AccentTextFillColorSecondaryBrush", textAccent, 0.9);
            Brush(dictionary, "AccentTextFillColorTertiaryBrush", textAccent, 0.8);
            Color foreground = Luminance(accent) > 0.179 ? Microsoft.UI.Colors.Black : Microsoft.UI.Colors.White;
            Brush(dictionary, "TextOnAccentFillColorPrimaryBrush", foreground);
            Brush(dictionary, "TextOnAccentFillColorSecondaryBrush", foreground, 0.7);
            Brush(dictionary, "TextOnAccentFillColorDisabledBrush", foreground, 0.5);
            Brush(dictionary, "StudioAccentBrush", accent);
            Brush(dictionary, "StudioCategoryVerticalBrush", accent);
            Brush(dictionary, "StudioAccentHoverBrush", Mix(accent, dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black, 0.06));
            Brush(dictionary, "StudioAccentPressedBrush", accent, 0.8);
            Brush(dictionary, "StudioAccentSubtleBrush", accent, 0.08);
            Brush(dictionary, "StudioAccentBorderBrush", accent, 0.45);
            Brush(dictionary, "StudioAccentGlowBrush", accent, 0.22);
            Brush(dictionary, "StudioTextOnAccentBrush", foreground);
            Brush(dictionary, "StudioAccentKeycapTopBrush", Mix(accent, Microsoft.UI.Colors.White, 0.16));
            Brush(dictionary, "StudioAccentKeycapSideBrush", Mix(accent, Microsoft.UI.Colors.Black, 0.5));
            dictionary["StudioAccentGlowColor"] = Color.FromArgb(97, accent.R, accent.G, accent.B);
        }

        private static void Brush(ResourceDictionary resources, string key, Color color, double opacity = 1)
        {
            if (resources.ContainsKey(key) && resources[key] is SolidColorBrush existing)
            {
                existing.Color = color;
                existing.Opacity = opacity;
            }
            else resources[key] = new SolidColorBrush(color) { Opacity = opacity };
        }

        private static double Luminance(Color color)
        {
            static double Linear(byte channel)
            {
                double value = channel / 255.0;
                return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
        }

        private static Color ParseColor(string value)
        {
            string normalized = AccentColorSettings.Normalize(value, AccentColorSettings.DefaultColor);
            return Color.FromArgb(255,
                Convert.ToByte(normalized.Substring(1, 2), 16),
                Convert.ToByte(normalized.Substring(3, 2), 16),
                Convert.ToByte(normalized.Substring(5, 2), 16));
        }

        private static Color Mix(Color from, Color to, double ratio) => Color.FromArgb(255,
            (byte)Math.Round(from.R + (to.R - from.R) * ratio),
            (byte)Math.Round(from.G + (to.G - from.G) * ratio),
            (byte)Math.Round(from.B + (to.B - from.B) * ratio));

    }
}
