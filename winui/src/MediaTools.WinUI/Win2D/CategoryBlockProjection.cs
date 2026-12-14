#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MediaTools.Modules.Sorter;

namespace MediaTools.WinUI.Win2D;

internal enum CategoryBlockKind { Horizontal, Vertical, Square, Image, Review }

internal sealed record CategoryBlockGroup(string Name, IReadOnlyList<CategoryBlockKind> Items)
{
    public string Target { get; init; } = string.Empty;
    public IReadOnlyList<MediaFile> Files { get; init; } = Array.Empty<MediaFile>();
    public long TotalBytes { get; init; }
}

/// <summary>把服务返回的实际分类映射到画布几何；不探测媒体内容，也不补猜未知方向。</summary>
internal static class CategoryBlockProjection
{
    public static CategoryBlockKind Project(MediaFile file)
    {
        return (CategoryBlockKind)file.CategorySlot;
    }

    public static IReadOnlyList<CategoryBlockKind> ProjectFiles(IEnumerable<MediaFile> files) =>
        files.Select(Project).ToArray();

    public static IReadOnlyList<CategoryBlockGroup> GroupFiles(IEnumerable<MediaFile> files, int sortMode = 0)
    {
        var groups = files
            .GroupBy(GroupKey, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var fileList = group.ToArray();
                return new CategoryBlockGroup(Path.GetFileName(group.Key), ProjectFiles(fileList))
                {
                    Target = group.Key,
                    Files = fileList,
                    TotalBytes = fileList.Sum(f => Math.Max(0, f.SourceLength))
                };
            });
        return (sortMode switch
        {
            1 => groups.OrderByDescending(g => g.Items.Count).ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase),
            2 => groups.OrderByDescending(g => g.TotalBytes).ThenByDescending(g => g.Items.Count),
            3 => groups.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase),
            _ => groups
        }).ToArray();
    }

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
        if (!string.IsNullOrWhiteSpace(file.TargetPath)) return Path.GetDirectoryName(file.TargetPath) ?? file.TargetPath;
        if (!string.IsNullOrWhiteSpace(file.GroupFolder)) return Path.TrimEndingDirectorySeparator(file.GroupFolder);
        if (!string.IsNullOrWhiteSpace(file.Group)) return file.Group;
        if (!string.IsNullOrWhiteSpace(file.Path)) return Path.GetDirectoryName(file.Path) ?? file.Path;
        return "未分组";
    }
}
