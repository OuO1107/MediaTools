#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace MediaTools.Services.FormatConvert.EncryptedMusic;

public sealed record EncryptedDecryptOutcome(
    bool Success,
    string DetectedExtension,
    string SchemeLabel,
    string ErrorMessage)
{
    public static EncryptedDecryptOutcome Ok(string extension, string schemeLabel)
        => new(true, extension.StartsWith('.') ? extension.ToLowerInvariant() : "." + extension.ToLowerInvariant(), schemeLabel, string.Empty);

    public static EncryptedDecryptOutcome Fail(string error)
        => new(false, string.Empty, string.Empty, error);
}

public sealed class EncryptedMusicDecryptOptions
{
    public string? KggDatabasePath { get; init; }
    public IReadOnlyDictionary<string, string>? QmcExternalEKeys { get; init; }
}

/// <summary>加密音乐统一还原入口（网易云 / QQ / 酷狗 / 酷我），纯无损原样还原、绝不假装成功。</summary>
public static class EncryptedMusicDecryptor
{
    private static readonly HashSet<string> QmcExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".qmc0", ".qmc2", ".qmc3", ".qmc4", ".qmc6", ".qmc8",
        ".qmcflac", ".qmcogg", ".qmcra",
        ".tkm",
        ".bkcmp3", ".bkcm4a", ".bkcflac", ".bkcwav", ".bkcape", ".bkcogg", ".bkcwma",
        ".666c6163", ".6d7033", ".6f6767", ".6d3461", ".776176",
        ".mmp4",
        ".mflac", ".mflac0", ".mflac1", ".mflac2", ".mflaca", ".mflach", ".mflacl", ".mflacm",
        ".mgg", ".mgg0", ".mgg1", ".mgg2", ".mgga", ".mggh", ".mggl", ".mggm"
    };

    private static readonly HashSet<string> TmExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".tm0", ".tm2", ".tm3", ".tm6"
    };

    private static readonly HashSet<string> KgmExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".kgm", ".kgma", ".vpr", ".kgg", ".kge"
    };

    private static readonly string[] DoubleAudioSuffixes = { ".flac", ".mp3", ".ogg", ".wav", ".m4a" };

    /// <summary>提取加密容器扩展名，兼容手机端附加音频后缀（如 xxx.kgm.flac、xxx.kgg.flac）。</summary>
    public static string GetContainerExtension(string pathOrFileName)
    {
        string fileName = Path.GetFileName(pathOrFileName);
        if (string.IsNullOrWhiteSpace(fileName)) return string.Empty;

        string ext = Path.GetExtension(fileName);
        if (IsKnownEncryptedSingleExtension(ext)) return ext.ToLowerInvariant();

        // 检查双扩展名（例如 song.kgm.flac / song.vpr.flac / song.kgg.flac）
        foreach (string trailing in DoubleAudioSuffixes)
        {
            if (fileName.EndsWith(trailing, StringComparison.OrdinalIgnoreCase))
            {
                string withoutTrailing = fileName[..^trailing.Length];
                string innerExt = Path.GetExtension(withoutTrailing);
                if (KgmExtensions.Contains(innerExt))
                    return innerExt.ToLowerInvariant();
            }
        }
        return ext.ToLowerInvariant();
    }

    /// <summary>提取去掉加密容器后缀（含双后缀）后的纯净文件名主干。</summary>
    public static string GetCleanFileStem(string pathOrFileName)
    {
        string fileName = Path.GetFileName(pathOrFileName);
        if (string.IsNullOrWhiteSpace(fileName)) return "output";

        string ext = Path.GetExtension(fileName);
        if (!IsKnownEncryptedSingleExtension(ext))
        {
            foreach (string trailing in DoubleAudioSuffixes)
            {
                if (fileName.EndsWith(trailing, StringComparison.OrdinalIgnoreCase))
                {
                    string withoutTrailing = fileName[..^trailing.Length];
                    string innerExt = Path.GetExtension(withoutTrailing);
                    if (KgmExtensions.Contains(innerExt))
                        return Path.GetFileNameWithoutExtension(withoutTrailing);
                }
            }
        }
        return Path.GetFileNameWithoutExtension(fileName);
    }

    public static bool IsEncryptedMusicPath(string pathOrFileName)
    {
        string containerExt = GetContainerExtension(pathOrFileName);
        return IsKnownEncryptedSingleExtension(containerExt);
    }

    private static bool IsKnownEncryptedSingleExtension(string ext)
    {
        if (string.IsNullOrWhiteSpace(ext)) return false;
        return ext.Equals(".ncm", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".kwm", StringComparison.OrdinalIgnoreCase)
            || QmcExtensions.Contains(ext)
            || TmExtensions.Contains(ext)
            || KgmExtensions.Contains(ext);
    }

    public static Task<EncryptedDecryptOutcome> DecryptToTempFileAsync(
        string sourcePath,
        string outputTempPath,
        EncryptedMusicDecryptOptions? options = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() => DecryptToTempFile(sourcePath, outputTempPath, options, progress, cancellationToken), cancellationToken);
    }

    public static EncryptedDecryptOutcome DecryptToTempFile(
        string sourcePath,
        string outputTempPath,
        EncryptedMusicDecryptOptions? options = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            return EncryptedDecryptOutcome.Fail("源文件不存在或已被移除。");

        string ext = GetContainerExtension(sourcePath);
        try
        {
            using var fs = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 65536);
            if (ext.Equals(".ncm", StringComparison.OrdinalIgnoreCase))
                return NcmDecryptor.Decrypt(fs, outputTempPath, progress, cancellationToken);

            if (ext.Equals(".kwm", StringComparison.OrdinalIgnoreCase))
                return KwmDecryptor.Decrypt(fs, outputTempPath, progress, cancellationToken);

            if (TmExtensions.Contains(ext))
                return QmcDecryptor.DecryptTm(fs, outputTempPath, progress, cancellationToken);

            if (QmcExtensions.Contains(ext))
                return QmcDecryptor.DecryptQmc(fs, sourcePath, outputTempPath, options?.QmcExternalEKeys, progress, cancellationToken);

            if (KgmExtensions.Contains(ext))
                return KgmDecryptor.Decrypt(fs, sourcePath, outputTempPath, options?.KggDatabasePath, progress, cancellationToken);

            return EncryptedDecryptOutcome.Fail($"暂不支持的加密音乐格式：{ext}");
        }
        catch (OperationCanceledException)
        {
            TryDeleteQuietly(outputTempPath);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDeleteQuietly(outputTempPath);
            return EncryptedDecryptOutcome.Fail("读取或写入文件失败：" + ex.Message);
        }
        catch (Exception ex)
        {
            TryDeleteQuietly(outputTempPath);
            return EncryptedDecryptOutcome.Fail("解密过程发生异常：" + ex.Message);
        }
    }

    private static void TryDeleteQuietly(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }
}
