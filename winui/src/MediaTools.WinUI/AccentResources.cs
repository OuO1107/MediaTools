#nullable enable

using System;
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
        private readonly ResourceDictionary _light = new ResourceDictionary();
        private readonly ResourceDictionary _dark = new ResourceDictionary();
        private readonly ResourceDictionary _highContrast = new ResourceDictionary();
        private readonly UISettings _system = new UISettings();
        internal string CurrentColor { get; private set; } = AccentColorSettings.DefaultColor;

        internal AccentResources(ResourceDictionary resources)
        {
            resources.ThemeDictionaries["Light"] = _light;
            resources.ThemeDictionaries["Default"] = _dark;
            // 不添加 HighContrast 字典，让高对比度继续走 SDK 系统色。
        }

        internal void Apply(WinUiSettings settings)
        {
            Color accent = settings.FollowAccentColor
                ? _system.GetColorValue(UIColorType.Accent)
                : FromRgb(AccentColorSettings.Rgb(settings.CustomAccentColor));
            CurrentColor = $"#{accent.R:X2}{accent.G:X2}{accent.B:X2}";
            ApplyDictionary(_light, accent, dark: false, settings.FollowAccentColor);
            ApplyDictionary(_dark, accent, dark: true, settings.FollowAccentColor);
        }

        private void ApplyDictionary(ResourceDictionary dictionary, Color accent, bool dark, bool followSystem)
        {
            dictionary["SystemAccentColor"] = accent;
            for (int index = 1; index <= 3; index++)
            {
                Color lighter = Mix(accent, Microsoft.UI.Colors.White, index * 0.18);
                Color darker = Mix(accent, Microsoft.UI.Colors.Black, index * 0.18);
                if (followSystem)
                {
                    lighter = _system.GetColorValue(index == 1 ? UIColorType.AccentLight1
                        : index == 2 ? UIColorType.AccentLight2 : UIColorType.AccentLight3);
                    darker = _system.GetColorValue(index == 1 ? UIColorType.AccentDark1
                        : index == 2 ? UIColorType.AccentDark2 : UIColorType.AccentDark3);
                }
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

        private static Color Mix(Color from, Color to, double ratio) => Color.FromArgb(255,
            (byte)Math.Round(from.R + (to.R - from.R) * ratio),
            (byte)Math.Round(from.G + (to.G - from.G) * ratio),
            (byte)Math.Round(from.B + (to.B - from.B) * ratio));

        private static Color FromRgb(uint rgb) => Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
    }
}
