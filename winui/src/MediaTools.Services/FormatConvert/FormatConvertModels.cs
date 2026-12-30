#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using MediaTools.Services.Native;

namespace MediaTools.Services.FormatConvert;

public enum FormatMediaCategory
{
    Audio,
    Video,
    Image,
    EncryptedMusic
}

public enum FormatJobStatus
{
    Pending,
    Running,
    Completed,
    Failed,
    Cancelled
}

public enum FormatPresetKind
{
    AllLossless,
    ExtractAudioMp3,
    ExtractAudioFlac,
    VideoToMp4,
    ImageToPng
}

public sealed record FormatTargetOption(
    string Id,
    string Extension,
    string ShortName,
    string DisplayLabel,
    bool IsLossless,
    bool IsAudioExtraction = false,
    bool IsOriginalRestore = false)
{
    public override string ToString() => DisplayLabel;
}

public sealed record MediaStreamInfo(
    bool Probed,
    double DurationSeconds,
    string VideoCodec,
    string AudioCodec,
    bool HasVideo,
    bool HasAudio,
    int AudioBitsPerSample,
    int Width,
    int Height)
{
    public static MediaStreamInfo Empty { get; } = new(false, 0, string.Empty, string.Empty, false, false, 0, 0, 0);
}

public sealed record FormatConvertPreferences(
    string AudioTargetId = "",
    string VideoTargetId = "",
    string ImageTargetId = "",
    string EncryptedTargetId = "restore");

public sealed record FormatConvertRequest(
    string SourcePath,
    FormatMediaCategory Category,
    string TargetId,
    string? OutputDirectory,
    string? FfmpegPath,
    string? FfprobePath,
    MediaStreamInfo? StreamInfo = null,
    EncryptedMusic.EncryptedMusicDecryptOptions? DecryptOptions = null);

public sealed record FormatConvertProgress(
    double Percent,
    string StageText,
    bool UsedTranscode);

public sealed record FormatConvertResult(
    bool Success,
    bool Cancelled,
    string OutputPath,
    string OutputExtension,
    bool UsedTranscode,
    string SummaryText,
    string ErrorMessage)
{
    public static FormatConvertResult Ok(string outputPath, string outputExtension, bool usedTranscode, string summaryText)
        => new(true, false, outputPath, outputExtension, usedTranscode, summaryText, string.Empty);

    public static FormatConvertResult Fail(string error)
        => new(false, false, string.Empty, string.Empty, false, string.Empty, error);

    public static FormatConvertResult Canceled()
        => new(false, true, string.Empty, string.Empty, false, "已取消", string.Empty);
}

public sealed record ImageConvertBackendItem(
    int Index,
    string SourcePath,
    string TargetId,
    string OutputPath,
    string? FfmpegPath);

public sealed record ImageConvertBackendRequest(ImageConvertBackendItem[] Items);

public sealed record ImageConvertBackendData(int Index, int Width, int Height, long Bytes, string TargetExtension);

/// <summary>
/// One image conversion batch entry. Each item carries its own cancellation
/// token; the batch also observes a shared cancellation token.
/// </summary>
public sealed record FormatConvertBatchItem(
    FormatConvertRequest Request,
    CancellationToken CancellationToken = default);

internal static class FormatNative
{
    internal static string CategoryKey(FormatMediaCategory category) => category switch
    {
        FormatMediaCategory.Audio => "audio",
        FormatMediaCategory.Video => "video",
        FormatMediaCategory.Image => "image",
        _ => "encrypted"
    };

    internal static string? ParseCategoryKey(string? value) => value switch
    {
        "audio" => "Audio",
        "video" => "Video",
        "image" => "Image",
        _ => null
    };

    internal static MediaStreamInfo ToStreamInfo(MediaStreamInfoDto? dto)
    {
        if (dto is null) return MediaStreamInfo.Empty;
        return new MediaStreamInfo(dto.Probed, dto.DurationSeconds, dto.VideoCodec ?? string.Empty,
            dto.AudioCodec ?? string.Empty, dto.HasVideo, dto.HasAudio, dto.AudioBitsPerSample,
            dto.Width, dto.Height);
    }

    internal static List<FormatTargetOption> Targets(string category)
    {
        var response = NativeBackendHost.Execute<object, TargetsResponse>(
            "format.catalog.targets", new { category });
        EnsureEnvelope(response, "读取格式目录");
        return response.Payload?.Targets?.SelectTargets() ?? new List<FormatTargetOption>();
    }

