#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace MediaTools.Services.AssetParser;

public static class ParserResponseAdapter
{
    private static readonly string[] UrlNames = { "download_url", "downloadUrl", "file_url", "fileUrl", "video_url", "videoUrl", "play_url", "playUrl", "original_url", "originalUrl", "url", "src", "source", "link", "image_url", "imageUrl", "image" };
    private static readonly string[] ThumbnailNames = { "thumbnail_url", "thumbnail", "thumb_url", "thumb", "cover_url", "cover", "poster", "preview", "image_url", "image" };
    private static readonly string[] NameNames = { "name", "filename", "file_name", "title", "description", "desc", "label" };
    private static readonly string[] QualityNames = { "quality", "resolution", "definition", "clarity", "height" };
    private static readonly string[] BitrateNames = { "bitrate", "bit_rate", "bitRate", "bandwidth", "avg_bitrate", "avgBitrate" };
    private static readonly string[] FormatNames = { "format", "extension", "ext", "mime_type", "mimeType" };
    private static readonly string[] SizeNames = { "size", "file_size", "fileSize", "filesize", "content_length", "contentLength" };

    public static ParserParseResult Parse(JsonElement data)
    {
        string title = ReadString(data, "title") ?? string.Empty;
        int separator = title.IndexOf("|||", StringComparison.Ordinal);
        if (separator >= 0) title = title[..separator];
        title = title.Trim();
        string text = ReadString(data, "text") ?? string.Empty;
        var items = new List<ParserMediaItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (TryGetProperty(data, "videos", out JsonElement videos))
            AddRootCollection(videos, "视频", "videos", items, seen);
        if (TryGetProperty(data, "video", out JsonElement video))
            AddRootCollection(video, "视频", "video", items, seen);
        if (TryGetProperty(data, "images", out JsonElement images))
            AddRootCollection(images, "图片", "images", items, seen);
        if (TryGetProperty(data, "audios", out JsonElement audios))
            AddRootCollection(audios, "音频", "audios", items, seen);
        if (TryGetProperty(data, "audio", out JsonElement audio))
            AddRootCollection(audio, "音频", "audio", items, seen);

        var details = new List<string>();
        if (data.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in data.EnumerateObject())
            {
                if (IsKnownTopLevel(property.Name)) continue;
                if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    Collect(property.Value, property.Name, "extra:" + property.Name, string.Empty, items, seen, null, 0);
                else if (property.Value.ValueKind == JsonValueKind.String && TryAbsoluteWebUrl(property.Value.GetString(), out _))
                    Collect(property.Value, property.Name, "extra:" + property.Name, string.Empty, items, seen, null, 0);
                details.Add(property.Name + ": " + property.Value.ToString());
            }
        }

