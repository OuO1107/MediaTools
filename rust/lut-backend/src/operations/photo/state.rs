use super::model::*;
use super::model::value as encode;
use crate::ProcessingError;
use serde::{Deserialize, Serialize};
use serde_json::{json, Map, Value};
use std::fs;
use std::io::Write as _;
use std::path::Path;

fn camelize_keys(value: Value) -> Value {
    match value {
        Value::Object(map) => {
            let mut output = Map::new();
            for (key, item) in map {
                let mut chars = key.chars();
                let normalized = match chars.next() {
                    Some(first) => first.to_ascii_lowercase().to_string() + chars.as_str(),
                    None => String::new(),
                };
                output.insert(normalized, camelize_keys(item));
            }
            Value::Object(output)
        }
        Value::Array(items) => Value::Array(items.into_iter().map(camelize_keys).collect()),
        other => other,
    }
}

fn get_value<'a>(map: &'a Map<String, Value>, name: &str) -> Option<&'a Value> {
    map.get(name).or_else(|| map.iter().find(|(key, _)| key.eq_ignore_ascii_case(name)).map(|(_, value)| value))
}

fn number_field(map: &Map<String, Value>, name: &str) -> Result<f64, String> {
    match get_value(map, name) {
        None | Some(Value::Null) => Ok(0.0),
        Some(Value::Number(number)) => number.as_f64().ok_or_else(|| format!("invalid number {name}")),
        Some(Value::String(text)) => text.parse::<f64>().map_err(|_| format!("invalid number {name}")),
        _ => Err(format!("invalid number {name}")),
    }
}
fn int_field(map: &Map<String, Value>, name: &str, default: i32) -> Result<i32, String> {
    match get_value(map, name) {
        None | Some(Value::Null) => Ok(default),
        Some(Value::Number(number)) => number
            .as_i64()
            .or_else(|| number.as_f64().map(|v| v as i64))
            .map(|v| v as i32)
            .ok_or_else(|| format!("invalid integer {name}")),
        _ => Err(format!("invalid integer {name}")),
    }
}
fn bool_field(map: &Map<String, Value>, name: &str, default: bool) -> Result<bool, String> {
    match get_value(map, name) {
        None | Some(Value::Null) => Ok(default),
        Some(Value::Bool(value)) => Ok(*value),
        _ => Err(format!("invalid boolean {name}")),
    }
}
fn text_field(map: &Map<String, Value>, name: &str, default: &str) -> Result<String, String> {
    match get_value(map, name) {
        None | Some(Value::Null) => Ok(default.to_owned()),
        Some(Value::String(text)) => Ok(text.clone()),
        _ => Err(format!("invalid string {name}")),
    }
}

fn photo_from_map(map: &Map<String, Value>) -> Result<Photo, String> {
    Ok(Photo {
        id: text_field(map, "Id", "")?,
        source_path: text_field(map, "SourcePath", "")?,
        x: number_field(map, "X")?,
        y: number_field(map, "Y")?,
        width: number_field(map, "Width")?,
        height: number_field(map, "Height")?,
        pixel_width: int_field(map, "PixelWidth", 0)?,
        pixel_height: int_field(map, "PixelHeight", 0)?,
        crop_aspect_ratio: number_field(map, "CropAspectRatio")?,
        image_scale: match get_value(map, "ImageScale") {
            None | Some(Value::Null) => 1.0,
            _ => number_field(map, "ImageScale")?,
        },
        image_offset_x: number_field(map, "ImageOffsetX")?,
        image_offset_y: number_field(map, "ImageOffsetY")?,
        rotation_degrees: number_field(map, "RotationDegrees")?,
    })
}

fn valid_any_guid(value: &str) -> bool {
    normalize_guid(value).len() == 32
}

fn photo_to_file_value(photo: &Photo) -> Value {
    json!({
        "Id": photo.id,
        "SourcePath": photo.source_path,
        "X": photo.x,
        "Y": photo.y,
        "Width": photo.width,
        "Height": photo.height,
        "PixelWidth": photo.pixel_width,
        "PixelHeight": photo.pixel_height,
        "CropAspectRatio": photo.crop_aspect_ratio,
        "ImageScale": photo.image_scale,
        "ImageOffsetX": photo.image_offset_x,
        "ImageOffsetY": photo.image_offset_y,
        "RotationDegrees": photo.rotation_degrees,
    })
}
fn layout_to_file_value(layout: &ModeState) -> Value {
    json!({
        "Mode": layout.mode,
        "Portrait": layout.portrait,
        "Gap": layout.gap,
        "Rows": layout.rows,
        "Columns": layout.columns,
    })
}

