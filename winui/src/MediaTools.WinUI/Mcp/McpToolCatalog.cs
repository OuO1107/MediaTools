#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;

namespace MediaTools.WinUI.Mcp;

internal sealed record McpToolDefinition(
    string Name,
    string Title,
    string Description,
    JsonObject InputSchema,
    JsonObject OutputSchema,
    bool ReadOnlyHint,
    bool DestructiveHint,
    bool IdempotentHint,
    bool OpenWorldHint);

internal static class McpErrorCodes
{
    public const string SettingsUnreadable = "SETTINGS_UNREADABLE";
    public const string AiAccessDisabled = "AI_ACCESS_DISABLED";
    public const string UnknownTool = "UNKNOWN_TOOL";
    public const string InvalidArgument = "INVALID_ARGUMENT";
    public const string Cancelled = "CANCELLED";
    public const string ToolException = "TOOL_EXCEPTION";
    public const string NoSupportedFiles = "NO_SUPPORTED_FILES";
    public const string MissingTools = "MISSING_TOOLS";
    public const string DirectoryNotFound = "DIRECTORY_NOT_FOUND";
    public const string FileNotFound = "FILE_NOT_FOUND";
    public const string DraftRootNotFound = "DRAFT_ROOT_NOT_FOUND";
    public const string InvalidUrl = "INVALID_URL";
    public const string AuthRequired = "AUTH_REQUIRED";
    public const string ParseFailed = "PARSE_FAILED";
    public const string PresetNotFound = "PRESET_NOT_FOUND";
    public const string PresetSlotMissing = "PRESET_SLOT_MISSING";
    public const string PngSizeLimitExceeded = "PNG_SIZE_LIMIT_EXCEEDED";
    public const string ExportFailed = "EXPORT_FAILED";
    public const string NoSortRecord = "NO_SORT_RECORD";
    public const string UndoNotAvailable = "UNDO_NOT_AVAILABLE";
    public const string UndoFailed = "UNDO_FAILED";

    public static IReadOnlyList<(string Code, string Meaning)> All { get; } = new[]
    {
        (SettingsUnreadable, "读取 MediaTools 设置失败，已拒绝执行。"),
        (AiAccessDisabled, "「设置 → AI 访问」开关关闭，所有 tools/call 被拒绝。"),
        (UnknownTool, "工具名不在目录内（协议层已先拦截，保留防御分支）。"),
        (InvalidArgument, "参数未知或拼错、缺少必填项、类型错误、枚举值无效或数值超范围；payload 的 parameter 会点名出错参数。"),
        (Cancelled, "调用收到取消请求，未完整执行。"),
        (ToolException, "工具执行中出现未归类的异常。"),
        (NoSupportedFiles, "输入路径中未发现受支持的文件。"),
        (MissingTools, "任务所需外部工具或模型缺失；请读取 missingTools 数组。"),
        (DirectoryNotFound, "素材整理目录不存在。"),
        (FileNotFound, "指定的 LUT 或时间线输入路径不存在。"),
        (DraftRootNotFound, "剪映草稿目录不存在。"),
        (InvalidUrl, "媒体解析输入中未找到有效 http/https 链接。"),
        (AuthRequired, "媒体解析账号未登录或登录会话已过期。"),
        (ParseFailed, "媒体解析接口返回失败。"),
        (PresetNotFound, "未找到指定或当前启用的水印预设。"),
        (PresetSlotMissing, "水印预设缺少任务所需方向的透明 PNG。"),
        (PngSizeLimitExceeded, "照片拼版 PNG 超出体积上限，且未允许改用 JPG。"),
        (ExportFailed, "照片拼版或水印未生成任何成品文件。"),
        (NoSortRecord, "未找到可撤销的上一批整理记录。"),
        (UndoNotAvailable, "找到整理记录，但当前状态不可撤销或需要人工核对。"),
        (UndoFailed, "撤销执行失败或中途停止；已恢复数量和跳过项见返回字段。")
    };
}

