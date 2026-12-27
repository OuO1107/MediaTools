#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core;

namespace MediaTools.Services.FormatConvert;

public sealed class FormatConvertHistoryEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public string SourcePath { get; set; } = string.Empty;
    public string OutputPath { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public FormatMediaCategory Category { get; set; }
    public string SourceFormatBadge { get; set; } = string.Empty;
    public string TargetId { get; set; } = string.Empty;
    public string TargetLabel { get; set; } = string.Empty;
    public bool Succeeded { get; set; }
    public bool UsedTranscode { get; set; }
    public string Summary { get; set; } = string.Empty;
    public long OutputBytes { get; set; }

    [JsonIgnore]
    public string DisplayTitle
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(FileName)) return FileName;
            if (!string.IsNullOrWhiteSpace(SourcePath))
            {
                string name = Path.GetFileName(SourcePath);
                if (!string.IsNullOrWhiteSpace(name)) return name;
            }
            return "未命名文件";
        }
    }

    [JsonIgnore]
    public string TargetFormatBadge
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(OutputPath))
            {
                string ext = Path.GetExtension(OutputPath).TrimStart('.');
                if (!string.IsNullOrWhiteSpace(ext)) return ext.ToUpperInvariant();
            }
            if (string.Equals(TargetId, "restore", StringComparison.OrdinalIgnoreCase))
                return "原样还原";
            if (!string.IsNullOrWhiteSpace(TargetId))
            {
                int colon = TargetId.IndexOf(':');
                string raw = colon >= 0 && colon + 1 < TargetId.Length ? TargetId[(colon + 1)..] : TargetId;
                int dash = raw.IndexOf('-');
                if (dash > 0) raw = raw[..dash];
                return raw.ToUpperInvariant();
            }
            return string.IsNullOrWhiteSpace(TargetLabel) ? "目标" : TargetLabel;
        }
    }

    [JsonIgnore]
    public string FormatFlowDisplay
    {
        get
        {
            string src = string.IsNullOrWhiteSpace(SourceFormatBadge) ? "文件" : SourceFormatBadge;
            return $"{src} → {TargetFormatBadge}";
        }
    }

    [JsonIgnore]
    public string StatusShortDisplay => Succeeded
        ? (UsedTranscode ? "转码完成" : "已完成")
        : (string.IsNullOrWhiteSpace(Summary) ? "失败" : Summary);

    [JsonIgnore]
    public string MetaCompactDisplay
        => $"{CreatedAt.ToLocalTime():MM-dd HH:mm} · {FormatFlowDisplay} · {StatusShortDisplay}";

    [JsonIgnore]
    public string TooltipSummary
    {
        get
        {
            var lines = new List<string>(4) { $"{DisplayTitle}（{FormatFlowDisplay}）" };
            if (!string.IsNullOrWhiteSpace(SourcePath)) lines.Add("源文件：" + SourcePath);
            if (!string.IsNullOrWhiteSpace(OutputPath)) lines.Add("输出文件：" + OutputPath);
            if (!string.IsNullOrWhiteSpace(Summary)) lines.Add("状态：" + Summary);
            return string.Join(Environment.NewLine, lines);
        }
    }

    [JsonIgnore]
    public string CategoryGlyph => Category switch
    {
        FormatMediaCategory.Audio => "\uE8D6",
        FormatMediaCategory.Video => "\uE714",
        FormatMediaCategory.Image => "\uEB9F",
        FormatMediaCategory.EncryptedMusic => "\uE72E",
        _ => "\uE8A5"
    };

    [JsonIgnore]
    public bool CanOpenOutput => Succeeded && !string.IsNullOrWhiteSpace(OutputPath);

    [JsonIgnore]
    public bool CanRequeue => !string.IsNullOrWhiteSpace(SourcePath);
}

public sealed class FormatConvertHistoryData
{
    public int Version { get; set; } = 1;
    public List<FormatConvertHistoryEntry> Entries { get; set; } = new();
}