fn ensure_parent(path: &str) -> Result<std::path::PathBuf, ProcessingError> {
    let path_obj = Path::new(path);
    let parent = path_obj.parent().map(|p| p.to_path_buf()).unwrap_or_default();
    if parent.as_os_str().is_empty() {
        return Err(failure("照片拼版状态保存路径无效。"));
    }
    fs::create_dir_all(&parent).map_err(|error| failure(error.to_string()))?;
    Ok(parent)
}

fn write_atomic_text(path: &str, text: &str) -> Result<(), ProcessingError> {
    ensure_parent(path)?;
    let temporary = format!("{path}.tmp");
    let result = (|| -> Result<(), ProcessingError> {
        {
            let mut file = fs::File::create(&temporary).map_err(|error| failure(error.to_string()))?;
            file.write_all(text.as_bytes())
                .map_err(|error| failure(error.to_string()))?;
        }
        fs::rename(&temporary, path).map_err(|error| failure(error.to_string()))?;
        Ok(())
    })();
    if result.is_err() && Path::new(&temporary).exists() {
        let _ = fs::remove_file(&temporary);
    }
    result
}

fn read_limited(path: &str, maximum: u64) -> Result<Option<String>, String> {
    if !Path::new(path).exists() {
        return Ok(None);
    }
    let metadata = fs::metadata(path).map_err(|error| error.to_string())?;
    if metadata.len() > maximum {
        return Err("照片拼版状态文件超过安全大小限制。".to_owned());
    }
    fs::read_to_string(path).map(Some).map_err(|error| error.to_string())
}

