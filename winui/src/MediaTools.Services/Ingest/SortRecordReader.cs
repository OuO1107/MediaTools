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

    public sealed class ScanRequest
    {
        public string Root { get; set; } = string.Empty;
        public bool CopyXml { get; set; }
    }
    public sealed class ScanEntryResponse
    {
        public string Source { get; set; } = string.Empty;
        public string RelativePath { get; set; } = string.Empty;
        public bool IsDirectory { get; set; }
        public string State { get; set; } = string.Empty;
        public long SourceSize { get; set; }
        public long SourceLastWriteTicks { get; set; }
        public string Error { get; set; } = string.Empty;
    }
    public sealed class ScanResponse
    {
        public bool Complete { get; set; }
        public int SkippedXml { get; set; }
        public int SkippedThumbnails { get; set; }
        public int SkippedSystem { get; set; }
        public int SkippedSystemUncountedDirectories { get; set; }
        public ScanEntryResponse[] Entries { get; set; } = Array.Empty<ScanEntryResponse>();
    }

    public sealed class LocationCandidateRequest
    {
        public string Manifest { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
    }
    public sealed class LocationFileRequest
    {
        public string PublishedPath { get; set; } = string.Empty;
        public string PublishedIdentity { get; set; } = string.Empty;
        public string[] FinalPaths { get; set; } = Array.Empty<string>();
        public LocationCandidateRequest[] Candidates { get; set; } = Array.Empty<LocationCandidateRequest>();
        public string[] BoundManifests { get; set; } = Array.Empty<string>();
    }
    public sealed class LocationsRefreshRequest
    {
        public string[] ManifestPaths { get; set; } = Array.Empty<string>();
        public string[] Directories { get; set; } = Array.Empty<string>();
        public LocationFileRequest[] Files { get; set; } = Array.Empty<LocationFileRequest>();
        public string StateRoot { get; set; } = string.Empty;
    }
    public sealed class LocationFileResponse
    {
        public string[] FinalPaths { get; set; } = Array.Empty<string>();
        public string[] RepairablePaths { get; set; } = Array.Empty<string>();
        public bool Changed { get; set; }
    }
    public sealed class LocationsRefreshResponse
    {
        public bool Ok { get; set; }
        public string Error { get; set; } = string.Empty;
        public LocationFileResponse[] Files { get; set; } = Array.Empty<LocationFileResponse>();
    }

    public sealed class CopyPlanItem
    {
        public string Destination { get; set; } = string.Empty;
        public long SourceSize { get; set; }
        public bool IsDirectory { get; set; }
        public string State { get; set; } = string.Empty;
    }
    public sealed class CopyPlanRequest
    {
        public CopyPlanItem[] Items { get; set; } = Array.Empty<CopyPlanItem>();
        public long SmallThreshold { get; set; }
    }
    public sealed class CopyPlanResponse
    {
        public int[] Small { get; set; } = Array.Empty<int>();
        public int[] Large { get; set; } = Array.Empty<int>();
        public int[] Sequential { get; set; } = Array.Empty<int>();
    }
    public sealed class RetryCheckRequest
    {
        public bool ReadOnly { get; set; }
        public string LocationError { get; set; } = string.Empty;
        public string SortProjectionError { get; set; } = string.Empty;
        public bool InFiles { get; set; }
        public bool CanRetry { get; set; }
    }
    public sealed class RetryCorruptRequest
    {
        public string State { get; set; } = string.Empty;
        public string SortProjectionError { get; set; } = string.Empty;
        public string Destination { get; set; } = string.Empty;
        public string[] RepairablePaths { get; set; } = Array.Empty<string>();
        public string[] Directories { get; set; } = Array.Empty<string>();
    }
    public sealed class RetryDecisionResponse
    {
        public bool Ok { get; set; }
        public string Kind { get; set; } = string.Empty;
        public string Error { get; set; } = string.Empty;
    }
    public sealed class ManifestWriteRequest
    {
        public string Path { get; set; } = string.Empty;
        public string Temporary { get; set; } = string.Empty;
        public string Content { get; set; } = string.Empty;
        public bool Replace { get; set; }
    }
    public sealed class ManifestWriteResponse
    {
        public string Identity { get; set; } = string.Empty;
    }


    public sealed class ManifestLoadRequest
    {
        public string Path { get; set; } = string.Empty;
        public string DataDirectory { get; set; } = string.Empty;
        public string SorterStateRoot { get; set; } = string.Empty;
    }
    public sealed class ManifestCandidateResponse
    {
        public string Manifest { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
    }
    public sealed class ManifestFileResponse
    {
        public string FileId { get; set; } = string.Empty;
        public string PublishedPath { get; set; } = string.Empty;
        public string PublishedIdentity { get; set; } = string.Empty;
        public string SourceIdentity { get; set; } = string.Empty;
        public long SourceLastWriteTimeUtcTicks { get; set; }
        public string[] BoundManifests { get; set; } = Array.Empty<string>();
        public string RelativePath { get; set; } = string.Empty;
        public string Source { get; set; } = string.Empty;
        public string Destination { get; set; } = string.Empty;
        public string CopyDestination { get; set; } = string.Empty;
        public bool SortHandled { get; set; }
        public string[] FinalPaths { get; set; } = Array.Empty<string>();
        public ManifestCandidateResponse[] SortCandidates { get; set; } = Array.Empty<ManifestCandidateResponse>();
        public string[] RepairablePaths { get; set; } = Array.Empty<string>();
        public bool IsDirectory { get; set; }
        public string State { get; set; } = string.Empty;
        public long SourceSize { get; set; }
        public long DestinationSize { get; set; }
        public long DestinationCreationTimeUtcTicks { get; set; }
        public long DestinationLastWriteTimeUtcTicks { get; set; }
        public uint DestinationAttributes { get; set; }
        public string SourceSha256 { get; set; } = string.Empty;
        public string DestinationSha256 { get; set; } = string.Empty;
        public string SortError { get; set; } = string.Empty;
        public string Error { get; set; } = string.Empty;
        public string CorruptBackup { get; set; } = string.Empty;
    }
    public sealed class ManifestLoadResponse
    {
        public string Id { get; set; } = string.Empty;
        public string SourceRoot { get; set; } = string.Empty;
        public string? ExplicitDestination { get; set; }
        public string SourceVolumeIdentity { get; set; } = string.Empty;
        public bool SourceChanged { get; set; }
        public string StartedAt { get; set; } = string.Empty;
        public bool CopyXml { get; set; }
        public bool CopyAndSort { get; set; }
        public int SkippedXml { get; set; }
        public int SkippedThumbnails { get; set; }
        public int SkippedSystem { get; set; }
        public int SkippedSystemUncountedDirectories { get; set; }
        public string SortStatus { get; set; } = string.Empty;
        public string SortProjectionError { get; set; } = string.Empty;
        public string[] SortManifestPaths { get; set; } = Array.Empty<string>();
        public string[] Directories { get; set; } = Array.Empty<string>();
        public string[] ManifestPaths { get; set; } = Array.Empty<string>();
        public string ManifestPath { get; set; } = string.Empty;
        public bool Owned { get; set; }
        public bool EnumerationComplete { get; set; }
        public bool Cancelled { get; set; }
        public bool VerifiedAfterCancellation { get; set; }
        public string Error { get; set; } = string.Empty;
        public bool ReadOnly { get; set; }
        public string LocationError { get; set; } = string.Empty;
        public bool IsolationProjectionSkipped { get; set; }
        public bool CopyFinished { get; set; }
        public int CopiedCount { get; set; }
        public bool AllCopied { get; set; }
        public bool CanContinueVerification { get; set; }
        public bool AllVerified { get; set; }
        public string VerificationState { get; set; } = string.Empty;
        public string VerificationError { get; set; } = string.Empty;
        public ManifestFileResponse[] Files { get; set; } = Array.Empty<ManifestFileResponse>();
    }

    public sealed class UnfinishedFileDto
    {
        public string Source { get; set; } = string.Empty;
        public string Destination { get; set; } = string.Empty;
        public string CopyDestination { get; set; } = string.Empty;
        public string State { get; set; } = string.Empty;
        public string Error { get; set; } = string.Empty;
    }
    public sealed class MarkUnfinishedRequest
    {
        public bool Cancelled { get; set; }
        public string Error { get; set; } = string.Empty;
        public string ManifestError { get; set; } = string.Empty;
        public bool SourceChanged { get; set; }
        public string FirstDirectory { get; set; } = string.Empty;
        public UnfinishedFileDto[] Files { get; set; } = Array.Empty<UnfinishedFileDto>();
    }
    public sealed class MarkUnfinishedResponse
    {
        public UnfinishedFileDto[] Files { get; set; } = Array.Empty<UnfinishedFileDto>();
    }
    public sealed class LocationsBindRequest
    {
        public string[] Directories { get; set; } = Array.Empty<string>();
        public string Target { get; set; } = string.Empty;
        public string PublishedIdentity { get; set; } = string.Empty;
    }
    public sealed class LocationsBindResponse
    {
        public bool Ok { get; set; }
        public string Error { get; set; } = string.Empty;
    }
    public sealed class CoordinatorFileDto
    {
        public bool IsCopied { get; set; }
        public bool SortHandled { get; set; }
        public string PublishedPath { get; set; } = string.Empty;
        public string PublishedIdentity { get; set; } = string.Empty;
        public string[] SortManifestPaths { get; set; } = Array.Empty<string>();
    }
    public sealed class CoordinatorSessionDto
    {
        public CoordinatorFileDto[] Files { get; set; } = Array.Empty<CoordinatorFileDto>();
    }
    public sealed class CoordinatorAffectedRequest
    {
        public string Root { get; set; } = string.Empty;
        public string Manifest { get; set; } = string.Empty;
        public CoordinatorSessionDto[] Sessions { get; set; } = Array.Empty<CoordinatorSessionDto>();
    }
    public sealed class CoordinatorAffectedResponse
    {
        public int[] Indices { get; set; } = Array.Empty<int>();
    }
    public sealed class BatchFileDto
    {
        public bool IsCopied { get; set; }
        public bool SortHandled { get; set; }
        public bool Supported { get; set; }
        public string PublishedPath { get; set; } = string.Empty;
    }
    public sealed class BatchPrepareRequest
    {
        public bool ReadOnly { get; set; }
        public string ManifestError { get; set; } = string.Empty;
        public string LocationError { get; set; } = string.Empty;
        public string SortProjectionError { get; set; } = string.Empty;
        public bool HasCorrupt { get; set; }
        public string VerificationState { get; set; } = string.Empty;
        public bool CopyFinished { get; set; }
        public bool AllCopied { get; set; }
        public bool CopyAndSort { get; set; }
        public int SortManifestCount { get; set; }
        public BatchFileDto[] Files { get; set; } = Array.Empty<BatchFileDto>();
        public string[] Directories { get; set; } = Array.Empty<string>();
    }
    public sealed class BatchDirectoryDto
    {
        public string Directory { get; set; } = string.Empty;
        public string[] Paths { get; set; } = Array.Empty<string>();
    }
    public sealed class BatchPrepareResponse
    {
        public bool Ok { get; set; }
        public string Error { get; set; } = string.Empty;
        public bool Stop { get; set; }
        public string Status { get; set; } = string.Empty;
        public string? VerificationState { get; set; }
        public bool ClearCancelled { get; set; }
        public int[] MarkSortHandled { get; set; } = Array.Empty<int>();
        public BatchDirectoryDto[] Directories { get; set; } = Array.Empty<BatchDirectoryDto>();
    }
    public sealed class BatchOutcomeDto
    {
        public string Source { get; set; } = string.Empty;
        public bool Copied { get; set; }
        public string Error { get; set; } = string.Empty;
        public string Target { get; set; } = string.Empty;
    }
    public sealed class BatchApplyRequest
    {
        public string[] Directories { get; set; } = Array.Empty<string>();
        public CoordinatorFileDto[] Files { get; set; } = Array.Empty<CoordinatorFileDto>();
        public BatchOutcomeDto[] Outcomes { get; set; } = Array.Empty<BatchOutcomeDto>();
        public string RecordPath { get; set; } = string.Empty;
        public bool RecordFailed { get; set; }
        public bool ResultSuccess { get; set; }
        public string ResultMessage { get; set; } = string.Empty;
        public bool ResultCancelled { get; set; }
        public bool CancellationRequested { get; set; }
        public string[] EnumerationErrors { get; set; } = Array.Empty<string>();
    }
    public sealed class BatchUpdateDto
    {
        public string Source { get; set; } = string.Empty;
        public string SortError { get; set; } = string.Empty;
        public bool BoundOk { get; set; }
        public string PublishedPath { get; set; } = string.Empty;
        public string[] FinalPaths { get; set; } = Array.Empty<string>();
        public string RecordPath { get; set; } = string.Empty;
    }
    public sealed class BatchApplyResponse
    {
        public BatchUpdateDto[] Updates { get; set; } = Array.Empty<BatchUpdateDto>();
        public string LocationError { get; set; } = string.Empty;
        public string ThrowError { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public int Remaining { get; set; }
    }

    private sealed record FileProgress(long Bytes, long Total);

    public static TResponse Execute<TRequest, TResponse>(string operation, TRequest payload,
        Func<int>? getCancellationStatus = null, Action<long, long>? report = null)
        where TResponse : class
    {
        var response = report is null
            ? NativeBackendHost.Execute<TRequest, TResponse>(operation, payload, null, getCancellationStatus)
            : NativeBackendHost.ExecuteWithProgress<TRequest, TResponse, FileProgress>(operation, payload,
                value => report(value.Bytes, value.Total), getCancellationStatus);
        if (!response.Success || response.Payload is null)
            throw new NativeIngestException(response.Error ?? "原生收卡服务返回失败。", response.Cancelled);
        return response.Payload;
    }
}