    internal static (string? Category, string Badge) Classify(string path)
    {
        var response = NativeBackendHost.Execute<object, ClassifyResponse>(
            "format.catalog.classify", new { path });
        EnsureEnvelope(response, "识别格式分类");
        return (response.Payload?.Category, response.Payload?.Badge ?? string.Empty);
    }

    internal static string DefaultTarget(FormatMediaCategory category, string sourcePath, FormatConvertPreferences? preferences)
    {
        var response = NativeBackendHost.Execute<object, TargetIdResponse>(
            "format.catalog.default", new
            {
                category = CategoryKey(category),
                sourcePath,
                preferences = new
                {
                    audioTargetId = preferences?.AudioTargetId ?? string.Empty,
                    videoTargetId = preferences?.VideoTargetId ?? string.Empty,
                    imageTargetId = preferences?.ImageTargetId ?? string.Empty
                }
            });
        EnsureEnvelope(response, "选择默认目标格式");
        return response.Payload?.TargetId ?? string.Empty;
    }

    internal static bool Transcode(FormatMediaCategory category, string sourcePath, string targetId, MediaStreamInfo? streamInfo)
    {
        var response = NativeBackendHost.Execute<object, BoolResponse>(
            "format.catalog.transcode", new
            {
                category = CategoryKey(category),
                sourcePath,
                targetId,
                streamInfo = streamInfo is null ? null : new MediaStreamInfoDto
                {
                    Probed = streamInfo.Probed,
                    DurationSeconds = streamInfo.DurationSeconds,
                    VideoCodec = streamInfo.VideoCodec,
                    AudioCodec = streamInfo.AudioCodec,
                    HasVideo = streamInfo.HasVideo,
                    HasAudio = streamInfo.HasAudio,
                    AudioBitsPerSample = streamInfo.AudioBitsPerSample,
                    Width = streamInfo.Width,
                    Height = streamInfo.Height
                }
            });
        EnsureEnvelope(response, "判定视频转码需求");
        return response.Payload?.Value ?? false;
    }

    internal static bool Remux(string? videoCodec, string? audioCodec, bool hasVideo, bool hasAudio, string targetContainer)
    {
        var response = NativeBackendHost.Execute<object, BoolResponse>(
            "format.catalog.remux", new { videoCodec, audioCodec, hasVideo, hasAudio, targetContainer });
        EnsureEnvelope(response, "判定媒体流复制兼容性");
        return response.Payload?.Value ?? false;
    }

    internal static bool VideoCodecCompatible(string videoCodec, string targetContainer)
    {
        var response = NativeBackendHost.Execute<object, BoolResponse>(
            "format.catalog.videocodec", new { videoCodec, targetContainer });
        EnsureEnvelope(response, "判定视频编码兼容性");
        return response.Payload?.Value ?? false;
    }

    internal static bool AudioCodecCompatible(string audioCodec, string targetContainer)
    {
        var response = NativeBackendHost.Execute<object, BoolResponse>(
            "format.catalog.audiocodec", new { audioCodec, targetContainer });
        EnsureEnvelope(response, "判定音频编码兼容性");
        return response.Payload?.Value ?? false;
    }

    internal static string DisplayName(FormatMediaCategory category)
    {
        var response = NativeBackendHost.Execute<object, ValueResponse>(
            "format.catalog.display", new { category = CategoryKey(category) });
        EnsureEnvelope(response, "读取分类显示名");
        return response.Payload?.Value ?? "其他";
    }

    internal static List<string> ExpandPaths(IEnumerable<string> paths)
    {
        var response = NativeBackendHost.Execute<object, FilesResponse>(
            "format.catalog.expand", new { paths = new List<string>(paths) });
        EnsureEnvelope(response, "扫描受支持媒体文件");
        return response.Payload?.Files ?? new List<string>();
    }

    internal static string OutputDirectory(string sourcePath, string? configuredOutputDirectory)
    {
        var response = NativeBackendHost.Execute<object, PathResponse>(
            "format.path.outputdir", new { sourcePath, configuredOutputDirectory });
        EnsureEnvelope(response, "规划输出目录");
        return response.Payload?.Path ?? string.Empty;
    }

