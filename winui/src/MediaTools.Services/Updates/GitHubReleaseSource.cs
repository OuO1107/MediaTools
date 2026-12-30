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
    private readonly HttpClient _http;
    private readonly string _version;
    private readonly SemVersion _current;
    private readonly UpdateIoSourcePolicy _policy;

    public GitHubReleaseSource(string version, HttpClient? httpClient = null)
    {
        if (!SemVersion.TryParse(version, out var current))
        {
            UpdateIoVersionError error = UpdateIoNative.VersionError(nameof(version));
            throw new ArgumentException(error.Message, error.ParamName);
        }
        _current = current!;
        _version = version;
        _policy = UpdateIoNative.SourcePolicy();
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
        deadline.CancelAfter(TimeSpan.FromMilliseconds(_policy.DeadlineMs));
        CancellationToken token = deadline.Token;
        string atom = await GetTextAsync("atom", null, token).ConfigureAwait(false);
        Candidate[] candidates = BuildCandidates(UpdatesNative.AtomCandidates(atom, _current.Value));
        foreach (Candidate candidate in candidates)
        {
            string page = await GetTextAsync("page", candidate.Tag, token).ConfigureAwait(false);
            // 正式版只看主线非预发布 Release；尝鲜版接收支线 prerelease，也允许在更高正式版发布后跟进升级。
            if (!UpdatesNative.InspectPage(page, channel.ToString()).Eligible) continue;
            string assetsHtml = await GetTextAsync("assets", candidate.Tag, token).ConfigureAwait(false);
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
                throw new XmlException(UpdateIoNative.CandidateError(item.Version).Message);
            candidates[index] = new Candidate(item.Tag, version!, new DateTimeOffset(item.UpdatedAtTicks, TimeSpan.Zero), item.Notes);
        }
        return candidates;
    }

    private async Task<string> GetTextAsync(string kind, string? tag, CancellationToken token)
    {
        UpdateIoSourceRequestPlan plan = UpdateIoNative.SourceRequestPlan(kind, tag, _version, 0, null, false);
        using var response = await GetAsync(new Uri(plan.Url), plan, token, null).ConfigureAwait(false);
        using var memory = new MemoryStream();
        await CopyLimitedAsync(response, memory, plan.Limit, null, token).ConfigureAwait(false);
        return Encoding.UTF8.GetString(memory.GetBuffer(), 0, (int)memory.Length);
    }

    public async Task DownloadAssetAsync(ReleaseAsset asset, string destination, IProgress<DownloadProgress>? progress, CancellationToken cancellationToken)
    {
        UpdateIoSourceUriCheck assetCheck = UpdateIoNative.SourceUriCheck("asset",
            asset.DownloadUri.Scheme, asset.DownloadUri.Host, asset.DownloadUri.AbsolutePath);
        if (!assetCheck.Valid) throw new InvalidDataException(assetCheck.Message);
        UpdateIoDownloadLimits limits = UpdateIoNative.DownloadLimits(asset.Name, asset.Size);
        // 本轮传输断线可断点重试；取消或最终失败由状态机清除整轮缓存，绝不保留坏包待安装。
        using var file = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true);
        EntityTagHeaderValue? etag = null;
        for (int attempt = 0; ; attempt++)
        {
            long offset = file.Length;
            try
            {
                UpdateIoSourceRequestPlan plan = UpdateIoNative.SourceRequestPlan("asset", null, _version,
                    offset, etag?.ToString(), etag?.IsWeak ?? false);
                using var response = await GetAsync(asset.DownloadUri, plan, cancellationToken, etag).ConfigureAwait(false);
                if (offset > 0)
                {
                    UpdateIoDownloadResume resume = UpdateIoNative.DownloadResume(offset, (int)response.StatusCode,
                        response.Content.Headers.ContentRange?.From, response.Content.Headers.ContentRange?.Length, asset.Size);
                    if (!resume.Valid) throw new InvalidDataException(resume.Message);
                    if (resume.Reset) { file.SetLength(0); offset = 0; }
                }
                etag = response.Headers.ETag;
                UpdateIoDownloadTransfer transfer = UpdateIoNative.DownloadTransfer(offset,
                    response.Content.Headers.ContentRange?.Length, response.Content.Headers.ContentLength,
                    limits.Maximum, asset.Size);
                if (transfer.Invalid) throw new InvalidDataException(transfer.Message);
                await CopyLimitedAsync(response, file, limits.Maximum, progress, cancellationToken, offset, transfer.Total).ConfigureAwait(false);
                await file.FlushAsync(cancellationToken).ConfigureAwait(false);
                UpdateIoDownloadComplete complete = UpdateIoNative.DownloadComplete(file.Length, asset.Size, transfer.Expected);
                if (!complete.Ok) throw new IOException(complete.Message);
                return;
            }
            catch (Exception error)
            {
                string kind = error switch
                {
                    InvalidDataException => "invalidData",
                    IOException => "io",
                    HttpRequestException http when http.StatusCode is null => "httpNull",
                    HttpRequestException => "httpStatus",
                    OperationCanceledException => "cancelled",
                    _ => "other"
                };
                UpdateIoDownloadRetry retry = UpdateIoNative.DownloadRetry(attempt, cancellationToken.IsCancellationRequested, kind);
                if (!retry.Retry || retry.DelayMs is not long delay) throw;
                await Task.Delay(TimeSpan.FromMilliseconds(delay), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<HttpResponseMessage> GetAsync(Uri uri, UpdateIoSourceRequestPlan plan, CancellationToken token,
        EntityTagHeaderValue? etag)
    {
        for (int redirect = 0; ; redirect++)
        {
            UpdateIoSourceUriCheck check = UpdateIoNative.SourceUriCheck("request", uri.Scheme, uri.Host, uri.AbsolutePath);
            if (!check.Valid) throw new InvalidDataException(check.Message);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd(plan.UserAgent);
            request.Headers.Accept.ParseAdd(plan.Accept);
            if (plan.RangeFrom is long from)
            {
                request.Headers.Range = new RangeHeaderValue(from, null);
                if (plan.IfRange && etag is not null) request.Headers.IfRange = new RangeConditionHeaderValue(etag);
            }
            HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            UpdateIoSourceStatus status = UpdateIoNative.SourceStatus((int)response.StatusCode,
                response.Headers.Location is not null, redirect);
            if (status.Action == "redirect" && response.Headers.Location is Uri location)
            {
                uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
                response.Dispose();
                continue;
            }
            if (status.Action == "success") return response;
            HttpStatusCode code = response.StatusCode;
            response.Dispose();
            if (status.Action == "exhausted") throw new HttpRequestException(status.Message);
            throw new HttpRequestException(status.Message, null, code);
        }
    }

    private async Task CopyLimitedAsync(HttpResponseMessage response, Stream destination, long maximum,
        IProgress<DownloadProgress>? progress, CancellationToken token, long offset = 0, long total = 0)
    {
        if (response.Content.Headers.ContentLength is long announced)
        {
            UpdateIoDownloadAnnounced precheck = UpdateIoNative.DownloadAnnounced(announced, maximum, offset);
            if (precheck.Exceeded) throw new InvalidDataException(precheck.Message);
        }
        using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        byte[] buffer = new byte[131072];
        long count = offset;
        long resolvedTotal = total > 0 ? total : response.Content.Headers.ContentLength is long length ? length + offset : 0;
        var clock = Stopwatch.StartNew();
        int read;
        while ((read = await source.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) > 0)
        {
            count += read;
            if (count > maximum) throw new InvalidDataException(_policy.TooLargeMessage);
            await destination.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            progress?.Report(new(count, resolvedTotal, (count - offset) / Math.Max(clock.Elapsed.TotalSeconds, .001)));
        }
    }

    public void Dispose() => _http.Dispose();
}
