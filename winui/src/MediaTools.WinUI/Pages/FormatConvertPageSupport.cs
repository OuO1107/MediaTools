#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MediaTools.Services.FormatConvert;

namespace MediaTools.WinUI.Pages;

internal readonly record struct FormatFilterCounts(int All, int Audio, int Video, int Image, int EncryptedMusic);

internal sealed record FormatOutputFolderGroup(
    string DirectoryPath,
    IReadOnlyList<string> OutputFiles,
    string PrimaryFileToSelect)
{
    public string FolderDisplayName
    {
        get
        {
            string trimmed = DirectoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string name = Path.GetFileName(trimmed);
            return string.IsNullOrWhiteSpace(name) ? DirectoryPath : name;
        }
    }
}

internal sealed record FormatOutputOpenPlan(
    IReadOnlyList<FormatOutputFolderGroup> Groups,
    string? FallbackDirectory,
    bool RequiresDistributionDialog,
    string SummaryText)
{
    public bool HasTargets => Groups.Count > 0 || !string.IsNullOrWhiteSpace(FallbackDirectory);
}

internal static class FormatConvertPageSupport
{
    public const string FilterAll = "all";
    public const string FilterAudio = "audio";
    public const string FilterVideo = "video";
    public const string FilterImage = "image";
    public const string FilterEncrypted = "encrypted";
    public const int DefaultDirectOpenDirectoryLimit = 4;

    public static FormatFilterCounts CountByCategory(IEnumerable<FormatMediaCategory> categories)
    {
        int all = 0, audio = 0, video = 0, image = 0, enc = 0;
        foreach (FormatMediaCategory category in categories)
        {
            all++;
            switch (category)
            {
                case FormatMediaCategory.Audio: audio++; break;
                case FormatMediaCategory.Video: video++; break;
                case FormatMediaCategory.Image: image++; break;
                case FormatMediaCategory.EncryptedMusic: enc++; break;
            }
        }
        return new FormatFilterCounts(all, audio, video, image, enc);
    }

    public static bool MatchesFilter(FormatMediaCategory category, string filterKey) => filterKey switch
    {
        FilterAudio => category == FormatMediaCategory.Audio,
        FilterVideo => category == FormatMediaCategory.Video,
        FilterImage => category == FormatMediaCategory.Image,
        FilterEncrypted => category == FormatMediaCategory.EncryptedMusic,
        _ => true
    };

    public static string CategoryGlyph(FormatMediaCategory category) => category switch
    {
        FormatMediaCategory.Audio => "\uE8D6",
        FormatMediaCategory.Video => "\uE714",
        FormatMediaCategory.Image => "\uEB9F",
        FormatMediaCategory.EncryptedMusic => "\uE72E",
        _ => "\uE8A5"
    };

