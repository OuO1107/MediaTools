#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace MediaTools.WinUI.Settings
{
    public sealed partial record UiFontOption(string FamilyName, string DisplayName, int[] Weights)
    {
        public bool IsDefault => FamilyName.Length == 0;
        public override string ToString() => DisplayName;
    }

    public sealed record UiFontWeightResolution(int RequestedWeight, int ResolvedWeight, bool ExactMatch);

    /// <summary>系统字体枚举（DirectWrite 实测非伪粗字重）、最近字重匹配与重启参数筛选。</summary>
    public static class UiFontCatalog
    {
        public const string DefaultFontId = "";
        public const string DefaultDisplayName = "系统默认（Segoe UI Variable）";
        public const string DefaultContentFamily = "Segoe UI Variable, Segoe UI, Microsoft YaHei UI";
        public const string DefaultDisplayFamily = "Segoe UI Variable Display, Segoe UI, Microsoft YaHei UI";
        public const string DefaultTextFamily = "Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI";
        public const string DefaultCanvasFamily = "Segoe UI";

        private static readonly int[] StandardUiWeights = { 300, 400, 500, 600, 700 };

        public static string NormalizeFontFamily(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return string.Empty;
            string trimmed = value.Trim();
            if (trimmed.Length > 256) trimmed = trimmed[..256];
            foreach (char ch in trimmed)
            {
                if (char.IsControl(ch)) return string.Empty;
            }
            return trimmed;
        }

        /// <summary>
        /// 从可用字重中选择与目标字重距离最近者。
        /// 规则：最小化 |w - requested|；距离完全相等时，requested >= 500 取较粗，requested &lt; 500 取较细。
        /// </summary>
        public static UiFontWeightResolution ResolveNearestWeight(int requestedWeight, IReadOnlyCollection<int>? availableWeights)
        {
            int target = Math.Clamp(requestedWeight, 100, 900);
            if (availableWeights is null || availableWeights.Count == 0)
                return new UiFontWeightResolution(target, target, ExactMatch: true);

            int[] valid = availableWeights
                .Where(w => w >= 100 && w <= 900)
                .Distinct()
                .OrderBy(w => w)
                .ToArray();
            if (valid.Length == 0)
                return new UiFontWeightResolution(target, target, ExactMatch: true);

            int best = valid
                .OrderBy(w => Math.Abs(w - target))
                .ThenBy(w => target >= 500 ? -w : w)
                .First();
            return new UiFontWeightResolution(target, best, ExactMatch: best == target);
        }

        public static IReadOnlyDictionary<int, UiFontWeightResolution> BuildWeightMap(IReadOnlyCollection<int>? availableWeights)
        {
            var map = new Dictionary<int, UiFontWeightResolution>(StandardUiWeights.Length);
            foreach (int weight in StandardUiWeights)
                map[weight] = ResolveNearestWeight(weight, availableWeights);
            return map;
        }

        public static string BuildFontFamilyFallback(string? selectedFamily, string slot = "text")
        {
            string normalized = NormalizeFontFamily(selectedFamily);
            if (normalized.Length == 0)
            {
                return slot switch
                {
                    "display" => DefaultDisplayFamily,
                    "content" => DefaultContentFamily,
                    "canvas" => DefaultCanvasFamily,
                    _ => DefaultTextFamily
                };
            }
            if (string.Equals(slot, "canvas", StringComparison.Ordinal)) return normalized;
            return normalized + ", Segoe UI, Microsoft YaHei UI";
        }

        public static UiFontOption? FindFamily(IReadOnlyList<UiFontOption> fonts, string? familyName)
        {
            string normalized = NormalizeFontFamily(familyName);
            if (normalized.Length == 0) return null;
            return fonts.FirstOrDefault(f =>
                !f.IsDefault && (string.Equals(f.FamilyName, normalized, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(f.DisplayName, normalized, StringComparison.OrdinalIgnoreCase)));
        }

        public static string FormatWeightSummary(UiFontOption? option)
        {
            if (option is null || option.IsDefault) return "使用系统默认字重";
            if (option.Weights.Length == 0) return "未读取到字重信息";
            string available = string.Join(" / ", option.Weights.Distinct().OrderBy(w => w));
            var fallbacks = new List<string>();
            foreach (int req in new[] { 400, 500, 600, 700 })
            {
                var r = ResolveNearestWeight(req, option.Weights);
                if (!r.ExactMatch) fallbacks.Add($"{WeightLabel(req)}{req}→{r.ResolvedWeight}");
            }
            return fallbacks.Count == 0
                ? $"可用字重 {available}"
                : $"可用字重 {available} · 映射：{string.Join("、", fallbacks)}";
        }

        public static string WeightLabel(int weight) => weight switch
        {
            300 => "细体",
            400 => "常规",
            500 => "中等",
            600 => "半粗",
            700 => "粗体",
            _ => "字重"
        };

        /// <summary>生成重启时传给主程序的命令行参数：保留测试隔离等参数，移除自动最小化标记。</summary>
        public static string[] ResolveRelaunchArgs(IEnumerable<string> currentCommandLineArgs)
        {
            var result = new List<string>();
            foreach (string arg in currentCommandLineArgs.Skip(1))
            {
                if (string.IsNullOrWhiteSpace(arg)) continue;
                if (string.Equals(arg, "--startup", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(arg, "--minimized", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(arg, "--unelevated-relaunch", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(arg, "--no-start-hidden", StringComparison.OrdinalIgnoreCase))
                    continue;
                result.Add(arg);
            }
            result.Add("--no-start-hidden");
            return result.ToArray();
        }

        public static IReadOnlyList<UiFontOption> EnumerateSystemFonts()
        {
            if (!OperatingSystem.IsWindows()) return Array.Empty<UiFontOption>();
            var list = new List<UiFontOption>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            IDWriteFactory? factory = null;
            IDWriteFontCollection? collection = null;
            try
            {
                Guid factoryIid = typeof(IDWriteFactory).GUID;
                int hr = DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED, ref factoryIid, out factory);
                if (hr != 0 || factory is null) return Array.Empty<UiFontOption>();
                hr = factory.GetSystemFontCollection(out collection, checkForUpdates: false);
                if (hr != 0 || collection is null) return Array.Empty<UiFontOption>();

                string uiCulture = CultureInfo.CurrentUICulture.Name;
                uint familyCount = collection.GetFontFamilyCount();
                for (uint i = 0; i < familyCount; i++)
                {
                    IDWriteFontFamily? family = null;
                    IDWriteLocalizedStrings? names = null;
                    try
                    {
                        if (collection.GetFontFamily(i, out family) != 0 || family is null) continue;
                        if (family.GetFamilyNames(out names) != 0 || names is null) continue;

                        string canonical = ReadPreferredName(names, "en-us", fallbackFirst: true);
                        string localized = ReadPreferredName(names, uiCulture, fallbackFirst: false);
                        if (string.IsNullOrWhiteSpace(canonical)) canonical = localized;
                        canonical = NormalizeFontFamily(canonical);
                        if (canonical.Length == 0 || !seen.Add(canonical)) continue;

                        var uprightExact = new HashSet<int>();
                        var uprightAny = new HashSet<int>();
                        var allWeights = new HashSet<int>();
                        bool allSymbol = true;

                        uint fontCount = family.GetFontCount();
                        for (uint f = 0; f < fontCount; f++)
                        {
                            IDWriteFont? font = null;
                            try
                            {
                                if (family.GetFont(f, out font) != 0 || font is null) continue;
                                if (font.IsSymbolFont()) continue;
                                allSymbol = false;
                                int weight = font.GetWeight();
                                int style = font.GetStyle();
                                int simulations = font.GetSimulations();
                                if (weight < 100 || weight > 900) continue;
                                allWeights.Add(weight);
                                if (style == 0)
                                {
                                    uprightAny.Add(weight);
                                    if (simulations == 0) uprightExact.Add(weight);
                                }
                            }
                            finally { ReleaseCom(font); }
                        }

                        if (allSymbol || allWeights.Count == 0) continue;
                        int[] weights = (uprightExact.Count > 0 ? uprightExact : uprightAny.Count > 0 ? uprightAny : allWeights)
                            .OrderBy(w => w)
                            .ToArray();

                        string display = !string.IsNullOrWhiteSpace(localized)
                            && !string.Equals(localized, canonical, StringComparison.OrdinalIgnoreCase)
                            ? $"{localized} ({canonical})"
                            : canonical;
                        list.Add(new UiFontOption(canonical, display, weights));
                    }
                    finally
                    {
                        ReleaseCom(names);
                        ReleaseCom(family);
                    }
                }
            }
            catch (Exception error)
            {
                MediaTools.Core.Logging.AppLog.Warn("WinUI", "枚举系统字体失败，已回退默认字体列表。", error);
                return Array.Empty<UiFontOption>();
            }
            finally
            {
                ReleaseCom(collection);
                ReleaseCom(factory);
            }

            list.Sort((a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(a.DisplayName, b.DisplayName));
            return list;
        }

        private static string ReadPreferredName(IDWriteLocalizedStrings strings, string locale, bool fallbackFirst)
        {
            uint index = 0;
            bool exists = false;
            if (!string.IsNullOrWhiteSpace(locale))
            {
                if (strings.FindLocaleName(locale, out index, out exists) != 0) exists = false;
                if (!exists && locale.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
                {
                    if (strings.FindLocaleName("zh-cn", out index, out exists) != 0) exists = false;
                }
            }
            if (!exists)
            {
                if (!fallbackFirst || strings.GetCount() == 0) return string.Empty;
                index = 0;
            }
            if (strings.GetStringLength(index, out uint length) != 0 || length == 0) return string.Empty;
            var buffer = new StringBuilder(checked((int)length + 1));
            return strings.GetString(index, buffer, length + 1) == 0 ? buffer.ToString() : string.Empty;
        }

        private static void ReleaseCom(object? value)
        {
            if (OperatingSystem.IsWindows() && value is not null && Marshal.IsComObject(value))
                Marshal.FinalReleaseComObject(value);
        }

        private const int DWRITE_FACTORY_TYPE_SHARED = 0;

        [DllImport("dwrite.dll", ExactSpelling = true)]
        private static extern int DWriteCreateFactory(int factoryType, ref Guid iid, out IDWriteFactory factory);

        [ComImport]
        [Guid("b859ee5a-d838-4b5b-a2e8-1adc7d93db48")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDWriteFactory
        {
            [PreserveSig]
            int GetSystemFontCollection(out IDWriteFontCollection fontCollection, [MarshalAs(UnmanagedType.Bool)] bool checkForUpdates);
        }

        [ComImport]
        [Guid("a84cee02-3eea-4eee-a827-87c1a02a0fcc")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDWriteFontCollection
        {
            [PreserveSig]
            uint GetFontFamilyCount();
            [PreserveSig]
            int GetFontFamily(uint index, out IDWriteFontFamily fontFamily);
        }

        [ComImport]
        [Guid("da20d8ef-812a-4c43-9802-62ec4abd7add")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDWriteFontFamily
        {
            [PreserveSig]
            int GetFontCollection(out IDWriteFontCollection fontCollection);
            [PreserveSig]
            uint GetFontCount();
            [PreserveSig]
            int GetFont(uint index, out IDWriteFont font);
            [PreserveSig]
            int GetFamilyNames(out IDWriteLocalizedStrings names);
        }

        [ComImport]
        [Guid("acd16696-8c14-4f5d-877e-fe3fc1d32737")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDWriteFont
        {
            [PreserveSig]
            int GetFontFamily(out IDWriteFontFamily fontFamily);
            [PreserveSig]
            int GetWeight();
            [PreserveSig]
            int GetStretch();
            [PreserveSig]
            int GetStyle();
            [PreserveSig]
            [return: MarshalAs(UnmanagedType.Bool)]
            bool IsSymbolFont();
            [PreserveSig]
            int GetFaceNames(out IDWriteLocalizedStrings names);
            [PreserveSig]
            int GetInformationalStrings(int informationalStringId, out IDWriteLocalizedStrings informationalStrings, [MarshalAs(UnmanagedType.Bool)] out bool exists);
            [PreserveSig]
            int GetSimulations();
        }

        [ComImport]
        [Guid("08256209-099a-4b34-b86d-c22b110e7771")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDWriteLocalizedStrings
        {
            [PreserveSig]
            uint GetCount();
            [PreserveSig]
            int FindLocaleName([MarshalAs(UnmanagedType.LPWStr)] string localeName, out uint index, [MarshalAs(UnmanagedType.Bool)] out bool exists);
            [PreserveSig]
            int GetLocaleNameLength(uint index, out uint length);
            [PreserveSig]
            int GetLocaleName(uint index, [Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder localeName, uint size);
            [PreserveSig]
            int GetStringLength(uint index, out uint length);
            [PreserveSig]
            int GetString(uint index, [Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder stringBuffer, uint size);
        }
    }
}