/// <summary>MediaTools MCP 暴露的全部 9 个业务工具定义（不含老板键等纯桌面交互功能）。</summary>
internal static class McpToolCatalog
{
    public const string ToolSortMedia = "sort_media";
    public const string ToolUndoSort = "undo_sort";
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
                "收卡状态与工具体检",
                "查询收卡台当前可移动存储卡、默认收卡根目录容量，以及外部工具（ffmpeg/ffprobe/方向模型/MPV/ONNX）就绪状态。",
                Schema(
                    props: new()
                    {
                        ["includeToolsStatus"] = Prop("boolean", "是否返回外部工具就绪与缺失影响清单（默认 true）。")
                    },
                    required: Array.Empty<string>()),
                OutputSchema(),
                ReadOnlyHint: true,
                DestructiveHint: false,
                IdempotentHint: true,
                OpenWorldHint: false),

            new(
                ToolConvertFormat,
                "聚合格式转换",
                "聚合格式转换（无损优先）：支持音频 MP3/WAV/FLAC/AAC/OGG、视频 MP4/MOV/MKV/WebM 及提取音频、图片 JPG/PNG/WebP、加密音乐（网易云/QQ/酷狗/酷我）原样还原。原文件不动，同名自动加后缀。",
                Schema(
                    props: new()
                    {
                        ["inputs"] = ArrayProp("string", "待转换的文件或文件夹路径列表（支持整文件夹递归扫描）。", minItems: 1),
                        ["target"] = EnumProp(
                            "目标格式 ID（可选；留空按无损优先自动选择）。",
                            "flac", "wav", "mp3", "aac", "ogg",
                            "mkv", "mp4", "mov", "webm",
                            "extract:flac", "extract:wav", "extract:mp3", "extract:aac", "extract:ogg",
                            "png", "webp-lossless", "webp", "jpg", "restore"),
                        ["outputDirectory"] = Prop("string", "自定义输出目录（可选；留空沿用界面已保存目录，再空则输出到原文件目录）。")
                    },
                    required: new[] { "inputs" }),
                OutputSchema(),
                ReadOnlyHint: false,
                DestructiveHint: false,
                IdempotentHint: false,
                OpenWorldHint: false),

            new(
                ToolSortMedia,
                "素材整理",
                "素材整理：按后缀或横竖方向（快速 / ONNX 准确模式）预览或执行归类整理。默认 dryRun=true 仅预览规划；只有用户确认规划后才能传 dryRun=false。AI 调用强制关闭“核验后删除原件”，绝不继承界面开关，也不会删除原件。",
                Schema(
                    props: new()
                    {
                        ["directory"] = Prop("string", "待整理素材文件夹路径（可选；留空沿用界面上次记忆的目录）。"),
                        ["mode"] = EnumProp("整理模式（可选；留空沿用界面当前设置）。", "extension", "orientation_fast", "orientation_accurate"),
                        ["dryRun"] = Prop("boolean", "是否仅预览规划而不移动文件（默认 true）。必须先向用户报告规划，用户确认后才可传 false。"),
                        ["groupMode"] = IntProp("按后缀分组方式：0=按扩展名，1=按大类，2=视频图片分开（可选）。", 0, 2),
                        ["fixWrongRotation"] = Prop("boolean", "准确模式下是否原位修正错误旋转标记（可选）。")
                    },
                    required: Array.Empty<string>()),
                OutputSchema(),
                ReadOnlyHint: false,
                DestructiveHint: true,
                IdempotentHint: false,
                OpenWorldHint: false),

            new(
                ToolUndoSort,
                "撤销上一批整理",
                "撤销最近一批整理，复用界面“一键撤销”的清单校验与逐项跳过机制。未传 manifestPath 时撤销设置中记录的上一次整理。原位置已有文件、目标已不存在等冲突项逐项跳过并报告，不覆盖、不删除冲突文件。",
                Schema(
                    props: new()
                    {
                        ["manifestPath"] = Prop("string", "sort_media 返回的 manifestPath / undoRecordPath（可选；留空使用设置中记录的上一批整理）。")
                    },
                    required: Array.Empty<string>()),
                OutputSchema(),
                ReadOnlyHint: false,
                DestructiveHint: true,
                IdempotentHint: false,
                OpenWorldHint: false),

            new(
                ToolParseMedia,
                "媒体链接解析",
                "媒体解析：按指定解析源（parse-video 本地引擎或 flyparse 账号通道）解析平台分享链接获取标题、清晰度与直链，可选直接下载到本地。",
                Schema(
                    props: new()
                    {
                        ["url"] = Prop("string", "待解析的 http/https 链接或含链接的分享文本。"),
                        ["source"] = EnumProp("解析源（可选；留空沿用解析页当前已选源，不做跨源自动切换）。", "parse-video", "flyparse"),
                        ["download"] = Prop("boolean", "是否自动下载选定清晰度条目（默认 false，仅解析直链）。"),
                        ["downloadDirectory"] = Prop("string", "下载目录（可选；留空沿用解析页保存的目录）。"),
                        ["qualityIndex"] = IntProp("多清晰度条目下标，0 为最高清晰度（默认 0）。", minimum: 0)
                    },
                    required: new[] { "url" }),
                OutputSchema(),
                ReadOnlyHint: false,
                DestructiveHint: false,
                IdempotentHint: false,
                OpenWorldHint: true),

            new(
                ToolApplyWatermark,
                "批量水印",
                "批量水印：复用界面中配置好的透明 PNG 水印预设（自动区分横图与竖图），批量无损加印导出，不覆盖原图。部分图片失败时 ok=false，并分别报告 outputs 与 failed 清单。",
                Schema(
                    props: new()
                    {
                        ["inputs"] = ArrayProp("string", "待加水印的图片或文件夹路径列表。", minItems: 1),
                        ["presetName"] = Prop("string", "水印预设名称（可选；留空使用当前启用预设）。"),
                        ["outputDirectory"] = Prop("string", "自定义输出目录（可选；留空沿用界面设置或原目录下“水印”文件夹）。"),
                        ["outputFormat"] = EnumProp("输出格式（可选）。", "original", "jpg", "png"),
                        ["opacity"] = NumberProp("覆盖水印不透明度（可选；允许 0.05 到 1.0）。", 0.05, 1.0)
                    },
                    required: new[] { "inputs" }),
                OutputSchema(),
                ReadOnlyHint: false,
                DestructiveHint: false,
                IdempotentHint: false,
                OpenWorldHint: false),

            new(
                ToolCreatePhotoLayout,
                "照片拼版",
                "照片拼版：将多张照片按横向、纵向、网格或等高行自动排版导出成品拼图，可沿用界面保存的水印与导出规格。",
                Schema(
                    props: new()
                    {
                        ["inputs"] = ArrayProp("string", "待拼版的照片文件或文件夹路径列表。", minItems: 1),
                        ["mode"] = EnumProp("排版模式（可选；留空沿用界面保存模式）。", "horizontal", "vertical", "grid", "justified"),
                        ["outputDirectory"] = Prop("string", "输出目录（可选；留空默认为首图所在目录下的“拼版输出”）。"),
                        ["format"] = EnumProp("导出图片格式（可选）。", "jpg", "png"),
                        ["gap"] = IntProp("照片间距像素（可选；0 到 1000）。", 0, 1000),
                        ["rows"] = IntProp("网格模式行数（可选；0 为自动，最多 2000）。", 0, 2000),
                        ["columns"] = IntProp("网格模式列数（可选；0 为自动，最多 2000）。", 0, 2000),
                        ["outputWidth"] = IntProp("成品宽度像素，0 为自动（可选；最多 16000）。", 0, 16000),
                        ["maxSizeMb"] = NumberProp("单张成品体积上限 MB（可选；0.1 到 100）。", 0.1, 100),
                        ["transparentBackground"] = Prop("boolean", "PNG 模式是否使用透明背景（可选）。"),
                        ["useSavedWatermark"] = Prop("boolean", "是否沿用拼版页保存的上下水印（默认 true）。")
                    },
                    required: new[] { "inputs" }),
                OutputSchema(),
                ReadOnlyHint: false,
                DestructiveHint: false,
                IdempotentHint: false,
                OpenWorldHint: false),

            new(
                ToolSplitLut,
                "分离 LUT",
                "分离 LUT：检查 .cube 网格尺寸，或拆解导出颜色/光影独立 LUT，支持高精度重采样（33³→65³ 等）与数值校验。",
                Schema(
                    props: new()
                    {
                        ["inputPath"] = Prop("string", ".cube 文件路径，或内置 builtin:sony-slog3-rec709 / builtin:sony-slog3-lc709。"),
                        ["action"] = EnumProp("操作类型：export（默认）或 inspect（只读检测尺寸）。", "export", "inspect"),
                        ["mode"] = EnumProp("导出模式（默认 all）。", "all", "color", "light", "original", "rebuild"),
                        ["outputPath"] = Prop("string", "输出路径：mode=all 时为目录，单模式时为 .cube 文件路径（可选，留空输出到源文件目录）。"),
                        ["colorStrength"] = IntProp("颜色强度（默认 100）。", 0, 200),
                        ["lightStrength"] = IntProp("光影强度（默认 100）。", 0, 200),
                        ["protect"] = IntProp("保护强度（默认 0）。", 0, 100),
                        ["slogConservative"] = Prop("boolean", "是否启用 S-Log 保守影调保护（默认 false）。"),
                        ["targetSize"] = IntProp("重采样目标网格尺寸（可选；2 到 256，留空保持原尺寸）。", 2, 256),
                        ["interpolation"] = EnumProp("重采样插值算法（默认 tetrahedral）。", "tetrahedral", "trilinear"),
                        ["precision"] = IntEnumProp("小数精度位数（默认 9）。", 6, 9, 15),
                        ["overwrite"] = Prop("boolean", "是否允许覆盖已有输出文件（默认 false）。")
                    },
                    required: new[] { "inputPath" }),
                OutputSchema(),
                ReadOnlyHint: false,
                DestructiveHint: true,
                IdempotentHint: false,
                OpenWorldHint: false),

            new(
                ToolConvertTimeline,
                "时间线转换",
                "时间线转换：列出本机剪映草稿，或将指定剪映草稿转换为达芬奇 Resolve 可导入 XML 与转换报告。",
                Schema(
                    props: new()
                    {
                        ["action"] = EnumProp("操作类型：list_drafts 或 convert（未提供 inputPath 时默认 list_drafts）。", "list_drafts", "convert"),
                        ["inputPath"] = Prop("string", "草稿文件夹或 draft_content.json / draft_info.json 路径（convert 模式必填）。"),
                        ["outputDirectory"] = Prop("string", "XML 输出目录（可选；留空沿用界面保存目录或草稿目录）。"),
                        ["outputTypes"] = EnumProp("输出类型（可选；留空沿用界面时间码设置）。", "audio_df", "audio_comp", "video_df")
                    },
                    required: Array.Empty<string>()),
                OutputSchema(),
                ReadOnlyHint: false,
                DestructiveHint: false,
                IdempotentHint: false,
                OpenWorldHint: false)
        };
    }

    public static McpToolCallResult? ValidateArguments(string toolName, JsonObject args)
    {
        McpToolDefinition? definition = All.FirstOrDefault(item =>
            string.Equals(item.Name, toolName, StringComparison.Ordinal));
        if (definition?.InputSchema["properties"] is not JsonObject properties) return null;

        foreach (KeyValuePair<string, JsonNode?> pair in args)
        {
            if (!properties.ContainsKey(pair.Key))
                return InvalidArgument(pair.Key, $"未知参数：{pair.Key}（工具 {toolName} 不接受该参数）。");
        }

        if (definition.InputSchema["required"] is JsonArray required)
        {
            foreach (JsonNode? item in required)
            {
                if (!TryReadString(item, out string name)) continue;
                if (!args.ContainsKey(name))
                    return InvalidArgument(name, $"缺少必填参数：{name}。");
            }
        }

        foreach (KeyValuePair<string, JsonNode?> property in properties)
        {
            if (!args.TryGetPropertyValue(property.Key, out JsonNode? value)) continue;
            if (property.Value is not JsonObject schema) continue;
            string? error = ValidateValue(property.Key, value, schema);
            if (error is not null) return InvalidArgument(property.Key, error);
        }

        return null;
    }

    private static string? ValidateValue(string parameter, JsonNode? node, JsonObject schema)
    {
        string type = schema["type"]?.GetValue<string>() ?? string.Empty;
        if (node is null) return $"参数 {parameter} 不能为 null。";

        double numeric = 0;
        string actual = string.Empty;
        switch (type)
        {
            case "string":
                if (!TryReadString(node, out actual))
                    return TypeError(parameter, type);
                break;
            case "boolean":
                if (!TryReadBool(node, out _))
                    return TypeError(parameter, type);
                break;
            case "integer":
                if (!TryReadInt(node, out int integer))
                    return TypeError(parameter, type);
                numeric = integer;
                actual = integer.ToString(CultureInfo.InvariantCulture);
                break;
            case "number":
                if (!TryReadDouble(node, out double number))
                    return TypeError(parameter, type);
                numeric = number;
                actual = number.ToString("0.########", CultureInfo.InvariantCulture);
                break;
            case "array":
                if (node is not JsonArray array)
                    return TypeError(parameter, type);
                if (schema["minItems"] is JsonNode minItemsNode && TryReadInt(minItemsNode, out int minItems)
                    && array.Count < minItems)
                    return $"参数 {parameter} 至少需要 {minItems} 项，实际 {array.Count} 项。";
                if (schema["maxItems"] is JsonNode maxItemsNode && TryReadInt(maxItemsNode, out int maxItems)
                    && array.Count > maxItems)
                    return $"参数 {parameter} 最多允许 {maxItems} 项，实际 {array.Count} 项。";
                if (schema["items"] is JsonObject itemSchema)
                {
                    for (int index = 0; index < array.Count; index++)
                    {
                        string? itemError = ValidateValue($"{parameter}[{index}]", array[index], itemSchema);
                        if (itemError is not null) return itemError;
                    }
                }
                return null;
            default:
                return null;
        }

        if (schema["enum"] is JsonArray allowed)
        {
            bool matched = false;
            var labels = new List<string>();
            foreach (JsonNode? option in allowed)
            {
                string label;
                if (type == "integer")
                {
                    if (!TryReadInt(option, out int optionInt)) continue;
                    label = optionInt.ToString(CultureInfo.InvariantCulture);
                    if (numeric == optionInt) matched = true;
                }
                else if (type == "number")
                {
                    if (!TryReadDouble(option, out double optionNumber)) continue;
                    label = optionNumber.ToString("0.########", CultureInfo.InvariantCulture);
                    if (numeric == optionNumber) matched = true;
                }
                else
                {
                    if (!TryReadString(option, out label)) continue;
                    if (string.Equals(label, actual, StringComparison.Ordinal)) matched = true;
                }
                labels.Add(label);
            }
            if (!matched)
                return $"参数 {parameter} 值无效：{actual}（可用：{string.Join(" / ", labels)}）。";
        }

        double minimum = 0;
        double maximum = 0;
        bool hasMinimum = schema["minimum"] is JsonNode minimumNode && TryReadDouble(minimumNode, out minimum);
        bool hasMaximum = schema["maximum"] is JsonNode maximumNode && TryReadDouble(maximumNode, out maximum);
        if ((hasMinimum && numeric < minimum) || (hasMaximum && numeric > maximum))
        {
            string range = hasMinimum && hasMaximum
                ? $"{minimum.ToString("0.########", CultureInfo.InvariantCulture)} 到 {maximum.ToString("0.########", CultureInfo.InvariantCulture)}"
                : hasMinimum
                    ? $"不小于 {minimum.ToString("0.########", CultureInfo.InvariantCulture)}"
                    : $"不大于 {maximum.ToString("0.########", CultureInfo.InvariantCulture)}";
            return $"参数 {parameter} 超出范围：{actual}（允许 {range}）。";
        }

        return null;
    }

    private static string TypeError(string parameter, string type)
    {
        string label = type switch
        {
            "string" => "字符串（string）",
            "boolean" => "布尔值（boolean）",
            "integer" => "整数（integer）",
            "number" => "数值（number）",
            "array" => "数组（array）",
            _ => type
        };
        return $"参数 {parameter} 类型错误：需要{label}。";
    }

    private static McpToolCallResult InvalidArgument(string parameter, string message) => new(false, new JsonObject
    {
        ["ok"] = false,
        ["errorCode"] = McpErrorCodes.InvalidArgument,
        ["parameter"] = parameter,
        ["message"] = message
    });

    private static JsonObject Schema(Dictionary<string, JsonObject> props, string[] required)
    {
        var propertiesObj = new JsonObject();
        foreach (KeyValuePair<string, JsonObject> pair in props)
            propertiesObj[pair.Key] = pair.Value;

        var reqArr = new JsonArray();
        foreach (string item in required) reqArr.Add(item);

        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = propertiesObj,
            ["required"] = reqArr,
            ["additionalProperties"] = false
        };
    }

    private static JsonObject OutputSchema()
    {
        var required = new JsonArray();
        required.Add("ok");
        var missingRequired = new JsonArray();
        missingRequired.Add("id");
        missingRequired.Add("shortName");
        missingRequired.Add("displayName");
        missingRequired.Add("impact");
        missingRequired.Add("recordedPath");
        var missingProperties = new JsonObject
        {
            ["id"] = new JsonObject { ["type"] = "string" },
            ["shortName"] = new JsonObject { ["type"] = "string" },
            ["displayName"] = new JsonObject { ["type"] = "string" },
            ["impact"] = new JsonObject { ["type"] = "string" },
            ["recordedPath"] = new JsonObject { ["type"] = new JsonArray { "string", "null" } }
        };
        var properties = new JsonObject
        {
            ["ok"] = new JsonObject { ["type"] = "boolean", ["description"] = "工具是否完整成功；部分成功为 false。" },
            ["tool"] = new JsonObject { ["type"] = "string" },
            ["errorCode"] = new JsonObject { ["type"] = "string", ["description"] = "失败时的机器可读错误码。" },
            ["parameter"] = new JsonObject { ["type"] = "string", ["description"] = "INVALID_ARGUMENT 时出错的参数名。" },
            ["message"] = new JsonObject { ["type"] = "string" },
            ["missingTools"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = missingProperties,
                    ["required"] = missingRequired,
                    ["additionalProperties"] = false
                }
            }
        };
        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = required,
            ["additionalProperties"] = true
        };
    }

    private static JsonObject Prop(string type, string description) => new()
    {
        ["type"] = type,
        ["description"] = description
    };

    private static JsonObject IntProp(string description, int? minimum = null, int? maximum = null)
    {
        var schema = Prop("integer", description);
        if (minimum.HasValue) schema["minimum"] = minimum.Value;
        if (maximum.HasValue) schema["maximum"] = maximum.Value;
        return schema;
    }

    private static JsonObject NumberProp(string description, double minimum, double maximum) => new()
    {
        ["type"] = "number",
        ["description"] = description,
        ["minimum"] = minimum,
        ["maximum"] = maximum
    };

    private static JsonObject EnumProp(string description, params string[] values)
    {
        var arr = new JsonArray();
        foreach (string value in values) arr.Add(value);
        return new JsonObject
        {
            ["type"] = "string",
            ["description"] = description,
            ["enum"] = arr
        };
    }

    private static JsonObject IntEnumProp(string description, params int[] values)
    {
        var arr = new JsonArray();
        foreach (int value in values) arr.Add(value);
        return new JsonObject
        {
            ["type"] = "integer",
            ["description"] = description,
            ["enum"] = arr
        };
    }

    private static JsonObject ArrayProp(string itemType, string description, int minItems = 0)
    {
        var schema = new JsonObject
        {
            ["type"] = "array",
            ["description"] = description,
            ["items"] = new JsonObject { ["type"] = itemType }
        };
        if (minItems > 0) schema["minItems"] = minItems;
        return schema;
    }

    private static bool TryReadString(JsonNode? node, out string value)
    {
        value = string.Empty;
        if (node is not JsonValue jsonValue) return false;
        if (jsonValue.TryGetValue(out string? parsed) && parsed is not null)
        {
            value = parsed;
            return true;
        }
        return false;
    }

    private static bool TryReadBool(JsonNode? node, out bool value)
    {
        value = false;
        return node is JsonValue jsonValue && jsonValue.TryGetValue(out value);
    }

    private static bool TryReadInt(JsonNode? node, out int value)
    {
        value = 0;
        if (node is not JsonValue jsonValue) return false;
        if (jsonValue.TryGetValue(out value)) return true;
        if (jsonValue.TryGetValue(out long longValue) && longValue >= int.MinValue && longValue <= int.MaxValue)
        {
            value = (int)longValue;
            return true;
        }
        if (jsonValue.TryGetValue(out double doubleValue) && double.IsFinite(doubleValue)
            && doubleValue == Math.Truncate(doubleValue) && doubleValue >= int.MinValue && doubleValue <= int.MaxValue)
        {
            value = (int)doubleValue;
            return true;
        }
        if (jsonValue.TryGetValue(out decimal decimalValue) && decimalValue == decimal.Truncate(decimalValue)
            && decimalValue >= int.MinValue && decimalValue <= int.MaxValue)
        {
            value = (int)decimalValue;
            return true;
        }
        return false;
    }

    private static bool TryReadDouble(JsonNode? node, out double value)
    {
        value = 0;
        if (node is not JsonValue jsonValue) return false;
        if (jsonValue.TryGetValue(out value) && double.IsFinite(value)) return true;
        if (jsonValue.TryGetValue(out int intValue)) { value = intValue; return true; }
        if (jsonValue.TryGetValue(out long longValue)) { value = longValue; return double.IsFinite(value); }
        if (jsonValue.TryGetValue(out decimal decimalValue)) { value = (double)decimalValue; return double.IsFinite(value); }
        return false;
    }
}
