#nullable enable

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using global::Windows.UI.Text;

namespace MediaTools.WinUI.Settings
{
    /// <summary>进程启动时锁定界面字体与最近可用字重映射；“稍后重启”期间不修改本状态。</summary>
    internal static class UiFontRuntime
    {
        private static readonly ConditionalWeakTable<DependencyObject, StrongBox<ushort>> OriginalWeights = new();

        internal static string ActiveFontFamily { get; private set; } = string.Empty;
        internal static UiFontOption? ActiveFontOption { get; private set; }
        internal static string? ActiveFallbackNotice { get; private set; }
        internal static bool HasCustomFont => ActiveFontFamily.Length > 0;
        private static string? _canvasFontFamily;
        internal static string CanvasFontFamily => _canvasFontFamily ??= UiFontCatalog.BuildFontFamilyFallback(ActiveFontFamily, "canvas");
        internal static string DisplayFontFamily => UiFontCatalog.BuildFontFamilyFallback(ActiveFontFamily, "display");
        internal static string TextFontFamily => UiFontCatalog.BuildFontFamilyFallback(ActiveFontFamily, "text");

        private static FontFamily? _activeContentFont;
        private static FontFamily? _activeDisplayFont;
        private static FontFamily? _activeTextFont;

        internal static void ApplyStartupFont(ResourceDictionary appResources, string? savedFontFamily)
        {
            _activeContentSource = _activeTextSource = _canvasFontFamily = null;
            ResolvedWeights.Clear();
            string requested = UiFontCatalog.NormalizeFontFamily(savedFontFamily);
            ActiveFallbackNotice = null;
            if (requested.Length == 0)
            {
                ActiveFontFamily = string.Empty;
                ActiveFontOption = null;
                _activeContentFont = _activeDisplayFont = _activeTextFont = null;
                return;
            }

            IReadOnlyList<UiFontOption> installed = UiFontCatalog.EnumerateSystemFonts();
            UiFontOption? match = UiFontCatalog.FindFamily(installed, requested);
            if (match is null)
            {
                ActiveFontFamily = string.Empty;
                ActiveFontOption = null;
                _activeContentFont = _activeDisplayFont = _activeTextFont = null;
                ActiveFallbackNotice = $"已保存的字体“{requested}”当前电脑未安装，已回退系统默认字体。";
                return;
            }

            ActiveFontFamily = match.FamilyName;
            ActiveFontOption = match;

            _activeContentFont = new FontFamily(UiFontCatalog.BuildFontFamilyFallback(match.FamilyName, "content"));
            _activeDisplayFont = new FontFamily(UiFontCatalog.BuildFontFamilyFallback(match.FamilyName, "display"));
            _activeTextFont = new FontFamily(UiFontCatalog.BuildFontFamilyFallback(match.FamilyName, "text"));

            // WinUI 3 禁止直接改写带有 Source 的已合并 ResourceDictionary（如 StudioTokens.xaml），
            // 通过追加无 Source 的内联字典并写入 Application.Resources 覆盖所有 ThemeResource/StaticResource。
            var fontOverride = new ResourceDictionary
            {
                ["ContentControlThemeFontFamily"] = _activeContentFont,
                ["StudioDisplayFontFamily"] = _activeDisplayFont,
                ["StudioTextFontFamily"] = _activeTextFont
            };
            appResources.MergedDictionaries.Add(fontOverride);
            appResources["ContentControlThemeFontFamily"] = _activeContentFont;
            appResources["StudioDisplayFontFamily"] = _activeDisplayFont;
            appResources["StudioTextFontFamily"] = _activeTextFont;
        }

        internal static FontWeight ResolveWeight(FontWeight requested)
        {
            if (!HasCustomFont || ActiveFontOption is null) return requested;
            int resolved = UiFontCatalog.ResolveNearestWeight(requested.Weight, ActiveFontOption.Weights).ResolvedWeight;
            return new FontWeight { Weight = (ushort)resolved };
        }

        internal static string ActiveSummary()
            => HasCustomFont && ActiveFontOption is not null
                ? $"{ActiveFontOption.DisplayName}（{UiFontCatalog.FormatWeightSummary(ActiveFontOption)}）"
                : UiFontCatalog.DefaultDisplayName;

        internal static void ApplyWeightsToTree(DependencyObject? root)
        {
            if (!HasCustomFont || root is null) return;
            ApplyNode(root);
        }

        private static string? _activeContentSource;
        private static string? _activeTextSource;
        private static readonly Dictionary<ushort, ushort> ResolvedWeights = new();

        private static ushort CachedWeight(ushort original)
        {
            if (ResolvedWeights.TryGetValue(original, out ushort resolved)) return resolved;
            resolved = ResolveWeight(new FontWeight { Weight = original }).Weight;
            ResolvedWeights[original] = resolved;
            return resolved;
        }

        private static void ApplyNode(DependencyObject node)
        {
            if (node is TextBlock textBlock)
            {
                FontFamily? family = textBlock.FontFamily;
                bool matched = family is not null && ReferenceEquals(family, _activeTextFont)
                    && !IsProtectedFont(_activeTextSource ??= _activeTextFont!.Source);
                string? source = matched ? null : family?.Source;
                if (matched || !IsProtectedFont(source))
                {
                    if (!matched && _activeTextFont is not null
                        && !string.Equals(source, _activeTextSource ??= _activeTextFont.Source, StringComparison.Ordinal))
                        textBlock.FontFamily = _activeTextFont;
                    ushort current = textBlock.FontWeight.Weight;
                    ushort resolved = CachedWeight(GetOriginalWeight(textBlock, current));
                    if (current != resolved)
                        textBlock.FontWeight = new FontWeight { Weight = resolved };
                }
            }
            else if (node is Control control && node is not FontIcon)
            {
                FontFamily? family = control.FontFamily;
                bool matched = family is not null && ReferenceEquals(family, _activeContentFont)
                    && !IsProtectedFont(_activeContentSource ??= _activeContentFont!.Source);
                string? source = matched ? null : family?.Source;
                if (matched || !IsProtectedFont(source))
                {
                    if (!matched && _activeContentFont is not null
                        && !string.Equals(source, _activeContentSource ??= _activeContentFont.Source, StringComparison.Ordinal))
                        control.FontFamily = _activeContentFont;
                    ushort current = control.FontWeight.Weight;
                    ushort resolved = CachedWeight(GetOriginalWeight(control, current));
                    if (current != resolved)
                        control.FontWeight = new FontWeight { Weight = resolved };
                }
            }

            int count = VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < count; i++)
                ApplyNode(VisualTreeHelper.GetChild(node, i));
        }

        private static ushort GetOriginalWeight(DependencyObject node, ushort current)
        {
            if (OriginalWeights.TryGetValue(node, out var box)) return box.Value;
            OriginalWeights.Add(node, new StrongBox<ushort>(current));
            return current;
        }

        private static bool IsProtectedFont(string? source)
        {
            if (string.IsNullOrEmpty(source)) return false;
            return source.Contains("Fluent", StringComparison.OrdinalIgnoreCase)
                || source.Contains("MDL2", StringComparison.OrdinalIgnoreCase)
                || source.Contains("Cascadia", StringComparison.OrdinalIgnoreCase)
                || source.Contains("Consolas", StringComparison.OrdinalIgnoreCase);
        }
    }
}
