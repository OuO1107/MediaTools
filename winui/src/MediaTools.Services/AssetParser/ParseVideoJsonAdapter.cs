#nullable enable
using System;

namespace MediaTools.Services.AssetParser;

/// <summary>将 wujunwei928/parse-video CLI 的 JSON 输出转换为 MediaTools 统一的 ParserParseResult（业务在 Rust）。</summary>
public static class ParseVideoJsonAdapter
{
    public static ParserParseResult Parse(string json)
        => ParserNative.ParseVideoJson(json ?? string.Empty);
}
