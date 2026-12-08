#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using MediaTools.Modules.Sorter;
using MediaTools.WinUI.Win2D;

internal static class Win2DProjectionSelfTest
{
    private static int _checks;

    private static void Require(bool condition, string message)
    {
        _checks++;
        if (!condition) throw new InvalidOperationException(message);
    }

    public static void Main()
    {
        var files = new List<MediaFile>
        {
            new() { IsVideo = true, Category = MediaOrientation.Horizontal, Group = "20261208" },
            new() { IsVideo = true, Category = MediaOrientation.Vertical, Group = "20261208" },
            new() { IsVideo = true, Category = MediaOrientation.Square, Group = "20261208" },
            new() { IsVideo = false, Category = MediaOrientation.Image, Group = "20261208" },
            new() { IsVideo = true, Category = MediaOrientation.Unknown, Group = "20261209" },
            new() { IsVideo = true, Category = MediaOrientation.Review, Review = true, Group = "20261209" }
        };

        IReadOnlyList<CategoryBlockKind> projected = CategoryBlockProjection.ProjectFiles(files);
        Require(projected.Count == 6, "五桶夹具投影数量错误");
        Require(projected.Contains(CategoryBlockKind.Horizontal)
            && projected.Contains(CategoryBlockKind.Vertical)
            && projected.Contains(CategoryBlockKind.Square)
            && projected.Contains(CategoryBlockKind.Image)
            && projected.Count(item => item == CategoryBlockKind.Review) == 2,
            "五种几何形态或待确认映射缺失");

        IReadOnlyList<CategoryBlockGroup> groups = CategoryBlockProjection.GroupFiles(files);
        Require(groups.Count == 2 && groups.Any(group => group.Items.Count == 4)
            && groups.Any(group => group.Items.Count == 2), "按文件夹分组投影错误");

        IReadOnlyList<double> shares = CategoryBlockProjection.NormalizeShares(new[] { 2d, 3d, 5d, 0d, 0d });
        Require(shares.Count == 5 && Math.Abs(shares.Sum() - 1d) < 0.000001d, "占比未归一化到1");
        Require(Math.Abs(shares[0] - 0.2d) < 0.000001d && Math.Abs(shares[2] - 0.5d) < 0.000001d,
            "占比计算不保持五桶权重");

        IReadOnlyList<double> zeros = CategoryBlockProjection.NormalizeShares(new[] { double.NaN, -1d, 0d });
        Require(zeros.Count == 5 && zeros.All(value => value == 0d), "非法或空权重不能产生伪造占比");
        Console.WriteLine("PASS_WIN2D_PROJECTION checks=" + _checks);
    }
}
