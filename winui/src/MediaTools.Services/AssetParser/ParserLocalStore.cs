#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core;

namespace MediaTools.Services.AssetParser;

public sealed class ParserLocalStore
{
    private readonly IReadOnlyList<string> _candidatePaths;
    private string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    public Exception? FallbackError { get; private set; }
    public string? FallbackNotice { get; private set; }
    public string? LastWarning { get; private set; }
    public IReadOnlyList<string> CandidatePaths => _candidatePaths;

    public ParserLocalStore(string? directory = null, string? fallbackDirectory = null)
    {
        _candidatePaths = BuildCandidatePaths(directory, fallbackDirectory);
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

    private static IReadOnlyList<string> BuildCandidatePaths(string? directory, string? fallbackDirectory)
    {
        var raw = new List<string>();
        if (directory is not null)
        {
            raw.Add(Path.Combine(Path.GetFullPath(directory), "history.json"));
            if (!string.IsNullOrWhiteSpace(fallbackDirectory))
                raw.Add(Path.Combine(Path.GetFullPath(fallbackDirectory), "history.json"));
        }
        else if (AppPaths.IsTestIsolationEnabled)
        {
            raw.Add(Path.Combine(AppPaths.AppFolder, "asset-parser", "history.json"));
        }
        else
        {
            // 旧位置优先（%APPDATA%\MediaTools\asset-parser），再依次尝试 LocalAppData / 当前已选数据根 / Temp / 程序目录\data。
            if (!string.IsNullOrWhiteSpace(AppPaths.LegacyAppFolder))
                raw.Add(Path.Combine(AppPaths.LegacyAppFolder, "asset-parser", "history.json"));
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(local))
                raw.Add(Path.Combine(local, AppPaths.AppName, "asset-parser", "history.json"));
            foreach (string root in AppPaths.GetDataFolderCandidates())
                raw.Add(Path.Combine(root, "asset-parser", "history.json"));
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

    public async Task<ParserLocalData> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            LastWarning = null;
            foreach (string candidate in _candidatePaths)
            {
                bool exists;
                try { exists = File.Exists(candidate); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    LastWarning = AppPaths.FormatStorageError("读取解析历史", candidate, ex);
                    continue;
                }
                if (!exists) continue;

                try
                {
                    var info = new FileInfo(candidate);
                    if (info.Length == 0) { _path = candidate; return NewDefault(); }
                    await using var stream = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
                    ParserLocalData? data = await JsonSerializer.DeserializeAsync<ParserLocalData>(stream, JsonOptions, cancellationToken).ConfigureAwait(false);
                    _path = candidate;
                    if (data is null) return NewDefault();
                    data.Options ??= new ParserAppOptions();
                    data.History ??= new();
                    foreach (ParserHistoryEntry entry in data.History)
                    {
                        entry.MediaItems ??= new();
                        if (string.IsNullOrWhiteSpace(entry.Id)) entry.Id = Guid.NewGuid().ToString("N");
                    }
                    return data;
                }
                catch (JsonException error)
                {
                    throw new InvalidDataException($"本地解析历史格式无效（路径：{candidate}）。", error);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    LastWarning = AppPaths.FormatStorageError("读取解析历史", candidate, ex);
                }
            }
            return NewDefault();
        }
        finally { _gate.Release(); }
    }

    public async Task SaveAsync(ParserLocalData data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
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
                    await WriteAsync(target, data, cancellationToken).ConfigureAwait(false);
                    bool fellBack = !string.Equals(target, _candidatePaths[0], StringComparison.OrdinalIgnoreCase);
                    _path = target;
                    if (fellBack && failures.Count > 0)
                    {
                        FallbackError = failures[0].Error;
                        FallbackNotice = AppPaths.FormatStorageError("写入默认解析数据目录", failures[0].Path, failures[0].Error)
                            + $" 已自动切换至备用目录：{target}";
                    }
                    else if (fellBack)
                    {
                        FallbackNotice = $"解析历史已保存至备用目录：{target}";
                    }
                    else
                    {
                        FallbackError = null;
                        FallbackNotice = null;
                    }
                    return;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    failures.Add((target, error));
                }
            }
            throw AppPaths.BuildAllPathsFailedException("写入本机解析数据", failures);
        }
        finally
        {
            _gate.Release();
        }
    }

    public string FormatFailureMessage(Exception error)
    {
        if (error is IOException && error.InnerException is AggregateException && ContainsChinese(error.Message))
            return error.Message;
        return AppPaths.FormatStorageError("写入本机解析数据", _path, error);
    }

    private static bool ContainsChinese(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (char ch in text)
            if (ch >= 0x4E00 && ch <= 0x9FFF) return true;
        return false;
    }

    private static async Task WriteAsync(string path, ParserLocalData data, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                await JsonSerializer.SerializeAsync(stream, data, JsonOptions, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(true);
            }
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temporary, path, true);
                    break;
                }
                catch (IOException) when (attempt < 3)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(80 * (attempt + 1)), cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public string HistoryPath => _path;

    public void ClearFallbackError() { FallbackError = null; FallbackNotice = null; }

    public static string GetDefaultDownloadDirectory()
    {
        Guid downloadsFolder = new("374DE290-123F-4565-9164-39C4925E467B");
        IntPtr path = IntPtr.Zero;
        try
        {
            if (SHGetKnownFolderPath(downloadsFolder, 0, IntPtr.Zero, out path) == 0)
            {
                string? known = Marshal.PtrToStringUni(path);
                if (!string.IsNullOrWhiteSpace(known)) return known;
            }
        }
        catch (DllNotFoundException) { }
        finally { if (path != IntPtr.Zero) Marshal.FreeCoTaskMem(path); }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    private static ParserLocalData NewDefault()
        => new() { Options = new ParserAppOptions { DownloadDirectory = GetDefaultDownloadDirectory() } };

    [DllImport("shell32.dll", PreserveSig = true)]
    private static extern int SHGetKnownFolderPath(in Guid folderId, uint flags, IntPtr token, out IntPtr path);
}