        string summary = $"{items.Count} 项素材 · 视频 {items.Count(item => item.Type == "视频")} · 图片 {items.Count(item => item.Type == "图片")} · 音频 {items.Count(item => item.Type == "音频")}";
        return new ParserParseResult
        {
            Title = title,
            Text = text,
            AdditionalInfo = string.Join(Environment.NewLine, details),
            MediaItems = items,
            Summary = summary
        };
    }

    public static string? ReadString(JsonElement element, string name)
    {
        if (!TryGetProperty(element, name, out JsonElement value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.ToString(),
            _ => null
        };
    }

    public static int? ReadInt(JsonElement element, string name)
    {
        if (!TryGetProperty(element, name, out JsonElement value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number)) return number;
        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number)) return number;
        return null;
    }

    public static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    private static void AddRootCollection(JsonElement value, string kind, string groupPrefix, List<ParserMediaItem> items, HashSet<string> seen)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            JsonElement[] elements = value.EnumerateArray().ToArray();
            string?[] identities = elements.Select(GetVideoGroupIdentity).ToArray();
            var identityCounts = identities.Where(identity => !string.IsNullOrWhiteSpace(identity))
                .GroupBy(identity => identity!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
            for (int index = 0; index < elements.Length; index++)
            {
                string? identity = identities[index];
                string group = !string.IsNullOrWhiteSpace(identity) && identityCounts.TryGetValue(identity, out int count) && count > 1
                    ? groupPrefix + ":" + identity
                    : groupPrefix + ":" + index.ToString(CultureInfo.InvariantCulture);
                Collect(elements[index], groupPrefix, group, string.Empty, items, seen, kind, 0);
            }
            return;
        }
        if (value.ValueKind is JsonValueKind.Object or JsonValueKind.String)
            Collect(value, groupPrefix, groupPrefix + ":single", string.Empty, items, seen, kind, 0);
    }

    private static string? GetVideoGroupIdentity(JsonElement item)
    {
        string? id = FirstString(item, new[] { "video_id", "videoId", "media_id", "mediaId", "item_id", "itemId", "id" });
        return string.IsNullOrWhiteSpace(id) ? null : id;
    }

    private static void Collect(JsonElement value, string hint, string group, string nameFallback, List<ParserMediaItem> items, HashSet<string> seen, string? forcedKind, int depth)
    {
        if (depth > 32) return;
        if (value.ValueKind == JsonValueKind.String)
        {
            if (TryAbsoluteWebUrl(value.GetString(), out Uri? uri) && uri is not null && (forcedKind is not null || LooksLikeUrlField(hint)))
                AddItem(uri, hint, group, nameFallback, null, items, seen, forcedKind);
            return;
        }
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement child in value.EnumerateArray())
                Collect(child, hint, group, nameFallback, items, seen, forcedKind, depth + 1);
            return;
        }
        if (value.ValueKind != JsonValueKind.Object) return;

        Uri? mediaUri = FindMediaUri(value);
        if (mediaUri is not null) AddItem(mediaUri, hint, group, nameFallback, value, items, seen, forcedKind);

        foreach (JsonProperty property in value.EnumerateObject())
        {
            string normalized = Normalize(property.Name);
            if (IsThumbnailField(normalized) || IsMetadataField(normalized)) continue;
            if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                Collect(property.Value, property.Name, group, nameFallback, items, seen, forcedKind ?? InferKind(property.Name, null), depth + 1);
            else if (property.Value.ValueKind == JsonValueKind.String
                && TryAbsoluteWebUrl(property.Value.GetString(), out _)
                && (forcedKind is not null || LooksLikeUrlField(property.Name)))
                Collect(property.Value, property.Name, group, nameFallback, items, seen, forcedKind ?? InferKind(property.Name, null), depth + 1);
        }
    }

    private static void AddItem(Uri uri, string hint, string group, string nameFallback, JsonElement? source, List<ParserMediaItem> items, HashSet<string> seen, string? forcedKind)
    {
        string url = uri.AbsoluteUri;
        if (!seen.Add(url)) return;
        JsonElement node = source.GetValueOrDefault();
        string? name = source.HasValue ? FirstString(node, NameNames) : null;
        string? quality = source.HasValue ? FirstString(node, QualityNames) : null;
        string? bitrate = source.HasValue ? FirstString(node, BitrateNames) : null;
        string? format = source.HasValue ? FirstString(node, FormatNames) : null;
        string? size = source.HasValue ? FirstString(node, SizeNames) : null;
        string? thumb = source.HasValue ? FirstString(node, ThumbnailNames) : null;
        if (string.IsNullOrWhiteSpace(name)) name = nameFallback;
        if (string.IsNullOrWhiteSpace(format)) format = GetUrlExtension(uri);
        string type = forcedKind ?? InferKind(hint, uri);
        string displayName = string.IsNullOrWhiteSpace(name)
            ? (uri.Segments.Length > 1 ? Uri.UnescapeDataString(uri.Segments[^1]) : type)
            : name.Trim();
        items.Add(new ParserMediaItem
        {
            GroupKey = group,
            Url = url,
            Name = displayName,
            ThumbnailUrl = IsWebUrl(thumb) ? thumb!.Trim() : type == "图片" ? url : string.Empty,
            Type = type,
            Quality = quality?.Trim() ?? string.Empty,
            Bitrate = bitrate?.Trim() ?? string.Empty,
            Format = format?.Trim() ?? string.Empty,
            Size = NormalizeSize(size)
        });
    }

    private static Uri? FindMediaUri(JsonElement value)
    {
        foreach (string name in UrlNames)
            if (TryGetProperty(value, name, out JsonElement candidate) && candidate.ValueKind == JsonValueKind.String
                && TryAbsoluteWebUrl(candidate.GetString(), out Uri? uri)) return uri;
        foreach (JsonProperty property in value.EnumerateObject())
            if (LooksLikeUrlField(property.Name) && !IsThumbnailField(Normalize(property.Name))
                && property.Value.ValueKind == JsonValueKind.String && TryAbsoluteWebUrl(property.Value.GetString(), out Uri? uri)) return uri;
        return null;
    }

    private static string? FirstString(JsonElement value, IEnumerable<string> names)
    {
        foreach (string name in names)
        {
            if (!TryGetProperty(value, name, out JsonElement candidate)) continue;
            if (candidate.ValueKind == JsonValueKind.String) return candidate.GetString();
            if (candidate.ValueKind == JsonValueKind.Number) return candidate.ToString();
        }
        return null;
    }

    private static string NormalizeSize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long bytes) || bytes < 0) return value.Trim();
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double amount = bytes;
        int unit = 0;
        while (amount >= 1024 && unit < units.Length - 1) { amount /= 1024; unit++; }
        return amount.ToString(unit == 0 ? "0" : "0.##", CultureInfo.InvariantCulture) + " " + units[unit];
    }

    private static string GetUrlExtension(Uri uri)
    {
        string extension = System.IO.Path.GetExtension(uri.AbsolutePath).TrimStart('.');
        return extension.Length is > 0 and <= 8 ? extension.ToLowerInvariant() : string.Empty;
    }

    private static string InferKind(string hint, Uri? uri)
    {
        string normalized = Normalize(hint);
        if (normalized.Contains("image", StringComparison.OrdinalIgnoreCase) || normalized.Contains("photo", StringComparison.OrdinalIgnoreCase) || normalized.Contains("picture", StringComparison.OrdinalIgnoreCase) || normalized.Contains("图片", StringComparison.OrdinalIgnoreCase)) return "图片";
        if (normalized.Contains("video", StringComparison.OrdinalIgnoreCase) || normalized.Contains("影片", StringComparison.OrdinalIgnoreCase) || normalized.Contains("视频", StringComparison.OrdinalIgnoreCase)) return "视频";
        string extension = uri is null ? string.Empty : GetUrlExtension(uri);
        if (extension is "jpg" or "jpeg" or "png" or "gif" or "webp" or "bmp" or "avif") return "图片";
        if (extension is "mp4" or "mov" or "m4v" or "webm" or "mkv" or "avi") return "视频";
        if (normalized.Contains("audio", StringComparison.OrdinalIgnoreCase) || normalized.Contains("音频", StringComparison.OrdinalIgnoreCase)) return "音频";
        if (extension is "mp3" or "m4a" or "aac" or "wav" or "flac" or "ogg" or "opus") return "音频";
        return "其他";
    }

    private static bool IsKnownTopLevel(string name)
        => name.Equals("videos", StringComparison.OrdinalIgnoreCase)
            || name.Equals("video", StringComparison.OrdinalIgnoreCase)
            || name.Equals("images", StringComparison.OrdinalIgnoreCase)
            || name.Equals("audios", StringComparison.OrdinalIgnoreCase)
            || name.Equals("audio", StringComparison.OrdinalIgnoreCase)
            || name.Equals("title", StringComparison.OrdinalIgnoreCase)
            || name.Equals("text", StringComparison.OrdinalIgnoreCase);

    private static bool IsThumbnailField(string normalized)
        => normalized.Contains("thumb", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("cover", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("poster", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("preview", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("thumbnail", StringComparison.OrdinalIgnoreCase);

    private static bool IsMetadataField(string normalized)
        => normalized is "name" or "filename" or "title" or "description" or "desc" or "label" or "quality" or "resolution" or "definition" or "clarity" or "height" or "format" or "extension" or "ext" or "size" or "filesize" or "mime" or "mimetype" or "type" or "id" or "duration" or "width" or "bitrate" or "bandwidth" or "avgbitrate";

    private static bool LooksLikeUrlField(string name)
    {
        string normalized = Normalize(name);
        return normalized.Contains("url", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("src", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("link", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("download", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("play", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("file", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("video", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("image", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("original", StringComparison.OrdinalIgnoreCase);
    }

    private static string Normalize(string value) => value.Replace("_", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal).ToLowerInvariant();

    private static bool TryAbsoluteWebUrl(string? value, out Uri? uri)
    {
        if (Uri.TryCreate(value?.Trim(), UriKind.Absolute, out Uri? parsed)
            && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps))
        {
            uri = parsed;
            return true;
        }
        uri = null;
        return false;
    }

    private static bool IsWebUrl(string? value) => TryAbsoluteWebUrl(value, out _);
}
