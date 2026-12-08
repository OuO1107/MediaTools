#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MediaTools.Modules.Sorter;

namespace MediaTools.WinUI.Win2D;

internal enum CategoryBlockKind { Horizontal, Vertical, Square, Image, Review }

internal sealed record CategoryBlockGroup(string Name, IReadOnlyList<CategoryBlockKind> Items);

/// <summary>把服务返回的实际分类映射到画布几何；不探测媒体内容，也不补猜未知方向。</summary>
internal static class CategoryBlockProjection
{
    public static CategoryBlockKind Project(MediaFile file)
    {
        if (file.Review || file.Category == MediaOrientation.Review) return CategoryBlockKind.Review;
        if (!file.IsVideo) return CategoryBlockKind.Image;
        return file.Category switch
        {
            MediaOrientation.Horizontal => CategoryBlockKind.Horizontal,
            MediaOrientation.Vertical => CategoryBlockKind.Vertical,
            MediaOrientation.Square => CategoryBlockKind.Square,
            _ => CategoryBlockKind.Review
        };
    }

    public static IReadOnlyList<CategoryBlockKind> ProjectFiles(IEnumerable<MediaFile> files) =>
        files.Select(Project).ToArray();

    public static IReadOnlyList<CategoryBlockGroup> GroupFiles(IEnumerable<MediaFile> files) => files
        .GroupBy(GroupKey, StringComparer.OrdinalIgnoreCase)
        .Select(group => new CategoryBlockGroup(group.Key, ProjectFiles(group)))
        .ToArray();

    public static IReadOnlyList<double> NormalizeShares(IEnumerable<double>? values)
    {
        double[] safe = (values ?? Array.Empty<double>()).Take(5)
            .Select(static value => double.IsFinite(value) ? Math.Max(0, value) : 0)
            .ToArray();
        double total = safe.Sum();
        if (safe.Length < 5) Array.Resize(ref safe, 5);
        return total <= 0 ? safe : safe.Select(value => value / total).ToArray();
    }

    private static string GroupKey(MediaFile file)
    {
        if (!string.IsNullOrWhiteSpace(file.GroupFolder)) return Path.TrimEndingDirectorySeparator(file.GroupFolder);
        if (!string.IsNullOrWhiteSpace(file.Group)) return file.Group;
        if (!string.IsNullOrWhiteSpace(file.Path)) return Path.GetDirectoryName(file.Path) ?? file.Path;
        return "未分组";
    }
}