/// <summary>格式转换本地历史持久化存储（原子写盘、上限裁剪、兼容测试隔离与备用目录回退）。</summary>
public sealed class FormatConvertHistoryStore
{
    public const int MaxEntries = 200;

    private readonly IReadOnlyList<string> _candidatePaths;
    private string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public string HistoryPath => _path;

    public FormatConvertHistoryStore(string? directory = null)
    {
        _candidatePaths = BuildCandidatePaths(directory);
        _path = _candidatePaths[0];
        foreach (string candidate in _candidatePaths)
        {
            try
            {
                if (File.Exists(candidate)) { _path = candidate; break; }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static IReadOnlyList<string> BuildCandidatePaths(string? directory)
    {
        var raw = new List<string>();
        if (!string.IsNullOrWhiteSpace(directory))
        {
            raw.Add(Path.Combine(Path.GetFullPath(directory), "history.json"));
        }
        else if (AppPaths.IsTestIsolationEnabled)
        {
            raw.Add(Path.Combine(AppPaths.AppFolder, "format-convert", "history.json"));
        }
        else
        {
            raw.Add(Path.Combine(AppPaths.AppFolder, "format-convert", "history.json"));
            foreach (string root in AppPaths.GetDataFolderCandidates())
                raw.Add(Path.Combine(root, "format-convert", "history.json"));
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (string item in raw)
        {
            string full = Path.GetFullPath(item);
            if (seen.Add(full)) list.Add(full);
        }
        return list;
    }

    public async Task<List<FormatConvertHistoryEntry>> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (string candidate in _candidatePaths)
            {
                bool exists;
                try { exists = File.Exists(candidate); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                if (!exists) continue;

                try
                {
                    var info = new FileInfo(candidate);
                    if (info.Length == 0) { _path = candidate; return new List<FormatConvertHistoryEntry>(); }
                    await using var stream = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.Read, 32768, true);
                    FormatConvertHistoryData? data = await JsonSerializer.DeserializeAsync<FormatConvertHistoryData>(
                        stream, JsonOptions, cancellationToken).ConfigureAwait(false);
                    _path = candidate;
                    if (data?.Entries is null) return new List<FormatConvertHistoryEntry>();
                    var cleaned = new List<FormatConvertHistoryEntry>(Math.Min(MaxEntries, data.Entries.Count));
                    foreach (FormatConvertHistoryEntry entry in data.Entries
                        .Where(e => e is not null)
                        .OrderByDescending(e => e.CreatedAt)
                        .Take(MaxEntries))
                    {
                        if (string.IsNullOrWhiteSpace(entry.Id))
                            entry.Id = Guid.NewGuid().ToString("N");
                        cleaned.Add(entry);
                    }
                    return cleaned;
                }
                catch (JsonException)
                {
                    return new List<FormatConvertHistoryEntry>();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }
            }
            return new List<FormatConvertHistoryEntry>();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(IEnumerable<FormatConvertHistoryEntry> entries, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var payload = new FormatConvertHistoryData
        {
            Version = 1,
            Entries = entries
                .Where(e => e is not null)
                .OrderByDescending(e => e.CreatedAt)
                .Take(MaxEntries)
                .ToList()
        };

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var ordered = new List<string> { _path };
            foreach (string candidate in _candidatePaths)
                if (!ordered.Any(p => string.Equals(p, candidate, StringComparison.OrdinalIgnoreCase)))
                    ordered.Add(candidate);

            var failures = new List<(string Path, Exception Error)>();
            foreach (string target in ordered)
            {
                try
                {
                    await WriteAtomicAsync(target, payload, cancellationToken).ConfigureAwait(false);
                    _path = target;
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failures.Add((target, ex));
                }
            }
            throw AppPaths.BuildAllPathsFailedException("写入格式转换历史", failures);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task WriteAtomicAsync(string path, FormatConvertHistoryData data, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);

        string tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 32768, true))
            {
                await JsonSerializer.SerializeAsync(stream, data, JsonOptions, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(true);
            }
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(tempPath, path, overwrite: true);
                    break;
                }
                catch (IOException) when (attempt < 3)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(60 * (attempt + 1)), cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
