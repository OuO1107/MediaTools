#nullable enable
using System;

namespace MediaTools.Services.AssetParser;

/// <summary>媒体解析源标识与平台规则。选哪个用哪个，不做跨源自动切换。</summary>
public static class ParserSource
{
    public const string ParseVideo = "parse-video";
    public const string Flyparse = "flyparse";

    public const string Default = ParseVideo;

    public const string WeChatUnsupportedMessage = "parse-video 不支持微信视频号，请将解析源切换为 flyparse 后重试。";

    public static string Normalize(string? raw)
        => string.Equals(raw?.Trim(), Flyparse, StringComparison.OrdinalIgnoreCase)
            ? Flyparse
            : ParseVideo;

    public static string GetDisplayName(string? source)
        => Normalize(source);

    /// <summary>判断链接是否属于微信视频号或微信生态视频链接（parse-video 明确不支持）。</summary>
    public static bool IsWeChatChannelsUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri)) return false;
        string host = uri.Host.ToLowerInvariant();
        return host == "channels.weixin.qq.com"
            || host.EndsWith(".channels.weixin.qq.com", StringComparison.Ordinal)
            || host == "finder.video.qq.com"
            || host.EndsWith(".finder.video.qq.com", StringComparison.Ordinal)
            || host == "weixin.qq.com"
            || host.EndsWith(".weixin.qq.com", StringComparison.Ordinal)
            || host == "wechat.com"
            || host.EndsWith(".wechat.com", StringComparison.Ordinal);
    }
}
