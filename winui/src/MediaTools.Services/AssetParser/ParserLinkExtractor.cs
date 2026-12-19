#nullable enable
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace MediaTools.Services.AssetParser;

/// <summary>从任意分享文本（抖音/小红书/B站/快手/视频号等）中提取 http/https 链接，忽略前后中文文案、口令与标点。</summary>
public static class ParserLinkExtractor
{
    private static readonly Regex WebUrlRegex = new(
        @"https?://[A-Za-z0-9\-._~:/?#\[\]@!$&'()*+,;=%]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string[] ExtractWebLinks(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Array.Empty<string>();
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in WebUrlRegex.Matches(text))
        {
            string candidate = TrimTrailingPunctuation(match.Value);
            if (!IsWebLink(candidate)) continue;
            if (seen.Add(candidate)) results.Add(candidate);
        }
        return results.ToArray();
    }

    public static bool IsWebLink(string? value)
        => !string.IsNullOrWhiteSpace(value)
            && Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static string TrimTrailingPunctuation(string url)
    {
        int end = url.Length;
        while (end > 0)
        {
            char ch = url[end - 1];
            if (ch is '.' or ',' or ';' or ':' or '!' or '?' or '"' or '\'' or '>' or '<')
            {
                end--;
                continue;
            }
            if (ch == ')' && CountUnmatchedClosing(url, end, '(', ')') > 0)
            {
                end--;
                continue;
            }
            if (ch == ']' && CountUnmatchedClosing(url, end, '[', ']') > 0)
            {
                end--;
                continue;
            }
            break;
        }
        return url[..end];
    }

    private static int CountUnmatchedClosing(string text, int length, char open, char close)
    {
        int balance = 0;
        for (int index = 0; index < length; index++)
        {
            if (text[index] == open) balance++;
            else if (text[index] == close) balance--;
        }
        return balance < 0 ? -balance : 0;
    }
}
