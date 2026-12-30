#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using MediaTools.Modules.Sorter;
using MediaTools.Services.Native;

namespace MediaTools.Services.Ingest;

/// <summary>收尾记录里的一行（只读）：原路径、是否已复制、失败原因。</summary>
public sealed record SortRecordFile(string Source, bool Copied, string Error, string Target = "");

/// <summary>一次“后缀整理收尾”的只读投影（<c>results-*.json</c>）。</summary>
public sealed record SortRecord(string FilePath, string Root, string Message, IReadOnlyList<SortRecordFile> Files)
{
    /// <summary>记录类型，正常必须是 <c>ExtensionSortResult</c>。</summary>
    public string RecordType { get; init; } = string.Empty;

    /// <summary>是否支持撤销；新版本后缀整理位置记录为 true，并复用同一 JSON 结构撤销。</summary>
    public bool UndoSupported { get; init; }
}

/// <summary>
/// 读“后缀整理结果”记录：这套 JSON 解析原来塞在收卡台 UI 服务里（四层 try/for/foreach/foreach），
/// 但读目录、校验 RecordType/UndoSupported/Root、逐文件回填，一行 UI 逻辑都没有。
/// 现在收进服务层，收卡台只做状态赋值。
///
/// <para><b>只读</b>：不写、不改；两个目录都要读（旧素材根内部夹 + 新 sorter-state\locations）。
/// 撤销由 <see cref="MediaTools.Modules.Sorter.SortUndoService"/> 统一处理。</para>
/// </summary>
public static class SortRecordReader
{
    /// <summary>解析结果要按路径做集合比较，Windows 大小写不敏感、其它平台敏感。</summary>
    public static readonly StringComparer Comparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>
    /// 一个素材根下可能出现位置记录的两个目录：旧版素材根内部的 <c>_extension_sort_results</c>，
    /// 与现在的 <c>%LOCALAPPDATA%\MediaTools\sorter-state\&lt;rootKey&gt;\locations</c>。
    /// 旧夹名取自 <see cref="SorterStatePaths.LegacyLocationsFolder"/>，不再自己抄字面量。
    /// </summary>
    public static string[] Directories(string root) => new[]
    {
        Path.Combine(root, SorterStatePaths.LegacyLocationsFolder),
        SorterStatePaths.Locations(root)
    };

    /// <summary>目录下的 <c>results-*.json</c>，按路径序数排序（与既有读取顺序一致）。</summary>
    public static string[] Files(string directory) => Directory
        .EnumerateFiles(directory, "results-*.json")
        .OrderBy(value => value, StringComparer.Ordinal)
        .ToArray();

    /// <summary>读一条记录；解析由 Rust ingest.sort.read 完成，结构缺失时抛 <see cref="IOException"/>。</summary>
    public static SortRecord Read(string path)
    {
        IngestNativeBridge.SortReadResponse parsed;
        try
        {
            parsed = IngestNativeBridge.Execute<IngestNativeBridge.SortReadRequest, IngestNativeBridge.SortReadResponse>(
                "ingest.sort.read", new IngestNativeBridge.SortReadRequest { Path = path });
        }
        catch (IngestNativeBridge.NativeIngestException error)
        {
            throw new IOException(error.Message, error);
        }
        var files = parsed.Files.Select(item => new SortRecordFile(item.Source, item.Copied, item.Error, item.Target)).ToArray();
        return new SortRecord(path, parsed.Root, parsed.Message, files) { RecordType = parsed.RecordType, UndoSupported = parsed.UndoSupported };
    }

    /// <summary>记录是否属于这个素材根（校验类型与根目录；新旧撤销标记都接受）。</summary>
    public static bool BelongsTo(SortRecord record, string root)
        => string.Equals(record.RecordType, "ExtensionSortResult", StringComparison.Ordinal)
            && Comparer.Equals(record.Root, root);
}

/// <summary>C# 收卡服务调用 Rust ingest.* 的唯一入口；失败以异常明确呈现，不做静默回退。</summary>
public static class IngestNativeBridge
{
    public sealed class NativeIngestException : Exception
    {
        public bool Cancelled { get; }
        public NativeIngestException(string message, bool cancelled = false) : base(message) { Cancelled = cancelled; }
    }

