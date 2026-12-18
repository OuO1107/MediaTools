#nullable enable
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MediaTools.Services.AssetParser;

public sealed class ParserLocalStore
{
    private readonly string _primaryPath;
    private readonly string? _fallbackPath;
    private string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    public Exception? FallbackError { get; private set; }

    public ParserLocalStore(string? directory = null, string? fallbackDirectory = null)
    {
        string primary = directory ?? Path.Combine(global::MediaTools.Core.AppPaths.AppFolder, "asset-parser");
        _primaryPath = Path.Combine(Path.GetFullPath(primary), "history.json");
        string? fallback = fallbackDirectory;
        if (fallback is null && directory is null)
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(local)) fallback = Path.Combine(local, "MediaTools", "asset-parser");
        }
        _fallbackPath = string.IsNullOrWhiteSpace(fallback) ? null : Path.Combine(Path.GetFullPath(fallback), "history.json");
        _path = _fallbackPath is not null && File.Exists(_fallbackPath) ? _fallbackPath : _primaryPath;
    }

    public async Task<ParserLocalData> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_fallbackPath is not null && File.Exists(_fallbackPath)) _path = _fallbackPath;
            if (!File.Exists(_path)) return NewDefault();
            var info = new FileInfo(_path);
            if (info.Length == 0) return NewDefault();
            try
            {
                await using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
                ParserLocalData? data = await JsonSerializer.DeserializeAsync<ParserLocalData>(stream, JsonOptions, cancellationToken).ConfigureAwait(false);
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
            catch (JsonException error) { throw new InvalidDataException("本地解析历史格式无效。", error); }
        }
        finally { _gate.Release(); }
    }

    public async Task SaveAsync(ParserLocalData data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            try
            {
                await WriteAsync(_path, data, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception primaryError) when (_fallbackPath is not null
                && !_path.Equals(_fallbackPath, StringComparison.OrdinalIgnoreCase)
                && (primaryError is IOException or UnauthorizedAccessException))
            {
                try
                {
                    await WriteAsync(_fallbackPath, data, cancellationToken).ConfigureAwait(false);
                    _path = _fallbackPath;
                    FallbackError = primaryError;
                }
                catch (Exception fallbackError) when (fallbackError is IOException or UnauthorizedAccessException)
                {
                    throw new IOException("主历史目录和本机备用目录均无法写入。", new AggregateException(primaryError, fallbackError));
                }
            }
        }
        finally
        {
            _gate.Release();
        }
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

    public void ClearFallbackError() => FallbackError = null;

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
