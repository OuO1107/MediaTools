use serde_json::{Map, Value, json};

pub const TOOL_GET_INGEST_STATUS: &str = "get_ingest_status";
pub const TOOL_CONVERT_FORMAT: &str = "convert_format";
pub const TOOL_SORT_MEDIA: &str = "sort_media";
pub const TOOL_UNDO_SORT: &str = "undo_sort";
pub const TOOL_PARSE_MEDIA: &str = "parse_media";
pub const TOOL_APPLY_WATERMARK: &str = "apply_watermark";
pub const TOOL_CREATE_PHOTO_LAYOUT: &str = "create_photo_layout";
pub const TOOL_SPLIT_LUT: &str = "split_lut";
pub const TOOL_CONVERT_TIMELINE: &str = "convert_timeline";

fn schema(props: Value, required: &[&str]) -> Value {
    json!({
        "type": "object",
        "properties": props,
        "required": required,
        "additionalProperties": false
    })
}

fn output_schema() -> Value {
    json!({
        "type": "object",
        "properties": {
            "ok": { "type": "boolean", "description": "工具是否完整成功；部分成功为 false。" },
            "tool": { "type": "string" },
            "errorCode": { "type": "string", "description": "失败时的机器可读错误码。" },
            "parameter": { "type": "string", "description": "INVALID_ARGUMENT 时出错的参数名。" },
            "message": { "type": "string" },
            "missingTools": {
                "type": "array",
                "items": {
                    "type": "object",
                    "properties": {
                        "id": { "type": "string" },
                        "shortName": { "type": "string" },
                        "displayName": { "type": "string" },
                        "impact": { "type": "string" },
                        "recordedPath": { "type": ["string", "null"] }
                    },
                    "required": ["id", "shortName", "displayName", "impact", "recordedPath"],
                    "additionalProperties": false
                }
            }
        },
        "required": ["ok"],
        "additionalProperties": true
    })
}

fn prop(kind: &str, description: &str) -> Value {
    json!({ "type": kind, "description": description })
}

fn int_prop(description: &str, min: Option<i64>, max: Option<i64>) -> Value {
    let mut m = Map::new();
    m.insert("type".into(), json!("integer"));
    m.insert("description".into(), json!(description));
    if let Some(v) = min {
        m.insert("minimum".into(), json!(v));
    }
    if let Some(v) = max {
        m.insert("maximum".into(), json!(v));
    }
    Value::Object(m)
}

fn number_prop(description: &str, min: f64, max: f64) -> Value {
    json!({ "type": "number", "description": description, "minimum": min, "maximum": max })
}

fn enum_prop(description: &str, values: &[&str]) -> Value {
    json!({ "type": "string", "description": description, "enum": values })
}

fn int_enum_prop(description: &str, values: &[i64]) -> Value {
    json!({ "type": "integer", "description": description, "enum": values })
}

fn array_prop(item_type: &str, description: &str, min_items: i64) -> Value {
    let mut v = json!({
        "type": "array",
        "description": description,
        "items": { "type": item_type }
    });
    if min_items > 0 {
        v["minItems"] = json!(min_items);
    }
    v
}

