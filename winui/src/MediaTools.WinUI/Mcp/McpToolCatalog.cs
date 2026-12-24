#nullable enable
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MediaTools.WinUI.Mcp;

internal sealed record McpToolDefinition(
    string Name,
    string Description,
    JsonObject InputSchema);

/// <summary>MediaTools MCP 暴露的全部 8 个业务工具定义（不含老板键等纯桌面交互功能）。</summary>
internal static class McpToolCatalog
{
    public const string ToolSortMedia = "sort_media";
    public const string ToolConvertFormat = "convert_format";
    public const string ToolParseMedia = "parse_media";
    public const string ToolApplyWatermark = "apply_watermark";
    public const string ToolCreatePhotoLayout = "create_photo_layout";
    public const string ToolSplitLut = "split_lut";
    public const string ToolConvertTimeline = "convert_timeline";
    public const string ToolGetIngestStatus = "get_ingest_status";

    public static IReadOnlyList<McpToolDefinition> All { get; } = BuildCatalog();

    private static IReadOnlyList<McpToolDefinition> BuildCatalog()
    {
        return new McpToolDefinition[]
        {
            new(
                ToolGetIngestStatus,
                "查询收卡台当前可移动存储卡、默认收卡根目录容量，以及外部工具（ffmpeg/ffprobe/方向模型/MPV/ONNX）就绪状态。",
                Schema(
                    props: new()
                    {
                        ["includeToolsStatus"] = Prop("boolean", "是否返回外部工具就绪与缺失影响清单（默认 true）。")
                    },
                    required: Array.Empty<string>())),

            new(
                ToolConvertFormat,
                "聚合格式转换（无损优先）：支持音频 MP3/WAV/FLAC/AAC/OGG、视频 MP4/MOV/MKV/WebM 及提取音频、图片 JPG/PNG/WebP、加密音乐（网易云/QQ/酷狗/酷我）原样还原。原文件不动，同名自动加后缀。",
                Schema(
                    props: new()
                    {
                        ["inputs"] = ArrayProp("string", "待转换的文件或文件夹路径列表（支持整文件夹递归扫描）。"),
                        ["target"] = Prop("string", "目标格式 ID（可选；留空按无损优先自动选择）。音频：flac/wav/mp3/aac/ogg；视频：mp4/mov/mkv/webm/extract:mp3/extract:flac；图片：png/webp-lossless/webp/jpg；加密音乐：restore。"),
                        ["outputDirectory"] = Prop("string", "自定义输出目录（可选；留空沿用界面已保存目录，再空则输出到原文件目录）。")
                    },
                    required: new[] { "inputs" })),

            new(
                ToolSortMedia,
                "素材整理：按后缀或横竖方向（快速 / ONNX 准确模式）预览或执行归类整理。默认 dryRun=true 仅预览规划，确认后传 dryRun=false 移动文件。",
                Schema(
                    props: new()
                    {
                        ["directory"] = Prop("string", "待整理素材文件夹路径（可选；留空沿用界面上次记忆的目录）。"),
                        ["mode"] = EnumProp("整理模式（可选；留空沿用界面当前设置）。", "extension", "orientation_fast", "orientation_accurate"),
                        ["dryRun"] = Prop("boolean", "是否仅预览规划而不移动文件（默认 true）。"),
                        ["groupMode"] = Prop("integer", "按后缀分组方式：0=按扩展名，1=按大类，2=视频图片分开（可选）。"),
                        ["fixWrongRotation"] = Prop("boolean", "准确模式下是否原位修正错误旋转标记（可选）。")
                    },
                    required: Array.Empty<string>())),

            new(
                ToolParseMedia,
                "媒体解析：解析平台分享链接获取标题、清晰度与直链，可选直接下载到本地。复用界面中已登录的媒体解析账号与下载目录。",
                Schema(
                    props: new()
                    {
                        ["url"] = Prop("string", "待解析的 http/https 链接或含链接的分享文本。"),
                        ["download"] = Prop("boolean", "是否自动下载选定清晰度条目（默认 false，仅解析直链）。"),
                        ["downloadDirectory"] = Prop("string", "下载目录（可选；留空沿用解析页保存的目录）。"),
                        ["qualityIndex"] = Prop("integer", "多清晰度条目下标，0 为最高清晰度（默认 0）。")
                    },
                    required: new[] { "url" })),

            new(
                ToolApplyWatermark,
                "批量水印：复用界面中配置好的透明 PNG 水印预设（自动区分横图与竖图），批量无损加印导出，不覆盖原图。",
                Schema(
                    props: new()
                    {
                        ["inputs"] = ArrayProp("string", "待加水印的图片或文件夹路径列表。"),
                        ["presetName"] = Prop("string", "水印预设名称（可选；留空使用当前启用预设）。"),
                        ["outputDirectory"] = Prop("string", "自定义输出目录（可选；留空沿用界面设置或原目录下“水印”文件夹）。"),
                        ["outputFormat"] = EnumProp("输出格式（可选）。", "original", "jpg", "png"),
                        ["opacity"] = Prop("number", "覆盖水印不透明度（0.05 ~ 1.0，可选）。")
                    },
                    required: new[] { "inputs" })),

            new(
                ToolCreatePhotoLayout,
                "照片拼版：将多张照片按横向、纵向、网格或等高行自动排版导出成品拼图，可沿用界面保存的水印与导出规格。",
                Schema(
                    props: new()
                    {
                        ["inputs"] = ArrayProp("string", "待拼版的照片文件或文件夹路径列表。"),
                        ["mode"] = EnumProp("排版模式（可选；留空沿用界面保存模式）。", "horizontal", "vertical", "grid", "justified"),
                        ["outputDirectory"] = Prop("string", "输出目录（可选；留空默认为首图所在目录下的“拼版输出”）。"),
                        ["format"] = EnumProp("导出图片格式（可选）。", "jpg", "png"),
                        ["gap"] = Prop("integer", "照片间距像素（可选）。"),
                        ["rows"] = Prop("integer", "网格模式行数（可选）。"),
                        ["columns"] = Prop("integer", "网格模式列数（可选）。"),
                        ["outputWidth"] = Prop("integer", "成品宽度像素，0 为自动（可选）。"),
                        ["maxSizeMb"] = Prop("number", "单张成品体积上限 MB（可选）。"),
                        ["transparentBackground"] = Prop("boolean", "PNG 模式是否使用透明背景（可选）。"),
                        ["useSavedWatermark"] = Prop("boolean", "是否沿用拼版页保存的上下水印（默认 true）。")
                    },
                    required: new[] { "inputs" })),

            new(
                ToolSplitLut,
                "分离 LUT：检查 .cube 网格尺寸，或拆解导出颜色/光影独立 LUT，支持高精度重采样（33³→65³ 等）与数值校验。",
                Schema(
                    props: new()
                    {
                        ["inputPath"] = Prop("string", ".cube 文件路径，或内置 builtin:sony-slog3-rec709 / builtin:sony-slog3-lc709。"),
                        ["action"] = EnumProp("操作类型：export（默认）或 inspect（只读检测尺寸）。", "export", "inspect"),
                        ["mode"] = EnumProp("导出模式（默认 all）。", "all", "color", "light", "original", "rebuild"),
                        ["outputPath"] = Prop("string", "输出路径：mode=all 时为目录，单模式时为 .cube 文件路径（可选，留空输出到源文件目录）。"),
                        ["colorStrength"] = Prop("integer", "颜色强度 0..200（默认 100）。"),
                        ["lightStrength"] = Prop("integer", "光影强度 0..200（默认 100）。"),
                        ["protect"] = Prop("integer", "保护强度 0..100（默认 0）。"),
                        ["slogConservative"] = Prop("boolean", "是否启用 S-Log 保守影调保护（默认 false）。"),
                        ["targetSize"] = Prop("integer", "重采样目标网格尺寸 2..256（可选；留空保持原尺寸）。"),
                        ["interpolation"] = EnumProp("重采样插值算法（默认 tetrahedral）。", "tetrahedral", "trilinear"),
                        ["precision"] = Prop("integer", "小数精度位数：6 / 9 / 15（默认 9）。"),
                        ["overwrite"] = Prop("boolean", "是否允许覆盖已有输出文件（默认 false）。")
                    },
                    required: new[] { "inputPath" })),

            new(
                ToolConvertTimeline,
                "时间线转换：列出本机剪映草稿，或将指定剪映草稿转换为达芬奇 Resolve 可导入 XML 与转换报告。",
                Schema(
                    props: new()
                    {
                        ["action"] = EnumProp("操作类型：list_drafts 或 convert（未提供 inputPath 时默认 list_drafts）。", "list_drafts", "convert"),
                        ["inputPath"] = Prop("string", "草稿文件夹或 draft_content.json / draft_info.json 路径（convert 模式必填）。"),
                        ["outputDirectory"] = Prop("string", "XML 输出目录（可选；留空沿用界面保存目录或草稿目录）。"),
                        ["outputTypes"] = EnumProp("输出类型（可选；留空沿用界面时间码设置）。", "audio_df", "audio_comp", "video_df")
                    },
                    required: Array.Empty<string>()))
        };
    }

    private static JsonObject Schema(Dictionary<string, JsonObject> props, string[] required)
    {
        var propertiesObj = new JsonObject();
        foreach (var pair in props)
            propertiesObj[pair.Key] = pair.Value;

        var reqArr = new JsonArray();
        foreach (string r in required) reqArr.Add(r);

        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = propertiesObj,
            ["required"] = reqArr,
            ["additionalProperties"] = false
        };
    }

    private static JsonObject Prop(string type, string description) => new()
    {
        ["type"] = type,
        ["description"] = description
    };

    private static JsonObject EnumProp(string description, params string[] values)
    {
        var arr = new JsonArray();
        foreach (string v in values) arr.Add(v);
        return new JsonObject
        {
            ["type"] = "string",
            ["description"] = description,
            ["enum"] = arr
        };
    }

    private static JsonObject ArrayProp(string itemType, string description) => new()
    {
        ["type"] = "array",
        ["description"] = description,
        ["items"] = new JsonObject { ["type"] = itemType }
    };
}
