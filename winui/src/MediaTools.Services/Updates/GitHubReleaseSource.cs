#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace MediaTools.Services.Updates;

/// <summary>
/// 通过 GitHub 公开发布页读取更新，避开需要配额和令牌的 api.github.com：
/// releases.atom 列出候选 SemVer tag，发布页判断 Pre-release，expanded_assets 取资产直链。
/// HttpClient 保持默认系统代理，匿名请求，不带任何令牌。
/// </summary>
public sealed class GitHubReleaseSource : IReleaseSource, IDisposable
{
    public const string Repository = "OuO1107/MediaTools";
    public const string ReleasesPage = "https://github.com/" + Repository + "/releases";
    public const string ReleasesAtom = ReleasesPage + ".atom";
    private const long MaxPageBytes = 4L * 1024 * 1024;
    private const long MaxAtomBytes = 2L * 1024 * 1024;
    private const long MaxAssetListBytes = 1024 * 1024;
    private const string HtmlAccept = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8";
    private const string AtomAccept = "application/atom+xml,application/xml;q=0.9,text/xml;q=0.8";
    private readonly HttpClient _http;
    private readonly string _version;
    private readonly SemVersion _current;

    public GitHubReleaseSource(string version, HttpClient? httpClient = null)
    {
        if (!SemVersion.TryParse(version, out var current)) throw new ArgumentException("当前程序集版本不是有效 SemVer。", nameof(version));
        _current = current!;
        _version = version;
        _http = httpClient ?? new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            UseProxy = true,
            Proxy = null
        }) { Timeout = TimeSpan.FromMinutes(15) };
    }

    private sealed record Candidate(string Tag, SemVersion Version, DateTimeOffset UpdatedAt, string Notes);

    public async Task<UpdateRelease?> GetLatestAsync(UpdateChannel channel, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        string atom = await GetTextAsync(new Uri(ReleasesAtom), AtomAccept, MaxAtomBytes, token).ConfigureAwait(false);
        Candidate[] candidates = BuildCandidates(UpdatesNative.AtomCandidates(atom, _current.Value));
        foreach (Candidate candidate in candidates)
        {
            string pageUrl = ReleasesPage + "/tag/" + Uri.EscapeDataString(candidate.Tag);
            string page = await GetTextAsync(new Uri(pageUrl), HtmlAccept, MaxPageBytes, token).ConfigureAwait(false);
            // 正式版只看主线非预发布 Release；尝鲜版接收支线 prerelease，也允许在更高正式版发布后跟进升级。
            if (!UpdatesNative.InspectPage(page, channel.ToString()).Eligible) continue;
            string assetsHtml = await LoadAssetsHtmlAsync(candidate, token).ConfigureAwait(false);
            AssetsSelectResult selected = UpdatesNative.SelectAssets(assetsHtml, candidate.Tag, candidate.Version.Value);
            var package = new ReleaseAsset(selected.Package.Name, new Uri(selected.Package.DownloadUri), 0);
            var sums = new ReleaseAsset(selected.Checksums.Name, new Uri(selected.Checksums.DownloadUri), 0);
            return new UpdateRelease(candidate.Version, candidate.UpdatedAt, candidate.Notes, package, sums);
        }
        return null;
    }

    private static Candidate[] BuildCandidates(AtomCandidateResult[] parsed)
    {
        var candidates = new Candidate[parsed.Length];
        for (int index = 0; index < parsed.Length; index++)
        {
            AtomCandidateResult item = parsed[index];
            if (!SemVersion.TryParse(item.Version, out SemVersion? version))
                throw new XmlException("Atom 候选版本无效：" + item.Version);
            candidates[index] = new Candidate(item.Tag, version!, new DateTimeOffset(item.UpdatedAtTicks, TimeSpan.Zero), item.Notes);
        }
        return candidates;
    }

    private async Task<string> LoadAssetsHtmlAsync(Candidate candidate, CancellationToken token)
    {
        string url = ReleasesPage + "/expanded_assets/" + Uri.EscapeDataString(candidate.Tag);
        return await GetTextAsync(new Uri(url), HtmlAccept, MaxAssetListBytes, token).ConfigureAwait(false);
    }

    private async Task<string> GetTextAsync(Uri uri, string accept, long limit, CancellationToken token)
    {
        using var response = await GetAsync(uri, accept, token).ConfigureAwait(false);
        using var memory = new MemoryStream();
        await CopyLimitedAsync(response, memory, limit, null, token).ConfigureAwait(false);
        return Encoding.UTF8.GetString(memory.GetBuffer(), 0, (int)memory.Length);
    }

    public async Task DownloadAssetAsync(ReleaseAsset asset, string destination, IProgress<DownloadProgress>? progress, CancellationToken cancellationToken)
    {
        ValidateAssetUri(asset.DownloadUri);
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
                using var response = await GetAsync(asset.DownloadUri, "application/octet-stream", cancellationToken, offset, etag).ConfigureAwait(false);
                if (offset > 0)
                {
                    if (response.StatusCode == HttpStatusCode.PartialContent)
                    {
                        if (response.Content.Headers.ContentRange?.From != offset
                            || response.Content.Headers.ContentRange?.Length is long rangeTotal && asset.Size > 0 && rangeTotal != asset.Size)
                            throw new InvalidDataException("断点下载范围与更新包不一致。");
                    }
                    else { file.SetLength(0); offset = 0; }
                }
                etag = response.Headers.ETag;
                long? expected = response.Content.Headers.ContentRange?.Length
                    ?? (response.Content.Headers.ContentLength is long length ? length + offset : null);
                if (expected is long size && (size <= 0 || size > maximum)) throw new InvalidDataException("更新包大小超出支持范围。");
                await CopyLimitedAsync(response, file, maximum, progress, cancellationToken, offset, expected ?? asset.Size).ConfigureAwait(false);
                await file.FlushAsync(cancellationToken).ConfigureAwait(false);
                if (asset.Size > 0 && file.Length != asset.Size) throw new IOException("更新包传输未完成。");
                if (expected is long expectedLength && file.Length != expectedLength) throw new IOException("更新包传输未完成。");
                return;
            }
            catch (Exception error) when (attempt < 2 && !cancellationToken.IsCancellationRequested
                && (error is IOException && error is not InvalidDataException
                    || error is HttpRequestException { StatusCode: null }))
            { await Task.Delay(500 * (attempt + 1), cancellationToken).ConfigureAwait(false); }
        }
    }

    private async Task<HttpResponseMessage> GetAsync(Uri uri, string accept, CancellationToken token,
        long offset = 0, EntityTagHeaderValue? etag = null)
    {
        for (int redirect = 0; redirect < 8; redirect++)
        {
            ValidateUri(uri);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("MediaTools/" + _version);
            request.Headers.Accept.ParseAdd(accept);
            if (offset > 0)
            {
                request.Headers.Range = new RangeHeaderValue(offset, null);
                if (etag is not null && !etag.IsWeak) request.Headers.IfRange = new RangeConditionHeaderValue(etag);
            }
            HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is Uri location)
            {
                uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
                response.Dispose();
                continue;
            }
            if (response.IsSuccessStatusCode) return response;
            HttpStatusCode code = response.StatusCode;
            response.Dispose();
            throw new HttpRequestException(DescribeHttpError(code), null, code);
        }
        throw new HttpRequestException("GitHub 发布页重定向次数过多，请稍后重试。");
    }

    private static void ValidateUri(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps) throw new InvalidDataException("更新地址必须使用 HTTPS。");
        if (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            if (!uri.AbsolutePath.StartsWith("/" + Repository + "/", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("更新地址不属于 MediaTools 公开仓库。");
            return;
        }
        if (uri.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase)
            && uri.Host.Length > ".githubusercontent.com".Length)
            return;
        throw new InvalidDataException("更新下载地址不属于 GitHub 安全分发域。");
    }

    private static void ValidateAssetUri(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            || !uri.AbsolutePath.StartsWith("/" + Repository + "/releases/download/", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("更新资产地址无效。");
    }

    private static string DescribeHttpError(HttpStatusCode code) => code switch
    {
        HttpStatusCode.NotFound => "未找到 GitHub 发布页或发布版本（HTTP 404），请确认仓库已公开且已发布版本。",
        HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests => "GitHub 发布页请求被拒绝或限流（HTTP " + (int)code + "），请稍后重试。",
        _ => "GitHub 发布页请求失败（HTTP " + (int)code + "），请稍后重试。"
    };

    private static async Task CopyLimitedAsync(HttpResponseMessage response, Stream destination, long maximum,
        IProgress<DownloadProgress>? progress, CancellationToken token, long offset = 0, long total = 0)
    {
        if (response.Content.Headers.ContentLength is long announced && announced > maximum - offset)
            throw new InvalidDataException("下载内容超出大小限制。");
        using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        byte[] buffer = new byte[131072];
        long count = offset;
        long resolvedTotal = total > 0 ? total : response.Content.Headers.ContentLength is long length ? length + offset : 0;
        var clock = Stopwatch.StartNew();
        int read;
        while ((read = await source.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) > 0)
        {
            count += read;
            if (count > maximum) throw new InvalidDataException("下载内容超出大小限制。");
            await destination.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            progress?.Report(new(count, resolvedTotal, (count - offset) / Math.Max(clock.Elapsed.TotalSeconds, .001)));
        }
    }

    public void Dispose() => _http.Dispose();
}
