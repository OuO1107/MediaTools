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
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core.Settings;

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
        => Catalog.FirstOrDefault(item => item.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"工具清单中没有 {id}。");

    public static MediaPaths FindLocal(string folder)
    {
        string root = Path.GetFullPath(folder);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("所选工具目录不存在。");
        return new MediaPaths(
            FindInDirectory(GetTool("ffmpeg"), root, 2),
            FindInDirectory(GetTool("ffprobe"), root, 2),
            FindInDirectory(GetTool("orientation-model"), root, 2));
    }

    public static string? FindToolInFolder(string id, string folder, int maxDepth = 2)
    {
        if (maxDepth is < 0 or > 2) throw new ArgumentOutOfRangeException(nameof(maxDepth), "手动扫描最多向下两层。");
        string root = Path.GetFullPath(folder);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("所选工具目录不存在。");
        return FindInDirectory(GetTool(id), root, maxDepth);
    }

    public static string? FindTool(string id, string? configuredPath = null)
    {
        MediaToolDefinition tool = GetTool(id);
        string? configured = FindConfigured(tool, configuredPath);
        if (configured is not null) return configured;

        foreach (string directory in FixedDirectories())
        {
            string? found = FindInDirectory(tool, directory, 2);
            if (found is not null) return found;
        }

        if (tool.Id.Equals("onnx-runtime", StringComparison.OrdinalIgnoreCase))
        {
            string? loadedRuntime = FindLoadedRuntime();
            if (loadedRuntime is not null) return loadedRuntime;
        }

        string? path = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(path))
        {
            foreach (string directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string? found = FindInDirectory(tool, directory.Trim('"'), 0);
                if (found is not null) return found;
            }
        }

        foreach (string directory in CommonDirectories(tool.Id))
        {
            string? found = FindInDirectory(tool, directory, 2);
            if (found is not null) return found;
        }
        return null;
    }

    public static string ValidateTool(string id, string path)
    {
        MediaToolDefinition tool = GetTool(id);
        if (!File.Exists(path)) throw new FileNotFoundException($"未找到 {tool.DisplayName} 文件。", path);
        if (tool.Kind.Equals("executable", StringComparison.OrdinalIgnoreCase)
            || tool.Kind.Equals("range-entry", StringComparison.OrdinalIgnoreCase)) return ReadExecutableVersion(tool, path);
        if (tool.Kind.Equals("onnx-runtime", StringComparison.OrdinalIgnoreCase))
        {
            IntPtr library = NativeLibrary.Load(Path.GetFullPath(path));
            try
            {
                if (!NativeLibrary.TryGetExport(library, "OrtGetApiBase", out _))
                    throw new InvalidDataException("推理库缺少 OrtGetApiBase 接口。");
            }
            finally { NativeLibrary.Free(library); }
            string version = FileVersionInfo.GetVersionInfo(path).ProductVersion ?? string.Empty;
            return string.IsNullOrWhiteSpace(version) ? tool.Version : version;
        }
        if (tool.Kind.Equals("model", StringComparison.OrdinalIgnoreCase))
        {
            using var classifier = new Gpu.OnnxOrientationClassifier(path, false);
            return string.Equals(HashFile(path), tool.FileSha256, StringComparison.OrdinalIgnoreCase)
                ? tool.Version : "自选模型";
        }
        throw new InvalidDataException($"工具清单中的类型无效：{tool.Kind}");
    }

    public static async Task<string> DownloadToolAsync(string id, string cacheDirectory,
        IProgress<string>? progress, CancellationToken cancellationToken, HttpClient? httpClient = null)
        => await DownloadToolAsync(GetTool(id), cacheDirectory, progress, cancellationToken, httpClient).ConfigureAwait(false);

    public static async Task<string> DownloadToolAsync(MediaToolDefinition tool, string cacheDirectory,
        IProgress<string>? progress, CancellationToken cancellationToken, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(tool);
        HttpClient client = httpClient ?? Client;
        string targetDirectory = Path.Combine(Path.GetFullPath(cacheDirectory), tool.Id, tool.Version);
        Directory.CreateDirectory(targetDirectory);
        string target = Path.Combine(targetDirectory, tool.FileName);
        if (File.Exists(target) && await MatchesAsync(target, tool.FileSha256, cancellationToken).ConfigureAwait(false))
            return target;

        if (tool.Kind.Equals("range-entry", StringComparison.OrdinalIgnoreCase))
        {
            await DownloadRangedEntryAsync(tool, target, client, progress, cancellationToken).ConfigureAwait(false);
            return target;
        }

        string stagedPackage = Path.Combine(cacheDirectory, $"{Guid.NewGuid():N}.part");
        try
        {
            await DownloadVerifiedAsync(client, tool.DownloadUrl, tool.PackageSha256, tool.DisplayName,
                stagedPackage, progress, cancellationToken).ConfigureAwait(false);
            if (tool.Kind.Equals("file", StringComparison.OrdinalIgnoreCase)
                || tool.Kind.Equals("model", StringComparison.OrdinalIgnoreCase))
            {
                await VerifyFileAsync(stagedPackage, tool.FileSha256, tool.DisplayName, cancellationToken).ConfigureAwait(false);
                File.Move(stagedPackage, target, true);
                return target;
            }

            if (!tool.Kind.Equals("archive-files", StringComparison.OrdinalIgnoreCase)
                && !tool.Kind.Equals("onnx-runtime", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"工具清单中的下载类型无效：{tool.Kind}");
            using var archive = ZipFile.OpenRead(stagedPackage);
            var files = new List<(string FileName, string EntryPath, string Sha256)>
            {
                (tool.FileName, tool.EntryPath, tool.FileSha256)
            };
            files.AddRange(tool.CompanionFiles.Select(item => (item.FileName, item.EntryPath, item.FileSha256)));
            foreach ((string fileName, string entryPath, string sha256) in files)
            {
                ZipArchiveEntry entry = archive.GetEntry(entryPath)
                    ?? throw new InvalidDataException($"{tool.DisplayName} 包内缺少 {entryPath}。");
                string destination = Path.Combine(targetDirectory, fileName);
                await ExtractVerifiedAsync(entry, destination, sha256, cancellationToken).ConfigureAwait(false);
            }
            return target;
        }
        finally { if (File.Exists(stagedPackage)) File.Delete(stagedPackage); }
    }

    public static async Task<string> GetLatestVersionAsync(string id, CancellationToken cancellationToken = default)
    {
        MediaToolDefinition tool = GetTool(id);
        using HttpResponseMessage response = await Client.GetAsync(tool.LatestVersionUrl, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using JsonDocument document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), cancellationToken: cancellationToken).ConfigureAwait(false);
        if (tool.LatestVersionUrl.Contains("api.nuget.org", StringComparison.OrdinalIgnoreCase))
        {
            JsonElement versions = document.RootElement.GetProperty("versions");
            for (int index = versions.GetArrayLength() - 1; index >= 0; index--)
            {
                string version = versions[index].GetString() ?? string.Empty;
                if (Version.TryParse(version, out _)) return version;
            }
            throw new InvalidDataException("NuGet 没有返回可读的稳定版本号。");
        }
        string tag = document.RootElement.GetProperty("tag_name").GetString() ?? string.Empty;
        if (tag.StartsWith("v", StringComparison.OrdinalIgnoreCase)) tag = tag[1..];
        if (!Version.TryParse(tag, out _)) throw new InvalidDataException("发布页没有返回可读的稳定版本号。");
        return tag;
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
        MediaToolCatalog catalog = JsonSerializer.Deserialize<MediaToolCatalog>(stream,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("外部工具清单为空。");
        if (catalog.Tools.Count == 0 || catalog.Tools.Any(tool => string.IsNullOrWhiteSpace(tool.Id)
            || string.IsNullOrWhiteSpace(tool.DisplayName) || string.IsNullOrWhiteSpace(tool.Version)
            || string.IsNullOrWhiteSpace(tool.FileName) || string.IsNullOrWhiteSpace(tool.DownloadUrl)
            || string.IsNullOrWhiteSpace(tool.FileSha256) || string.IsNullOrWhiteSpace(tool.OfficialUrl)
            || string.IsNullOrWhiteSpace(tool.LatestVersionUrl)))
            throw new InvalidDataException("外部工具清单有字段缺失。");
        if (catalog.Tools.Select(tool => tool.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != catalog.Tools.Count)
            throw new InvalidDataException("外部工具清单含重复 ID。");
        return catalog.Tools.AsReadOnly();
    }

    private static string? FindConfigured(MediaToolDefinition tool, string? configuredPath)
    {
        if (string.IsNullOrWhiteSpace(configuredPath)) return null;
        if (File.Exists(configuredPath))
            return IsToolFile(tool, configuredPath) ? Path.GetFullPath(configuredPath) : null;
        return FindInDirectory(tool, configuredPath, 2);
    }

    private static string? FindInDirectory(MediaToolDefinition tool, string directory, int maxDepth)
    {
        if (!Directory.Exists(directory)) return null;
        var pending = new Queue<(string Path, int Depth)>();
        pending.Enqueue((Path.GetFullPath(directory), 0));
        while (pending.Count > 0)
        {
            (string current, int depth) = pending.Dequeue();
            foreach (string name in new[] { tool.FileName }.Concat(tool.AlternateFileNames))
            {
                string candidate = Path.Combine(current, name);
                if (File.Exists(candidate)) return candidate;
            }
            if (depth >= maxDepth) continue;
            try
            {
                foreach (string child in Directory.EnumerateDirectories(current))
                {
                    try
                    {
                        if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                        pending.Enqueue((child, depth + 1));
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return null;
    }

    private static bool IsToolFile(MediaToolDefinition tool, string path)
        => string.Equals(Path.GetFileName(path), tool.FileName, StringComparison.OrdinalIgnoreCase)
            || tool.AlternateFileNames.Any(name => string.Equals(Path.GetFileName(path), name, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<string> FixedDirectories()
    {
        yield return AppContext.BaseDirectory;
        yield return Path.Combine(AppContext.BaseDirectory, "tools");
        yield return Path.Combine(AppContext.BaseDirectory, "Dependencies");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MediaTools", "Dependencies");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MediaTools", "Tools");
    }

    private static IEnumerable<string> CommonDirectories(string toolId)
    {
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (toolId is "ffmpeg" or "ffprobe")
        {
            yield return Path.Combine(programFiles, "FFmpeg", "bin");
            yield return Path.Combine(programFiles, "Gyan", "ffmpeg", "bin");
            yield return Path.Combine(programFilesX86, "FFmpeg", "bin");
            yield return Path.Combine(local, "Programs", "ffmpeg", "bin");
            yield return Path.Combine(profile, "scoop", "apps", "ffmpeg", "current", "bin");
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "chocolatey", "bin");
        }
        else if (toolId.Equals("orientation-model", StringComparison.OrdinalIgnoreCase))
        {
            yield return Path.Combine(programFiles, "MediaTools", "Assets", "Models");
        }
    }

    private static string? FindLoadedRuntime()
    {
        try
        {
            using Process process = Process.GetCurrentProcess();
            ProcessModule[] modules = process.Modules.Cast<ProcessModule>().ToArray();
            string? loaded = modules.FirstOrDefault(module =>
                module.ModuleName.Equals("onnxruntime.dll", StringComparison.OrdinalIgnoreCase))?.FileName;
            if (loaded is not null) return loaded;
            ProcessModule? xaml = modules.FirstOrDefault(module =>
                module.ModuleName.Equals("Microsoft.UI.Xaml.dll", StringComparison.OrdinalIgnoreCase));
            if (xaml is null) return null;
            string frameworkRuntime = Path.Combine(Path.GetDirectoryName(xaml.FileName)!, "onnxruntime.dll");
            return File.Exists(frameworkRuntime) ? frameworkRuntime : null;
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    private static string ReadExecutableVersion(MediaToolDefinition tool, string path)
    {
        var start = new ProcessStartInfo(path, "-version")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using Process process = Process.Start(start) ?? throw new InvalidOperationException($"无法启动 {tool.DisplayName}。");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(5000))
        {
            process.Kill(true);
            throw new TimeoutException($"{tool.DisplayName} 版本检查超时。");
        }
        Task.WaitAll(stdout, stderr);
        string line = (stdout.Result + "\n" + stderr.Result).Split('\n')
            .Select(value => value.Trim())
            .FirstOrDefault(value => value.StartsWith(tool.VersionPrefix, StringComparison.OrdinalIgnoreCase)) ?? string.Empty;
        if (process.ExitCode != 0 || line.Length == 0)
            throw new InvalidDataException($"所选 {tool.DisplayName} 未通过版本校验。");
        return line.Length > 120 ? line[..120] : line;
    }

    private static async Task DownloadRangedEntryAsync(MediaToolDefinition tool, string target, HttpClient client,
        IProgress<string>? progress, CancellationToken cancellationToken)
    {
        if (tool.ByteRangeOffset < 0 || tool.ByteRangeLength <= 0 || tool.ByteRangeLength > MaximumDownloadBytes
            || tool.CompressionMethod is not (0 or 8))
            throw new InvalidDataException($"{tool.DisplayName} 单文件下载范围无效。");
        progress?.Report($"正在连接 · {tool.DisplayName} {tool.Version}");
        using var head = new HttpRequestMessage(HttpMethod.Head, tool.DownloadUrl);
        using HttpResponseMessage headResponse = await client.SendAsync(head, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        headResponse.EnsureSuccessStatusCode();
        Uri rangedUri = headResponse.RequestMessage?.RequestUri ?? new Uri(tool.DownloadUrl);
        if (!string.Equals(rangedUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || headResponse.Content.Headers.ContentLength is not long total
            || tool.ByteRangeOffset + tool.ByteRangeLength > total)
            throw new InvalidDataException($"{tool.DisplayName} 官方下载源不支持此版本的单文件范围。");

        long end = tool.ByteRangeOffset + tool.ByteRangeLength - 1;
        using var request = new HttpRequestMessage(HttpMethod.Get, rangedUri);
        request.Headers.Range = new RangeHeaderValue(tool.ByteRangeOffset, end);
        using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange?.From != tool.ByteRangeOffset
            || response.Content.Headers.ContentRange?.To != end || response.Content.Headers.ContentRange?.Length != total)
            throw new InvalidDataException($"{tool.DisplayName} 下载源没有返回清单中的单文件范围。");
        await using Stream source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        string temporary = target + $".{Guid.NewGuid():N}.part";
        try
        {
            using var compressed = new MemoryStream(checked((int)tool.ByteRangeLength));
            await source.CopyToAsync(compressed, 131072, cancellationToken).ConfigureAwait(false);
            if (compressed.Length != tool.ByteRangeLength) throw new EndOfStreamException($"{tool.DisplayName} 单文件下载长度不完整。");
            compressed.Position = 0;
            using Stream input = tool.CompressionMethod == 0 ? compressed : new DeflateStream(compressed, CompressionMode.Decompress, true);
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true))
            {
                var buffer = new byte[131072];
                long written = 0;
                int count;
                while ((count = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    written += count;
                    if (written > MaximumDownloadBytes) throw new InvalidDataException($"{tool.DisplayName} 文件大小异常。");
                    await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                    progress?.Report($"正在下载 {tool.DisplayName} · {written / 1048576.0:0.0} MiB");
                }
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                output.Flush(true);
            }
            await VerifyFileAsync(temporary, tool.FileSha256, tool.DisplayName, cancellationToken).ConfigureAwait(false);
            File.Move(temporary, target, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static async Task DownloadVerifiedAsync(HttpClient client, string url, string hash, string name,
        string file, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        progress?.Report($"正在下载 {name}");
        using HttpResponseMessage response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        long? total = response.Content.Headers.ContentLength;
        if (total > MaximumDownloadBytes) throw new InvalidDataException($"{name} 下载大小异常。");
        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true))
        {
            var buffer = new byte[131072];
            long received = 0;
            int count;
            while ((count = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                received += count;
                if (received > MaximumDownloadBytes) throw new InvalidDataException($"{name} 下载大小异常。");
                await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                progress?.Report(total is > 0 ? $"正在下载 {name} · {received * 100 / total.Value}%" : $"正在下载 {name} · {received / 1048576.0:0.0} MiB");
            }
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            output.Flush(true);
        }
        await VerifyFileAsync(file, hash, name, cancellationToken).ConfigureAwait(false);
    }

    private static async Task ExtractVerifiedAsync(ZipArchiveEntry entry, string destination, string sha256,
        CancellationToken cancellationToken)
    {
        if (entry.Length is <= 0 or > MaximumDownloadBytes) throw new InvalidDataException("推理库文件大小异常。");
        string temporary = destination + $".{Guid.NewGuid():N}.part";
        try
        {
            await using (Stream input = entry.Open())
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true))
            {
                await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                output.Flush(true);
            }
            await VerifyFileAsync(temporary, sha256, Path.GetFileName(destination), cancellationToken).ConfigureAwait(false);
            File.Move(temporary, destination, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static async Task VerifyFileAsync(string file, string expected, string name, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(file);
        string actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
        if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"{name} SHA-256 校验失败，未登记该文件。");
    }

    private static string HashFile(string file)
    {
        using FileStream stream = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static async Task<bool> MatchesAsync(string file, string hash, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = File.OpenRead(file);
            string actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
            return actual.Equals(hash, StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
