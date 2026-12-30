#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace MediaTools.Services.AssetParser;

/// <summary>解析结果适配：业务解析与封面编排在 Rust，C# 仅保留 JSON 读取与模型装配。</summary>
public static class ParserResponseAdapter
{
    public const string CoverScopeRoot = "root";
    public const string CoverScopeRootId = "root-id";
    public const string CoverScopeId = "id";
    public const string CoverScopeNonRoot = "nonroot";

    public static ParserParseResult Parse(JsonElement data) => ParserNative.ParseResponse(data.GetRawText());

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
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) { value = property.Value; return true; }
            }
        }
        value = default;
        return false;
    }

    public static string GetResultGroupKey(ParserMediaItem item)
        => item.Type + ":" + (string.IsNullOrWhiteSpace(item.GroupKey) ? item.Id : item.GroupKey);

    public static HashSet<string> CollectVideoUrlSet(IReadOnlyList<ParserMediaItem> items)
    {
        NativeLinks? unused = null; _ = unused;
        var payloadItems = new List<object>(items.Count);
        foreach (ParserMediaItem item in items)
            payloadItems.Add(new { groupKey = item.GroupKey, coverGroupId = item.CoverGroupId, coverGroupScope = item.CoverGroupScope,
                name = item.Name, url = item.Url, thumbnailUrl = item.ThumbnailUrl, type = item.Type, quality = item.Quality,
                bitrate = item.Bitrate, format = item.Format, size = item.Size });
        return new HashSet<string>(ParserNative.CollectVideoUrls(payloadItems), StringComparer.OrdinalIgnoreCase);
    }

    public static bool IsValidCoverUrl(string? candidate, ISet<string>? excludedVideoUrls = null, bool allowIsolatedLocalFile = false)
    {
        bool allow = allowIsolatedLocalFile
            && MediaTools.Core.AppPaths.IsTestIsolationEnabled;
        return ParserNative.IsValidCoverUrl(candidate, excludedVideoUrls ?? new HashSet<string>(), allow);
    }

    public static Dictionary<string, string> ResolveFallbackThumbnailMap(IReadOnlyList<ParserMediaItem> items, bool allowIsolatedLocalFile = false)
    {
        bool allow = allowIsolatedLocalFile && MediaTools.Core.AppPaths.IsTestIsolationEnabled;
        return ParserNative.FallbackMap(items, allow);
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
}