    internal static string NormalizePath(string path)
    {
        var response = NativeBackendHost.Execute<object, PathResponse>(
            "format.path.normalize", new { path });
        EnsureEnvelope(response, "规范输出路径");
        return response.Payload?.Path ?? string.Empty;
    }

    internal static string ResolveUniquePath(string normalizedSource, string? configuredOutputDirectory,
        string targetExtension, string[] reserved, string stemOverride)
    {
        var response = NativeBackendHost.Execute<object, PathResponse>(
            "format.path.resolve", new
            {
                sourcePath = normalizedSource,
                configuredOutputDirectory,
                targetExtension,
                reserved,
                stemOverride
            });
        EnsureEnvelope(response, "规划非覆盖输出路径");
        return response.Payload?.Path ?? string.Empty;
    }

    internal static string SiblingTempPath(string finalOutputPath, string extensionForMuxer)
    {
        var response = NativeBackendHost.Execute<object, PathResponse>(
            "format.path.temp", new { finalOutputPath, extensionForMuxer });
        EnsureEnvelope(response, "规划临时输出路径");
        return response.Payload?.Path ?? string.Empty;
    }

    internal static (string? Path, JsonElement Entries) HistoryLoad(IReadOnlyList<string> candidates, Func<int>? cancellationStatus = null)
    {
        var response = NativeBackendHost.Execute<object, HistoryLoadResponse>(
            "format.history.load", new { candidates }, null, cancellationStatus);
        EnsureEnvelope(response, "读取格式转换历史", cancellationStatus);
        return (response.Payload?.Path, response.Payload?.Entries ?? default);
    }

    internal static HistorySaveResponse HistorySave(IReadOnlyList<string> paths, string entriesJson, Func<int>? cancellationStatus = null)
    {
        var response = NativeBackendHost.Execute<object, HistorySaveResponse>(
            "format.history.save", new { paths, entriesJson }, null, cancellationStatus);
        EnsureEnvelope(response, "保存格式转换历史", cancellationStatus);
        return response.Payload ?? new HistorySaveResponse();
    }

    internal static MediaStreamInfo Probe(string sourcePath, string ffprobePath, CancellationToken cancellationToken)
    {
        var response = NativeBackendHost.Execute<object, MediaStreamInfoDto>(
            "format.probe", new { sourcePath, ffprobePath }, null,
            () => cancellationToken.IsCancellationRequested ? 1 : 0);
        if (response.Payload is null) return MediaStreamInfo.Empty;
        return ToStreamInfo(response.Payload);
    }

    internal static MediaStreamInfo ParseFfprobeJson(string json)
    {
        var response = NativeBackendHost.Execute<object, MediaStreamInfoDto>(
            "format.probe.parse", new { json });
        if (response.Payload is null) return MediaStreamInfo.Empty;
        return ToStreamInfo(response.Payload);
    }

    internal static NativeResponse<ConvertResponsePayload> Convert(ConvertPayload payload,
        Action<ConvertProgressDto> report, Func<int>? cancellationStatus)
    {
        return NativeBackendHost.ExecuteWithProgress<ConvertPayload, ConvertResponsePayload, ConvertProgressDto>(
            "format.convert", payload, report, cancellationStatus);
    }

    internal static NativeResponse<ImageBatchResponsePayload> ConvertImages(ImageBatchPayload payload,
        Action<ImageProgressDto> report, Func<int>? cancellationStatus)
    {
        return NativeBackendHost.ExecuteWithProgress<ImageBatchPayload, ImageBatchResponsePayload, ImageProgressDto>(
            "format.images.convert", payload, report, cancellationStatus);
    }

    internal static void EnsureEnvelope<T>(NativeResponse<T> response, string action, Func<int>? cancellationStatus = null)
        where T : class
    {
        if (response.Cancelled || (cancellationStatus is not null && cancellationStatus() == 1))
            throw new OperationCanceledException();
        if (!response.Success)
            throw new InvalidOperationException($"{action}失败：{response.Error ?? "原生后端返回失败。"}");
    }
}

internal sealed class TargetsResponse
{
    public List<TargetDto> Targets { get; set; } = new();
}

internal sealed class TargetDto
{
    public string Id { get; set; } = string.Empty;
    public string Extension { get; set; } = string.Empty;
    public string ShortName { get; set; } = string.Empty;
    public string DisplayLabel { get; set; } = string.Empty;
    public bool IsLossless { get; set; }
    public bool IsAudioExtraction { get; set; }
    public bool IsOriginalRestore { get; set; }
}

