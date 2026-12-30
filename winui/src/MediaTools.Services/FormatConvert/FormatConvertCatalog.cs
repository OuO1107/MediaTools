#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MediaTools.Services.FormatConvert.EncryptedMusic;

namespace MediaTools.Services.FormatConvert;

/// <summary>
/// 聚合格式转换目录、无损优先目标排序、智能默认格式推荐与视频流复制兼容性判定。
/// 普通目录与兼容性规则委托 Rust 原生后端；加密音乐分类/目标保留原 C# 接缝。
/// </summary>
public static class FormatConvertCatalog
{
    public static readonly IReadOnlyList<FormatTargetOption> AudioTargets = FormatNative.Targets("audio");
    public static readonly IReadOnlyList<FormatTargetOption> VideoTargets = FormatNative.Targets("video");
    public static readonly IReadOnlyList<FormatTargetOption> ImageTargets = FormatNative.Targets("image");

    // 加密音乐目标属于不迁移的加密处理接缝。
    public static readonly IReadOnlyList<FormatTargetOption> EncryptedMusicTargets = new[]
    {
        new FormatTargetOption("restore", "", "原样还原", "原样还原 · 无损", IsLossless: true, IsOriginalRestore: true),
        new FormatTargetOption("flac", ".flac", "FLAC", "FLAC · 无损", IsLossless: true),
        new FormatTargetOption("wav", ".wav", "WAV", "WAV · 无损", IsLossless: true),
        new FormatTargetOption("mp3", ".mp3", "MP3", "MP3 · 有损", IsLossless: false),
        new FormatTargetOption("aac", ".aac", "AAC", "AAC · 有损", IsLossless: false),
        new FormatTargetOption("ogg", ".ogg", "OGG", "OGG · 有损", IsLossless: false)
    };

    public static readonly string[] AllSupportedFilePickerFilters = new[]
    {
        // 音频
        ".mp3", ".wav", ".flac", ".aac", ".ogg", ".m4a", ".opus", ".wma", ".aiff", ".ape",
        // 视频
        ".mp4", ".mov", ".mkv", ".webm", ".avi", ".flv", ".wmv", ".m4v", ".ts", ".m2ts",
        // 图片
        ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".tif", ".tiff", ".gif", ".heic", ".heif",
        // 加密音乐
        ".ncm", ".qmc0", ".qmc2", ".qmc3", ".qmcflac", ".qmcogg", ".mflac", ".mflac0", ".mflach",
        ".mgg", ".mgg0", ".mgg1", ".mggl", ".tkm", ".tm0", ".tm2", ".tm3", ".tm6",
        ".kgm", ".kgma", ".vpr", ".kgg", ".kge", ".kwm"
    };

    public static bool TryClassify(string pathOrFileName, out FormatMediaCategory category, out string sourceFormatBadge)
    {
        category = default;
        sourceFormatBadge = string.Empty;
        if (string.IsNullOrWhiteSpace(pathOrFileName)) return false;

        // 优先检查加密音乐（包括 .kgm.flac 等双扩展名，原加密接缝）。
        if (EncryptedMusicDecryptor.IsEncryptedMusicPath(pathOrFileName))
        {
            category = FormatMediaCategory.EncryptedMusic;
            sourceFormatBadge = EncryptedMusicDecryptor.GetContainerExtension(pathOrFileName).TrimStart('.').ToUpperInvariant();
            return true;
        }

        (string? categoryKey, string badge) = FormatNative.Classify(pathOrFileName);
        if (categoryKey is null) return false;
        category = categoryKey switch
        {
            "audio" => FormatMediaCategory.Audio,
            "video" => FormatMediaCategory.Video,
            "image" => FormatMediaCategory.Image,
            _ => default
        };
        sourceFormatBadge = badge;
        return true;
    }

    public static IReadOnlyList<FormatTargetOption> GetTargets(FormatMediaCategory category) => category switch
    {
        FormatMediaCategory.Audio => AudioTargets,
        FormatMediaCategory.Video => VideoTargets,
        FormatMediaCategory.Image => ImageTargets,
        FormatMediaCategory.EncryptedMusic => EncryptedMusicTargets,
        _ => AudioTargets
    };

    public static FormatTargetOption? FindTarget(FormatMediaCategory category, string? targetId)
    {
        if (string.IsNullOrWhiteSpace(targetId)) return null;
        return GetTargets(category).FirstOrDefault(t => t.Id.Equals(targetId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>拖入文件时自动匹配最佳目标格式：普通分类委托 Rust，加密音乐保留原接缝。</summary>
    public static FormatTargetOption SelectDefaultTarget(
        FormatMediaCategory category,
        string sourcePath,
        FormatConvertPreferences? preferences = null)
    {
        if (category == FormatMediaCategory.EncryptedMusic)
        {
            FormatTargetOption? prefEnc = FindTarget(category, preferences?.EncryptedTargetId);
            return prefEnc ?? EncryptedMusicTargets[0];
        }

        string targetId = FormatNative.DefaultTarget(category, sourcePath, preferences);
        return FindTarget(category, targetId)
            ?? throw new InvalidOperationException($"原生后端返回了未知的默认目标格式：{targetId}");
    }

    /// <summary>判断是否需要依赖 FFmpeg（仅加密音乐「原样还原」不依赖 FFmpeg）。</summary>
    public static bool RequiresFfmpeg(FormatMediaCategory category, string targetId)
    {
        if (category == FormatMediaCategory.EncryptedMusic
            && string.Equals(targetId, "restore", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return true;
    }

    /// <summary>评估视频容器转换是否必须重编码，规则委托 Rust。</summary>
    public static bool WillRequireVideoTranscode(
        FormatMediaCategory category,
        string sourcePath,
        string targetId,
        MediaStreamInfo? streamInfo)
        => FormatNative.Transcode(category, sourcePath, targetId, streamInfo);

    /// <summary>判断给定视频/音频编解码器能否直接流复制（-c copy）进目标容器。</summary>
    public static bool CanRemuxStreams(string? videoCodec, string? audioCodec, bool hasVideo, bool hasAudio, string targetContainer)
        => FormatNative.Remux(videoCodec, audioCodec, hasVideo, hasAudio, targetContainer);

    public static bool IsVideoCodecCompatible(string videoCodec, string targetContainer)
        => FormatNative.VideoCodecCompatible(videoCodec, targetContainer);

    public static bool IsAudioCodecCompatible(string audioCodec, string targetContainer)
        => FormatNative.AudioCodecCompatible(audioCodec, targetContainer);

    public static string CategoryDisplayName(FormatMediaCategory category)
    {
        if (category == FormatMediaCategory.EncryptedMusic) return "加密音乐";
        return FormatNative.DisplayName(category);
    }

    /// <summary>收集拖入的文件与文件夹中的所有受支持文件（递归扫描委托 Rust，分类接缝保留在 C#）。</summary>
    public static List<string> ExpandSupportedPaths(IEnumerable<string> inputPaths)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string full in FormatNative.ExpandPaths(inputPaths))
        {
            if (TryClassify(full, out _, out _) && seen.Add(full))
                results.Add(full);
        }
        return results;
    }
}
