#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using MediaTools.Services.FormatConvert.EncryptedMusic;

namespace MediaTools.Services.FormatConvert;

/// <summary>
/// 安全的非覆盖输出路径规划器：
/// - 原文件绝不改动、绝不覆盖；
/// - 目标路径若与原文件同路径、磁盘已存在或与本批次其他待出文件冲突，自动追加 _1、_2... 后缀。
/// </summary>
public sealed class FormatOutputPathResolver
{
    private readonly object _gate = new();
    private readonly HashSet<string> _reserved = new(StringComparer.OrdinalIgnoreCase);

    public string ResolveOutputDirectory(string sourcePath, string? configuredOutputDirectory)
    {
        if (!string.IsNullOrWhiteSpace(configuredOutputDirectory))
            return Path.GetFullPath(configuredOutputDirectory.Trim());
        string? parent = Path.GetDirectoryName(Path.GetFullPath(sourcePath));
        return string.IsNullOrWhiteSpace(parent) ? Environment.CurrentDirectory : parent;
    }

    public string ReserveUniquePath(string sourcePath, string? configuredOutputDirectory, string targetExtension)
    {
        string normalizedSource = Path.GetFullPath(sourcePath);
        string outputDir = ResolveOutputDirectory(normalizedSource, configuredOutputDirectory);
        string stem = EncryptedMusicDecryptor.IsEncryptedMusicPath(normalizedSource)
            ? EncryptedMusicDecryptor.GetCleanFileStem(normalizedSource)
            : Path.GetFileNameWithoutExtension(normalizedSource);
        if (string.IsNullOrWhiteSpace(stem)) stem = "converted";

        string ext = string.IsNullOrWhiteSpace(targetExtension)
            ? string.Empty
            : (targetExtension.StartsWith('.') ? targetExtension.ToLowerInvariant() : "." + targetExtension.ToLowerInvariant());

        lock (_gate)
        {
            string candidate = Path.Combine(outputDir, stem + ext);
            if (!IsConflict(candidate, normalizedSource))
            {
                _reserved.Add(candidate);
                return candidate;
            }

            for (int index = 1; index < 100_000; index++)
            {
                candidate = Path.Combine(outputDir, $"{stem}_{index}{ext}");
                if (!IsConflict(candidate, normalizedSource))
                {
                    _reserved.Add(candidate);
                    return candidate;
                }
            }

            string fallback = Path.Combine(outputDir, $"{stem}_{Guid.NewGuid():N}{ext}");
            _reserved.Add(fallback);
            return fallback;
        }
    }

    public void Release(string reservedPath)
    {
        if (string.IsNullOrWhiteSpace(reservedPath)) return;
        lock (_gate) _reserved.Remove(Path.GetFullPath(reservedPath));
    }

    private bool IsConflict(string candidatePath, string normalizedSource)
    {
        if (string.Equals(candidatePath, normalizedSource, StringComparison.OrdinalIgnoreCase))
            return true;
        if (_reserved.Contains(candidatePath))
            return true;
        return File.Exists(candidatePath);
    }

    public static string CreateSiblingTempPath(string finalOutputPath, string extensionForMuxer)
    {
        string dir = Path.GetDirectoryName(finalOutputPath) ?? Environment.CurrentDirectory;
        string ext = string.IsNullOrWhiteSpace(extensionForMuxer)
            ? ".tmp"
            : (extensionForMuxer.StartsWith('.') ? extensionForMuxer.ToLowerInvariant() : "." + extensionForMuxer.ToLowerInvariant());
        return Path.Combine(dir, $".mtconv_{Guid.NewGuid():N}{ext}");
    }
}