    public static string FormatFileSize(long bytes)
    {
        if (bytes < 0) return string.Empty;
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / 1048576.0:0.0} MB";
        return $"{bytes / 1073741824.0:0.00} GB";
    }

    public static string FormatStreamSummary(long fileBytes, MediaStreamInfo? info)
    {
        string size = FormatFileSize(fileBytes);
        if (info is not { Probed: true }) return size;
        var parts = new List<string>(4);
        if (!string.IsNullOrEmpty(size)) parts.Add(size);
        if (info.HasVideo && !string.IsNullOrEmpty(info.VideoCodec))
            parts.Add(info.VideoCodec.ToUpperInvariant());
        if (info.HasAudio && !string.IsNullOrEmpty(info.AudioCodec))
            parts.Add(info.AudioCodec.ToUpperInvariant());
        if (info.DurationSeconds > 0.5)
        {
            TimeSpan ts = TimeSpan.FromSeconds(info.DurationSeconds);
            parts.Add(ts.TotalHours >= 1 ? ts.ToString(@"hh\:mm\:ss") : ts.ToString(@"mm\:ss"));
        }
        return string.Join(" · ", parts);
    }

    /// <summary>应用快捷预设，返回该条目新的目标格式 ID（null 表示该条不受此预设影响）。</summary>
    public static string? ResolvePresetTargetId(FormatPresetKind preset, FormatMediaCategory category, string sourcePath)
    {
        return preset switch
        {
            FormatPresetKind.AllLossless => FormatConvertCatalog.SelectDefaultTarget(category, sourcePath, null).Id,
            FormatPresetKind.ExtractAudioMp3 => category == FormatMediaCategory.Video ? "extract:mp3" : null,
            FormatPresetKind.ExtractAudioFlac => category == FormatMediaCategory.Video ? "extract:flac" : null,
            FormatPresetKind.VideoToMp4 => category == FormatMediaCategory.Video ? "mp4" : null,
            FormatPresetKind.ImageToPng => category == FormatMediaCategory.Image ? "png" : null,
            _ => null
        };
    }

    /// <summary>
    /// 规划「打开文件夹」动作：按实际输出目录聚合所有已完成文件，单目录直接定位选中，
    /// 多源目录（≤ 阈值）逐个打开并提示分布，超过阈值则交由分布清单弹框避免瞬间弹出过多资源管理器窗口。
    /// </summary>
    public static FormatOutputOpenPlan BuildOpenOutputsPlan(
        IEnumerable<string> completedOutputPaths,
        string? configuredOutputDirectory,
        int directOpenDirectoryLimit = DefaultDirectOpenDirectoryLimit)
    {
        int limit = Math.Max(1, directOpenDirectoryLimit);
        var orderedDirs = new List<string>();
        var filesByDir = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (completedOutputPaths is not null)
        {
            foreach (string? raw in completedOutputPaths)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string fullPath;
                try { fullPath = Path.GetFullPath(raw.Trim()); }
                catch { continue; }
                if (!seenFiles.Add(fullPath)) continue;

                string? dir = Path.GetDirectoryName(fullPath);
                if (string.IsNullOrWhiteSpace(dir)) continue;

                if (!filesByDir.TryGetValue(dir, out List<string>? bucket))
                {
                    bucket = new List<string>();
                    filesByDir[dir] = bucket;
                    orderedDirs.Add(dir);
                }
                bucket.Add(fullPath);
            }
        }

        if (orderedDirs.Count == 0)
        {
            string? fallback = null;
            if (!string.IsNullOrWhiteSpace(configuredOutputDirectory))
            {
                try { fallback = Path.GetFullPath(configuredOutputDirectory.Trim()); }
                catch { fallback = configuredOutputDirectory.Trim(); }
            }
            string emptySummary = string.IsNullOrWhiteSpace(fallback)
                ? "尚无已完成的输出文件。"
                : $"当前输出目录：{fallback}";
            return new FormatOutputOpenPlan(Array.Empty<FormatOutputFolderGroup>(), fallback, false, emptySummary);
        }

        var groups = new List<FormatOutputFolderGroup>(orderedDirs.Count);
        int totalFiles = 0;
        foreach (string dir in orderedDirs)
        {
            List<string> files = filesByDir[dir];
            totalFiles += files.Count;
            groups.Add(new FormatOutputFolderGroup(dir, files, files[0]));
        }

        bool requiresDialog = groups.Count > limit;
        string summary;
        if (groups.Count == 1)
        {
            FormatOutputFolderGroup only = groups[0];
            summary = $"输出到 {only.DirectoryPath}（{only.OutputFiles.Count} 个文件）";
        }
        else
        {
            string brief = string.Join("、", groups.Take(4).Select(g => $"{g.FolderDisplayName}({g.OutputFiles.Count})"));
            if (groups.Count > 4) brief += $" 等 {groups.Count} 个目录";
            summary = $"共 {totalFiles} 个文件分布在 {groups.Count} 个目录：{brief}";
        }

        return new FormatOutputOpenPlan(groups, null, requiresDialog, summary);
    }

    /// <summary>生成 explorer.exe 原生参数，避免 ArgumentList 转义引号导致 /select 失效。</summary>
    public static string BuildExplorerArguments(string targetPath, bool selectFile)
    {
        string clean = (targetPath ?? string.Empty).Trim().Replace("\"", string.Empty);
        return selectFile ? $"/select,\"{clean}\"" : $"\"{clean}\"";
    }

    /// <summary>生成可追溯落点的结构化转换日志行。</summary>
    public static string FormatConversionLogEntry(
        string status,
        string sourcePath,
        string? outputPath,
        FormatMediaCategory category,
        string targetId,
        bool usedTranscode,
        string? detail)
    {
        string mode = usedTranscode ? "转码" : "无损/流复制";
        string outputPart = string.IsNullOrWhiteSpace(outputPath) ? "无" : outputPath;
        string detailPart = string.IsNullOrWhiteSpace(detail) ? string.Empty : $" | 说明={detail}";
        return $"{status}：源={sourcePath} -> 输出={outputPart} | 分类={category} 目标={targetId} 模式={mode}{detailPart}";
    }
}
