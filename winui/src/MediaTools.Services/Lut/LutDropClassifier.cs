#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace MediaTools.Services.Lut;

/// <summary>拖放类型分派（#4：一个入口，页面拖放与文件选择器共用）。</summary>
public enum LutDropKind { Unsupported, Lut, Image, Video }

public sealed record LutDropPlan(string? LutPath, string? MediaPath, bool MediaIsVideo, int Ignored, int Rejected)
{
    public bool HasLut => LutPath is not null;
    public bool HasMedia => MediaPath is not null;
    public bool Usable => HasLut || HasMedia;
}

/// <summary>
/// 拖放/选择器的扩展名表与分派规则（唯一实现位于原生后端 lutcube.drop.*）。
/// </summary>
public static class LutDropClassifier
{
    public static readonly string[] CubeExtensions = { ".cube" };
    public static readonly string[] ImageExtensions =
        { ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".tif", ".tiff", ".heic", ".gif", ".avif" };
    public static readonly string[] VideoExtensions =
        { ".mp4", ".mov", ".mkv", ".avi", ".mxf", ".mts", ".m2ts", ".webm", ".mpg", ".mpeg", ".ts", ".wmv", ".flv", ".m4v" };

    public const string Hint =
        "支持：.cube / mp4 mov mkv avi mxf mts webm / jpg png webp bmp tif 图片（可同时拖入 1 个 LUT + 1 个参考素材）";

    public static LutDropKind Classify(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return LutDropKind.Unsupported;
        var payload = new JsonObject { ["path"] = JsonValue.Create(path) };
        string kind = LutCubeNative.Call("lutcube.drop.classify", payload)["kind"]?.GetValue<string>() ?? "Unsupported";
        return kind switch
        {
            "Lut" => LutDropKind.Lut,
            "Image" => LutDropKind.Image,
            "Video" => LutDropKind.Video,
            _ => LutDropKind.Unsupported
        };
    }

    public static bool IsMedia(string? path) => Classify(path) is LutDropKind.Image or LutDropKind.Video;
    public static bool IsVideo(string? path) => Classify(path) == LutDropKind.Video;

    /// <summary>一次拖入多个文件时的分派：取第一个 .cube + 第一个视频/图片，其余计数不报错。</summary>
    public static LutDropPlan Plan(IEnumerable<string>? paths)
    {
        var array = new JsonArray();
        foreach (string? path in paths ?? Array.Empty<string>())
            array.Add(path is null ? null : JsonValue.Create(path));
        JsonObject response = LutCubeNative.Call("lutcube.drop.plan", new JsonObject { ["paths"] = array });
        return new LutDropPlan(
            response["lutPath"]?.GetValue<string>(),
            response["mediaPath"]?.GetValue<string>(),
            response["mediaIsVideo"]?.GetValue<bool>() ?? false,
            response["ignored"]?.GetValue<int>() ?? 0,
            response["rejected"]?.GetValue<int>() ?? 0);
    }
}