    public sealed class SortReadRequest
    {
        public string Path { get; set; } = string.Empty;
    }
    public sealed class SortReadResponse
    {
        public string FilePath { get; set; } = string.Empty;
        public string RecordType { get; set; } = string.Empty;
        public bool UndoSupported { get; set; }
        public string Root { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public SortFileResponse[] Files { get; set; } = Array.Empty<SortFileResponse>();
    }
    public sealed class SortFileResponse
    {
        public string Source { get; set; } = string.Empty;
        public bool Copied { get; set; }
        public string Error { get; set; } = string.Empty;
        public string Target { get; set; } = string.Empty;
    }

    public sealed class TemplateResolveRequest
    {
        public string Root { get; set; } = string.Empty;
        public string? Template { get; set; }
        public int Year { get; set; }
        public uint Month { get; set; }
        public uint Day { get; set; }
        public string? Project { get; set; }
    }
    public sealed class TemplateResolveResponse
    {
        public string Path { get; set; } = string.Empty;
    }
    public sealed class SuffixSanitizeRequest
    {
        public string? Suffix { get; set; }
    }
    public sealed class SuffixSanitizeResponse
    {
        public string Suffix { get; set; } = string.Empty;
    }
    public sealed class SuffixResolveRequest
    {
        public string Automatic { get; set; } = string.Empty;
        public string? Custom { get; set; }
        public string? Suffix { get; set; }
    }
    public sealed class SuffixResolveResponse
    {
        public string FinalPath { get; set; } = string.Empty;
        public string? ExplicitDestination { get; set; }
    }
    public sealed class ExtractRootRequest
    {
        public string Picked { get; set; } = string.Empty;
    }
    public sealed class ExtractRootResponse
    {
        public string Root { get; set; } = string.Empty;
        public string? OneOff { get; set; }
    }
    public sealed class VerifyFileRequest
    {
        public string SourcePath { get; set; } = string.Empty;
        public string DestinationPath { get; set; } = string.Empty;
        public string? SourceIdentity { get; set; }
        public string? DestinationIdentity { get; set; }
        public string? CheckSourceIdentity { get; set; }
        public string? CheckDestinationIdentity { get; set; }
        public long? ExpectedSourceLastWrite { get; set; }
    }
    public sealed class VerifyFileResponse
    {
        public bool Passed { get; set; }
        public bool Missing { get; set; }
        public string SourceHash { get; set; } = string.Empty;
        public string DestinationHash { get; set; } = string.Empty;
        public long SourceLength { get; set; }
        public long DestinationLength { get; set; }
        public string SourceIdentity { get; set; } = string.Empty;
        public string DestinationIdentity { get; set; } = string.Empty;
        public long DestinationCreationTicks { get; set; }
        public long DestinationLastWriteTicks { get; set; }
        public uint DestinationAttributes { get; set; }
        public string Error { get; set; } = string.Empty;
    }
    public sealed class CopyFileRequest
    {
        public string Source { get; set; } = string.Empty;
        public string Destination { get; set; } = string.Empty;
        public string Temporary { get; set; } = string.Empty;
        public string? Backup { get; set; }
        public bool Replacing { get; set; }
        public long ExpectedSize { get; set; }
        public long? ExpectedLastWriteTicks { get; set; }
        public string? SourceIdentity { get; set; }
        public string? PublishedIdentity { get; set; }
        public string? OriginalDigest { get; set; }
        public int ChunkBytes { get; set; }
    }
    public sealed class CopyFileResponse
    {
        public string Outcome { get; set; } = string.Empty;
        public string Error { get; set; } = string.Empty;
        public string SourceIdentity { get; set; } = string.Empty;
        public string PublishedIdentity { get; set; } = string.Empty;
        public long DestinationSize { get; set; }
        public long DestinationCreationTicks { get; set; }
        public long DestinationLastWriteTicks { get; set; }
        public uint DestinationAttributes { get; set; }
        public long CopiedBytes { get; set; }
        public string BackupPath { get; set; } = string.Empty;
        public double ElapsedMs { get; set; }
    }

    public static TResponse Execute<TRequest, TResponse>(string operation, TRequest payload, Func<int>? getCancellationStatus = null)
        where TResponse : class
    {
        var response = NativeBackendHost.Execute<TRequest, TResponse>(operation, payload, null, getCancellationStatus);
        if (!response.Success || response.Payload is null)
            throw new NativeIngestException(response.Error ?? "原生收卡服务返回失败。", response.Cancelled);
        return response.Payload;
    }
}
