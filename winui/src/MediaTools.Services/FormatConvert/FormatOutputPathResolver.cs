#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using MediaTools.Services.FormatConvert.EncryptedMusic;

namespace MediaTools.Services.FormatConvert;

/// <summary>
/// 安全的非覆盖输出路径规划器：路径归一化、冲突顺延与临时路径由 Rust 计算，
/// 本类仅保留批次内已预留路径的线程安全集合（加密文件名清洗保留原接缝）。
/// </summary>
public sealed class FormatOutputPathResolver
{
    private readonly object _gate = new();
    private readonly HashSet<string> _reserved = new(StringComparer.OrdinalIgnoreCase);

    public string ResolveOutputDirectory(string sourcePath, string? configuredOutputDirectory)
        => FormatNative.OutputDirectory(sourcePath, configuredOutputDirectory);

    public string ReserveUniquePath(string sourcePath, string? configuredOutputDirectory, string targetExtension)
    {
        string normalizedSource = FormatNative.NormalizePath(sourcePath);
        string stemOverride = EncryptedMusicDecryptor.IsEncryptedMusicPath(normalizedSource)
            ? EncryptedMusicDecryptor.GetCleanFileStem(normalizedSource)
            : string.Empty;
        lock (_gate)
        {
            string candidate = FormatNative.ResolveUniquePath(
                normalizedSource, configuredOutputDirectory, targetExtension,
                _reserved.ToArray(), stemOverride);
            _reserved.Add(candidate);
            return candidate;
        }
    }

    public void Release(string reservedPath)
    {
        if (string.IsNullOrWhiteSpace(reservedPath)) return;
        string normalized = FormatNative.NormalizePath(reservedPath);
        lock (_gate) _reserved.Remove(normalized);
    }

    public static string CreateSiblingTempPath(string finalOutputPath, string extensionForMuxer)
        => FormatNative.SiblingTempPath(finalOutputPath, extensionForMuxer);
}
