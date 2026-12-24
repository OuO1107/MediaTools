#nullable enable
using System;

namespace MediaTools.WinUI.Pages;

internal readonly record struct HomeGridMetrics(
    int Columns,
    int Rows,
    double ColumnStarWeight,
    double RowHeight,
    double Gap,
    double PaddingLeft,
    double PaddingTop,
    double PaddingRight,
    double PaddingBottom,
    bool FitWithoutVerticalScroll);

/// <summary>首页 9 卡统一网格几何：全列等宽（1*）、全行等高，宽屏默认 3x3 对齐。</summary>
internal static class HomeGridLayout
{
    internal const double WideBreakpoint = 1000;
    internal const double NarrowBreakpoint = 680;
    internal const double SpaciousBreakpoint = 1440;
    internal const double DesktopMinRowHeight = 166;
    internal const double DesktopMaxRowHeight = 208;
    internal const double NarrowRowHeight = 154;

    internal static HomeGridMetrics Compute(double viewportWidth, double viewportHeight, bool hasMissingToolsBanner, int tileCount = 9)
    {
        double w = double.IsFinite(viewportWidth) && viewportWidth > 0 ? viewportWidth : 1180;
        double h = double.IsFinite(viewportHeight) && viewportHeight > 0 ? viewportHeight : 744;
        int count = Math.Max(1, tileCount);

        bool narrow = w < NarrowBreakpoint;
        bool wide = w >= WideBreakpoint;
        bool spacious = w >= SpaciousBreakpoint;

        int columns = narrow ? 1 : wide ? 3 : 2;
        int rows = (count + columns - 1) / columns;
        double gap = spacious ? 14 : 12;

        double padX = narrow ? 14 : spacious ? 32 : wide ? 24 : 18;
        double padTop = narrow ? 14 : spacious ? 20 : 16;
        double padBottom = narrow ? 20 : spacious ? 24 : 20;

        double headerReserve = (narrow ? 148 : 118) + (hasMissingToolsBanner ? 34 : 0) + padTop + padBottom;
        double availableForGrid = h - headerReserve;

        double minRow = narrow ? NarrowRowHeight : DesktopMinRowHeight;
        double rowHeight = minRow;
        bool fitWithoutScroll = false;

        if (wide && availableForGrid > 0)
        {
            double fitted = Math.Floor((availableForGrid - (rows - 1) * gap) / rows);
            if (fitted >= minRow)
            {
                rowHeight = Math.Min(fitted, DesktopMaxRowHeight);
                fitWithoutScroll = true;
            }
        }
        else if (availableForGrid >= rows * minRow + (rows - 1) * gap)
        {
            fitWithoutScroll = true;
        }

        return new HomeGridMetrics(
            Columns: columns,
            Rows: rows,
            ColumnStarWeight: 1.0,
            RowHeight: rowHeight,
            Gap: gap,
            PaddingLeft: padX,
            PaddingTop: padTop,
            PaddingRight: padX,
            PaddingBottom: padBottom,
            FitWithoutVerticalScroll: fitWithoutScroll);
    }
}
