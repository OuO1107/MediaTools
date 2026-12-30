#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using SharpCompress.Archives;
using SharpCompress.Common;
using MediaTools.Services.Native;

namespace MediaTools.Services;

public sealed record MediaPaths(string? Ffmpeg = null, string? Ffprobe = null, string? Model = null)
{
    public bool Empty => Ffmpeg is null && Ffprobe is null && Model is null;
}

public sealed record MissingMedia(bool Ffmpeg, bool Ffprobe, bool Model);

public sealed class MediaToolCatalog
{
    public List<MediaToolDefinition> Tools { get; set; } = new();
}

public sealed class MediaToolDefinition
{
    public string Id { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string[] AlternateFileNames { get; set; } = Array.Empty<string>();
    public string DownloadUrl { get; set; } = string.Empty;
    public string PackageSha256 { get; set; } = string.Empty;
    public string EntryPath { get; set; } = string.Empty;
    public string FileSha256 { get; set; } = string.Empty;
    public long ByteRangeOffset { get; set; }
    public long ByteRangeLength { get; set; }
    public int CompressionMethod { get; set; }
    public string OfficialUrl { get; set; } = string.Empty;
    public string LatestVersionUrl { get; set; } = string.Empty;
    public string VersionArguments { get; set; } = string.Empty;
    public string VersionPrefix { get; set; } = string.Empty;
    public List<MediaToolFileDefinition> CompanionFiles { get; set; } = new();
}

public sealed class MediaToolFileDefinition
{
    public string FileName { get; set; } = string.Empty;
    public string EntryPath { get; set; } = string.Empty;
    public string FileSha256 { get; set; } = string.Empty;
}

public static class MediaDependencies
{
    private const long MaximumDownloadBytes = 256L * 1024 * 1024;
    private static readonly Lazy<IReadOnlyList<MediaToolDefinition>> CatalogValue = new(LoadCatalog);
    private static readonly HttpClient Client = new(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All })
    {
        Timeout = TimeSpan.FromMinutes(20)
    };

    static MediaDependencies()
    {
        Client.DefaultRequestHeaders.UserAgent.ParseAdd("MediaTools/1.0 (+https://github.com/OuO1107/MediaTools)");
    }

    public static IReadOnlyList<MediaToolDefinition> Catalog => CatalogValue.Value;

    public static MediaToolDefinition GetTool(string id)
    {
        CatalogGetResponse response = Invoke<CatalogGetResponse>("tools.catalog.get", new { tools = Catalog, id }, CancellationToken.None);
        ThrowOutcome(response);
        return response.Tool ?? throw new InvalidOperationException("原生工具服务未返回工具定义。");
    }

    public static MediaPaths FindLocal(string folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        LocalResponse response = Invoke<LocalResponse>("tools.locate.local", new { folder, tools = Catalog }, CancellationToken.None);
        ThrowOutcome(response);
        return response.Paths ?? new MediaPaths();
    }

    public static string? FindToolInFolder(string id, string folder, int maxDepth = 2)
    {
        PathResponse response = Invoke<PathResponse>("tools.locate.folder", new { id, folder, maxDepth, tools = Catalog }, CancellationToken.None);
        ThrowOutcome(response);
        return response.Path;
    }

    public static string? FindTool(string id, string? configuredPath = null)
    {
        MediaToolDefinition tool = GetTool(id);
        (string? loadedRuntime, string? xamlModule) = tool.Id.Equals("onnx-runtime", StringComparison.OrdinalIgnoreCase)
            ? QueryLoadedRuntimeModules()
            : (null, null);
        PathResponse response = Invoke<PathResponse>("tools.locate.find", new
        {
            tool,
            configuredPath,
            baseDirectory = AppContext.BaseDirectory,
            dependencyCacheCandidates = global::MediaTools.Core.AppPaths.GetDependenciesCacheCandidates(),
            systemFolders = new
            {
                programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                localApplicationData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                commonApplicationData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                applicationData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
            },
            pathEnv = Environment.GetEnvironmentVariable("PATH"),
            loadedRuntimeModule = loadedRuntime,
            xamlModulePath = xamlModule
        }, CancellationToken.None);
        ThrowOutcome(response);
        return response.Path;
    }

