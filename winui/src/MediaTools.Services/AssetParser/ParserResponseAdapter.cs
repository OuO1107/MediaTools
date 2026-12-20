#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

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
    private static readonly string[] VideoExtensions = { ".mp4", ".mov", ".m4v", ".webm", ".mkv", ".avi", ".flv", ".wmv", ".ts", ".m3u8", ".3gp", ".ogv" };
    private static readonly string[] VideoFormatNames = { "mp4", "mov", "m4v", "webm", "mkv", "avi", "flv", "wmv", "ts", "m3u8", "3gp", "ogv" };
    private static readonly Regex ResolutionPairRegex = new(@"(?<a>\d{2,5})\s*[xX×]\s*(?<b>\d{2,5})", RegexOptions.Compiled);
    private static readonly Regex QualityNumberRegex = new(@"(?<number>\d+(?:\.\d+)?)\s*(?<unit>[KkPp]?)", RegexOptions.Compiled);
    private static readonly Regex BitrateRegex = new(@"(?<number>\d+(?:\.\d+)?)\s*(?<unit>[KMG]?)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static ParserParseResult Parse(JsonElement data)
    {
        string title = ReadString(data, "title") ?? string.Empty;
        int separator = title.IndexOf("|||", StringComparison.Ordinal);
        if (separator >= 0) title = title[..separator];
        title = title.Trim();
        string text = ReadString(data, "text") ?? string.Empty;
        var items = new List<ParserMediaItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        bool hasVideos = TryGetProperty(data, "videos", out JsonElement videos);
        bool hasVideo = TryGetProperty(data, "video", out JsonElement video);
        bool hasImages = TryGetProperty(data, "images", out JsonElement images);
        var videoIdentities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var imageIdentities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (hasVideos) CollectRootIdentities(videos, videoIdentities);
        if (hasVideo) CollectRootIdentities(video, videoIdentities);
        if (hasImages) CollectRootIdentities(images, imageIdentities);
        var sharedIdentities = new HashSet<string>(videoIdentities, StringComparer.OrdinalIgnoreCase);
        sharedIdentities.IntersectWith(imageIdentities);

        if (hasVideos)
            AddRootCollection(videos, "视频", "videos", items, seen, sharedIdentities);
        if (hasVideo)
            AddRootCollection(video, "视频", "video", items, seen, sharedIdentities);
        if (hasImages)
            AddRootCollection(images, "图片", "images", items, seen, sharedIdentities);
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

        // 第 4 条：在同一次解析结果内，为缺失有效封面的视频补齐同组高清图片封面。
        ApplyImageCoverFallbacks(items, allowIsolatedLocalFile: false);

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

    private static void CollectRootIdentities(JsonElement value, HashSet<string> target)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement element in value.EnumerateArray())
            {
                string? identity = GetVideoGroupIdentity(element);
                if (!string.IsNullOrWhiteSpace(identity)) target.Add(identity);
            }
            return;
        }
        if (value.ValueKind == JsonValueKind.Object)
        {
            string? identity = GetVideoGroupIdentity(value);
            if (!string.IsNullOrWhiteSpace(identity)) target.Add(identity);
        }
    }

    private static void AddRootCollection(JsonElement value, string kind, string groupPrefix, List<ParserMediaItem> items, HashSet<string> seen, ISet<string>? sharedIdentities = null)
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
                string group;
                if (!string.IsNullOrWhiteSpace(identity) && sharedIdentities is not null && sharedIdentities.Contains(identity))
                    group = groupPrefix + ":id:" + identity;
                else if (!string.IsNullOrWhiteSpace(identity) && identityCounts.TryGetValue(identity, out int count) && count > 1)
                    group = groupPrefix + ":" + identity;
                else
                    group = groupPrefix + ":" + index.ToString(CultureInfo.InvariantCulture);
                Collect(elements[index], groupPrefix, group, string.Empty, items, seen, kind, 0);
            }
            return;
        }
        if (value.ValueKind is JsonValueKind.Object or JsonValueKind.String)
        {
            string? identity = value.ValueKind == JsonValueKind.Object ? GetVideoGroupIdentity(value) : null;
            string group = !string.IsNullOrWhiteSpace(identity) && sharedIdentities is not null && sharedIdentities.Contains(identity)
                ? groupPrefix + ":id:" + identity
                : groupPrefix + ":single";
            Collect(value, groupPrefix, group, string.Empty, items, seen, kind, 0);
        }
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
        string? normalizedThumb = null;
        if (type == "视频")
        {
            var selfVideoUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { NormalizeUrlKey(url) };
            if (IsValidCoverUrl(thumb, selfVideoUrls, allowIsolatedLocalFile: false))
                normalizedThumb = thumb!.Trim();
        }
        else if (IsWebUrl(thumb))
        {
            normalizedThumb = thumb!.Trim();
        }
        items.Add(new ParserMediaItem
        {
            GroupKey = group,
            Url = url,
            Name = displayName,
            ThumbnailUrl = normalizedThumb ?? (type == "图片" ? url : string.Empty),
            Type = type,
            Quality = quality?.Trim() ?? string.Empty,
            Bitrate = bitrate?.Trim() ?? string.Empty,
            Format = format?.Trim() ?? string.Empty,
            Size = NormalizeSize(size)
        });
    }

    public static string GetResultGroupKey(ParserMediaItem item)
        => item.Type + ":" + (string.IsNullOrWhiteSpace(item.GroupKey) ? item.Id : item.GroupKey);

    public static HashSet<string> CollectVideoUrlSet(IReadOnlyList<ParserMediaItem> items)
    {
        var videoUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ParserMediaItem item in items)
        {
            if (string.Equals(item.Type, "视频", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(item.Url))
                videoUrls.Add(NormalizeUrlKey(item.Url));
        }
        return videoUrls;
    }

    public static bool IsValidCoverUrl(string? candidate, ISet<string>? excludedVideoUrls = null, bool allowIsolatedLocalFile = false)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        string trimmed = candidate.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri)) return false;

        bool remote = uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;
        bool isolatedFile = allowIsolatedLocalFile
            && uri.IsFile
            && global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
            && global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(uri.LocalPath)
            && File.Exists(uri.LocalPath);
        if (!remote && !isolatedFile) return false;

        if (excludedVideoUrls is not null && excludedVideoUrls.Contains(NormalizeUrlKey(trimmed)))
            return false;

        string extension = Path.GetExtension(uri.AbsolutePath);
        if (!string.IsNullOrEmpty(extension) && VideoExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
            return false;

        return true;
    }

    public static Dictionary<string, string> ResolveFallbackThumbnailMap(IReadOnlyList<ParserMediaItem> items, bool allowIsolatedLocalFile = false)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (items.Count == 0) return map;

        HashSet<string> videoUrls = CollectVideoUrlSet(items);
        var videoGroupIdentities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var videoGroups = new List<(string ResultGroupKey, string GroupKey, List<ParserMediaItem> Variants)>();
        var videoGroupLookup = new Dictionary<string, List<ParserMediaItem>>(StringComparer.Ordinal);

        foreach (ParserMediaItem item in items)
        {
            if (!string.Equals(item.Type, "视频", StringComparison.Ordinal)) continue;
            string resultKey = GetResultGroupKey(item);
            if (!videoGroupLookup.TryGetValue(resultKey, out List<ParserMediaItem>? variants))
            {
                variants = new List<ParserMediaItem>();
                videoGroupLookup[resultKey] = variants;
                videoGroups.Add((resultKey, item.GroupKey?.Trim() ?? string.Empty, variants));
            }
            variants.Add(item);
            if (TryExtractCollectionIdentity(item.GroupKey, expectImage: false, out string videoId))
                videoGroupIdentities.Add(videoId);
        }

        if (videoGroups.Count == 0) return map;

        // 先全量收集候选图片，避免组内视频排在图片前面时漏配。
        var byExactGroupKey = new Dictionary<string, List<ImageCoverCandidate>>(StringComparer.OrdinalIgnoreCase);
        var bySharedIdentity = new Dictionary<string, List<ImageCoverCandidate>>(StringComparer.OrdinalIgnoreCase);
        var unpairedRootImages = new List<ImageCoverCandidate>();

        for (int index = 0; index < items.Count; index++)
        {
            ParserMediaItem item = items[index];
            if (!string.Equals(item.Type, "图片", StringComparison.Ordinal)) continue;
            if (!TryGetImageCoverCandidate(item, videoUrls, allowIsolatedLocalFile, out string coverUrl, out bool isPrimaryUrl))
                continue;

            var candidate = new ImageCoverCandidate(coverUrl, isPrimaryUrl, GetCoverQualityScore(item.Quality), GetBitrateScore(item.Bitrate), index);
            string groupKey = item.GroupKey?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(groupKey))
            {
                if (!byExactGroupKey.TryGetValue(groupKey, out List<ImageCoverCandidate>? exactList))
                {
                    exactList = new List<ImageCoverCandidate>();
                    byExactGroupKey[groupKey] = exactList;
                }
                exactList.Add(candidate);
            }

            bool hasExplicitIdentity = TryExtractCollectionIdentity(groupKey, expectImage: true, out string imageId);
            if (hasExplicitIdentity)
            {
                if (!bySharedIdentity.TryGetValue(imageId, out List<ImageCoverCandidate>? idList))
                {
                    idList = new List<ImageCoverCandidate>();
                    bySharedIdentity[imageId] = idList;
                }
                idList.Add(candidate);
            }

            bool isPairedToVideoIdentity = hasExplicitIdentity && videoGroupIdentities.Contains(imageId);
            if (!isPairedToVideoIdentity && IsRootImageOrEmptyGroupKey(groupKey))
                unpairedRootImages.Add(candidate);
        }

        bool hasAnyCrossCollectionPair = bySharedIdentity.Keys.Any(videoGroupIdentities.Contains);

        foreach ((string resultKey, string groupKey, List<ParserMediaItem> variants) in videoGroups)
        {
            // 视频组任意清晰度已带有效封面时，保留既有封面不替换。
            if (variants.Any(item => IsValidCoverUrl(item.ThumbnailUrl, videoUrls, allowIsolatedLocalFile)))
                continue;

            string? best = null;
            if (!string.IsNullOrEmpty(groupKey) && byExactGroupKey.TryGetValue(groupKey, out List<ImageCoverCandidate>? exactCandidates))
                best = PickBestCover(exactCandidates);
            else if (TryExtractCollectionIdentity(groupKey, expectImage: false, out string videoId)
                && bySharedIdentity.TryGetValue(videoId, out List<ImageCoverCandidate>? pairedCandidates))
                best = PickBestCover(pairedCandidates);
            else if (!hasAnyCrossCollectionPair && IsRootVideoOrEmptyGroupKey(groupKey))
                best = PickBestCover(unpairedRootImages);

            if (!string.IsNullOrEmpty(best))
                map[resultKey] = best;
        }

        return map;
    }

    public static void ApplyImageCoverFallbacks(IReadOnlyList<ParserMediaItem> items, bool allowIsolatedLocalFile = false)
    {
        if (items.Count == 0) return;
        Dictionary<string, string> fallbackMap = ResolveFallbackThumbnailMap(items, allowIsolatedLocalFile);
        if (fallbackMap.Count == 0) return;

        HashSet<string> videoUrls = CollectVideoUrlSet(items);
        foreach (ParserMediaItem item in items)
        {
            if (!string.Equals(item.Type, "视频", StringComparison.Ordinal)) continue;
            if (IsValidCoverUrl(item.ThumbnailUrl, videoUrls, allowIsolatedLocalFile)) continue;
            if (fallbackMap.TryGetValue(GetResultGroupKey(item), out string? fallback) && !string.IsNullOrWhiteSpace(fallback))
                item.ThumbnailUrl = fallback;
        }
    }

    private static bool TryGetImageCoverCandidate(
        ParserMediaItem item,
        ISet<string> videoUrls,
        bool allowIsolatedLocalFile,
        out string coverUrl,
        out bool isPrimaryUrl)
    {
        if (!HasVideoFormat(item) && IsValidCoverUrl(item.Url, videoUrls, allowIsolatedLocalFile))
        {
            coverUrl = item.Url.Trim();
            isPrimaryUrl = true;
            return true;
        }
        if (IsValidCoverUrl(item.ThumbnailUrl, videoUrls, allowIsolatedLocalFile))
        {
            coverUrl = item.ThumbnailUrl.Trim();
            isPrimaryUrl = false;
            return true;
        }
        coverUrl = string.Empty;
        isPrimaryUrl = false;
        return false;
    }

    private static string? PickBestCover(List<ImageCoverCandidate> candidates)
    {
        if (candidates.Count == 0) return null;
        return candidates
            .OrderByDescending(item => item.QualityScore)
            .ThenByDescending(item => item.IsPrimaryUrl ? 1 : 0)
            .ThenByDescending(item => item.BitrateScore)
            .ThenBy(item => item.Order)
            .First()
            .Url;
    }

    private static bool TryExtractCollectionIdentity(string? groupKey, bool expectImage, out string identity)
    {
        identity = string.Empty;
        if (string.IsNullOrWhiteSpace(groupKey)) return false;
        string trimmed = groupKey.Trim();
        string[] prefixes = expectImage ? new[] { "images:", "image:" } : new[] { "videos:", "video:" };
        foreach (string prefix in prefixes)
        {
            if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            string rest = trimmed[prefix.Length..].Trim();
            if (rest.StartsWith("id:", StringComparison.OrdinalIgnoreCase))
            {
                string explicitId = rest[3..].Trim();
                if (!string.IsNullOrEmpty(explicitId))
                {
                    identity = explicitId;
                    return true;
                }
                return false;
            }
            if (string.IsNullOrEmpty(rest) || rest.Equals("single", StringComparison.OrdinalIgnoreCase))
                return false;
            if (rest.All(char.IsAsciiDigit))
                return false;
            identity = rest;
            return true;
        }
        return false;
    }

    private static bool IsRootVideoOrEmptyGroupKey(string? groupKey)
    {
        if (string.IsNullOrWhiteSpace(groupKey)) return true;
        string trimmed = groupKey.Trim();
        return trimmed.StartsWith("videos:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("video:", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRootImageOrEmptyGroupKey(string? groupKey)
    {
        if (string.IsNullOrWhiteSpace(groupKey)) return true;
        string trimmed = groupKey.Trim();
        return trimmed.StartsWith("images:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("image:", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasVideoFormat(ParserMediaItem item)
    {
        if (string.IsNullOrWhiteSpace(item.Format)) return false;
        string normalized = item.Format.Trim().TrimStart('.').ToLowerInvariant();
        if (VideoFormatNames.Contains(normalized, StringComparer.OrdinalIgnoreCase)) return true;
        return normalized.StartsWith("video/", StringComparison.OrdinalIgnoreCase);
    }

    private static int GetCoverQualityScore(string? quality)
    {
        if (string.IsNullOrWhiteSpace(quality)) return 0;
        string text = quality.Trim();
        Match pair = ResolutionPairRegex.Match(text);
        if (pair.Success
            && int.TryParse(pair.Groups["a"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sideA)
            && int.TryParse(pair.Groups["b"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sideB))
            return Math.Max(sideA, sideB);

        Match numeric = QualityNumberRegex.Match(text);
        if (numeric.Success && double.TryParse(numeric.Groups["number"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
        {
            if (numeric.Groups["unit"].Value.Equals("K", StringComparison.OrdinalIgnoreCase)) value *= 1000;
            return (int)Math.Clamp(Math.Round(value), 0, int.MaxValue);
        }

        if (text.Contains("原图", StringComparison.OrdinalIgnoreCase)
            || text.Contains("original", StringComparison.OrdinalIgnoreCase)
            || text.Contains("source", StringComparison.OrdinalIgnoreCase))
            return 10000;
        if (text.Contains("超清", StringComparison.OrdinalIgnoreCase)
            || text.Contains("uhd", StringComparison.OrdinalIgnoreCase))
            return 4000;
        if (text.Contains("高清", StringComparison.OrdinalIgnoreCase)
            || text.Contains("fhd", StringComparison.OrdinalIgnoreCase)
            || text.Contains("hd", StringComparison.OrdinalIgnoreCase)
            || text.Contains("无水印", StringComparison.OrdinalIgnoreCase))
            return 1080;
        if (text.Contains("标清", StringComparison.OrdinalIgnoreCase)
            || text.Contains("sd", StringComparison.OrdinalIgnoreCase))
            return 480;
        if (text.Contains("缩略", StringComparison.OrdinalIgnoreCase)
            || text.Contains("预览", StringComparison.OrdinalIgnoreCase)
            || text.Contains("低清", StringComparison.OrdinalIgnoreCase)
            || text.Contains("thumb", StringComparison.OrdinalIgnoreCase)
            || text.Contains("preview", StringComparison.OrdinalIgnoreCase)
            || text.Contains("small", StringComparison.OrdinalIgnoreCase)
            || text.Contains("low", StringComparison.OrdinalIgnoreCase))
            return -100;
        return 0;
    }

    private static double GetBitrateScore(string? bitrate)
    {
        if (string.IsNullOrWhiteSpace(bitrate)) return 0;
        Match match = BitrateRegex.Match(bitrate);
        if (!match.Success || !double.TryParse(match.Groups["number"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)) return 0;
        return match.Groups["unit"].Value.ToUpperInvariant() switch
        {
            "K" => value * 1_000,
            "M" => value * 1_000_000,
            "G" => value * 1_000_000_000,
            _ => value
        };
    }

    private static string NormalizeUrlKey(string value)
    {
        string trimmed = value.Trim();
        return Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) ? uri.AbsoluteUri : trimmed;
    }

    private sealed record ImageCoverCandidate(string Url, bool IsPrimaryUrl, int QualityScore, double BitrateScore, int Order);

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
