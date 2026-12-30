#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json.Nodes;

namespace MediaTools.Services.Lut;

public sealed record BuiltInLutDescriptor(string Id, string DisplayName, string ShortTag, string FileName, string Description);

/// <summary>
/// 内置标准还原 3D LUT（严格依据 Sony 官方 S-Log3 / S-Gamut3.Cine 技术白皮书与 ITU-R BT.709 规范数学构建）。
/// 数学构建、33³ .cube 落盘与身份匹配由原生后端 lutcube.builtin.* 提供。
/// </summary>
public static class BuiltInLuts
{
    public const int DefaultGridSize = 33;
    public const string Slog3ToRec709Id = "sony-slog3-rec709";
    public const string Slog3ToLc709Id = "sony-slog3-lc709";

    public static readonly IReadOnlyList<BuiltInLutDescriptor> All = new[]
    {
        new BuiltInLutDescriptor(
            Slog3ToRec709Id,
            "Sony S-Log3 → Rec.709（官方标准）",
            "内置 · 709",
            "BuiltIn_Sony_SLog3_SGamut3Cine_To_Rec709.cube",
            "S-Log3 / S-Gamut3.Cine 标准还原至 Rec.709（800% 软肩高光滚降）"),
        new BuiltInLutDescriptor(
            Slog3ToLc709Id,
            "Sony S-Log3 → LC-709（电影低反差）",
            "内置 · LC709",
            "BuiltIn_Sony_SLog3_SGamut3Cine_To_LC709.cube",
            "S-Log3 / S-Gamut3.Cine 低反差电影感还原，保留更柔和的高光与肤色过渡")
    };

    private static readonly object Gate = new();
    private static readonly object Rec709Publication = new(), Lc709Publication = new();
    private static readonly Dictionary<string, CubeLut> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static CubeLut Get(string id)
    {
        lock (Gate)
        {
            if (Cache.TryGetValue(id, out var existing)) return existing;
            var payload = new JsonObject { ["id"] = JsonValue.Create(id) };
            JsonObject response = LutCubeNative.Call("lutcube.builtin.build", payload);
            int size = response["size"]!.GetValue<int>();
            string title = response["title"]?.GetValue<string>() ?? string.Empty;
            float[] channels = LutCubeNative.DecodeFloats(response["valuesBase64"]!.GetValue<string>());
            var values = new Vector3[channels.Length / 3];
            for (int i = 0; i < values.Length; i++)
                values[i] = new Vector3(channels[i * 3], channels[i * 3 + 1], channels[i * 3 + 2]);
            CubeLut created = new(size, values, title, Vector3.Zero, Vector3.One);
            Cache[id] = created;
            return created;
        }
    }

    public static bool TryGetDescriptorByPath(string? path, out BuiltInLutDescriptor? descriptor, string? cacheDirectory = null)
    {
        descriptor = null;
        if (string.IsNullOrWhiteSpace(path)) return false;
        var payload = new JsonObject
        {
            ["path"] = JsonValue.Create(path),
            ["cacheDirectory"] = cacheDirectory is null ? null : JsonValue.Create(cacheDirectory)
        };
        JsonObject response = LutCubeNative.Call("lutcube.builtin.match", payload);
        if (response["matched"]?.GetValue<bool>() != true) return false;
        string? id = response["id"]?.GetValue<string>();
        if (id is null) return false;
        foreach (var item in All)
        {
            if (string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase))
            {
                descriptor = item;
                return true;
            }
        }
        return false;
    }

    public static bool IsBuiltInCubePath(string? path, string? cacheDirectory = null) => TryGetDescriptorByPath(path, out _, cacheDirectory);

    public static string FormatDisplayName(string? path, string? cacheDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        return TryGetDescriptorByPath(path, out var descriptor, cacheDirectory) && descriptor is not null
            ? descriptor.DisplayName
            : Path.GetFileName(path);
    }

    /// <summary>将内置 LUT 持久化为标准 UTF-8（无 BOM）33³ .cube 文件，复用全套解析、拆解与导出链路。</summary>
    public static string EnsureCubeFile(string id, string cacheDirectory)
    {
        BuiltInLutDescriptor desc = All[0];
        foreach (var item in All)
            if (string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase)) { desc = item; break; }

        lock (desc.Id == Slog3ToRec709Id ? Rec709Publication : Lc709Publication)
        {
            var payload = new JsonObject
            {
                ["id"] = JsonValue.Create(desc.Id),
                ["cacheDirectory"] = JsonValue.Create(cacheDirectory)
            };
            return LutCubeNative.Call("lutcube.builtin.ensure", payload)["path"]!.GetValue<string>();
        }
    }
}
