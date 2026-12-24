#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using MediaTools.Services.FormatConvert;

namespace MediaTools.WinUI.Pages;

internal readonly record struct FormatFilterCounts(int All, int Audio, int Video, int Image, int EncryptedMusic);

internal static class FormatConvertPageSupport
{
    public const string FilterAll = "all";
    public const string FilterAudio = "audio";
    public const string FilterVideo = "video";
    public const string FilterImage = "image";
    public const string FilterEncrypted = "encrypted";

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
}
