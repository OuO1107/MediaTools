#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MediaTools.Services.Updates;

/// <summary>固定仓库、凭据仅发 GitHub API；资产重定向不携带 Authorization。</summary>
public sealed class GitHubReleaseSource : IReleaseSource, IDisposable
{
    public const string Repository = "Dylan-1107/MediaTools";
    public const string ReleasesPage = "https://github.com/" + Repository + "/releases";
    private readonly HttpClient _http;
    private readonly Func<string?> _readToken;
    private readonly string _version;
    public GitHubReleaseSource(string version, Func<string?> readToken, HttpClient? httpClient = null)
    {
        _version = version; _readToken = readToken;
        _http = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(15) };
    }
    public async Task<UpdateRelease?> GetLatestAsync(UpdateChannel channel, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var uri = new Uri("https://api.github.com/repos/" + Repository + "/releases" + (channel == UpdateChannel.Stable ? "/latest" : "?per_page=10"));
        using var response = await GetAsync(uri, false, deadline.Token).ConfigureAwait(false);
        using var memory = new MemoryStream();
        await CopyLimitedAsync(response, memory, 2 * 1024 * 1024, null, deadline.Token).ConfigureAwait(false);
        using var document = JsonDocument.Parse(memory.ToArray());
        JsonElement[] candidates = document.RootElement.ValueKind == JsonValueKind.Array ? document.RootElement.EnumerateArray().ToArray() : new[] { document.RootElement };
        foreach (var release in candidates.Where(r => !r.GetProperty("draft").GetBoolean())
            .OrderByDescending(r => r.GetProperty("published_at").GetDateTimeOffset()))
        {
            if (channel == UpdateChannel.Stable && release.GetProperty("prerelease").GetBoolean()) continue;
            if (!SemVersion.TryParse(release.GetProperty("tag_name").GetString(), out var version)) continue;
            var assets = release.GetProperty("assets").EnumerateArray().Select(a => new ReleaseAsset(
                a.GetProperty("name").GetString() ?? "", new Uri(a.GetProperty("url").GetString()!), a.GetProperty("size").GetInt64())).ToArray();
            string filename = "MediaTools-" + version!.Value + "-win-x64.zip";
            var package = assets.SingleOrDefault(a => a.Name.Equals(filename, StringComparison.OrdinalIgnoreCase));
            if (package is null) throw new InvalidDataException("此版本缺少完整的 win-x64 ZIP 更新包，请在发布页查看分发说明。");
            if (package.Size <= 0 || package.Size > 4L * 1024 * 1024 * 1024) throw new InvalidDataException("更新包大小超出支持范围。");
            var sums = assets.FirstOrDefault(a => a.Name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                ?? assets.FirstOrDefault(a => a.Name.Equals("VERSION.txt", StringComparison.OrdinalIgnoreCase));
            return new(version, release.GetProperty("published_at").GetDateTimeOffset(),
                release.TryGetProperty("body", out var body) ? (body.GetString() ?? "") : "", package, sums);
        }
        return null;
    }

    public async Task DownloadAssetAsync(ReleaseAsset asset, string destination, IProgress<DownloadProgress>? progress, CancellationToken cancellationToken)
    {
        ValidateApiAsset(asset.DownloadUri);
        long limit = asset.Name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) ? 1024 * 1024 : 4L * 1024 * 1024 * 1024;
        long maximum = Math.Min(limit, asset.Size > 0 ? asset.Size : limit);
        // 本轮传输断线可断点重试；取消或最终失败由状态机清除整轮缓存，绝不保留坏包待安装。
        using var file = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true);
        EntityTagHeaderValue? etag = null;
        for (int attempt = 0; ; attempt++)
        {
            long offset = file.Length;
            try
            {
                using var response = await GetAsync(asset.DownloadUri, true, cancellationToken, offset, etag).ConfigureAwait(false);
                if (offset > 0)
                {
                    if (response.StatusCode == HttpStatusCode.PartialContent)
                    {
                        if (response.Content.Headers.ContentRange?.From != offset
                            || response.Content.Headers.ContentRange?.Length is long total && asset.Size > 0 && total != asset.Size)
                            throw new InvalidDataException("断点下载范围与更新包不一致。");
                    }
                    else { file.SetLength(0); offset = 0; }
                }
                etag = response.Headers.ETag;
                await CopyLimitedAsync(response, file, maximum, progress, cancellationToken, offset, asset.Size).ConfigureAwait(false);
                await file.FlushAsync(cancellationToken).ConfigureAwait(false);
                if (asset.Size > 0 && file.Length != asset.Size) throw new IOException("更新包传输未完成。");
                return;
            }
            catch (Exception error) when (attempt < 2 && !cancellationToken.IsCancellationRequested
                && (error is IOException && error is not InvalidDataException
                    || error is HttpRequestException { StatusCode: null }))
            { await Task.Delay(500 * (attempt + 1), cancellationToken).ConfigureAwait(false); }
        }
    }

    private async Task<HttpResponseMessage> GetAsync(Uri uri, bool binary, CancellationToken token, long offset = 0, EntityTagHeaderValue? etag = null)
    {
        for (int redirect = 0; redirect < 6; redirect++)
        {
            if (uri.Scheme != "https" || !(uri.Host == "api.github.com" || uri.Host == "github.com"
                || uri.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("更新下载地址不属于 GitHub 安全分发域。");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("MediaTools/" + _version);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(binary ? "application/octet-stream" : "application/vnd.github+json"));
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            if (offset > 0)
            {
                request.Headers.Range = new RangeHeaderValue(offset, null);
                if (etag is not null && !etag.IsWeak) request.Headers.IfRange = new RangeConditionHeaderValue(etag);
            }
            if (uri.Host == "api.github.com")
            {
                if (!uri.AbsolutePath.StartsWith("/repos/" + Repository + "/releases", StringComparison.Ordinal)) throw new InvalidDataException("更新 API 地址越界。");
                string? secret;
                try { secret = _readToken(); } catch { throw new InvalidOperationException("无法解密私仓令牌，请在设置中重新配置。"); }
                if (!string.IsNullOrEmpty(secret)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            }
            HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is Uri location)
            {
                uri = location.IsAbsoluteUri ? location : new Uri(uri, location); response.Dispose(); continue;
            }
            if (response.IsSuccessStatusCode) return response;
            var code = response.StatusCode; response.Dispose();
            throw new HttpRequestException(code switch
            {
                HttpStatusCode.NotFound => "未找到 Release；私有仓库请配置有读取权限的令牌，也可能尚未发布版本。",
                HttpStatusCode.Unauthorized => "GitHub 令牌无效或已失效，请重新设置。",
                HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests => "GitHub 拒绝请求或已限流，请稍后重试并检查令牌权限。",
                _ => "GitHub 请求失败（HTTP " + (int)code + "），请稍后重试。"
            }, null, code);
        }
        throw new HttpRequestException("GitHub 下载重定向过多。");
    }
    private static void ValidateApiAsset(Uri uri)
    {
        if (uri.Scheme != "https" || uri.Host != "api.github.com"
            || !uri.AbsolutePath.StartsWith("/repos/" + Repository + "/releases/assets/", StringComparison.Ordinal))
            throw new InvalidDataException("Release 资产地址无效。");
    }
    private static async Task CopyLimitedAsync(HttpResponseMessage response, Stream destination, long maximum, IProgress<DownloadProgress>? progress, CancellationToken token, long offset = 0, long total = 0)
    {
        if (response.Content.Headers.ContentLength > maximum - offset) throw new InvalidDataException("下载内容超出大小限制。");
        using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        byte[] buffer = new byte[131072]; long count = offset; var clock = Stopwatch.StartNew();
        int read;
        while ((read = await source.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            count += read; if (count > maximum) throw new InvalidDataException("下载内容超出大小限制。");
            await destination.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            progress?.Report(new(count, total > 0 ? total : response.Content.Headers.ContentLength is long length ? length + offset : 0, (count - offset) / Math.Max(clock.Elapsed.TotalSeconds, .001)));
        }
    }
    public void Dispose() => _http.Dispose();
}