pub fn tool_definitions() -> Vec<Value> {
    let out = output_schema();
    vec![
        json!({
            "name": TOOL_GET_INGEST_STATUS,
            "title": "收卡状态与工具体检",
            "description": "查询收卡台当前可移动存储卡、默认收卡根目录容量，以及外部工具（ffmpeg/ffprobe/方向模型/MPV/ONNX）就绪状态。",
            "inputSchema": schema(json!({
                "includeToolsStatus": prop("boolean", "是否返回外部工具就绪与缺失影响清单（默认 true）。")
            }), &[]),
            "outputSchema": out,
            "readOnlyHint": true,
            "destructiveHint": false,
            "idempotentHint": true,
            "openWorldHint": false
        }),
        json!({
            "name": TOOL_CONVERT_FORMAT,
            "title": "聚合格式转换",
            "description": "聚合格式转换（无损优先）：支持音频 MP3/WAV/FLAC/AAC/OGG、视频 MP4/MOV/MKV/WebM 及提取音频、图片 JPG/PNG/WebP、加密音乐（网易云/QQ/酷狗/酷我）原样还原。原文件不动，同名自动加后缀。",
            "inputSchema": schema(json!({
                "inputs": array_prop("string", "待转换的文件或文件夹路径列表（支持整文件夹递归扫描）。", 1),
                "target": enum_prop("目标格式 ID（可选；留空按无损优先自动选择）。", &[
                    "flac", "wav", "mp3", "aac", "ogg",
                    "mkv", "mp4", "mov", "webm",
                    "extract:flac", "extract:wav", "extract:mp3", "extract:aac", "extract:ogg",
                    "png", "webp-lossless", "webp", "jpg", "restore"
                ]),
                "outputDirectory": prop("string", "自定义输出目录（可选；留空沿用界面已保存目录，再空则输出到原文件目录）。")
            }), &["inputs"]),
            "outputSchema": out,
            "readOnlyHint": false,
            "destructiveHint": false,
            "idempotentHint": false,
            "openWorldHint": false
        }),
        json!({
            "name": TOOL_SORT_MEDIA,
            "title": "素材整理",
            "description": "素材整理：按后缀或横竖方向（快速 / ONNX 准确模式）预览或执行归类整理。默认 dryRun=true 仅预览规划；只有用户确认规划后才能传 dryRun=false。AI 调用强制关闭“核验后删除原件”，绝不继承界面开关，也不会删除原件。",
            "inputSchema": schema(json!({
                "directory": prop("string", "待整理素材文件夹路径（可选；留空沿用界面上次记忆的目录）。"),
                "mode": enum_prop("整理模式（可选；留空沿用界面当前设置）。", &["extension", "orientation_fast", "orientation_accurate"]),
                "dryRun": prop("boolean", "是否仅预览规划而不移动文件（默认 true）。必须先向用户报告规划，用户确认后才可传 false。"),
                "groupMode": int_prop("按后缀分组方式：0=按扩展名，1=按大类，2=视频图片分开（可选）。", Some(0), Some(2)),
                "fixWrongRotation": prop("boolean", "准确模式下是否原位修正错误旋转标记（可选）。")
            }), &[]),
            "outputSchema": out,
            "readOnlyHint": false,
            "destructiveHint": true,
            "idempotentHint": false,
            "openWorldHint": false
        }),
        json!({
            "name": TOOL_UNDO_SORT,
            "title": "撤销上一批整理",
            "description": "撤销最近一批整理，复用界面“一键撤销”的清单校验与逐项跳过机制。未传 manifestPath 时撤销设置中记录的上一次整理。原位置已有文件、目标已不存在等冲突项逐项跳过并报告，不覆盖、不删除冲突文件。",
            "inputSchema": schema(json!({
                "manifestPath": prop("string", "sort_media 返回的 manifestPath / undoRecordPath（可选；留空使用设置中记录的上一批整理）。")
            }), &[]),
            "outputSchema": out,
            "readOnlyHint": false,
            "destructiveHint": true,
            "idempotentHint": false,
            "openWorldHint": false
        }),
        json!({
            "name": TOOL_PARSE_MEDIA,
            "title": "媒体链接解析",
            "description": "媒体解析：按指定解析源（parse-video 本地引擎或 flyparse 账号通道）解析平台分享链接获取标题、清晰度与直链，可选直接下载到本地。",
            "inputSchema": schema(json!({
                "url": prop("string", "待解析的 http/https 链接或含链接的分享文本。"),
                "source": enum_prop("解析源（可选；留空沿用解析页当前已选源，不做跨源自动切换）。", &["parse-video", "flyparse"]),
                "download": prop("boolean", "是否自动下载选定清晰度条目（默认 false，仅解析直链）。"),
                "downloadDirectory": prop("string", "下载目录（可选；留空沿用解析页保存的目录）。"),
                "qualityIndex": int_prop("多清晰度条目下标，0 为最高清晰度（默认 0）。", Some(0), None)
            }), &["url"]),
            "outputSchema": out,
            "readOnlyHint": false,
            "destructiveHint": false,
            "idempotentHint": false,
            "openWorldHint": true
        }),
        json!({
            "name": TOOL_APPLY_WATERMARK,
            "title": "批量水印",
            "description": "批量水印：复用界面中配置好的透明 PNG 水印预设（自动区分横图与竖图），批量无损加印导出，不覆盖原图。部分图片失败时 ok=false，并分别报告 outputs 与 failed 清单。",
            "inputSchema": schema(json!({
                "inputs": array_prop("string", "待加水印的图片或文件夹路径列表。", 1),
                "presetName": prop("string", "水印预设名称（可选；留空使用当前启用预设）。"),
                "outputDirectory": prop("string", "自定义输出目录（可选；留空沿用界面设置或原目录下“水印”文件夹）。"),
                "outputFormat": enum_prop("输出格式（可选）。", &["original", "jpg", "png"]),
                "opacity": number_prop("覆盖水印不透明度（可选；允许 0.05 到 1.0）。", 0.05, 1.0)
            }), &["inputs"]),
            "outputSchema": out,
            "readOnlyHint": false,
            "destructiveHint": false,
            "idempotentHint": false,
            "openWorldHint": false
        }),
        json!({
            "name": TOOL_CREATE_PHOTO_LAYOUT,
            "title": "照片拼版",
            "description": "照片拼版：将多张照片按横向、纵向、网格或等高行自动排版导出成品拼图，可沿用界面保存的水印与导出规格。",
            "inputSchema": schema(json!({
                "inputs": array_prop("string", "待拼版的照片文件或文件夹路径列表。", 1),
                "mode": enum_prop("排版模式（可选；留空沿用界面保存模式）。", &["horizontal", "vertical", "grid", "justified"]),
                "outputDirectory": prop("string", "输出目录（可选；留空默认为首图所在目录下的“拼版输出”）。"),
                "format": enum_prop("导出图片格式（可选）。", &["jpg", "png"]),
                "gap": int_prop("照片间距像素（可选；0 到 1000）。", Some(0), Some(1000)),
                "rows": int_prop("网格模式行数（可选；0 为自动，最多 2000）。", Some(0), Some(2000)),
                "columns": int_prop("网格模式列数（可选；0 为自动，最多 2000）。", Some(0), Some(2000)),
                "outputWidth": int_prop("成品宽度像素，0 为自动（可选；最多 16000）。", Some(0), Some(16000)),
                "maxSizeMb": number_prop("单张成品体积上限 MB（可选；0.1 到 100）。", 0.1, 100.0),
                "transparentBackground": prop("boolean", "PNG 模式是否使用透明背景（可选）。"),
                "useSavedWatermark": prop("boolean", "是否沿用拼版页保存的上下水印（默认 true）。")
            }), &["inputs"]),
            "outputSchema": out,
            "readOnlyHint": false,
            "destructiveHint": false,
            "idempotentHint": false,
            "openWorldHint": false
        }),
        json!({
            "name": TOOL_SPLIT_LUT,
            "title": "分离 LUT",
            "description": "分离 LUT：检查 .cube 网格尺寸，或拆解导出颜色/光影独立 LUT，支持高精度重采样（33³→65³ 等）与数值校验。",
            "inputSchema": schema(json!({
                "inputPath": prop("string", ".cube 文件路径，或内置 builtin:sony-slog3-rec709 / builtin:sony-slog3-lc709。"),
                "action": enum_prop("操作类型：export（默认）或 inspect（只读检测尺寸）。", &["export", "inspect"]),
                "mode": enum_prop("导出模式（默认 all）。", &["all", "color", "light", "original", "rebuild"]),
                "outputPath": prop("string", "输出路径：mode=all 时为目录，单模式时为 .cube 文件路径（可选，留空输出到源文件目录）。"),
                "colorStrength": int_prop("颜色强度（默认 100）。", Some(0), Some(200)),
                "lightStrength": int_prop("光影强度（默认 100）。", Some(0), Some(200)),
                "protect": int_prop("保护强度（默认 0）。", Some(0), Some(100)),
                "slogConservative": prop("boolean", "是否启用 S-Log 保守影调保护（默认 false）。"),
                "targetSize": int_prop("重采样目标网格尺寸（可选；2 到 256，留空保持原尺寸）。", Some(2), Some(256)),
                "interpolation": enum_prop("重采样插值算法（默认 tetrahedral）。", &["tetrahedral", "trilinear"]),
                "precision": int_enum_prop("小数精度位数（默认 9）。", &[6, 9, 15]),
                "overwrite": prop("boolean", "是否允许覆盖已有输出文件（默认 false）。")
            }), &["inputPath"]),
            "outputSchema": out,
            "readOnlyHint": false,
            "destructiveHint": true,
            "idempotentHint": false,
            "openWorldHint": false
        }),
        json!({
            "name": TOOL_CONVERT_TIMELINE,
            "title": "时间线转换",
            "description": "时间线转换：列出本机剪映草稿，或将指定剪映草稿转换为达芬奇 Resolve 可导入 XML 与转换报告。",
            "inputSchema": schema(json!({
                "action": enum_prop("操作类型：list_drafts 或 convert（未提供 inputPath 时默认 list_drafts）。", &["list_drafts", "convert"]),
                "inputPath": prop("string", "草稿文件夹或 draft_content.json / draft_info.json 路径（convert 模式必填）。"),
                "outputDirectory": prop("string", "XML 输出目录（可选；留空沿用界面保存目录或草稿目录）。"),
                "outputTypes": enum_prop("输出类型（可选；留空沿用界面时间码设置）。", &["audio_df", "audio_comp", "video_df"])
            }), &[]),
            "outputSchema": out,
            "readOnlyHint": false,
            "destructiveHint": false,
            "idempotentHint": false,
            "openWorldHint": false
        }),
    ]
}

