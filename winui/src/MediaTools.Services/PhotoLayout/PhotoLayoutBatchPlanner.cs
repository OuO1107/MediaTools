#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace MediaTools.Services.PhotoLayout;

public enum PhotoLayoutOrientation
{
    Horizontal,
    Vertical,
    Grid,
    Justified
}

public sealed record PhotoLayoutOptions(
    PhotoLayoutOrientation Mode = PhotoLayoutOrientation.Horizontal,
    int OutputWidth = 0,
    int Gap = 0,
    int Rows = 0,
    int Columns = 0);

public sealed record PhotoLayoutBatchValidation(
    bool IsCompatible,
    bool CanHorizontal,
    bool CanVertical,
    PhotoLayoutOrientation DefaultOrientation,
    IReadOnlyList<Guid> IncompatiblePhotoIds,
    string Message);

public static class PhotoLayoutBatchPlanner
{
    public static PhotoLayoutBatchValidation Validate(IEnumerable<PhotoLayoutPhoto?>? source)
    {
        PhotoLayoutPhoto?[] photos = source?.ToArray() ?? [];
        if (photos.Length == 0)
            return new(false, false, false, PhotoLayoutOrientation.Horizontal, [], "请先导入照片。");

        Guid[] invalidIds = photos.Where(photo => photo is null || photo.PixelWidth <= 0 || photo.PixelHeight <= 0)
            .Select(photo => photo?.Id ?? Guid.Empty).ToArray();
        if (invalidIds.Length > 0)
            return new(false, false, false, PhotoLayoutOrientation.Horizontal, invalidIds,
                "有照片无法读取尺寸，请检查文件后重试。");

        return new(true, true, true, PhotoLayoutOrientation.Horizontal, [], string.Empty);
    }

    public static (int Rows, int Columns) ResolveGrid(int count, int rows, int columns)
    {
        if (count <= 0) return (0, 0);
        if (columns <= 0)
            columns = rows > 0 ? 1 + (count - 1) / rows : (int)Math.Ceiling(Math.Sqrt(count));
        return (Math.Max(rows, 1 + (count - 1) / columns), columns);
    }

    public static PhotoLayoutBounds[] Plan(IReadOnlyList<PhotoLayoutPhoto?>? photos, PhotoLayoutOptions? options)
        => Compute(photos, options).Tiles;

    public static void ApplyLayout(IList<PhotoLayoutPhoto>? photos, PhotoLayoutOrientation orientation)
        => ApplyLayout(photos, new PhotoLayoutOptions(orientation));

    public static PhotoLayoutBounds ApplyLayout(IList<PhotoLayoutPhoto>? photos, PhotoLayoutOptions? options)
    {
        if (photos is null) return default;
        var (tiles, canvas) = Compute(photos as IReadOnlyList<PhotoLayoutPhoto?> ?? photos.ToArray(), options);
        for (int i = 0; i < tiles.Length; i++)
        {
            if (photos[i] is not { } photo) continue;
            photo.X = tiles[i].Left;
            photo.Y = tiles[i].Top;
            photo.Width = tiles[i].Width;
            photo.Height = tiles[i].Height;
        }
        return canvas;
    }

    private static (PhotoLayoutBounds[] Tiles, PhotoLayoutBounds Canvas) Compute(
        IReadOnlyList<PhotoLayoutPhoto?>? photos, PhotoLayoutOptions? options)
    {
        if (photos is null || photos.Count == 0) return ([], default);
        options ??= new PhotoLayoutOptions();
        int count = photos.Count;
        var tiles = new PhotoLayoutBounds[count];
        var ratios = new double[count];
        double minWidth = double.MaxValue;
        double minHeight = double.MaxValue;
        for (int i = 0; i < count; i++)
        {
            // 旧存档里的空项保留原下标，按正方形占位，不参与自然分辨率计算。
            PhotoLayoutPhoto? photo = photos[i];
            if (photo is null || photo.PixelWidth <= 0 || photo.PixelHeight <= 0)
            {
                ratios[i] = 1;
                continue;
            }
            double width = photo.PixelWidth;
            double height = photo.PixelHeight;
            double crop = photo.CropAspectRatio;
            double ratio = crop >= 1d / int.MaxValue && crop <= int.MaxValue ? crop : width / height;
            ratios[i] = ratio;
            minWidth = Math.Min(minWidth, Math.Min(width, height * ratio));
            minHeight = Math.Min(minHeight, Math.Min(height, width / ratio));
        }
        if (minWidth == double.MaxValue) minWidth = minHeight = 1;

        double gap = Math.Max(0, options.Gap);
        if (options.Mode == PhotoLayoutOrientation.Vertical)
        {
            double width = options.OutputWidth > 0 ? options.OutputWidth : minWidth;
            double y = 0;
            for (int i = 0; i < count; i++)
            {
                tiles[i] = new(0, y, width, width / ratios[i]);
                y = tiles[i].Bottom + gap;
            }
            return (tiles, new(0, 0, width, tiles[^1].Bottom));
        }

        if (options.Mode == PhotoLayoutOrientation.Grid)
        {
            var (rows, columns) = ResolveGrid(count, options.Rows, options.Columns);
            double width = options.OutputWidth > 0 ? options.OutputWidth
                : Math.Min(minWidth, minHeight) * columns + gap * (columns - 1);
            gap = FitGap(gap, width, columns);
            double side = (width - gap * (columns - 1)) / columns;
            for (int i = 0; i < count; i++)
                tiles[i] = new(i % columns * (side + gap), i / columns * (side + gap), side, side);
            return (tiles, new(0, 0, width, side * rows + gap * (rows - 1)));
        }

        // 横向拼接即单行。等高行按剩余照片的总宽高比分行，逐行反推满宽时的高度。
        int rowsLeft = options.Mode == PhotoLayoutOrientation.Justified ? (int)Math.Round(Math.Sqrt(count)) : 1;
        double ratioLeft = ratios.Sum();
        double canvasWidth = options.OutputWidth > 0 ? options.OutputWidth
            : (minHeight * ratioLeft + gap * (count - rowsLeft)) / rowsLeft;
        int start = 0;
        double top = 0;
        while (rowsLeft > 0)
        {
            double target = ratioLeft / rowsLeft;
            double rowRatio = ratios[start];
            int end = start + 1;
            // 选最接近目标宽度的断点，给后续每行至少留一张。
            while (end <= count - rowsLeft)
            {
                double next = rowRatio + ratios[end];
                if (rowsLeft > 1 && Math.Abs(next - target) > Math.Abs(rowRatio - target)) break;
                rowRatio = next;
                end++;
            }
            double rowGap = FitGap(gap, canvasWidth, end - start);
            double rowHeight = (canvasWidth - rowGap * (end - start - 1)) / rowRatio;
            double left = 0;
            for (int i = start; i < end; i++)
            {
                tiles[i] = new(left, top, rowHeight * ratios[i], rowHeight);
                left = tiles[i].Right + rowGap;
            }
            top += rowHeight + gap;
            ratioLeft -= rowRatio;
            rowsLeft--;
            start = end;
        }
        return (tiles, new(0, 0, canvasWidth, tiles[^1].Bottom));
    }

    // 输出宽度过窄时先压缩间距，保证每张至少能分到正宽度。
    private static double FitGap(double gap, double width, int columns)
        => columns <= 1 ? gap : Math.Min(gap, Math.Max(0, width - columns) / (columns - 1));
}
