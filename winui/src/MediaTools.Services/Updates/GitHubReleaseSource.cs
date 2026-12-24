#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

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
    private const string GithubOrigin = "https://github.com";
    private const long MaxPageBytes = 4L * 1024 * 1024;
    private const long MaxAtomBytes = 2L * 1024 * 1024;
    private const long MaxAssetListBytes = 1024 * 1024;
    private const string HtmlAccept = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8";
    private const string AtomAccept = "application/atom+xml,application/xml;q=0.9,text/xml;q=0.8";
    private static readonly Regex TagLinkPattern = new(@"/releases/tag/([^/?#]+)", RegexOptions.CultureInvariant);
    private static readonly Regex PrereleaseLabelPattern = new(@">\s*Pre-release\s*</span>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AssetHrefPattern = new(@"href=""([^""]+)""", RegexOptions.CultureInvariant);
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
        Candidate[] candidates = ParseAtom(atom)
            .Where(candidate => candidate.Version.CompareTo(_current) > 0)
            .OrderByDescending(candidate => candidate.Version)
            .ThenByDescending(candidate => candidate.UpdatedAt)
            .ToArray();
        foreach (Candidate candidate in candidates)
        {
            string pageUrl = ReleasesPage + "/tag/" + Uri.EscapeDataString(candidate.Tag);
            string page = await GetTextAsync(new Uri(pageUrl), HtmlAccept, MaxPageBytes, token).ConfigureAwait(false);
            bool prerelease = IsPrereleasePage(page);
            // 正式版只看主线非预发布 Release；尝鲜版接收支线 prerelease，也允许在更高正式版发布后跟进升级。
            if (channel == UpdateChannel.Stable && prerelease) continue;
            IReadOnlyList<ReleaseAsset> assets = await LoadAssetsAsync(candidate, token).ConfigureAwait(false);
            string packageName = "MediaTools-" + candidate.Version.Value + "-win-x64.zip";
            ReleaseAsset? package = assets.FirstOrDefault(asset => asset.Name.Equals(packageName, StringComparison.OrdinalIgnoreCase));
            if (package is null)
                throw new InvalidDataException($"版本 v{candidate.Version} 缺少 {packageName}，无法应用内更新，请前往发布页手动下载。");
            ReleaseAsset? sums = assets.FirstOrDefault(asset => asset.Name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase));
            if (sums is null)
                throw new InvalidDataException($"版本 v{candidate.Version} 缺少 SHA256SUMS.txt，已拒绝下载和安装。");
            return new UpdateRelease(candidate.Version, candidate.UpdatedAt, candidate.Notes, package, sums);
        }
        return null;
    }

    private async Task<IReadOnlyList<ReleaseAsset>> LoadAssetsAsync(Candidate candidate, CancellationToken token)
    {
        string url = ReleasesPage + "/expanded_assets/" + Uri.EscapeDataString(candidate.Tag);
        string html = await GetTextAsync(new Uri(url), HtmlAccept, MaxAssetListBytes, token).ConfigureAwait(false);
        string prefix = "/" + Repository + "/releases/download/";
        string expectedPrefix = prefix + candidate.Tag + "/";
        var assets = new List<ReleaseAsset>();
        foreach (Match match in AssetHrefPattern.Matches(html))
        {
            string href = WebUtility.HtmlDecode(match.Groups[1].Value);
            if (!href.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            Uri download = new(GithubOrigin + href);
            string path = Uri.UnescapeDataString(download.AbsolutePath);
            if (!path.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            string name = Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]);
            if (name.Length == 0 || assets.Any(existing => existing.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) continue;
            assets.Add(new ReleaseAsset(name, download, 0));
        }
        return assets;
    }

    private static IReadOnlyList<Candidate> ParseAtom(string xml)
    {
        xml = SanitizeXmlCharacters(xml);
        XDocument document;
        using (var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxAtomBytes
        }))
            document = XDocument.Load(reader);
        XNamespace ns = "http://www.w3.org/2005/Atom";
        var candidates = new List<Candidate>();
        foreach (XElement entry in document.Root?.Elements(ns + "entry") ?? Enumerable.Empty<XElement>())
        {
            string? href = entry.Elements(ns + "link")
                .FirstOrDefault(link => string.Equals((string?)link.Attribute("rel"), "alternate", StringComparison.OrdinalIgnoreCase))
                ?.Attribute("href")?.Value;
            Match tagMatch = TagLinkPattern.Match(href ?? string.Empty);
            if (!tagMatch.Success) continue;
            string tag = Uri.UnescapeDataString(tagMatch.Groups[1].Value);
            if (!tag.StartsWith("v", StringComparison.Ordinal) || !SemVersion.TryParse(tag, out var version)) continue;
            DateTimeOffset updated = DateTimeOffset.TryParse(entry.Element(ns + "updated")?.Value, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed) ? parsed : DateTimeOffset.MinValue;
            string notes = HtmlToText(entry.Element(ns + "content")?.Value ?? string.Empty);
            candidates.Add(new Candidate(tag, version!, updated, notes));
        }
        return candidates;
    }

    private static bool IsPrereleasePage(string html) => PrereleaseLabelPattern.IsMatch(html);

    private static string HtmlToText(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;
        string text = Regex.Replace(html, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        text = Regex.Replace(text, @"</(p|div|li|h[1-6]|ul|ol)>", "\n", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        text = Regex.Replace(text, @"<li[^>]*>", "• ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        text = Regex.Replace(text, @"<[^>]+>", string.Empty, RegexOptions.CultureInvariant);
        text = StripInvalidXmlCharacters(WebUtility.HtmlDecode(text)).Replace("\r\n", "\n").Replace('\r', '\n');
        return string.Join("\n", text.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0));
    }

    private static string SanitizeXmlCharacters(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        string cleaned = StripInvalidXmlCharacters(text);
        // GitHub 说明偶尔带 &#1; 等 XML 1.0 非法字符引用；单条坏字符不能让整次更新检查失败。
        return Regex.Replace(cleaned, @"&#(?:[xX][0-9a-fA-F]+|[0-9]+);", match =>
        {
            string value = match.Value[2..^1];
            bool hex = value.StartsWith('x') || value.StartsWith('X');
            if (!int.TryParse(hex ? value[1..] : value, hex ? NumberStyles.HexNumber : NumberStyles.Integer,
                CultureInfo.InvariantCulture, out int codePoint)) return match.Value;
            return IsValidXmlCodePoint(codePoint) ? match.Value : string.Empty;
        });
    }

    private static string StripInvalidXmlCharacters(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var builder = new StringBuilder(text.Length);
        for (int index = 0; index < text.Length; index++)
        {
            char current = text[index];
            if (char.IsHighSurrogate(current) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]))
            {
                builder.Append(current).Append(text[++index]);
                continue;
            }
            if (!char.IsSurrogate(current) && IsValidXmlCodePoint(current)) builder.Append(current);
        }
        return builder.ToString();
    }

    private static bool IsValidXmlCodePoint(int value)
    {
        if (value is 0x9 or 0xA or 0xD) return true;
        if (value is < 0x20 or >= 0x7F and <= 0x9F) return false;
        return value is >= 0x20 and <= 0xD7FF or >= 0xE000 and <= 0xFFFD or >= 0x10000 and <= 0x10FFFF;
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