    public static string ValidateTool(string id, string path)
    {
        MediaToolDefinition tool = GetTool(id);
        string fullPath = Path.GetFullPath(path);
        ValidateResponse plan = Invoke<ValidateResponse>("tools.validate.start", new { tool, path = fullPath }, CancellationToken.None);
        if (plan.Status == "error" && plan.Code == "fileNotFound")
            throw new FileNotFoundException(plan.Message, plan.Path ?? fullPath);
        try
        {
            ValidateResponse outcome = plan;
            if (plan.Status == "ok" && plan.ProbeKind is not null)
            {
                string probePath = plan.Path ?? fullPath;
                if (plan.ProbeKind == "mpv")
                {
                    bool ok = MediaTools.Services.Lut.MpvRuntimeProbe.TryLoad(probePath, out string reason);
                    outcome = Invoke<ValidateResponse>("tools.validate.finish", new
                    {
                        tool,
                        probeKind = "mpv",
                        path = probePath,
                        ok,
                        error = reason,
                        productVersion = (string?)null
                    }, CancellationToken.None);
                }
                else if (plan.ProbeKind == "onnxRuntime")
                {
                    bool exported;
                    IntPtr library = NativeLibrary.Load(probePath);
                    try
                    {
                        exported = NativeLibrary.TryGetExport(library, "OrtGetApiBase", out _);
                    }
                    finally { NativeLibrary.Free(library); }
                    string productVersion = exported
                        ? FileVersionInfo.GetVersionInfo(probePath).ProductVersion ?? string.Empty
                        : string.Empty;
                    outcome = Invoke<ValidateResponse>("tools.validate.finish", new
                    {
                        tool,
                        probeKind = "onnxRuntime",
                        path = probePath,
                        ok = exported,
                        error = (string?)null,
                        productVersion
                    }, CancellationToken.None);
                }
                else if (plan.ProbeKind == "model")
                {
                    using (var classifier = new Gpu.OnnxOrientationClassifier(probePath, false)) { }
                    outcome = Invoke<ValidateResponse>("tools.validate.finish", new
                    {
                        tool,
                        probeKind = "model",
                        path = probePath,
                        ok = true,
                        error = (string?)null,
                        productVersion = (string?)null
                    }, CancellationToken.None);
                }
            }
            ThrowOutcome(outcome);
            return outcome.Version ?? throw new InvalidOperationException("原生工具服务未返回校验结果。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException(global::MediaTools.Core.AppPaths.FormatStorageError($"校验 {tool.DisplayName}", fullPath, ex), ex);
        }
    }

    /// <summary>在缓存目录内同时查找旧落点（cache\文件名）与清单路径（cache\id\version\文件名）。</summary>
    public static string? FindExistingInCache(MediaToolDefinition tool, string cacheDirectory)
    {
        PathResponse response = Invoke<PathResponse>("tools.cache.find", new { tool, cacheDirectory }, CancellationToken.None);
        ThrowOutcome(response);
        return response.Path;
    }

    public static async Task<string> DownloadToolAsync(string id, string cacheDirectory,
        IProgress<string>? progress, CancellationToken cancellationToken, HttpClient? httpClient = null)
        => await DownloadToolAsync(GetTool(id), cacheDirectory, progress, cancellationToken, httpClient).ConfigureAwait(false);

    public static async Task<string> DownloadToolAsync(MediaToolDefinition tool, string cacheDirectory,
        IProgress<string>? progress, CancellationToken cancellationToken, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(tool);
        HttpClient client = httpClient ?? Client;
        string cacheRoot = Path.GetFullPath(cacheDirectory);
        BeginResponse begin = await InvokeAsync<BeginResponse>("tools.install.begin", new { tool, cacheDirectory = cacheRoot }, cancellationToken).ConfigureAwait(false);
        if (begin.Status != "ok")
        {
            if (begin.Code == "prepareDirectory")
            {
                string directory = begin.Path ?? string.Empty;
                var inner = new IOException(begin.Detail ?? begin.Message ?? string.Empty);
                throw new IOException(global::MediaTools.Core.AppPaths.FormatStorageError($"准备 {tool.DisplayName} 目录", directory, inner), inner);
            }
            ThrowOutcome(begin);
        }
        if (begin.Action == "reuse") return begin.Path ?? throw new InvalidOperationException("原生工具服务未返回缓存路径。");

        if (begin.Action == "downloadRange")
        {
            string target = begin.Target ?? throw new InvalidOperationException("原生工具服务未返回范围下载目标路径。");
            string temporary = begin.Temporary ?? throw new InvalidOperationException("原生工具服务未返回范围下载临时路径。");
            try
            {
                await DownloadRangedEntryAsync(tool, begin, target, temporary, client, progress, cancellationToken).ConfigureAwait(false);
                SimpleResponse commit = await InvokeAsync<SimpleResponse>("tools.install.commit", new
                {
                    entries = new[]
                    {
                        new { temporary, destination = target, sha256 = tool.FileSha256, hashMessageName = tool.DisplayName }
                    }
                }, cancellationToken).ConfigureAwait(false);
                if (commit.Status != "ok") ThrowOutcome(commit);
                return target;
            }
            finally { CleanupQuiet(new[] { temporary }); }
        }

        if (begin.Action != "downloadPackage")
            throw new InvalidOperationException("原生工具服务返回了未知的安装动作。");
        string staged = begin.StagedPackage ?? throw new InvalidOperationException("原生工具服务未返回下载暂存路径。");
        string packageTarget = begin.Target ?? throw new InvalidOperationException("原生工具服务未返回安装目标路径。");
        string targetDirectory = begin.TargetDirectory ?? throw new InvalidOperationException("原生工具服务未返回安装目录。");
        long maximumBytes = begin.MaximumBytes ?? MaximumDownloadBytes;
        var cleanup = new List<string?> { staged };
        try
        {
            await DownloadVerifiedBytesAsync(client, tool.DownloadUrl, tool.DisplayName, staged, progress, maximumBytes, cancellationToken).ConfigureAwait(false);
            PackageResponse package = await InvokeAsync<PackageResponse>("tools.install.package", new
            {
                tool,
                stagedPackage = staged,
                targetDirectory,
                target = packageTarget
            }, cancellationToken).ConfigureAwait(false);
            if (package.Status != "ok") ThrowOutcome(package);
            if (package.Action == "complete")
                return package.Path ?? packageTarget;
            if (package.Action != "extract")
                throw new InvalidOperationException("原生工具服务返回了未知的打包安装动作。");
            List<PackageEntryResponse> entries = package.Entries
                ?? throw new InvalidOperationException("原生工具服务未返回解包文件清单。");
            cleanup.AddRange(entries.Select(entry => (string?)entry.Temporary));
            if (package.ArchiveFormat == "sevenZip")
                await ExtractSevenZipAsync(package, staged, entries, cancellationToken).ConfigureAwait(false);
            else if (package.ArchiveFormat == "zip")
                await ExtractZipAsync(package, staged, entries, cancellationToken).ConfigureAwait(false);
            else
                throw new InvalidOperationException("原生工具服务返回了未知的压缩包格式。");
            SimpleResponse commit = await InvokeAsync<SimpleResponse>("tools.install.commit", new
            {
                entries = entries.Select(entry => new
                {
                    temporary = entry.Temporary,
                    destination = entry.Destination,
                    sha256 = entry.Sha256,
                    hashMessageName = entry.HashMessageName
                }).ToArray()
            }, cancellationToken).ConfigureAwait(false);
            if (commit.Status != "ok") ThrowOutcome(commit);
            return package.Path ?? packageTarget;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && ex is not InvalidDataException)
        {
            throw new IOException(global::MediaTools.Core.AppPaths.FormatStorageError($"保存 {tool.DisplayName}", packageTarget, ex), ex);
        }
        finally { CleanupQuiet(cleanup); }
    }

    public static async Task<string> GetLatestVersionAsync(string id, CancellationToken cancellationToken = default)
    {
        MediaToolDefinition tool = GetTool(id);
        using HttpResponseMessage response = await Client.GetAsync(tool.LatestVersionUrl, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        string text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        LatestResponse parsed = await InvokeAsync<LatestResponse>("tools.version.latest", new { tool, text }, cancellationToken).ConfigureAwait(false);
        ThrowOutcome(parsed);
        return parsed.Version ?? throw new InvalidOperationException("原生工具服务未返回最新版本号。");
    }

    public static async Task<MediaPaths> DownloadAsync(MissingMedia missing, string cache,
        IProgress<string>? progress, CancellationToken cancellationToken)
    {
        if (!missing.Ffmpeg && !missing.Ffprobe && !missing.Model) return new();
        string? ffmpeg = null;
        string? ffprobe = null;
        string? model = null;
        if (missing.Ffmpeg) ffmpeg = await DownloadToolAsync("ffmpeg", cache, progress, cancellationToken).ConfigureAwait(false);
        if (missing.Ffprobe) ffprobe = await DownloadToolAsync("ffprobe", cache, progress, cancellationToken).ConfigureAwait(false);
        if (missing.Model) model = await DownloadToolAsync("orientation-model", cache, progress, cancellationToken).ConfigureAwait(false);
        return new MediaPaths(ffmpeg, ffprobe, model);
    }

    private static IReadOnlyList<MediaToolDefinition> LoadCatalog()
    {
        using Stream stream = typeof(MediaDependencies).Assembly.GetManifestResourceStream("MediaTools.Services.ExternalTools.json")
            ?? throw new InvalidDataException("缺少外部工具清单 ExternalTools.json。");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        string text = reader.ReadToEnd();
        CatalogLoadResponse response = Invoke<CatalogLoadResponse>("tools.catalog.load", new { text }, CancellationToken.None);
        ThrowOutcome(response);
        if (response.Catalog is null) throw new InvalidDataException("外部工具清单为空。");
        return response.Catalog.Tools.AsReadOnly();
    }

    private static (string? LoadedRuntime, string? XamlModule) QueryLoadedRuntimeModules()
    {
        try
        {
            using Process process = Process.GetCurrentProcess();
            string? loaded = null;
            string? xaml = null;
            foreach (ProcessModule module in process.Modules)
            {
                if (loaded is null && module.ModuleName.Equals("onnxruntime.dll", StringComparison.OrdinalIgnoreCase))
                    loaded = module.FileName;
                if (xaml is null && module.ModuleName.Equals("Microsoft.UI.Xaml.dll", StringComparison.OrdinalIgnoreCase))
                    xaml = module.FileName;
                if (loaded is not null && xaml is not null) break;
            }
            return (loaded, xaml);
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return (null, null);
        }
    }

    private static async Task DownloadRangedEntryAsync(MediaToolDefinition tool, BeginResponse begin, string target,
        string temporary, HttpClient client, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        long offset = begin.Offset ?? 0;
        long length = begin.Length ?? 0;
        long maximumBytes = begin.MaximumBytes ?? MaximumDownloadBytes;
        int compressionMethod = begin.CompressionMethod ?? 0;
        progress?.Report($"正在连接 · {tool.DisplayName} {tool.Version}");
        using var head = new HttpRequestMessage(HttpMethod.Head, tool.DownloadUrl);
        using HttpResponseMessage headResponse = await client.SendAsync(head, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        headResponse.EnsureSuccessStatusCode();
        Uri rangedUri = headResponse.RequestMessage?.RequestUri ?? new Uri(tool.DownloadUrl);
        SimpleResponse headCheck = await InvokeAsync<SimpleResponse>("tools.install.range-head", new
        {
            tool,
            effectiveUrl = rangedUri.AbsoluteUri,
            contentLength = headResponse.Content.Headers.ContentLength
        }, cancellationToken).ConfigureAwait(false);
        if (headCheck.Status != "ok") ThrowOutcome(headCheck);
        long total = headResponse.Content.Headers.ContentLength ?? 0;

        long end = offset + length - 1;
        using var request = new HttpRequestMessage(HttpMethod.Get, rangedUri);
        request.Headers.Range = new RangeHeaderValue(offset, end);
        using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        SimpleResponse rangeCheck = await InvokeAsync<SimpleResponse>("tools.install.range-accept", new
        {
            tool,
            offset,
            length,
            total,
            statusCode = (int)response.StatusCode,
            contentRangeFrom = response.Content.Headers.ContentRange?.From,
            contentRangeTo = response.Content.Headers.ContentRange?.To,
            contentRangeLength = response.Content.Headers.ContentRange?.Length
        }, cancellationToken).ConfigureAwait(false);
        if (rangeCheck.Status != "ok") ThrowOutcome(rangeCheck);
        await using Stream source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var compressed = new MemoryStream(checked((int)length));
        await source.CopyToAsync(compressed, 131072, cancellationToken).ConfigureAwait(false);
        if (compressed.Length != length) throw new EndOfStreamException($"{tool.DisplayName} 单文件下载长度不完整。");
        compressed.Position = 0;
        using Stream input = compressionMethod == 0 ? compressed : new DeflateStream(compressed, CompressionMode.Decompress, true);
        await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true))
        {
            var buffer = new byte[131072];
            long written = 0;
            int count;
            while ((count = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                written += count;
                if (written > maximumBytes) throw new InvalidDataException($"{tool.DisplayName} 文件大小异常。");
                await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                progress?.Report($"正在下载 {tool.DisplayName} · {written / 1048576.0:0.0} MiB");
            }
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            output.Flush(true);
        }
    }

    private static async Task DownloadVerifiedBytesAsync(HttpClient client, string url, string name,
        string file, IProgress<string>? progress, long maximumBytes, CancellationToken cancellationToken)
    {
        progress?.Report($"正在下载 {name}");
        using HttpResponseMessage response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        long? total = response.Content.Headers.ContentLength;
        if (total > maximumBytes) throw new InvalidDataException($"{name} 下载大小异常。");
        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true))
        {
            var buffer = new byte[131072];
            long received = 0;
            int count;
            while ((count = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                received += count;
                if (received > maximumBytes) throw new InvalidDataException($"{name} 下载大小异常。");
                await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                progress?.Report(total is > 0 ? $"正在下载 {name} · {received * 100 / total.Value}%" : $"正在下载 {name} · {received / 1048576.0:0.0} MiB");
            }
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            output.Flush(true);
        }
    }

    private static async Task ExtractSevenZipAsync(PackageResponse package, string stagedPackage,
        List<PackageEntryResponse> entries, CancellationToken cancellationToken)
    {
        long dictionaryBytes = package.MaximumArchiveDictionaryBytes ?? 128L * 1024 * 1024;
        DictionarySizeLimits.Lzma = Math.Max(DictionarySizeLimits.Lzma, dictionaryBytes);
        DictionarySizeLimits.Lzma2 = Math.Max(DictionarySizeLimits.Lzma2, dictionaryBytes);
        using var archive = ArchiveFactory.OpenArchive(stagedPackage);
        foreach (PackageEntryResponse planned in entries)
        {
            var entry = archive.Entries.FirstOrDefault(item => !item.IsDirectory
                && item.Key is string key
                && key.Replace('\\', '/').Equals(planned.EntryPath, StringComparison.OrdinalIgnoreCase));
            if (entry is null) throw new InvalidDataException(planned.MissingMessage);
            Directory.CreateDirectory(Path.GetDirectoryName(planned.Destination)!);
            await using Stream input = entry.OpenEntryStream();
            await using FileStream output = new(planned.Temporary, FileMode.Create, FileAccess.Write, FileShare.None);
            await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task ExtractZipAsync(PackageResponse package, string stagedPackage,
        List<PackageEntryResponse> entries, CancellationToken cancellationToken)
    {
        long maximumBytes = package.MaximumBytes ?? MaximumDownloadBytes;
        string sizeError = package.EntrySizeError ?? "推理库文件大小异常。";
        using var archive = ZipFile.OpenRead(stagedPackage);
        foreach (PackageEntryResponse planned in entries)
        {
            ZipArchiveEntry entry = archive.GetEntry(planned.EntryPath)
                ?? throw new InvalidDataException(planned.MissingMessage);
            if (entry.Length <= 0 || entry.Length > maximumBytes)
                throw new InvalidDataException(sizeError);
            Directory.CreateDirectory(Path.GetDirectoryName(planned.Destination)!);
            await using (Stream input = entry.Open())
            await using (var output = new FileStream(planned.Temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true))
            {
                await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                output.Flush(true);
            }
        }
    }

    private static void CleanupQuiet(IEnumerable<string?> files)
    {
        string[] paths = files.Where(path => !string.IsNullOrWhiteSpace(path)).Select(path => path!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths.Length == 0) return;
        try
        {
            Invoke<SimpleResponse>("tools.install.cleanup", new { files = paths }, CancellationToken.None);
        }
        catch { }
    }

    private static void ThrowOutcome(BackendOutcome outcome)
    {
        if (outcome.Status == "ok") return;
        string message = outcome.Message ?? string.Empty;
        switch (outcome.Code)
        {
            case "json": throw new JsonException(message);
            case "xml": throw new XmlException(message);
            case "invalidData": throw new InvalidDataException(message);
            case "keyNotFound": throw new KeyNotFoundException(message);
            case "directoryNotFound": throw new DirectoryNotFoundException(message);
            case "argumentOutOfRange": throw new ArgumentOutOfRangeException(outcome.Path ?? "maxDepth", message);
            case "fileNotFound": throw new FileNotFoundException(message, outcome.Path);
            case "launchFailed": throw new InvalidOperationException(message);
            case "timeout": throw new TimeoutException(message);
            case "invalidOperation": throw new InvalidOperationException(message);
            case "path": throw new ArgumentException(message, outcome.Path);
            case "saveIo": throw new IOException(outcome.Detail ?? message);
            default: throw new InvalidOperationException(message);
        }
    }

    private static T Invoke<T>(string operation, object payload, CancellationToken cancellationToken) where T : class
    {
        Func<int>? getCancellationStatus = cancellationToken.CanBeCanceled
            ? () => cancellationToken.IsCancellationRequested ? 1 : 0
            : null;
        NativeResponse<T> response = NativeBackendHost.Execute<object, T>(operation, payload, null, getCancellationStatus);
        if (response.Cancelled || response.TimedOut) throw new OperationCanceledException(cancellationToken);
        if (!response.Success || response.Payload is null)
            throw new InvalidOperationException(response.Error ?? $"原生工具服务未返回结果：{operation}");
        return response.Payload;
    }

    private static Task<T> InvokeAsync<T>(string operation, object payload, CancellationToken cancellationToken) where T : class
        => Task.Run(() => Invoke<T>(operation, payload, cancellationToken), CancellationToken.None);

    private class BackendOutcome
    {
        public string Status { get; set; } = string.Empty;
        public string? Code { get; set; }
        public string? Message { get; set; }
        public string? Path { get; set; }
        public string? Detail { get; set; }
    }

    private sealed class CatalogLoadResponse : BackendOutcome
    {
        public MediaToolCatalog? Catalog { get; set; }
    }

    private sealed class CatalogGetResponse : BackendOutcome
    {
        public MediaToolDefinition? Tool { get; set; }
    }

    private sealed class LocalResponse : BackendOutcome
    {
        public MediaPaths? Paths { get; set; }
    }

    private sealed class PathResponse : BackendOutcome { }

    private sealed class ValidateResponse : BackendOutcome
    {
        public string? ProbeKind { get; set; }
        public string? Version { get; set; }
    }

    private sealed class BeginResponse : BackendOutcome
    {
        public string? Action { get; set; }
        public string? Target { get; set; }
        public string? TargetDirectory { get; set; }
        public string? Temporary { get; set; }
        public string? StagedPackage { get; set; }
        public long? Offset { get; set; }
        public long? Length { get; set; }
        public int? CompressionMethod { get; set; }
        public string? ExpectedSha256 { get; set; }
        public string? ExpectedPackageSha256 { get; set; }
        public long? MaximumBytes { get; set; }
    }

    private sealed class PackageEntryResponse
    {
        public string FileName { get; set; } = string.Empty;
        public string EntryPath { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
        public string Temporary { get; set; } = string.Empty;
        public string Destination { get; set; } = string.Empty;
        public string HashMessageName { get; set; } = string.Empty;
        public string MissingMessage { get; set; } = string.Empty;
    }

    private sealed class PackageResponse : BackendOutcome
    {
        public string? Action { get; set; }
        public string? ArchiveFormat { get; set; }
        public string? Target { get; set; }
        public string? TargetDirectory { get; set; }
        public long? MaximumBytes { get; set; }
        public long? MaximumArchiveDictionaryBytes { get; set; }
        public string? EntrySizeError { get; set; }
        public List<PackageEntryResponse>? Entries { get; set; }
    }

    private sealed class SimpleResponse : BackendOutcome { }

    private sealed class LatestResponse : BackendOutcome
    {
        public string? Version { get; set; }
    }
}
