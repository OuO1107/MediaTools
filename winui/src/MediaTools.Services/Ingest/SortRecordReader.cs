#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using MediaTools.Modules.Sorter;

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

    /// <summary>读一条记录；结构缺失时抛 <see cref="IOException"/>，不吞错、不给半截结果。</summary>
    public static SortRecord Read(string path)
    {
        using var input = File.OpenRead(path);
        using var document = JsonDocument.Parse(input);
        JsonElement record = document.RootElement;
        string recordType = record.GetProperty("RecordType").GetString() ?? string.Empty;
        bool undoSupported = record.GetProperty("UndoSupported").GetBoolean();
        string root = record.GetProperty("Root").GetString() ?? string.Empty;
        string message = record.TryGetProperty("Message", out JsonElement summary)
            && summary.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(summary.GetString())
            ? summary.GetString()! : "按后缀整理已结束";
        var files = new List<SortRecordFile>();
        foreach (JsonElement outcome in record.GetProperty("Files").EnumerateArray())
            files.Add(new SortRecordFile(outcome.GetProperty("Source").GetString() ?? string.Empty,
                outcome.GetProperty("Copied").GetBoolean(),
                outcome.GetProperty("Error").GetString() ?? string.Empty,
                outcome.TryGetProperty("Target", out var target) ? target.GetString() ?? string.Empty : string.Empty));
        return new SortRecord(path, root, message, files) { RecordType = recordType, UndoSupported = undoSupported };
    }

    /// <summary>记录是否属于这个素材根（校验类型与根目录；新旧撤销标记都接受）。</summary>
    public static bool BelongsTo(SortRecord record, string root)
        => string.Equals(record.RecordType, "ExtensionSortResult", StringComparison.Ordinal)
            && Comparer.Equals(record.Root, root);
}
