#nullable enable
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace MediaTools.Services;

public sealed record MediaPaths(string? Ffmpeg = null, string? Ffprobe = null, string? Model = null)
{
    public bool Empty => Ffmpeg is null && Ffprobe is null && Model is null;
}

public sealed record MissingMedia(bool Ffmpeg, bool Ffprobe, bool Model);

public static class MediaDependencies
{
    private const string ToolsUrl = "https://github.com/GyanD/codexffmpeg/releases/download/8.0.1/ffmpeg-8.0.1-essentials_build.zip";
    private const string ToolsHash = "E2AAEAA0FDBC397D4794828086424D4AAA2102CEF1FB6874F6FFD29C0B88B673";
    private const string FfmpegHash = "5AF82A0D4FE2B9EAE211B967332EA97EDFC51C6B328CA35B827E73EAC560DC0D";
    private const string FfprobeHash = "192A1D6899059765AC8C39764FC3148D4E6049955956DC2029F81F4BD6A8972D";
    private const string ModelUrl = "https://github.com/duartebarbosadev/deep-image-orientation-detection/releases/download/v2/orientation_model_v2_0.9882.onnx";
    private const string ModelHash = "CFFE911C1DFF47FBFBBD90110AAAB9C07134645C460D35B3AE8832079BEA91BA";
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(45) };

    public static MediaPaths FindLocal(string folder)
    {
        string root = Path.GetFullPath(folder);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("所选工具目录不存在。");
        string? Locate(params string[] names) => names.Select(name => Path.GetFullPath(name, root)).FirstOrDefault(File.Exists);
        return new MediaPaths(Locate("ffmpeg.exe", "bin/ffmpeg.exe", "tools/ffmpeg.exe"),
            Locate("ffprobe.exe", "bin/ffprobe.exe", "tools/ffprobe.exe"),
            Locate("orientation.onnx", "orientation-v2.onnx", "orientation_model_v2_0.9882.onnx", "Models/orientation.onnx", "Assets/Models/orientation.onnx"));
    }

    public static async Task<MediaPaths> DownloadAsync(MissingMedia missing, string cache,
        IProgress<string>? progress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!missing.Ffmpeg && !missing.Ffprobe && !missing.Model) return new();
        Directory.CreateDirectory(cache);
        async Task<string?> CachedAsync(bool requested, string name, string hash)
        {
            string path = Path.Combine(cache, "ffmpeg-8.0.1", name);
            return requested && File.Exists(path) && await MatchesAsync(path, hash, cancellationToken) ? path : null;
        }
        string? ffmpeg = await CachedAsync(missing.Ffmpeg, "ffmpeg.exe", FfmpegHash);
        string? ffprobe = await CachedAsync(missing.Ffprobe, "ffprobe.exe", FfprobeHash);
        string? model = null;
        if ((missing.Ffmpeg && ffmpeg == null) || (missing.Ffprobe && ffprobe == null))
        {
            string zip = await DownloadVerifiedAsync(ToolsUrl, ToolsHash, "视频工具", cache, progress, cancellationToken);
            try
            {
                using var archive = ZipFile.OpenRead(zip);
                if (missing.Ffmpeg) ffmpeg ??= await ExtractAsync(archive, "ffmpeg.exe", cache, cancellationToken);
                if (missing.Ffprobe) ffprobe ??= await ExtractAsync(archive, "ffprobe.exe", cache, cancellationToken);
            }
            finally { File.Delete(zip); }
        }
        if (missing.Model)
        {
            model = Path.Combine(cache, "orientation-v2.onnx");
            if (!File.Exists(model) || !await MatchesAsync(model, ModelHash, cancellationToken))
            {
                string file = await DownloadVerifiedAsync(ModelUrl, ModelHash, "方向模型", cache, progress, cancellationToken);
                try { File.Move(file, model, true); }
                finally { File.Delete(file); }
            }
        }
        return new MediaPaths(ffmpeg, ffprobe, model);
    }

    private static async Task<string> DownloadVerifiedAsync(string url, string hash, string name, string cache,
        IProgress<string>? progress, CancellationToken cancellationToken)
    {
        string file = Path.Combine(cache, $"{Guid.NewGuid():N}.part");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(20));
        CancellationToken token = timeout.Token;
        try
        {
            progress?.Report($"正在连接 · {name}");
            using var response = await Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            long? total = response.Content.Headers.ContentLength;
            const long limit = 256L * 1024 * 1024;
            if (total > limit) throw new InvalidDataException($"{name} 下载大小异常。");
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            var buffer = new byte[131072];
            long received = 0, next = 0;
            await using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, buffer.Length, true))
            {
                int count;
                while ((count = await stream.ReadAsync(buffer, token)) != 0)
                {
                    received += count;
                    if (received > limit) throw new InvalidDataException($"{name} 下载大小异常。");
                    await output.WriteAsync(buffer.AsMemory(0, count), token);
                    if (received >= next)
                    {
                        string size = total > 0 ? $"{received * 100 / total}%" : $"{received / 1048576.0:0.0} MiB";
                        progress?.Report($"正在下载{name} · {size}");
                        next = received + 524288;
                    }
                }
            }
            if (!await MatchesAsync(file, hash, token)) throw new InvalidDataException($"{name} 校验失败，未使用下载文件。");
            return file;
        }
        catch { File.Delete(file); throw; }
    }

    private static async Task<bool> MatchesAsync(string file, string hash, CancellationToken token)
    {
        await using var stream = File.OpenRead(file);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, token)).Equals(hash, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string> ExtractAsync(ZipArchive archive, string name, string cache, CancellationToken token)
    {
        var item = archive.GetEntry("ffmpeg-8.0.1-essentials_build/bin/" + name);
        if (item is null || item.Length is <= 0 or > 256 * 1024 * 1024) throw new InvalidDataException($"视频工具包内的 {name} 缺失或大小异常。");
        string destination = Path.Combine(cache, "ffmpeg-8.0.1", name);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        string temp = destination + $".{Guid.NewGuid():N}.part";
        try
        {
            await using (var input = item.Open())
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true))
                await input.CopyToAsync(output, token);
            token.ThrowIfCancellationRequested();
            File.Move(temp, destination, true);
            return destination;
        }
        finally { File.Delete(temp); }
    }
}
