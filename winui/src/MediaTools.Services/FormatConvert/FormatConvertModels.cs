#nullable enable
using System;
using System.Threading;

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