pub fn serialize_definitions() -> Value {
    Value::Array(tool_definitions())
}

pub fn error_codes() -> Value {
    json!({
        "settingsUnreadable": "SETTINGS_UNREADABLE",
        "aiAccessDisabled": "AI_ACCESS_DISABLED",
        "unknownTool": "UNKNOWN_TOOL",
        "invalidArgument": "INVALID_ARGUMENT",
        "cancelled": "CANCELLED",
        "toolException": "TOOL_EXCEPTION",
        "noSupportedFiles": "NO_SUPPORTED_FILES",
        "missingTools": "MISSING_TOOLS",
        "directoryNotFound": "DIRECTORY_NOT_FOUND",
        "fileNotFound": "FILE_NOT_FOUND",
        "draftRootNotFound": "DRAFT_ROOT_NOT_FOUND",
        "invalidUrl": "INVALID_URL",
        "authRequired": "AUTH_REQUIRED",
        "parseFailed": "PARSE_FAILED",
        "presetNotFound": "PRESET_NOT_FOUND",
        "presetSlotMissing": "PRESET_SLOT_MISSING",
        "pngSizeLimitExceeded": "PNG_SIZE_LIMIT_EXCEEDED",
        "exportFailed": "EXPORT_FAILED",
        "noSortRecord": "NO_SORT_RECORD",
        "undoNotAvailable": "UNDO_NOT_AVAILABLE",
        "undoFailed": "UNDO_FAILED"
    })
}
