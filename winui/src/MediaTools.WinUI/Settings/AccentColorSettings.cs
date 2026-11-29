#nullable enable

using System;
using System.Globalization;

namespace MediaTools.WinUI.Settings
{
    /// <summary>颜色输入与调色板只在此校验，UI 和无界面测试共用同一实现。</summary>
    public static class AccentColorSettings
    {
        public const string DefaultColor = "#0067C0";

        public static bool TryNormalize(string? input, out string normalized)
        {
            string text = input?.Trim() ?? string.Empty;
            if (text.Length == 7 && text[0] == '#'
                && uint.TryParse(text.AsSpan(1), NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture, out _))
            {
                normalized = text.ToUpperInvariant();
                return true;
            }
            normalized = string.Empty;
            return false;
        }

        public static string Normalize(string? input, string? fallback)
        {
            if (TryNormalize(input, out string value)) return value;
            return TryNormalize(fallback, out value) ? value : DefaultColor;
        }

        // 浅色页沿用用户指定色；明暗色阶交给原生控件的主题资源选择。
        public static uint Rgb(string value) => uint.Parse(Normalize(value, DefaultColor).AsSpan(1),
            NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
    }
}
