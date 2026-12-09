#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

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
/// 拖放/选择器的扩展名表与分派规则（唯一一份）。
/// 独立成文件的原因：调整一个扩展名不该动 500 行的 GPU 渲染引擎。
/// </summary>
public static class LutDropClassifier
{
    public static readonly string[] CubeExtensions = { ".cube", ".3dl" };
    public static readonly string[] ImageExtensions =
        { ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".tif", ".tiff", ".heic", ".gif", ".avif" };
    public static readonly string[] VideoExtensions =
        { ".mp4", ".mov", ".mkv", ".avi", ".mxf", ".mts", ".m2ts", ".webm", ".mpg", ".mpeg", ".ts", ".wmv", ".flv", ".m4v" };

    public const string Hint =
        "支持：.cube / mp4 mov mkv avi mxf mts webm / jpg png webp bmp tif 图片（可同时拖入 1 个 LUT + 1 个参考素材）";

    public static LutDropKind Classify(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return LutDropKind.Unsupported;
        string extension = Path.GetExtension(path).ToLowerInvariant();
        if (CubeExtensions.Contains(extension)) return LutDropKind.Lut;
        if (ImageExtensions.Contains(extension)) return LutDropKind.Image;
        if (VideoExtensions.Contains(extension)) return LutDropKind.Video;
        return LutDropKind.Unsupported;
    }

    public static bool IsMedia(string? path) => Classify(path) is LutDropKind.Image or LutDropKind.Video;
    public static bool IsVideo(string? path) => Classify(path) == LutDropKind.Video;

    /// <summary>一次拖入多个文件时的分派：取第一个 .cube + 第一个视频/图片，其余计数不报错。</summary>
    public static LutDropPlan Plan(IEnumerable<string>? paths)
    {
        string? lut = null, media = null;
        bool mediaIsVideo = false;
        int ignored = 0, rejected = 0;
        foreach (string path in paths ?? Array.Empty<string>())
        {
            switch (Classify(path))
            {
                case LutDropKind.Lut when lut is null: lut = path; break;
                case LutDropKind.Image when media is null: media = path; mediaIsVideo = false; break;
                case LutDropKind.Video when media is null: media = path; mediaIsVideo = true; break;
                case LutDropKind.Unsupported: rejected++; break;
                default: ignored++; break;
            }
        }
        return new LutDropPlan(lut, media, mediaIsVideo, ignored, rejected);
    }
}
