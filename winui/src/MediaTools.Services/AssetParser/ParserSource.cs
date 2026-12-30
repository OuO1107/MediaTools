#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using MediaTools.Services.Native;

namespace MediaTools.Services.AssetParser;

/// <summary>媒体解析源标识与平台规则。选哪个用哪个，不做跨源自动切换。</summary>
public static class ParserSource
{
    public const string ParseVideo = "parse-video";
    public const string Flyparse = "flyparse";
    public const string Default = ParseVideo;
    public const string WeChatUnsupportedMessage = "parse-video 不支持微信视频号，请将解析源切换为 flyparse 后重试。";

    public static string Normalize(string? raw) => ParserNative.SourceNormalize(raw);

    public static string GetDisplayName(string? source) => Normalize(source);

    /// <summary>判断链接是否属于微信视频号或微信生态视频链接（parse-video 明确不支持）。</summary>
    public static bool IsWeChatChannelsUrl(string? url) => ParserNative.IsWeChatChannelsUrl(url);
}

internal sealed class NativeValue { public string? Value { get; set; } }
internal sealed class NativeLinks { public string[]? Links { get; set; } }
internal sealed class NativeFallback { public Dictionary<string, string>? Map { get; set; } }
internal sealed class NativeBool { public bool Value { get; set; } }
internal sealed class NativeInt64 { public long Value { get; set; } }
internal sealed class NativeStringValue { public string? Value { get; set; } }
internal sealed class NativeCacheKey { public string? Hash { get; set; } public string? Extension { get; set; } }
internal sealed class NativeInspect { public bool Valid { get; set; } public int Width { get; set; } public int Height { get; set; } public string? Extension { get; set; } }
internal sealed class NativeVideoWrap { public bool Ok { get; set; } public string? ErrorKind { get; set; } public string? ErrorMessage { get; set; } public NativeParseResult? Result { get; set; } }
internal sealed class NativeParseResult
{
    public string? Title { get; set; }
    public string? Text { get; set; }
    public string? AdditionalInfo { get; set; }
    public NativeMediaItem[]? MediaItems { get; set; }
    public string? Summary { get; set; }
}
internal sealed class NativeMediaItem
{
    public string? GroupKey { get; set; }
    public string? CoverGroupId { get; set; }
    public string? CoverGroupScope { get; set; }
    public string? Name { get; set; }
    public string? Url { get; set; }
    public string? ThumbnailUrl { get; set; }
    public string? Type { get; set; }
    public string? Quality { get; set; }
    public string? Bitrate { get; set; }
    public string? Format { get; set; }
    public string? Size { get; set; }
}

internal static class ParserNative
{
    private static T Exec<T>(string operation, object payload, byte[]? binary = null) where T : class
    {
        NativeResponse<T> response = NativeBackendHost.Execute<object, T>(operation, payload, binary);
        if (!response.Success || response.Payload is null)
            throw new InvalidOperationException(response.Error ?? "素材解析原生后端返回空响应。");
        return response.Payload;
    }

    public static string[] ExtractWebLinks(string? text)
        => Exec<NativeLinks>("parser.links.extract", new { text = text ?? string.Empty }).Links ?? Array.Empty<string>();
    public static bool IsWebLink(string? value) => !string.IsNullOrWhiteSpace(value) && Exec<NativeBool>("parser.links.isweb", new { text = value }).Value;
    public static string SourceNormalize(string? raw) => Exec<NativeStringValue>("parser.source.normalize", new { source = raw ?? string.Empty }).Value ?? ParserSource.ParseVideo;
    public static bool IsWeChatChannelsUrl(string? url) => !string.IsNullOrWhiteSpace(url) && Exec<NativeBool>("parser.source.iswechaturl", new { url }).Value;

