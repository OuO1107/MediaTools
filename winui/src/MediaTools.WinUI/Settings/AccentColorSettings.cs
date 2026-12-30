#nullable enable

using System;

namespace MediaTools.WinUI.Settings
{
    /// <summary>颜色输入与调色板只在此校验，UI 和无界面测试共用同一 Rust 实现。</summary>
    public static class AccentColorSettings
    {
        public const string DefaultColor = "#0067C0";

        internal static bool TryNormalizeNative(string? input, out string normalized)
        {
            var result = SettingsNative.Call("settings.accent.trynormalize",
                SettingsNative.Payload(("input", input)));
            normalized = result["normalized"]?.GetValue<string>() ?? string.Empty;
            return result.RequiredBool("ok");
        }

        public static bool TryNormalize(string? input, out string normalized)
            => TryNormalizeNative(input, out normalized);

        public static string Normalize(string? input, string? fallback)
        {
            var result = SettingsNative.Call("settings.accent.normalize",
                SettingsNative.Payload(("input", input), ("fallback", fallback)));
            return result.RequiredString("value");
        }

        // 浅色页沿用用户指定色；明暗色阶交给原生控件的主题资源选择。
        public static uint Rgb(string value)
        {
            var result = SettingsNative.Call("settings.accent.rgb",
                SettingsNative.Payload(("value", value)));
            return result["rgb"]?.GetValue<uint>() ?? 0;
        }
    }
}
