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

/// <summary>首页 9 卡统一网格几何：全列等宽（1*）、全行等高，宽屏默认 3x3 对齐，保证统一装饰图舞台不撑乱网格。</summary>
internal static class HomeGridLayout
{
    internal const double TopBarInset = 56;
    internal const double WideBreakpoint = 1000;
    internal const double NarrowBreakpoint = 680;
    internal const double SpaciousBreakpoint = 1440;
    internal const double DesktopMinRowHeight = 186;
    internal const double DesktopMaxRowHeight = 224;
    internal const double NarrowRowHeight = 182;

    internal static HomeGridMetrics Compute(double viewportWidth, double viewportHeight, bool hasMissingToolsBanner, int tileCount = 9)
    {
        double w = double.IsFinite(viewportWidth) && viewportWidth > 0 ? viewportWidth : 1180;
        double h = double.IsFinite(viewportHeight) && viewportHeight > 0 ? viewportHeight : 800;
        int count = Math.Max(1, tileCount);

        bool narrow = w < NarrowBreakpoint;
        bool wide = w >= WideBreakpoint;
        bool spacious = w >= SpaciousBreakpoint;

        int columns = narrow ? 1 : wide ? 3 : 2;
        int rows = (count + columns - 1) / columns;
        double gap = spacious ? 14 : 12;

        double padX = narrow ? 14 : spacious ? 32 : wide ? 24 : 18;
        // 顶栏已悬浮铺盖在窗口顶部 56px 之上，首屏顶部必须留足 56px 安全区，窄窗与宽屏均不遮挡上沿。
        double padTop = TopBarInset + (narrow ? 12 : spacious ? 16 : 12);
        double padBottom = narrow ? 18 : spacious ? 22 : 18;

        double headerReserve = (narrow ? 136 : 102) + (hasMissingToolsBanner ? 32 : 0) + padTop + padBottom;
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