internal static class TargetDtoExtensions
{
    public static List<FormatTargetOption> SelectTargets(this List<TargetDto> targets)
        => targets.Select(t => new FormatTargetOption(t.Id, t.Extension, t.ShortName, t.DisplayLabel,
            t.IsLossless, t.IsAudioExtraction, t.IsOriginalRestore)).ToList();
}

internal sealed class ClassifyResponse
{
    public string? Category { get; set; }
    public string Badge { get; set; } = string.Empty;
}

internal sealed class TargetIdResponse
{
    public string TargetId { get; set; } = string.Empty;
}

internal sealed class BoolResponse
{
    public bool Value { get; set; }
}

internal sealed class ValueResponse
{
    public string Value { get; set; } = string.Empty;
}

internal sealed class FilesResponse
{
    public List<string> Files { get; set; } = new();
}

internal sealed class PathResponse
{
    public string Path { get; set; } = string.Empty;
}

internal sealed class MediaStreamInfoDto
{
    public bool Probed { get; set; }
    public double DurationSeconds { get; set; }
    public string? VideoCodec { get; set; }
    public string? AudioCodec { get; set; }
    public bool HasVideo { get; set; }
    public bool HasAudio { get; set; }
    public int AudioBitsPerSample { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
}

internal sealed class HistoryLoadResponse
{
    public string? Path { get; set; }
    public JsonElement Entries { get; set; }
}

internal sealed class HistorySaveResponse
{
    public string? SucceededPath { get; set; }
    public List<HistoryFailureDto> Failures { get; set; } = new();
}

internal sealed class HistoryFailureDto
{
    public string Path { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
}

internal sealed class ConvertTargetPayload
{
    public string Id { get; set; } = string.Empty;
    public string Extension { get; set; } = string.Empty;
    public string ShortName { get; set; } = string.Empty;
    public bool IsLossless { get; set; }
    public bool IsAudioExtraction { get; set; }
}

internal sealed class ConvertPayload
{
    public string SourcePath { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public ConvertTargetPayload Target { get; set; } = new();
    public string FinalPath { get; set; } = string.Empty;
    public string FfmpegPath { get; set; } = string.Empty;
    public MediaStreamInfoDto? StreamInfo { get; set; }
}

internal sealed class ConvertProgressDto
{
    public double Percent { get; set; }
    public string StageText { get; set; } = string.Empty;
    public bool UsedTranscode { get; set; }
}

internal sealed class ConvertResultDto
{
    public bool Success { get; set; }
    public bool Cancelled { get; set; }
    public string OutputPath { get; set; } = string.Empty;
    public string OutputExtension { get; set; } = string.Empty;
    public bool UsedTranscode { get; set; }
    public string SummaryText { get; set; } = string.Empty;
    public string ErrorMessage { get; set; } = string.Empty;
    public bool Published { get; set; }
}

internal sealed class ConvertResponsePayload
{
    public ConvertResultDto? Result { get; set; }
}

internal sealed class ImageBatchRustItem
{
    public int Index { get; set; }
    public string SourcePath { get; set; } = string.Empty;
    public string TargetId { get; set; } = string.Empty;
    public string TargetExtension { get; set; } = string.Empty;
    public string ShortName { get; set; } = string.Empty;
    public bool IsLossless { get; set; }
    public string FinalPath { get; set; } = string.Empty;
    public string FfmpegPath { get; set; } = string.Empty;
}

internal sealed class ImageBatchPayload
{
    public List<ImageBatchRustItem> Items { get; set; } = new();
}

internal sealed class ImageProgressDto
{
    public int Index { get; set; }
    public double Percent { get; set; }
    public string StageText { get; set; } = string.Empty;
    public bool UsedTranscode { get; set; }
}

internal sealed class ImageBatchResultDto
{
    public int Index { get; set; }
    public bool Success { get; set; }
    public bool Cancelled { get; set; }
    public string OutputPath { get; set; } = string.Empty;
    public string OutputExtension { get; set; } = string.Empty;
    public bool UsedTranscode { get; set; }
    public string SummaryText { get; set; } = string.Empty;
    public string ErrorMessage { get; set; } = string.Empty;
    public bool Published { get; set; }
}

internal sealed class ImageBatchResponsePayload
{
    public List<ImageBatchResultDto>? Results { get; set; }
}
