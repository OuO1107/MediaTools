#nullable enable
using System;

namespace MediaTools.Services.AssetParser;

/// <summary>从任意分享文本（抖音/小红书/B站/快手/视频号等）中提取 http/https 链接，忽略前后中文文案、口令与标点。</summary>
public static class ParserLinkExtractor
{
    public static string[] ExtractWebLinks(string? text)
        => string.IsNullOrWhiteSpace(text) ? Array.Empty<string>() : ParserNative.ExtractWebLinks(text);

    public static bool IsWebLink(string? value) => ParserNative.IsWebLink(value);
}
