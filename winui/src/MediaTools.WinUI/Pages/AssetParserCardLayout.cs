#nullable enable
using System;
using System.Collections.Generic;

namespace MediaTools.WinUI.Pages;

internal readonly record struct ParserCardMetrics(
    double CardWidth,
    double CoverWidth,
    double CoverHeight,
    double AspectRatio,
    bool UsedDefaultAspect);

internal readonly record struct ParserWrapRect(double X, double Y, double Width, double Height);

internal readonly record struct ParserWrapLayout(
    IReadOnlyList<ParserWrapRect> Slots,
    double TotalWidth,
    double TotalHeight);

/// <summary>媒体解析结果卡片纯几何计算：按素材原始宽高比推导卡片与封面尺寸，并执行顶对齐流式换行。</summary>
internal static class AssetParserCardLayout
{
    internal const double CardHorizontalChrome = 18d; // 左右 Padding 8*2 + BorderThickness 1*2
    internal const double DefaultAspectRatio = 1d;    // 未知/无封面/加载中/音频默认 1:1，避免偏向横版裁切
    // 结果区必须在默认 1180x800 视口内完整露出一排卡片并与底部历史区同屏，因此采用紧凑卡片尺寸。
    internal const double TargetCoverSide = 168d;
    internal const double MinCardWidth = 180d;
    internal const double MaxCardWidth = 296d;
    internal const double MinCoverHeight = 108d;
    internal const double MaxCoverHeight = 176d;
    internal const double DefaultSpacing = 10d;

    internal static ParserCardMetrics ComputeForDimensions(int pixelWidth, int pixelHeight)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0)
            return Compute(null);
        return Compute((double)pixelWidth / pixelHeight);
    }

    internal static ParserCardMetrics Compute(double? aspectRatio)
    {
        bool hasValid = aspectRatio.HasValue && double.IsFinite(aspectRatio.Value) && aspectRatio.Value > 0d;
        double rawRatio = hasValid ? aspectRatio!.Value : DefaultAspectRatio;
        double minCoverWidth = MinCardWidth - CardHorizontalChrome;
        double maxCoverWidth = MaxCardWidth - CardHorizontalChrome;

        // 按等视觉面积（sqrt(w*h) = 192）推导封面宽度，再约束卡片宽度与封面高度边界；
        // 常见比例（9:16 ~ 21:9）封面框严格贴合原始比例，极端长图/超宽图由 Stretch=Uniform 完整显示不裁切不压扁。
        double idealCoverWidth = TargetCoverSide * Math.Sqrt(rawRatio);
        double coverWidth = Math.Clamp(Math.Round(idealCoverWidth), minCoverWidth, maxCoverWidth);
        double uncappedHeight = coverWidth / rawRatio;
        double coverHeight = Math.Clamp(Math.Round(uncappedHeight), MinCoverHeight, MaxCoverHeight);
        if (uncappedHeight > MaxCoverHeight)
            coverWidth = Math.Clamp(Math.Round(MaxCoverHeight * rawRatio), 1d, maxCoverWidth);
        double cardWidth = Math.Max(MinCardWidth, coverWidth + CardHorizontalChrome);

        return new ParserCardMetrics(cardWidth, coverWidth, coverHeight, rawRatio, !hasValid);
    }

    internal static ParserWrapLayout LayoutWrap(
        IReadOnlyList<(double Width, double Height)> itemSizes,
        double availableWidth,
        double spacing = DefaultSpacing)
    {
        if (itemSizes.Count == 0)
            return new ParserWrapLayout(Array.Empty<ParserWrapRect>(), 0d, 0d);

        double gap = double.IsFinite(spacing) && spacing >= 0d ? spacing : 0d;
        bool hasFiniteWidth = double.IsFinite(availableWidth) && availableWidth > 0d;
        double maxRowWidth = hasFiniteWidth ? availableWidth : double.PositiveInfinity;

        var slots = new ParserWrapRect[itemSizes.Count];
        double x = 0d;
        double y = 0d;
        double rowHeight = 0d;
        double maxUsedWidth = 0d;

        for (int index = 0; index < itemSizes.Count; index++)
        {
            double itemW = Math.Max(0d, itemSizes[index].Width);
            double itemH = Math.Max(0d, itemSizes[index].Height);
            if (hasFiniteWidth && itemW > maxRowWidth)
                itemW = maxRowWidth;

            if (x > 0d && x + itemW > maxRowWidth + 0.01d)
            {
                maxUsedWidth = Math.Max(maxUsedWidth, Math.Max(0d, x - gap));
                y += rowHeight + gap;
                x = 0d;
                rowHeight = 0d;
            }

            slots[index] = new ParserWrapRect(x, y, itemW, itemH);
            x += itemW + gap;
            if (itemH > rowHeight) rowHeight = itemH;
        }

        maxUsedWidth = Math.Max(maxUsedWidth, Math.Max(0d, x - gap));
        double totalHeight = y + rowHeight;
        return new ParserWrapLayout(slots, maxUsedWidth, totalHeight);
    }
}
