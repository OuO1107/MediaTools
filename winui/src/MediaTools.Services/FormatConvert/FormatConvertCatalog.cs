#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MediaTools.Services.FormatConvert.EncryptedMusic;

namespace MediaTools.Services.FormatConvert;

/// <summary>
/// 聚合格式转换目录、无损优先目标排序、智能默认格式推荐与视频流复制兼容性判定。
/// </summary>
public static class FormatConvertCatalog
{
    private static readonly HashSet<string> AudioInputExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".wav", ".flac", ".aac", ".ogg",
        ".m4a", ".opus", ".wma", ".aif", ".aiff", ".ape", ".alac", ".amr"
    };

    private static readonly HashSet<string> VideoInputExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".mkv", ".webm",
        ".avi", ".flv", ".wmv", ".m4v", ".ts", ".m2ts", ".mts", ".mpg", ".mpeg", ".3gp"
    };

    private static readonly HashSet<string> ImageInputExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp",
        ".bmp", ".tif", ".tiff", ".gif", ".jfif", ".heic", ".heif", ".avif"
    };

    // 无损档全部排最前并带「无损」标记，有损档如实标「有损」
    public static readonly IReadOnlyList<FormatTargetOption> AudioTargets = new[]
    {
        new FormatTargetOption("flac", ".flac", "FLAC", "FLAC · 无损", IsLossless: true),
        new FormatTargetOption("wav", ".wav", "WAV", "WAV · 无损", IsLossless: true),
        new FormatTargetOption("mp3", ".mp3", "MP3", "MP3 · 有损", IsLossless: false),
        new FormatTargetOption("aac", ".aac", "AAC", "AAC · 有损", IsLossless: false),
        new FormatTargetOption("ogg", ".ogg", "OGG", "OGG · 有损", IsLossless: false)
    };

    public static readonly IReadOnlyList<FormatTargetOption> VideoTargets = new[]
    {
        new FormatTargetOption("mkv", ".mkv", "MKV", "MKV · 无损换封装", IsLossless: true),
        new FormatTargetOption("mp4", ".mp4", "MP4", "MP4 · 无损优先", IsLossless: true),
        new FormatTargetOption("mov", ".mov", "MOV", "MOV · 无损优先", IsLossless: true),
        new FormatTargetOption("webm", ".webm", "WebM", "WebM · 兼容封装", IsLossless: false),
        new FormatTargetOption("extract:flac", ".flac", "FLAC", "提取 FLAC · 无损", IsLossless: true, IsAudioExtraction: true),
        new FormatTargetOption("extract:wav", ".wav", "WAV", "提取 WAV · 无损", IsLossless: true, IsAudioExtraction: true),
        new FormatTargetOption("extract:mp3", ".mp3", "MP3", "提取 MP3 · 有损", IsLossless: false, IsAudioExtraction: true),
        new FormatTargetOption("extract:aac", ".aac", "AAC", "提取 AAC · 有损", IsLossless: false, IsAudioExtraction: true),
        new FormatTargetOption("extract:ogg", ".ogg", "OGG", "提取 OGG · 有损", IsLossless: false, IsAudioExtraction: true)
    };

    public static readonly IReadOnlyList<FormatTargetOption> ImageTargets = new[]
    {
        new FormatTargetOption("png", ".png", "PNG", "PNG · 无损", IsLossless: true),
        new FormatTargetOption("webp-lossless", ".webp", "WebP", "WebP · 无损", IsLossless: true),
        new FormatTargetOption("webp", ".webp", "WebP", "WebP · 有损", IsLossless: false),
        new FormatTargetOption("jpg", ".jpg", "JPG", "JPG · 有损", IsLossless: false)
    };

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

        // 优先检查加密音乐（包括 .kgm.flac 等双扩展名）
        if (EncryptedMusicDecryptor.IsEncryptedMusicPath(pathOrFileName))
        {
            category = FormatMediaCategory.EncryptedMusic;
            sourceFormatBadge = EncryptedMusicDecryptor.GetContainerExtension(pathOrFileName).TrimStart('.').ToUpperInvariant();
            return true;
        }

        string ext = Path.GetExtension(pathOrFileName).ToLowerInvariant();
        if (string.IsNullOrEmpty(ext)) return false;

        if (AudioInputExtensions.Contains(ext))
        {
            category = FormatMediaCategory.Audio;
            sourceFormatBadge = ext.TrimStart('.').ToUpperInvariant();
            return true;
        }

        if (VideoInputExtensions.Contains(ext))
        {
            category = FormatMediaCategory.Video;
            sourceFormatBadge = ext.TrimStart('.').ToUpperInvariant();
            return true;
        }

        if (ImageInputExtensions.Contains(ext))
        {
            category = FormatMediaCategory.Image;
            sourceFormatBadge = ext.TrimStart('.').ToUpperInvariant();
            return true;
        }

        return false;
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

    /// <summary>拖入文件时自动匹配最佳目标格式：无损优先写死，同时尊重用户记住的同类偏好（不与源格式同后缀空转）。</summary>
    public static FormatTargetOption SelectDefaultTarget(
        FormatMediaCategory category,
        string sourcePath,
        FormatConvertPreferences? preferences = null)
    {
        string sourceExt = Path.GetExtension(sourcePath).ToLowerInvariant();

        if (category == FormatMediaCategory.EncryptedMusic)
        {
            FormatTargetOption? prefEnc = FindTarget(category, preferences?.EncryptedTargetId);
            return prefEnc ?? EncryptedMusicTargets[0]; // 默认永远是「原样还原 · 无损」
        }

        if (category == FormatMediaCategory.Audio)
        {
            FormatTargetOption? prefAudio = FindTarget(category, preferences?.AudioTargetId);
            if (prefAudio is not null && !IsSameFormat(sourceExt, prefAudio.Extension))
                return prefAudio;
            // 无损优先：flac ↔ wav 互转无损；其他音频默认转 flac 无损
            return sourceExt == ".flac" ? FindTarget(category, "wav")! : FindTarget(category, "flac")!;
        }

        if (category == FormatMediaCategory.Image)
        {
            FormatTargetOption? prefImg = FindTarget(category, preferences?.ImageTargetId);
            if (prefImg is not null && !IsSameFormat(sourceExt, prefImg.Extension))
                return prefImg;
            // 图片默认 png 无损；若源图已是 png 则自动配无损 WebP 避免空转
            return sourceExt == ".png" ? FindTarget(category, "webp-lossless")! : FindTarget(category, "png")!;
        }

        // 视频：无损换封装优先
        FormatTargetOption? prefVideo = FindTarget(category, preferences?.VideoTargetId);
        if (prefVideo is not null && (prefVideo.IsAudioExtraction || !IsSameFormat(sourceExt, prefVideo.Extension)))
            return prefVideo;

        return sourceExt switch
        {
            ".mp4" => FindTarget(category, "mkv")!,   // MP4 → MKV 100% 无损流复制
            ".webm" => FindTarget(category, "mkv")!,  // WebM → MKV 100% 无损流复制
            _ => FindTarget(category, "mp4")!         // MOV/MKV/AVI/TS 等默认 MP4（优先无损流复制）
        };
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

    /// <summary>评估视频容器转换是否必须重编码（行尾标「转码」的客观依据）。</summary>
    public static bool WillRequireVideoTranscode(
        FormatMediaCategory category,
        string sourcePath,
        string targetId,
        MediaStreamInfo? streamInfo)
    {
        if (category != FormatMediaCategory.Video) return false;
        FormatTargetOption? target = FindTarget(category, targetId);
        if (target is null || target.IsAudioExtraction) return false;

        string targetContainer = target.Id.ToLowerInvariant();
        if (streamInfo is { Probed: true })
        {
            return !CanRemuxStreams(streamInfo.VideoCodec, streamInfo.AudioCodec, streamInfo.HasVideo, streamInfo.HasAudio, targetContainer);
        }

        // 未探测到具体编码时的静态预测
        string srcExt = Path.GetExtension(sourcePath).ToLowerInvariant();
        if (targetContainer == "mkv") return false;
        if (targetContainer == "webm") return srcExt != ".webm";
        if (targetContainer is "mp4" or "mov")
            return srcExt is ".webm" or ".wmv" or ".avi" or ".flv";
        return false;
    }

    /// <summary>判断给定视频/音频编解码器能否直接流复制（-c copy）进目标容器。</summary>
    public static bool CanRemuxStreams(string? videoCodec, string? audioCodec, bool hasVideo, bool hasAudio, string targetContainer)
    {
        string vc = (videoCodec ?? string.Empty).Trim().ToLowerInvariant();
        string ac = (audioCodec ?? string.Empty).Trim().ToLowerInvariant();
        string container = targetContainer.Trim().ToLowerInvariant();

        bool videoOk = !hasVideo || string.IsNullOrEmpty(vc) || IsVideoCodecCompatible(vc, container);
        bool audioOk = !hasAudio || string.IsNullOrEmpty(ac) || IsAudioCodecCompatible(ac, container);
        return videoOk && audioOk;
    }

    public static bool IsVideoCodecCompatible(string videoCodec, string targetContainer)
    {
        string vc = videoCodec.Trim().ToLowerInvariant();
        return targetContainer switch
        {
            "mkv" => true,
            "mp4" => vc is "h264" or "hevc" or "h265" or "mpeg4" or "av1" or "vp9" or "mjpeg" or "mpeg2video",
            "mov" => vc is "h264" or "hevc" or "h265" or "prores" or "dnxhd" or "mjpeg" or "mpeg4" or "mpeg2video",
            "webm" => vc is "vp8" or "vp9" or "av1",
            _ => false
        };
    }

    public static bool IsAudioCodecCompatible(string audioCodec, string targetContainer)
    {
        string ac = audioCodec.Trim().ToLowerInvariant();
        return targetContainer switch
        {
            "mkv" => true,
            "mp4" => ac is "aac" or "mp3" or "ac3" or "eac3" or "alac" or "opus" or "flac",
            "mov" => ac is "aac" or "mp3" or "alac" or "ac3" || ac.StartsWith("pcm_", StringComparison.Ordinal),
            "webm" => ac is "opus" or "vorbis",
            _ => false
        };
    }

    public static string CategoryDisplayName(FormatMediaCategory category) => category switch
    {
        FormatMediaCategory.Audio => "音频",
        FormatMediaCategory.Video => "视频",
        FormatMediaCategory.Image => "图片",
        FormatMediaCategory.EncryptedMusic => "加密音乐",
        _ => "其他"
    };

    /// <summary>收集拖入的文件与文件夹中的所有受支持文件（递归扫描目录，自动去重）。</summary>
    public static List<string> ExpandSupportedPaths(IEnumerable<string> inputPaths)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            string full;
            try { full = Path.GetFullPath(path); }
            catch { return; }
            if (TryClassify(full, out _, out _) && seen.Add(full))
                results.Add(full);
        }

        foreach (string raw in inputPaths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            try
            {
                if (File.Exists(raw))
                {
                    TryAddFile(raw);
                }
                else if (Directory.Exists(raw))
                {
                    var stack = new Stack<string>();
                    stack.Push(Path.GetFullPath(raw));
                    while (stack.Count > 0)
                    {
                        string current = stack.Pop();
                        try
                        {
                            foreach (string file in Directory.EnumerateFiles(current))
                                TryAddFile(file);
                            foreach (string dir in Directory.EnumerateDirectories(current))
                            {
                                try
                                {
                                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
                                    stack.Push(dir);
                                }
                                catch (IOException) { }
                                catch (UnauthorizedAccessException) { }
                            }
                        }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
        }

        return results;
    }

    private static bool IsSameFormat(string sourceExt, string targetExt)
    {
        if (string.IsNullOrEmpty(targetExt)) return false;
        if (sourceExt.Equals(targetExt, StringComparison.OrdinalIgnoreCase)) return true;
        if ((sourceExt is ".jpg" or ".jpeg") && (targetExt is ".jpg" or ".jpeg")) return true;
        return false;
    }
}