    public static ParserParseResult ParseResponse(string json)
    {
        NativeParseResult r = Exec<NativeParseResult>("parser.response.parse", new { json });
        return ToResult(r);
    }
    public static ParserParseResult ParseVideoJson(string json)
    {
        NativeVideoWrap wrap = Exec<NativeVideoWrap>("parser.videojson.parse", new { json });
        if (!wrap.Ok) throw new ParserApiException(wrap.ErrorMessage ?? "parse-video 解析失败。");
        return ToResult(wrap.Result ?? new NativeParseResult());
    }
    private static ParserParseResult ToResult(NativeParseResult r)
    {
        var items = new List<ParserMediaItem>();
        foreach (NativeMediaItem item in r.MediaItems ?? Array.Empty<NativeMediaItem>())
        {
            items.Add(new ParserMediaItem
            {
                GroupKey = item.GroupKey ?? string.Empty,
                CoverGroupId = item.CoverGroupId,
                CoverGroupScope = item.CoverGroupScope,
                Name = item.Name ?? string.Empty,
                Url = item.Url ?? string.Empty,
                ThumbnailUrl = item.ThumbnailUrl ?? string.Empty,
                Type = item.Type ?? "其他",
                Quality = item.Quality ?? string.Empty,
                Bitrate = item.Bitrate ?? string.Empty,
                Format = item.Format ?? string.Empty,
                Size = item.Size ?? string.Empty
            });
        }
        return new ParserParseResult
        {
            Title = r.Title ?? string.Empty,
            Text = r.Text ?? string.Empty,
            AdditionalInfo = r.AdditionalInfo ?? string.Empty,
            Summary = r.Summary ?? string.Empty,
            MediaItems = items
        };
    }
    public static Dictionary<string, string> FallbackMap(IReadOnlyList<ParserMediaItem> items, bool allowIsolatedLocalFile)
    {
        var payloadItems = new List<object>(items.Count);
        foreach (ParserMediaItem item in items)
        {
            payloadItems.Add(new
            {
                groupKey = item.GroupKey, coverGroupId = item.CoverGroupId, coverGroupScope = item.CoverGroupScope,
                name = item.Name, url = item.Url, thumbnailUrl = item.ThumbnailUrl, type = item.Type,
                quality = item.Quality, bitrate = item.Bitrate, format = item.Format, size = item.Size
            });
        }
        return Exec<NativeFallback>("parser.response.fallbackmap", new { items = payloadItems, allowIsolatedLocalFile }).Map
            ?? new Dictionary<string, string>(StringComparer.Ordinal);
    }
    public static (bool Valid, int Width, int Height, string Extension) InspectImage(byte[] data)
    {
        NativeInspect r = Exec<NativeInspect>("parser.thumb.inspect", new { }, data);
        return (r.Valid, r.Width, r.Height, r.Extension ?? string.Empty);
    }
    public static string FormatBytes(long bytes) => Exec<NativeStringValue>("parser.thumb.formatbytes", new { bytes }).Value ?? "0 B";
    public static string? PrimaryCover(string? thumbnailUrl, IReadOnlyList<ParserMediaItem> items, bool allowIsolatedLocalFile)
    {
        var payloadItems = new List<object>(items.Count);
        foreach (ParserMediaItem item in items)
            payloadItems.Add(new { groupKey = item.GroupKey, coverGroupId = item.CoverGroupId, coverGroupScope = item.CoverGroupScope,
                name = item.Name, url = item.Url, thumbnailUrl = item.ThumbnailUrl, type = item.Type, quality = item.Quality,
                bitrate = item.Bitrate, format = item.Format, size = item.Size });
        return Exec<NativeStringValue>("parser.thumb.primarycover", new { thumbnailUrl, items = payloadItems, allowIsolatedLocalFile }).Value;
    }
    public static (string Hash, string Extension) CacheKey(string url, string? contentType)
    {
        NativeCacheKey r = Exec<NativeCacheKey>("parser.thumb.cachekey", new { url, contentType });
        return (r.Hash ?? string.Empty, r.Extension ?? string.Empty);
    }
    public static bool IsValidCoverUrl(string? candidate, ISet<string> excluded, bool allowIsolatedLocalFile)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        return Exec<NativeBool>("parser.response.isvalidcover", new { candidate, excluded = excluded.ToArray(), allowIsolatedLocalFile }).Value;
    }
    public static string[] CollectVideoUrls(IEnumerable<object> items)
        => Exec<NativeValues>("parser.response.collectvideourls", new { items, allowIsolatedLocalFile = false }).Values ?? Array.Empty<string>();
    public static string ExtractCliJson(string stdout)
        => Exec<NativeStringValue>("parser.cli.extractjson", new { stdout }).Value ?? string.Empty;
    public static string FormatCliError(string stderr, string stdout, int exitCode)
        => Exec<NativeStringValue>("parser.cli.formaterror", new { stderr, stdout, exitCode }).Value ?? string.Empty;

    public static string? ResolveReferer(string url, string? originalLink)
        => Exec<NativeStringValue>("parser.download.referer", new { url, originalLink }).Value;
    public static string BuildProxyUri(string url, string? originalLink, string title, string itemName, string itemType)
        => Exec<NativeStringValue>("parser.download.proxyuri", new { url, originalLink, title, itemName, itemType }).Value ?? string.Empty;
    public static string FinalExtension(string format, string url, string dispositionName, string contentType)
        => Exec<NativeStringValue>("parser.download.finalextension", new { format, url, dispositionName, contentType }).Value ?? ".download";
    public static string SanitizeFileName(string? value)
        => Exec<NativeStringValue>("parser.download.sanitizefilename", new { value = value ?? string.Empty }).Value ?? string.Empty;
    public static string SafeKey(string? value, string fallback)
        => Exec<NativeStringValue>("parser.download.safekey", new { value = value ?? string.Empty, fallback }).Value ?? fallback;
    public static string BaseName(string? title, string? itemName)
        => Exec<NativeStringValue>("parser.download.basename", new { title = title ?? string.Empty, itemName = itemName ?? string.Empty }).Value ?? "素材";
    public static string FormatDownloadError(string kind, int status, bool allowProxy, string fallback)
        => Exec<NativeStringValue>("parser.download.formaterror", new { kind, status, allowProxy, fallback }).Value ?? fallback;
    public static string SafeHost(string? url)
        => Exec<NativeStringValue>("parser.download.safehost", new { url = url ?? string.Empty }).Value ?? "无效地址";

    public static NativeEnvelope ReadEnvelope(int status, bool httpSuccess, string body)
        => Exec<NativeEnvelope>("parser.api.envelope", new { status, httpSuccess, body });
    public static bool IsTransientEnvelope(int status, string? message)
        => Exec<NativeBool>("parser.api.transientenvelope", new { status, message = message ?? string.Empty }).Value;
    public static string FormatApiError(string? raw, int status)
        => Exec<NativeStringValue>("parser.api.formaterror", new { raw = raw ?? string.Empty, status }).Value ?? string.Empty;

    public static string AutoTargetsSummary(bool audio, bool video, bool image, bool text)
        => Exec<NativeStringValue>("parser.models.targetssummary", new { audio, video, image, text }).Value ?? "未勾选";
    public static NativeLayout ComputeLayout(int width, int height, bool hasThumbnail)
        => Exec<NativeLayout>("parser.models.layout", new { width, height, hasThumbnail });
    public static NativeHistoryDisplay HistoryDisplay(string created, string compactTime, string source, string status, string summary, string downloadStatus, string text, int video, int image, int audio, int other)
        => Exec<NativeHistoryDisplay>("parser.models.historydisplay", new { created, compactTime, source, status, summary, downloadStatus, text, video, image, audio, other });
    public static NativeMediaDisplay MediaDisplay(ParserDownloadStatus status, double progress, string quality, string bitrate, string format, string size)
        => Exec<NativeMediaDisplay>("parser.models.mediadisplay", new { status = (int)status, progress, quality, bitrate, format, size });
    public static string[] OrderPaths(string? active, IEnumerable<string> candidates)
        => Exec<NativePaths>("parser.models.orderpaths", new { active = active ?? string.Empty, candidates = candidates.ToArray() }).Paths ?? Array.Empty<string>();
    public static string? AuthSaveError(string email, string password, string sessionId)
        => Exec<NativeError>("parser.models.authsaveerror", new { email, password, sessionId }).Error;
    public static string? CredentialsError(string email, string password)
        => Exec<NativeError>("parser.models.credentialserror", new { email, password }).Error;
    public static string? FallbackNotice(string prefix, string target, string kind, bool fellBack, bool hadFailure)
        => Exec<NativeStringValue>("parser.models.fallbacknotice", new { prefix, target, kind, fellBack, hadFailure }).Value;

}
internal sealed class NativeValues { public string[]? Values { get; set; } }
internal sealed class NativeEnvelope { public bool Success { get; set; } public bool InvalidSession { get; set; } public string? Message { get; set; } public string? DataJson { get; set; } }
internal sealed class NativeLayout { public string? Orientation { get; set; } public string? Label { get; set; } public double CardWidth { get; set; } public double ThumbWidth { get; set; } public double ThumbHeight { get; set; } public int TitleLines { get; set; } public bool DrawerTop { get; set; } public double DrawerWidth { get; set; } public double DrawerHeight { get; set; } }
internal sealed class NativeHistoryDisplay { public string? MediaCount { get; set; } public string? Summary { get; set; } public string? Status { get; set; } public string? DownloadSummary { get; set; } public string? CompactMeta { get; set; } public string? PrimaryGlyph { get; set; } }
internal sealed class NativeMediaDisplay { public string? StatusDisplay { get; set; } public string? Metadata { get; set; } public string? QualityOption { get; set; } public string? ActionLabel { get; set; } }
internal sealed class NativePaths { public string[]? Paths { get; set; } }
internal sealed class NativeError { public string? Error { get; set; } }
