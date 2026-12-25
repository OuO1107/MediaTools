#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace MediaTools.Services.AssetParser;

/// <summary>将 wujunwei928/parse-video CLI 的 JSON 输出转换为 MediaTools 统一的 ParserParseResult。</summary>
public static class ParseVideoJsonAdapter
{
    public static ParserParseResult Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new ParserApiException("parse-video 未返回有效解析结果。");

        JsonDocument document;
        try { document = JsonDocument.Parse(json); }
        catch (JsonException ex)
        {
            throw new ParserApiException("parse-video 返回的 JSON 格式无效。", ex);
        }

        using (document)
        {
            return Parse(document.RootElement);
        }
    }

    public static ParserParseResult Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new ParserApiException("parse-video 返回结果不是有效的对象结构。");

        string title = (ParserResponseAdapter.ReadString(root, "title") ?? string.Empty).Trim();
        string authorName = string.Empty;
        string authorUid = string.Empty;
        if (ParserResponseAdapter.TryGetProperty(root, "author", out JsonElement author) && author.ValueKind == JsonValueKind.Object)
        {
            authorName = (ParserResponseAdapter.ReadString(author, "name") ?? string.Empty).Trim();
            authorUid = (ParserResponseAdapter.ReadString(author, "uid") ?? string.Empty).Trim();
        }

        string videoUrl = (ParserResponseAdapter.ReadString(root, "video_url") ?? string.Empty).Trim();
        string musicUrl = (ParserResponseAdapter.ReadString(root, "music_url") ?? string.Empty).Trim();
        string rawCoverUrl = (ParserResponseAdapter.ReadString(root, "cover_url") ?? string.Empty).Trim();
        string coverUrl = ParserResponseAdapter.IsValidCoverUrl(rawCoverUrl) ? rawCoverUrl : string.Empty;

        var items = new List<ParserMediaItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (IsWebUrl(videoUrl) && seen.Add(videoUrl))
        {
            string format = InferExtension(videoUrl, "mp4");
            items.Add(new ParserMediaItem
            {
                GroupKey = "videos:0",
                CoverGroupScope = ParserResponseAdapter.CoverScopeRoot,
                Name = string.IsNullOrWhiteSpace(title) ? "视频" : title,
                Url = videoUrl,
                ThumbnailUrl = coverUrl,
                Type = "视频",
                Quality = "无水印",
                Format = format
            });
        }

        if (ParserResponseAdapter.TryGetProperty(root, "images", out JsonElement images) && images.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (JsonElement element in images.EnumerateArray())
            {
                string imgUrl = string.Empty;
                string livePhotoUrl = string.Empty;
                if (element.ValueKind == JsonValueKind.String)
                {
                    imgUrl = (element.GetString() ?? string.Empty).Trim();
                }
                else if (element.ValueKind == JsonValueKind.Object)
                {
                    imgUrl = (ParserResponseAdapter.ReadString(element, "url") ?? string.Empty).Trim();
                    livePhotoUrl = (ParserResponseAdapter.ReadString(element, "live_photo_url") ?? string.Empty).Trim();
                }

                if (IsWebUrl(imgUrl) && seen.Add(imgUrl))
                {
                    items.Add(new ParserMediaItem
                    {
                        GroupKey = "images:" + index.ToString(CultureInfo.InvariantCulture),
                        CoverGroupScope = ParserResponseAdapter.CoverScopeRoot,
                        Name = $"图片 {index + 1}",
                        Url = imgUrl,
                        ThumbnailUrl = imgUrl,
                        Type = "图片",
                        Quality = "原图",
                        Format = InferExtension(imgUrl, "jpg")
                    });
                }

                if (IsWebUrl(livePhotoUrl) && seen.Add(livePhotoUrl))
                {
                    items.Add(new ParserMediaItem
                    {
                        GroupKey = "livephoto:" + index.ToString(CultureInfo.InvariantCulture),
                        CoverGroupScope = ParserResponseAdapter.CoverScopeNonRoot,
                        Name = $"实况视频 {index + 1}",
                        Url = livePhotoUrl,
                        ThumbnailUrl = ParserResponseAdapter.IsValidCoverUrl(imgUrl) ? imgUrl : coverUrl,
                        Type = "视频",
                        Quality = "LivePhoto",
                        Format = InferExtension(livePhotoUrl, "mp4")
                    });
                }

                index++;
            }
        }

        if (IsWebUrl(musicUrl) && seen.Add(musicUrl))
        {
            items.Add(new ParserMediaItem
            {
                GroupKey = "audios:0",
                CoverGroupScope = ParserResponseAdapter.CoverScopeNonRoot,
                Name = "背景音乐",
                Url = musicUrl,
                ThumbnailUrl = coverUrl,
                Type = "音频",
                Quality = "音频",
                Format = InferExtension(musicUrl, "mp3")
            });
        }

        ParserResponseAdapter.ApplyImageCoverFallbacks(items, allowIsolatedLocalFile: false);

        var extra = new List<string>();
        if (!string.IsNullOrWhiteSpace(authorName)) extra.Add("作者：" + authorName);
        if (!string.IsNullOrWhiteSpace(authorUid)) extra.Add("UID：" + authorUid);
        extra.Add("解析源：parse-video");

        int videoCount = items.Count(item => item.Type == "视频");
        int imageCount = items.Count(item => item.Type == "图片");
        int audioCount = items.Count(item => item.Type == "音频");
        string summary = $"{items.Count} 项素材 · 视频 {videoCount} · 图片 {imageCount} · 音频 {audioCount}";

        return new ParserParseResult
        {
            Title = string.IsNullOrWhiteSpace(title) ? authorName : title,
            Text = title,
            AdditionalInfo = string.Join(" · ", extra),
            MediaItems = items,
            Summary = summary
        };
    }

    private static bool IsWebUrl(string value)
        => !string.IsNullOrWhiteSpace(value)
            && Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static string InferExtension(string url, string fallback)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            string ext = Path.GetExtension(uri.AbsolutePath).TrimStart('.');
            if (ext.Length is > 0 and <= 8 && ext.All(char.IsLetterOrDigit))
                return ext.ToLowerInvariant();
        }
        return fallback;
    }
}
