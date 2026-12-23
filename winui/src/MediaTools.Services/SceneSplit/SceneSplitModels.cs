#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace MediaTools.Services.SceneSplit;

/// <summary>镜头切点检测灵敏度三档：钝（稳健防误切）/ 中（默认平衡）/ 锐（敏感捕捉）。</summary>
public enum SceneSplitSensitivity
{
    Dull = 0,
    Medium = 1,
    Sharp = 2
}

public sealed record SceneSplitVideoInfo(
    string VideoPath,
    double DurationSeconds,
    double Fps,
    int Width,
    int Height,
    bool HasAudio,
    string VideoCodec,
    string AudioCodec);

public sealed record SceneSegment(
    int Index,
    double StartSeconds,
    double EndSeconds,
    string? ThumbnailPath = null)
{
    public double DurationSeconds => Math.Max(0.0, EndSeconds - StartSeconds);

    public string FormatFileName(int totalSegments) =>
        SceneSplitNaming.FormatSegmentFileName(Index, DurationSeconds, totalSegments);
}

public sealed record SceneDetectionProgress(
    double Percent,
    string Stage,
    int CutsFound = 0,
    int FramesProcessed = 0,
    int EstimatedTotalFrames = 0);

public sealed record SceneDetectionResult(
    SceneSplitVideoInfo Video,
    SceneSplitSensitivity Sensitivity,
    double AnalysisFps,
    IReadOnlyList<SceneSegment> Segments,
    int RawCandidateCuts,
    int SuppressedFlashCuts);

public sealed record SceneExportOptions(
    string? ExportRootDirectory,
    bool OpenFolderAfterExport = true);

public sealed record SceneExportProgress(
    double Percent,
    string Stage,
    int CompletedItems,
    int TotalItems);

public sealed record SceneExportResult(
    string OutputFolder,
    IReadOnlyList<string> VideoFiles,
    string? AudioFile,
    bool HasAudio);

public static class SceneSplitNaming
{
    /// <summary>最短保留片段时长（秒）：0.15 秒及以上的每一段都完整保留、不自动合并。</summary>
    public const double MinSegmentSeconds = 0.15;

    /// <summary>整段独立音频导出文件名（与切段视频同目录，不含源文件名）。</summary>
    public const string AudioFileName = "audio.m4a";

    private static readonly Regex SegmentFilePattern = new(
        @"^\d{3,}_\d+\.\d{2}s\.mp4$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static string SanitizeFolderName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return "video";

        char[] invalid = Path.GetInvalidFileNameChars();
        char[] buffer = rawName.Trim().ToCharArray();
        for (int i = 0; i < buffer.Length; i++)
        {
            if (Array.IndexOf(invalid, buffer[i]) >= 0 || char.IsControl(buffer[i]))
                buffer[i] = '_';
        }

        string cleaned = new string(buffer).Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(cleaned))
            cleaned = "video";
        if (WindowsReservedNames.Contains(cleaned))
            cleaned += "_clips";
        return cleaned;
    }

    /// <summary>输出文件夹路径 = 导出根目录 / 原文件名（去扩展名）。</summary>
    public static string ResolveOutputFolder(string videoPath, string? exportRootDirectory)
    {
        if (string.IsNullOrWhiteSpace(videoPath))
            throw new ArgumentException("视频路径不能为空。", nameof(videoPath));

        string fullVideo = Path.GetFullPath(videoPath);
        string root = string.IsNullOrWhiteSpace(exportRootDirectory)
            ? (Path.GetDirectoryName(fullVideo) ?? Environment.CurrentDirectory)
            : Path.GetFullPath(exportRootDirectory.Trim());

        string folderName = SanitizeFolderName(Path.GetFileNameWithoutExtension(fullVideo));
        return Path.Combine(root, folderName);
    }

    /// <summary>规范片段命名：序号_时长.mp4（如 001_0.50s.mp4），不带源文件名。</summary>
    public static string FormatSegmentFileName(int oneBasedIndex, double durationSeconds, int totalSegments)
    {
        if (oneBasedIndex < 1)
            throw new ArgumentOutOfRangeException(nameof(oneBasedIndex), "序号必须从 1 开始。");

        int padWidth = Math.Max(3, Math.Max(totalSegments, oneBasedIndex).ToString(CultureInfo.InvariantCulture).Length);
        double clamped = Math.Max(0.01, durationSeconds);
        string indexPart = oneBasedIndex.ToString(CultureInfo.InvariantCulture).PadLeft(padWidth, '0');
        string durationPart = clamped.ToString("0.00", CultureInfo.InvariantCulture);
        return $"{indexPart}_{durationPart}s.mp4";
    }

    public static bool IsGeneratedSegmentFileName(string fileName) =>
        !string.IsNullOrWhiteSpace(fileName) && SegmentFilePattern.IsMatch(fileName);

    public static string FormatTimecode(double seconds)
    {
        double clamped = Math.Max(0.0, seconds);
        int totalMinutes = (int)(clamped / 60.0);
        double remSeconds = clamped - totalMinutes * 60.0;
        if (totalMinutes >= 60)
        {
            int hours = totalMinutes / 60;
            int mins = totalMinutes % 60;
            return string.Create(CultureInfo.InvariantCulture, $"{hours:00}:{mins:00}:{remSeconds:00.00}");
        }
        return string.Create(CultureInfo.InvariantCulture, $"{totalMinutes:00}:{remSeconds:00.00}");
    }

    public static string FormatDuration(double seconds)
    {
        double clamped = Math.Max(0.0, seconds);
        return string.Create(CultureInfo.InvariantCulture, $"{clamped:0.00}s");
    }

    public static string SensitivityToKey(SceneSplitSensitivity sensitivity) => sensitivity switch
    {
        SceneSplitSensitivity.Dull => "dull",
        SceneSplitSensitivity.Sharp => "sharp",
        _ => "medium"
    };

    public static SceneSplitSensitivity ParseSensitivity(string? key) => key?.Trim().ToLowerInvariant() switch
    {
        "dull" or "low" or "钝" => SceneSplitSensitivity.Dull,
        "sharp" or "high" or "锐" => SceneSplitSensitivity.Sharp,
        _ => SceneSplitSensitivity.Medium
    };

    public static string SensitivityDisplayName(SceneSplitSensitivity sensitivity) => sensitivity switch
    {
        SceneSplitSensitivity.Dull => "钝",
        SceneSplitSensitivity.Sharp => "锐",
        _ => "中"
    };
}