// ---------- generic raw JSON store ----------

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ReadRequest {
    path: String,
    maximum_bytes: i64,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ReadResponse {
    state: String,
    content: String,
    error: String,
}
pub(crate) fn json_read(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: ReadRequest = parse(payload)?;
    if !Path::new(&request.path).exists() {
        return encode(ReadResponse {
            state: "missing".to_owned(),
            content: String::new(),
            error: String::new(),
        });
    }
    match read_limited(&request.path, request.maximum_bytes.max(0) as u64) {
        Ok(Some(content)) => encode(ReadResponse {
            state: "ok".to_owned(),
            content,
            error: String::new(),
        }),
        Ok(None) => encode(ReadResponse {
            state: "missing".to_owned(),
            content: String::new(),
            error: String::new(),
        }),
        Err(error) if error == "照片拼版状态文件超过安全大小限制。" => encode(ReadResponse {
            state: "tooLarge".to_owned(),
            content: String::new(),
            error,
        }),
        Err(error) => encode(ReadResponse {
            state: "error".to_owned(),
            content: String::new(),
            error,
        }),
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SaveRequest {
    path: String,
    content: String,
}
pub(crate) fn json_save(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: SaveRequest = parse(payload)?;
    write_atomic_text(&request.path, &request.content)?;
    encode(json!({}))
}

// ---------- test-root isolation check ----------

pub(crate) fn is_within_test_root(path: &str, test_root: &str) -> bool {
    if test_root.trim().is_empty() || path.trim().is_empty() {
        return false;
    }
    let full = match normalize_full(path) {
        Ok(value) => trim_ending_separator(&value),
        Err(_) => return false,
    };
    let root = match normalize_full(test_root) {
        Ok(value) => trim_ending_separator(&value),
        Err(_) => return false,
    };
    let prefix = format!("{root}\\");
    if full.len() <= root.len()
        || !full
            .get(..prefix.len())
            .map(|head| head.eq_ignore_ascii_case(&prefix))
            .unwrap_or(false)
    {
        return false;
    }
    let mut cursor = Some(full.clone());
    loop {
        let Some(current) = cursor.clone() else { return false };
        if current.eq_ignore_ascii_case(&root) {
            break;
        }
        if Path::new(&current).exists() {
            if let Ok(metadata) = fs::symlink_metadata(&current) {
                use std::os::windows::fs::MetadataExt;
                if metadata.file_attributes() & 0x400 != 0 {
                    return false;
                }
            }
        }
        let parent = parent_path(&current);
        if parent.is_empty() || parent.eq_ignore_ascii_case(&current) {
            cursor = None;
            break;
        }
        cursor = Some(parent);
    }
    let Some(last) = cursor else { return false };
    if !last.eq_ignore_ascii_case(&root) {
        return false;
    }
    match fs::symlink_metadata(&root) {
        Ok(metadata) => {
            use std::os::windows::fs::MetadataExt;
            (metadata.file_attributes() & 0x400) == 0
        }
        Err(_) => false,
    }
}

fn isolated_violation(test_root: &Option<String>, paths: &[&str]) -> bool {
    match test_root {
        None => false,
        Some(root) => paths.iter().any(|path| !is_within_test_root(path, root)),
    }
}

// ---------- photo layout state ----------

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct StatePathsRequest {
    directory: String,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct StatePathsResponse {
    state_path: String,
    watermark_state_path: String,
    export_settings_path: String,
    orientation_state_path: String,
}
pub(crate) fn state_paths(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: StatePathsRequest = parse(payload)?;
    let root = trim_ending_separator(&request.directory);
    encode(StatePathsResponse {
        state_path: combine(&root, "photo-layout.json"),
        watermark_state_path: combine(&root, "photo-layout-watermark.json"),
        export_settings_path: combine(&root, "photo-layout-export-settings.json"),
        orientation_state_path: combine(&root, "photo-layout-orientation.json"),
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct PathRequest {
    path: String,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct LayoutResponse {
    state: ModeState,
    warning: String,
}
fn normalize_layout(mut state: ModeState) -> ModeState {
    if !(0..=3).contains(&state.mode) {
        state.mode = 0;
    }
    state.gap = state.gap.clamp(0, 1000);
    state.rows = state.rows.clamp(0, 2000);
    state.columns = state.columns.clamp(0, 2000);
    state
}
pub(crate) fn load_layout(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: PathRequest = parse(payload)?;
    match read_limited(&request.path, 1024) {
        Ok(None) => encode(LayoutResponse {
            state: ModeState::default(),
            warning: String::new(),
        }),
        Ok(Some(text)) => match serde_json::from_str::<Value>(&text) {
            Ok(value) => {
                let parsed = if let Some(number) = value.as_i64() {
                    ModeState {
                        mode: number as i32,
                        ..ModeState::default()
                    }
                } else if let Some(map) = value.as_object() {
                    let mode = int_field(map, "Mode", 0).unwrap_or(0);
                    let portrait = bool_field(map, "Portrait", false).unwrap_or(false);
                    let gap = int_field(map, "Gap", 0).unwrap_or(0);
                    let rows = int_field(map, "Rows", 0).unwrap_or(0);
                    let columns = int_field(map, "Columns", 0).unwrap_or(0);
                    ModeState { mode, portrait, gap, rows, columns }
                } else {
                    return encode(LayoutResponse {
                        state: ModeState::default(),
                        warning: format!("拼版设置读取失败：{}", "invalid layout state"),
                    });
                };
                encode(LayoutResponse {
                    state: normalize_layout(parsed),
                    warning: String::new(),
                })
            }
            Err(error) => encode(LayoutResponse {
                state: ModeState::default(),
                warning: format!("拼版设置读取失败：{error}"),
            }),
        },
        Err(error) => encode(LayoutResponse {
            state: ModeState::default(),
            warning: format!("拼版设置读取失败：{error}"),
        }),
    }
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct PhotosResponse {
    photos: Vec<Photo>,
    warning: String,
}
pub(crate) fn load_photos(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: PathRequest = parse(payload)?;
    match read_limited(&request.path, 32 * 1024 * 1024) {
        Ok(None) => encode(PhotosResponse {
            photos: Vec::new(),
            warning: String::new(),
        }),
        Ok(Some(text)) => match serde_json::from_str::<Value>(&text) {
            Ok(Value::Null) => encode(PhotosResponse {
                photos: Vec::new(),
                warning: String::new(),
            }),
            Ok(Value::Array(items)) => {
                let mut photos = Vec::new();
                let mut seen: Vec<String> = Vec::new();
                for item in items {
                    let Some(object) = item.as_object() else {
                        if item.is_null() {
                            continue;
                        }
                        return encode(PhotosResponse {
                            photos: Vec::new(),
                            warning: format!("画布状态读取失败：{}", "invalid photo item"),
                        });
                    };
                    let photo = match photo_from_map(object) {
                        Ok(photo) => photo,
                        Err(error) => {
                            return encode(PhotosResponse {
                                photos: Vec::new(),
                                warning: format!("画布状态读取失败：{error}"),
                            })
                        }
                    };
                    if !valid_any_guid(&photo.id) {
                        return encode(PhotosResponse {
                            photos: Vec::new(),
                            warning: format!("画布状态读取失败：{}", "invalid photo id"),
                        });
                    }
                    let key = normalize_guid(&photo.id);
                    if key.bytes().all(|b| b == b'0')
                        || photo.source_path.trim().is_empty()
                        || photo.pixel_width <= 0
                        || photo.pixel_height <= 0
                    {
                        continue;
                    }
                    if seen.iter().any(|existing| existing == &key) {
                        continue;
                    }
                    seen.push(key);
                    photos.push(photo);
                }
                encode(PhotosResponse {
                    photos,
                    warning: String::new(),
                })
            }
            Ok(_) => encode(PhotosResponse {
                photos: Vec::new(),
                warning: format!("画布状态读取失败：{}", "invalid photo array"),
            }),
            Err(error) => encode(PhotosResponse {
                photos: Vec::new(),
                warning: format!("画布状态读取失败：{error}"),
            }),
        },
        Err(error) => encode(PhotosResponse {
            photos: Vec::new(),
            warning: format!("画布状态读取失败：{error}"),
        }),
    }
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct WatermarkResponse {
    watermark: PhotoWatermarkState,
    warning: String,
}
pub(crate) fn load_watermark(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: PathRequest = parse(payload)?;
    match read_limited(&request.path, 1024 * 1024) {
        Ok(None) => encode(WatermarkResponse {
            watermark: PhotoWatermarkState::default(),
            warning: String::new(),
        }),
        Ok(Some(text)) => match serde_json::from_str::<Value>(&text) {
            Ok(Value::Null) => {
                let mut mark = PhotoWatermarkState::default();
                mark.normalize();
                encode(WatermarkResponse {
                    watermark: mark,
                    warning: String::new(),
                })
            }
            Ok(value) => {
                let object = camelize_keys(value);
                match serde_json::from_value::<PhotoWatermarkState>(object) {
                    Ok(mut mark) => {
                        mark.normalize();
                        encode(WatermarkResponse {
                            watermark: mark,
                            warning: String::new(),
                        })
                    }
                    Err(error) => encode(WatermarkResponse {
                        watermark: PhotoWatermarkState::default(),
                        warning: format!("水印设置读取失败：{error}"),
                    }),
                }
            }
            Err(error) => encode(WatermarkResponse {
                watermark: PhotoWatermarkState::default(),
                warning: format!("水印设置读取失败：{error}"),
            }),
        },
        Err(error) => encode(WatermarkResponse {
            watermark: PhotoWatermarkState::default(),
            warning: format!("水印设置读取失败：{error}"),
        }),
    }
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ExportSettingsResponse {
    settings: ExportSettingsState,
    warning: String,
}
pub(crate) fn load_export_settings(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: PathRequest = parse(payload)?;
    match read_limited(&request.path, 1024 * 1024) {
        Ok(None) => encode(ExportSettingsResponse {
            settings: ExportSettingsState {
                open_output_folder: true,
                ..ExportSettingsState::default()
            },
            warning: String::new(),
        }),
        Ok(Some(text)) => match serde_json::from_str::<Value>(&text) {
            Ok(Value::Null) => {
                let mut settings = ExportSettingsState::default();
                settings.normalize();
                encode(ExportSettingsResponse {
                    settings,
                    warning: String::new(),
                })
            }
            Ok(value) => {
                let object = camelize_keys(value);
                match serde_json::from_value::<ExportSettingsState>(object) {
                    Ok(mut settings) => {
                        settings.normalize();
                        encode(ExportSettingsResponse {
                            settings,
                            warning: String::new(),
                        })
                    }
                    Err(error) => encode(ExportSettingsResponse {
                        settings: ExportSettingsState::default(),
                        warning: format!("导出设置读取失败：{error}"),
                    }),
                }
            }
            Err(error) => encode(ExportSettingsResponse {
                settings: ExportSettingsState::default(),
                warning: format!("导出设置读取失败：{error}"),
            }),
        },
        Err(error) => encode(ExportSettingsResponse {
            settings: ExportSettingsState::default(),
            warning: format!("导出设置读取失败：{error}"),
        }),
    }
}

fn photo_watermark_value(mark: &PhotoWatermarkState) -> Value {
    json!({
        "SourcePath": mark.source_path,
        "SplitRatio": mark.split_ratio,
        "TopEnabled": mark.top_enabled,
        "BottomEnabled": mark.bottom_enabled,
        "WidthPercent": mark.width_percent,
        "TopXPercent": mark.top_x_percent,
        "TopYPercent": mark.top_y_percent,
        "BottomXPercent": mark.bottom_x_percent,
        "BottomYPercent": mark.bottom_y_percent,
        "Opacity": mark.opacity,
    })
}
fn export_settings_value(settings: &ExportSettingsState) -> Value {
    json!({
        "Format": settings.format,
        "MaximumFileSizeMegabytes": settings.maximum_file_size_megabytes,
        "Ppi": settings.ppi,
        "OutputWidth": settings.output_width,
        "BackgroundColorHex": settings.background_color_hex,
        "TransparentBackground": settings.transparent_background,
        "OutputDirectory": settings.output_directory,
        "OpenOutputFolder": settings.open_output_folder,
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SaveCanvasRequest {
    state_path: String,
    orientation_path: String,
    #[serde(default)]
    photos: Vec<Photo>,
    layout: ModeState,
    #[serde(default)]
    test_root: Option<String>,
}
pub(crate) fn save_canvas(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: SaveCanvasRequest = parse(payload)?;
    if isolated_violation(&request.test_root, &[&request.state_path, &request.orientation_path]) {
        return Err(failure("测试隔离模式禁止写入测试目录外的拼版状态。"));
    }
    let photos: Vec<Value> = request.photos.iter().map(photo_to_file_value).collect();
    let photo_text = serde_json::to_string_pretty(&photos).map_err(|error| failure(error.to_string()))?;
    let layout_text =
        serde_json::to_string_pretty(&layout_to_file_value(&request.layout)).map_err(|error| failure(error.to_string()))?;
    write_atomic_text(&request.state_path, &photo_text)?;
    write_atomic_text(&request.orientation_path, &layout_text)?;
    encode(json!({}))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SaveWatermarkRequest {
    path: String,
    watermark: PhotoWatermarkState,
    #[serde(default)]
    test_root: Option<String>,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct SavedWatermarkResponse {
    watermark: PhotoWatermarkState,
}
pub(crate) fn save_watermark(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: SaveWatermarkRequest = parse(payload)?;
    if isolated_violation(&request.test_root, &[&request.path]) {
        return Err(failure("测试隔离模式禁止写入测试目录外的水印设置。"));
    }
    let mut watermark = request.watermark;
    watermark.normalize();
    let text = serde_json::to_string_pretty(&photo_watermark_value(&watermark))
        .map_err(|error| failure(error.to_string()))?;
    write_atomic_text(&request.path, &text)?;
    encode(SavedWatermarkResponse { watermark })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SaveExportSettingsRequest {
    path: String,
    settings: ExportSettingsState,
    #[serde(default)]
    test_root: Option<String>,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct SavedExportSettingsResponse {
    settings: ExportSettingsState,
}
pub(crate) fn save_export_settings(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: SaveExportSettingsRequest = parse(payload)?;
    if isolated_violation(&request.test_root, &[&request.path]) {
        return Err(failure("测试隔离模式禁止写入测试目录外的导出设置。"));
    }
    let mut settings = request.settings;
    settings.normalize();
    let text = serde_json::to_string_pretty(&export_settings_value(&settings))
        .map_err(|error| failure(error.to_string()))?;
    write_atomic_text(&request.path, &text)?;
    encode(SavedExportSettingsResponse { settings })
}