/// <summary>手动修正拆段表：仅支持合并相邻段 / 删除切点，刻意不提供新增切点（不做补刀）。</summary>
public static class SceneSegmentEditor
{
    /// <summary>合并 index（0-based）与下一段，相当于删除两段之间的切点。</summary>
    public static IReadOnlyList<SceneSegment> MergeWithNext(IReadOnlyList<SceneSegment> segments, int zeroBasedIndex)
    {
        if (segments is null) throw new ArgumentNullException(nameof(segments));
        if (segments.Count < 2) return segments;
        if (zeroBasedIndex < 0 || zeroBasedIndex >= segments.Count - 1)
            throw new ArgumentOutOfRangeException(nameof(zeroBasedIndex), "无法合并最后一段或越界索引。");

        var result = new List<SceneSegment>(segments.Count - 1);
        for (int i = 0; i < segments.Count; i++)
        {
            if (i == zeroBasedIndex)
            {
                SceneSegment first = segments[i];
                SceneSegment second = segments[i + 1];
                result.Add(new SceneSegment(
                    Index: result.Count + 1,
                    StartSeconds: first.StartSeconds,
                    EndSeconds: second.EndSeconds,
                    ThumbnailPath: first.ThumbnailPath ?? second.ThumbnailPath));
                i++;
            }
            else
            {
                SceneSegment current = segments[i];
                result.Add(current with { Index = result.Count + 1 });
            }
        }
        return result;
    }

    /// <summary>删除第 segmentZeroBasedIndex 段起始处的切点（将其合并到前一段）。</summary>
    public static IReadOnlyList<SceneSegment> DeleteCutBefore(IReadOnlyList<SceneSegment> segments, int segmentZeroBasedIndex)
    {
        if (segments is null) throw new ArgumentNullException(nameof(segments));
        if (segmentZeroBasedIndex <= 0 || segmentZeroBasedIndex >= segments.Count)
            throw new ArgumentOutOfRangeException(nameof(segmentZeroBasedIndex), "首段之前没有可删除的切点。");
        return MergeWithNext(segments, segmentZeroBasedIndex - 1);
    }

    public static IReadOnlyList<SceneSegment> BuildSegmentsFromCuts(
        double durationSeconds,
        IReadOnlyList<double> sortedCutTimestamps)
    {
        double total = Math.Max(0.0, durationSeconds);
        if (total <= 0.0)
            return Array.Empty<SceneSegment>();

        var segments = new List<SceneSegment>((sortedCutTimestamps?.Count ?? 0) + 1);
        double cursor = 0.0;
        if (sortedCutTimestamps is not null)
        {
            foreach (double cut in sortedCutTimestamps)
            {
                if (cut <= cursor + 1e-4 || cut >= total - 1e-4) continue;
                segments.Add(new SceneSegment(segments.Count + 1, cursor, cut));
                cursor = cut;
            }
        }

        if (segments.Count == 0 || total - cursor > 1e-4)
            segments.Add(new SceneSegment(segments.Count + 1, cursor, total));

        return segments;
    }
}
