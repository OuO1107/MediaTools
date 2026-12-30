use crate::{Cancellation, Handler, ProcessingError};
use regex::Regex;
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::collections::BTreeMap;
use std::path::Path;

pub(crate) const OPERATIONS: &[(&str, Handler)] = &[
    ("sortplan.naming.normalize", naming_normalize),
    ("sortplan.cache.match", cache_match),
    ("sortplan.cache.validate", cache_validate),
    ("sortplan.extension.is_category_folder", extension_is_category_folder),
    ("sortplan.extension.describe", extension_describe),
    ("sortplan.extension.outcome", extension_outcome),
    ("sortplan.extension.preview", extension_preview),
    ("sortplan.extension.finish", extension_finish),
    ("sortplan.orientation.group", orientation_group),
    ("sortplan.orientation.accepts", orientation_accepts),
    ("sortplan.orientation.inherited", orientation_inherited),
    ("sortplan.orientation.visual", orientation_visual),
    ("sortplan.orientation.cache.valid", orientation_cache_valid),
    ("sortplan.orientation.plan", orientation_plan),
    ("sortplan.orientation.copy.plan", orientation_copy_plan),
    ("sortplan.orientation.copy.renamed", orientation_copy_renamed),
    ("sortplan.orientation.copy.copied", orientation_copy_copied),
    ("sortplan.orientation.existing", orientation_existing),
    ("sortplan.orientation.archive.decide", orientation_archive_decide),
    ("sortplan.orientation.archive.result", orientation_archive_result),
    ("sortplan.orientation.rotation.prepare", orientation_rotation_prepare),
    ("sortplan.orientation.rotation.failed", orientation_rotation_failed),
    ("sortplan.orientation.rotation.applied", orientation_rotation_applied),
    ("sortplan.orientation.verify", orientation_verify),
    ("sortplan.orientation.delete.decide", orientation_delete_decide),
    ("sortplan.orientation.delete.result", orientation_delete_result),
    ("sortplan.orientation.complete", orientation_complete),
    ("sortplan.report.extension", report_extension),
    ("sortplan.report.orientation", report_orientation),
];

fn failure(message: impl Into<String>) -> ProcessingError {
    ProcessingError::Failure(message.into())
}

fn value<T: Serialize>(data: T) -> Result<Value, ProcessingError> {
    serde_json::to_value(data).map_err(|error| failure(error.to_string()))
}

const DEFAULT_HORIZONTAL: &str = "横版素材";
const DEFAULT_VERTICAL: &str = "竖版素材";
const LEGACY_FOLDERS: &[&str] = &[
    "_orientation_sort_batches",
    "_orientation_sort_reports",
    "_extension_sort_results",
];
const SKIP_FOLDERS: &[&str] = &[
    "横版素材", "竖版素材", "方版素材", "无法识别", "需人工确认", "原素材", "其他",
];
const IMAGE_EXTENSIONS: &[&str] = &[
    ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif", ".tif", ".tiff", ".heic", ".heif",
    ".dng", ".arw", ".cr2", ".cr3", ".nef", ".orf", ".rw2", ".raf", ".srw", ".pef",
];
const VIDEO_EXTENSIONS: &[&str] = &[
    ".mp4", ".mov", ".m4v", ".avi", ".mkv", ".webm", ".wmv", ".mpg", ".mpeg", ".mts",
    ".m2ts", ".3gp", ".flv", ".ts", ".vob", ".rm", ".rmvb",
];

fn extension_of(path: &str) -> String {
    Path::new(path)
        .extension()
        .map(|item| format!(".{}", item.to_string_lossy().to_lowercase()))
        .unwrap_or_default()
}

fn is_video_path(path: &str) -> bool {
    let ext = extension_of(path);
    VIDEO_EXTENSIONS.iter().any(|item| *item == ext)
}

fn is_image_path(path: &str) -> bool {
    let ext = extension_of(path);
    IMAGE_EXTENSIONS.iter().any(|item| *item == ext)
}

fn is_reserved_name(name: &str) -> bool {
    let stem = name.split('.').next().unwrap_or(name).trim_end_matches(' ').to_uppercase();
    if matches!(stem.as_str(), "CON" | "PRN" | "AUX" | "NUL") {
        return true;
    }
    if stem.chars().count() == 4 {
        let upper: String = stem.chars().take(3).collect();
        let last = stem.chars().nth(3).unwrap_or(' ');
        if matches!(upper.as_str(), "COM" | "LPT") && "123456789¹²³".contains(last) {
            return true;
        }
    }
    false
}

fn normalize_folder_name(value: Option<&str>, fallback: &str) -> String {
    let normalized = value.unwrap_or_default().trim().to_owned();
    let valid = !normalized.is_empty()
        && normalized.chars().count() <= 255
        && normalized != "."
        && normalized != ".."
        && !normalized.ends_with(' ')
        && !normalized.ends_with('.')
        && !normalized
            .chars()
            .any(|ch| ch.is_control() || "<>:\"/\\|?*".contains(ch))
        && !is_reserved_name(&normalized);
    if valid { normalized } else { fallback.to_owned() }
}

fn base_name(value: &str) -> String {
    if value.trim().is_empty() {
        return String::new();
    }
    let mut name = value.to_owned();
    if name.contains('\\') || name.contains('/') {
        let trimmed = name.trim_end_matches(['\\', '/']);
        name = Path::new(trimmed)
            .file_name()
            .map(|item| item.to_string_lossy().into_owned())
            .unwrap_or_default();
    }
    let name = name.trim().to_owned();
    if name.is_empty() {
        return String::new();
    }
    let chars: Vec<char> = name.chars().collect();
    let leading = chars.iter().take_while(|ch| ch.is_ascii_digit()).count();
    if (4..=6).contains(&leading) && chars.get(leading).map(|ch| !ch.is_ascii_digit()).unwrap_or(true) {
        return chars.into_iter().take(leading).collect();
    }
    let duplicate = Regex::new(
        r"(?i)(\s*-\s*副本(\s*\(\d+\))?|\s*-\s*Copy(\s*\(\d+\))?|\s*\(\d+\)|\s*（\d+）)+\s*$",
    )
    .unwrap();
    let stripped = duplicate.replace(&name, "").trim().to_owned();
    if stripped.is_empty() { name } else { stripped }
}

#[derive(Deserialize, Serialize, Clone, Debug, Default)]
#[serde(rename_all = "camelCase", default)]
struct Options {
    group_mode: i32,
    orientation_mode: i32,
    date_folder_regex: String,
    workers: i32,
    skip_existing: bool,
    overwrite_mismatched: bool,
    delete_originals_after_verify: bool,
    horizontal_folder_name: Option<String>,
    vertical_folder_name: Option<String>,
    enable_direct_ml: bool,
}

impl Options {
    fn normalized_horizontal(&self) -> String {
        normalize_folder_name(self.horizontal_folder_name.as_deref(), DEFAULT_HORIZONTAL)
    }
    fn normalized_vertical(&self) -> String {
        normalize_folder_name(self.vertical_folder_name.as_deref(), DEFAULT_VERTICAL)
    }
}

fn categories_name(category: &str, options: &Options) -> String {
    match category {
        "horizontal" => options.normalized_horizontal(),
        "vertical" => options.normalized_vertical(),
        "square" => "方版素材".to_owned(),
        "review" => "需人工确认".to_owned(),
        "unknown" => "无法识别".to_owned(),
        _ => "其他".to_owned(),
    }
}

fn accepts(source: &str, mode: i32) -> bool {
    match mode {
        0 => source == "metadata",
        1 => source == "onnx_agrees_metadata_v1" || source == "onnx_corrects_metadata_v1",
        _ => false,
    }
}

fn is_axis(category: &str) -> bool {
    matches!(category, "horizontal" | "vertical" | "square")
}

fn is_review_category(category: &str) -> bool {
    matches!(category, "review" | "unknown")
}

fn classify(width: Option<i32>, height: Option<i32>) -> &'static str {
    match (width, height) {
        (Some(w), Some(h)) if w > 0 && h > 0 => {
            if w > h { "horizontal" } else if h > w { "vertical" } else { "square" }
        }
        _ => "unknown",
    }
}

// ---------- naming ----------

fn naming_normalize(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    #[derive(Deserialize, Default)]
    #[serde(rename_all = "camelCase", default)]
    struct Request {
        horizontal_folder_name: Option<String>,
        vertical_folder_name: Option<String>,
    }
    let request: Request = serde_json::from_value(payload).map_err(|e| failure(e.to_string()))?;
    let horizontal = normalize_folder_name(request.horizontal_folder_name.as_deref(), DEFAULT_HORIZONTAL);
    let vertical = normalize_folder_name(request.vertical_folder_name.as_deref(), DEFAULT_VERTICAL);
    value(serde_json::json!({ "horizontal": horizontal, "vertical": vertical }))
}

fn is_category_folder(name: &str, batch_name: &str, options: &Options) -> bool {
    let lower = name.to_lowercase();
    if LEGACY_FOLDERS.iter().any(|item| item.to_lowercase() == lower)
        || SKIP_FOLDERS.iter().any(|skip| lower.ends_with(&skip.to_lowercase()))
    {
        return true;
    }
    let base = base_name(batch_name).to_lowercase();
    for extension in IMAGE_EXTENSIONS.iter().chain(VIDEO_EXTENSIONS.iter()) {
        let bare = extension.trim_start_matches('.');
        if lower == bare
            || lower == format!("{}{}", batch_name.to_lowercase(), bare)
            || (!base.is_empty() && lower == format!("{}{}", base, bare))
        {
            return true;
        }
    }
    if !base.is_empty() && lower.starts_with(&base) {
        let suffix = &name[base.len()..];
        let h = options.normalized_horizontal().to_lowercase();
        let v = options.normalized_vertical().to_lowercase();
        let square = "方版素材";
        if [h, v, square.to_owned()].iter().any(|item| suffix.to_lowercase().ends_with(item)) {
            return true;
        }
    }
    false
}

fn extension_is_category_folder(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    #[derive(Deserialize, Default)]
    #[serde(rename_all = "camelCase", default)]
    struct Request {
        name: String,
        batch_name: String,
        horizontal_folder_name: Option<String>,
        vertical_folder_name: Option<String>,
    }
    let request: Request = serde_json::from_value(payload).map_err(|e| failure(e.to_string()))?;
    let options = Options {
        horizontal_folder_name: request.horizontal_folder_name,
        vertical_folder_name: request.vertical_folder_name,
        ..Default::default()
    };
    value(serde_json::json!({ "skip": is_category_folder(&request.name, &request.batch_name, &options) }))
}


// ---------- scan-plan cache decisions ----------

#[derive(Deserialize, Serialize, Clone, Debug, Default, PartialEq, Eq)]
#[serde(rename_all = "camelCase", default)]
struct ScanKey {
    orientation: bool,
    orientation_mode: i32,
    group_mode: i32,
    workers: i32,
    onnx_model_path: String,
    ffmpeg_path: String,
    ffprobe_path: String,
    enable_direct_ml: bool,
    horizontal_folder_name: String,
    vertical_folder_name: String,
}

fn path_key(path: &str) -> String { path.to_lowercase() }

fn cache_match(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    #[derive(Deserialize, Default)]
    #[serde(rename_all = "camelCase", default)]
    struct Request {
        orientation: bool,
        current_orientation: bool,
        cached_root: String,
        current_root: String,
        cached_options: ScanKey,
        current_options: ScanKey,
        cached_selected: Option<Vec<String>>,
        current_selected: Option<Vec<String>>,
    }
    let request: Request = serde_json::from_value(payload).map_err(|e| failure(e.to_string()))?;
    let selection_matches = match (&request.cached_selected, &request.current_selected) {
        (None, None) => true,
        (Some(cached), Some(current)) => {
            cached.iter().map(|p| path_key(p)).collect::<Vec<_>>()
                == current.iter().map(|p| path_key(p)).collect::<Vec<_>>()
        }
        _ => false,
    };
    let matched = request.orientation == request.current_orientation
        && path_key(&request.cached_root) == path_key(&request.current_root)
        && request.cached_options == request.current_options
        && selection_matches;
    value(serde_json::json!({ "match": matched }))
}

fn cache_validate(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    #[derive(Deserialize, Default)]
    #[serde(rename_all = "camelCase", default)]
    struct CachedStamp { path: String, length: i64, write_ticks: i64, identity: String }
    #[derive(Deserialize, Default)]
    #[serde(rename_all = "camelCase", default)]
    struct ActualStamp {
        path: String,
        exists: bool,
        length: i64,
        write_ticks: i64,
        identity: String,
    }
    #[derive(Deserialize, Default)]
    #[serde(rename_all = "camelCase", default)]
    struct Request {
        cached_stamps: Vec<CachedStamp>,
        current_paths: Option<Vec<String>>,
        actual_stamps: Vec<ActualStamp>,
    }
    let request: Request = serde_json::from_value(payload).map_err(|e| failure(e.to_string()))?;
    if let Some(current) = &request.current_paths {
        let expected: std::collections::HashSet<String> = request.cached_stamps.iter().map(|s| path_key(&s.path)).collect();
        let actual: std::collections::HashSet<String> = current.iter().map(|p| path_key(p)).collect();
        if expected != actual {
            return value(serde_json::json!({ "message": "扫描后素材目录发生了新增、删除或改名，已停止整理；请重新扫描后再开始。" }));
        }
    }
    let actual_by_path: std::collections::HashMap<String, &ActualStamp> = request.actual_stamps.iter()
        .map(|s| (path_key(&s.path), s)).collect();
    for expected in &request.cached_stamps {
        let key = path_key(&expected.path);
        let Some(actual) = actual_by_path.get(&key) else {
            return value(serde_json::json!({ "message": format!("扫描后素材已不存在或不可读取：{}；请重新扫描后再开始。", expected.path) }));
        };
        if !actual.exists {
            return value(serde_json::json!({ "message": format!("扫描后素材已不存在或不可读取：{}；请重新扫描后再开始。", expected.path) }));
        }
        let same = expected.length == actual.length
            && expected.write_ticks == actual.write_ticks
            && (expected.identity.is_empty() || actual.identity.is_empty()
                || expected.identity == actual.identity);
        if !same {
            return value(serde_json::json!({ "message": format!("扫描后素材已被修改：{}；请重新扫描后再开始。", expected.path) }));
        }
    }
    value(serde_json::json!({ "message": "" }))
}

// ---------- extension planning ----------

#[derive(Deserialize, Default)]
#[serde(rename_all = "camelCase", default)]
struct ExtensionInfoRequest {
    root: String,
    path: String,
    group_mode: i32,
    date_folder_regex: Option<String>,
}

fn extension_describe(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    let request: ExtensionInfoRequest = serde_json::from_value(payload).map_err(|e| failure(e.to_string()))?;
    let root = Path::new(request.root.trim_end_matches(['\\', '/'])).to_path_buf();
    let path = Path::new(&request.path).to_path_buf();
    let ext = extension_of(&request.path);
    let video = VIDEO_EXTENSIONS.iter().any(|item| *item == ext);
    let image = IMAGE_EXTENSIONS.iter().any(|item| *item == ext);
    if !video && !image {
        return value(serde_json::json!({ "eligible": false }));
    }
    let root_name_raw = root.file_name().map(|x| x.to_string_lossy().into_owned()).unwrap_or_default();
    let root_name = root_name_raw.trim().to_owned();
    let date_pattern = request.date_folder_regex.unwrap_or_else(|| r"^\d{4,6}$".to_owned());
    let date_regex = Regex::new(&date_pattern).map_err(|e| failure(format!("分组日期正则无效：{e}")))?;
    let relative = path.strip_prefix(&root).unwrap_or(&path);
    let relative_text = relative.to_string_lossy().into_owned();
    let first = relative_text.split(['\\', '/']).next().unwrap_or_default().to_owned();
    let selected_or_date_root = request.group_mode == 1 || date_regex.is_match(&root_name_raw);
    let (group_name, group_folder, group_relative) = if selected_or_date_root {
        (root_name.clone(), root.clone(), relative_text.clone())
    } else if first != relative_text && date_regex.is_match(&first) {
        let folder = root.join(&first);
        let group_relative = path.strip_prefix(&folder).map(|p| p.to_string_lossy().into_owned()).unwrap_or_default();
        (first.clone(), folder, group_relative)
    } else if request.group_mode != 2 {
        (root_name.clone(), root.clone(), relative_text.clone())
    } else {
        return value(serde_json::json!({ "eligible": false }));
    };
    let batch = base_name(&group_folder.to_string_lossy());
    let category_name = format!("{}{}", batch, ext.trim_start_matches('.'));
    let target = group_folder.join(format!("{}{}", batch, ext.trim_start_matches('.'))).join(&group_relative);
    // group_folder already includes batch? Target is group_folder / (batch + extension) / relative.
    let _ = category_name;
    value(serde_json::json!({
        "eligible": true,
        "isVideo": video,
        "category": if video { "unknown" } else { "image" },
        "groupName": group_name,
        "groupFolder": group_folder.to_string_lossy(),
        "relativePath": group_relative,
        "targetPath": target.to_string_lossy(),
        "probeSource": "extension-only"
    }))
}

fn extension_outcome(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    #[derive(Deserialize, Default)]
    #[serde(rename_all = "camelCase", default)]
    struct Request {
        error: String,
        target_exists: bool,
        target: String,
        mode: String,
    }
    let request: Request = serde_json::from_value(payload).map_err(|e| failure(e.to_string()))?;
    let error = if !request.error.is_empty() {
        request.error
    } else if request.target_exists {
        if request.mode == "execute" {
            format!("分类目标已存在，未读取内容、未覆盖：{}", request.target)
        } else {
            "分类目标已存在，执行时将报冲突，不覆盖。".to_owned()
        }
    } else {
        String::new()
    };
    value(serde_json::json!({ "error": error, "review": !error.is_empty() }))
}

#[derive(Deserialize, Default, Serialize, Clone)]
#[serde(rename_all = "camelCase", default)]
struct ExtensionOutcomeIn {
    source: String,
    target: String,
    copied: bool,
    archive: String,
    move_method: String,
    retained_copy: bool,
    cancelled: bool,
    error: String,
}

fn extension_preview(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    #[derive(Deserialize, Default)]
    #[serde(rename_all = "camelCase", default)]
    struct Request {
        outcomes: Vec<ExtensionOutcomeIn>,
        enumeration_errors: Vec<String>,
        files: Vec<SlotIn>,
    }
    let request: Request = serde_json::from_value(payload).map_err(|e| failure(e.to_string()))?;
    let review = request.outcomes.iter().filter(|item| !item.error.is_empty()).count() + request.enumeration_errors.len();
    let success = review == 0;
    let error_count = review;
    let ok = request.outcomes.iter().filter(|item| item.error.is_empty()).count();
    let message = format!("预览：按后缀将移动 {} 个，失败/冲突 {} 项；未移动文件。", ok, error_count);
    let slots = slots_of(&request.files);
    value(serde_json::json!({
        "success": success, "review": review, "message": message,
        "horizontalCount": slots[0], "verticalCount": slots[1], "squareCount": slots[2],
        "imageRawCount": slots[3], "reviewCount": slots[4]
    }))
}

#[derive(Deserialize, Default, Clone)]
#[serde(rename_all = "camelCase", default)]
struct SlotIn { slot: i32 }

impl Serialize for SlotIn {
    fn serialize<S: serde::Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        serializer.serialize_i32(self.slot)
    }
}

fn slots_of<T: SlotLike>(files: &[T]) -> [i32; 5] {
    let mut slots = [0i32; 5];
    for file in files {
        let slot = file.slot();
        if (0..5).contains(&slot) { slots[slot as usize] += 1; } else { slots[4] += 1; }
    }
    slots
}

trait SlotLike { fn slot(&self) -> i32; }
impl SlotLike for SlotIn { fn slot(&self) -> i32 { self.slot } }

#[derive(Deserialize, Default)]
#[serde(rename_all = "camelCase", default)]
struct ExtensionFinishRequest {
    outcomes: Vec<ExtensionOutcomeIn>,
    enumeration_errors: Vec<String>,
    slots: Vec<i32>,
    cancelled: bool,
    copied: i32,
    skipped: i32,
    dry_run: bool,
    location_record_failed: bool,
    location_record_path: String,
    // optional pre-computed overrides for report saving phases
    record_save_failed: bool,
    record_error: String,
}

fn extension_finish(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    let request: ExtensionFinishRequest = serde_json::from_value(payload).map_err(|e| failure(e.to_string()))?;
    let mut slots = [0i32; 5];
    for slot in &request.slots {
        if (0..5).contains(slot) { slots[*slot as usize] += 1; } else { slots[4] += 1; }
    }
    let review = if request.dry_run {
        request.outcomes.iter().filter(|item| !item.cancelled && !item.error.is_empty()).count() + request.enumeration_errors.len()
    } else {
        request.outcomes.iter().filter(|item| !item.cancelled && !item.error.is_empty()).count() + request.enumeration_errors.len()
    };
    let success = if request.dry_run { review == 0 && !request.cancelled } else { review == 0 && !request.cancelled && !request.record_save_failed };
    let state = if request.cancelled { "已取消" } else if success { "完成" } else { "未全部完成" };
    let message = if request.dry_run {
        format!("预览：按后缀将移动 {} 个，失败/冲突 {} 项；未移动文件。",
            request.outcomes.iter().filter(|item| item.error.is_empty()).count(), review)
    } else {
        format!("按后缀整理{}：移动 {}，跳过 {}，失败 {} 项。", state, request.copied, request.skipped, review)
    };
    value(serde_json::json!({
        "success": success, "review": review, "message": message,
        "horizontalCount": slots[0], "verticalCount": slots[1], "squareCount": slots[2],
        "imageRawCount": slots[3], "reviewCount": slots[4]
    }))
}

// ---------- orientation plan ----------

#[derive(Deserialize, Serialize, Clone, Default, Debug)]
#[serde(rename_all = "camelCase", default)]
struct Plan {
    source: String,
    group_name: String,
    group_folder: String,
    category: String,
    category_name: String,
    width: Option<i32>,
    height: Option<i32>,
    rotation: i32,
    display_width: Option<i32>,
    display_height: Option<i32>,
    orientation_source: String,
    visual_rotation: i32,
    visual_score: f64,
    frames_used: i32,
    requires_rotation_fix: bool,
    target_rotation: i32,
    rotation_fixed: bool,
    review: bool,
    error: String,
    source_length: i64,
    source_mtime_nanoseconds: i64,
    identify_milliseconds: f64,
    visual_milliseconds: f64,
    ffprobe_processes: i32,
    destination: String,
    archive_destination: Option<String>,
    status: String,
    was_copied: bool,
}

fn default_plan() -> Plan {
    Plan {
        category: "unknown".to_owned(),
        source_length: -1,
        source_mtime_nanoseconds: -1,
        status: "planned".to_owned(),
        ..Default::default()
    }
}

#[derive(Deserialize, Serialize, Clone, Default)]
#[serde(rename_all = "camelCase", default)]
struct Metadata {
    width: Option<i32>,
    height: Option<i32>,
    rotation: i32,
    display_width: Option<i32>,
    display_height: Option<i32>,
    duration_seconds: f64,
    error: String,
    in_process: bool,
}

#[derive(Deserialize, Serialize, Clone, Default)]
#[serde(rename_all = "camelCase", default)]
struct Content {
    sideways: Option<bool>,
    rotation: i32,
    score: f64,
    frames_used: i32,
    three_frames_agree: bool,
    error: String,
}

#[derive(Deserialize, Serialize, Clone)]
#[serde(rename_all = "camelCase", default)]
struct CacheEntry {
    width: Option<i32>,
    height: Option<i32>,
    rotation: i32,
    display_width: Option<i32>,
    display_height: Option<i32>,
    visual_rotation: i32,
    visual_score: f64,
    frames_used: i32,
    requires_rotation_fix: bool,
    target_rotation: i32,
    category: String,
    orientation_source: String,
    error: String,
}
impl Default for CacheEntry {
    fn default() -> Self {
        Self { width: None, height: None, rotation: 0, display_width: None, display_height: None,
            visual_rotation: 0, visual_score: 0.0, frames_used: 0, requires_rotation_fix: false,
            target_rotation: 0, category: "unknown".to_owned(), orientation_source: String::new(),
            error: String::new() }
    }
}

#[derive(Deserialize, Default)]
#[serde(rename_all = "camelCase", default)]
struct OrientationPlanRequest {
    root: String,
    options: Options,
    source: String,
    inherited: Option<Plan>,
    metadata: Option<Metadata>,
    content: Option<Content>,
    cache: Option<CacheEntry>,
    batch_state_changed: bool,
    captured_length: Option<i64>,
    captured_mtime_nanoseconds: Option<i64>,
    current_length: Option<i64>,
    current_mtime_nanoseconds: Option<i64>,
    format_supports_rotation_fix: bool,
    target_directory_exists: bool,
    target_file_exists: bool,
    target_file_length: Option<i64>,
    identify_milliseconds: f64,
    visual_milliseconds: f64,
    probe_processes: i32,
}

fn group_for(root: &str, source: &str, options: &Options) -> Option<(String, String, String)> {
    let root_path = Path::new(root);
    let root_raw = root_path.file_name().map(|x| x.to_string_lossy().into_owned()).unwrap_or_default();
    let mut root_name = root_raw.trim().to_owned();
    if root_name.is_empty() { root_name = "已选文件夹".to_owned(); }
    let relative = Path::new(source).strip_prefix(root_path).unwrap_or(Path::new(source))
        .to_string_lossy().into_owned();
    let pattern = if options.date_folder_regex.is_empty() { r"^\d{4,6}$" } else { &options.date_folder_regex };
    let date = Regex::new(pattern).map_err(|e| failure(format!("分组日期正则无效：{e}"))).ok()?;
    if options.group_mode == 1 || date.is_match(&root_raw) {
        return Some((root_name, root.to_owned(), relative));
    }
    let parts: Vec<&str> = relative.split(['\\', '/']).collect();
    if parts.len() > 1 && date.is_match(parts[0]) {
        let folder = root_path.join(parts[0]);
        let group_relative = Path::new(source).strip_prefix(&folder).map(|x| x.to_string_lossy().into_owned())
            .unwrap_or_default();
        return Some((parts[0].to_owned(), folder.to_string_lossy().into_owned(), group_relative));
    }
    if options.group_mode == 2 { None } else { Some((root_name, root.to_owned(), relative)) }
}

fn keep_for_review(plan: &mut Plan, error: Option<String>) {
    plan.category = "review".to_owned();
    plan.category_name = "需人工确认（原位保留）".to_owned();
    plan.review = true;
    plan.status = "manual_review_original_kept".to_owned();
    plan.destination = plan.source.clone();
    plan.error = error.unwrap_or_else(|| "source changed before or during write; manual review required".to_owned());
}

fn inherited_rejection(mode: i32, category: &str, source: &str, frames_used: i32, requires_rotation_fix: bool) -> String {
    if !matches!(category, "horizontal" | "vertical" | "square") || !accepts(source, mode) {
        return "识别清单不含当前模式的有效结论，原位保留待人工确认".to_owned();
    }
    if mode == 1 && frames_used < 1 {
        return "准确模式缺少内容核验帧，拒绝继承未核验结论".to_owned();
    }
    if requires_rotation_fix && frames_used < 3 {
        return "旋转修正需要三帧一致内容核验，拒绝复用不足帧结论".to_owned();
    }
    String::new()
}

fn decide_visual(metadata_category: &str, metadata_rotation: i32, content: &Content,
    format_supports_rotation_fix: bool) -> (String, String, bool, i32, String) {
    let sideways = content.sideways.unwrap_or(false) != matches!(metadata_rotation, 90 | 270);
    let visual_category = if sideways {
        match metadata_category {
            "horizontal" => "vertical",
            "vertical" => "horizontal",
            _ => "square",
        }
    } else { metadata_category };
    if visual_category == metadata_category {
        return (visual_category.to_owned(), "onnx_agrees_metadata_v1".to_owned(), false, 0, String::new());
    }
    let target_matches = matches!(content.rotation, 0 | 90 | 180 | 270)
        && (matches!(content.rotation, 90 | 270) == content.sideways.unwrap_or(false));
    let can_fix = format_supports_rotation_fix && target_matches && content.frames_used >= 3
        && content.three_frames_agree && content.score >= 0.90;
    if can_fix {
        (visual_category.to_owned(), "onnx_corrects_metadata_v1".to_owned(), true, content.rotation, String::new())
    } else {
        ("review".to_owned(), "visual_conflict_review".to_owned(), false, 0,
         format!("accurate mode conflict: metadata {metadata_category}, visual {visual_category}; 需要三帧一致高置信且格式可只改旋转标记，否则原位待人工确认"))
    }
}

fn orientation_accepts(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    #[derive(Deserialize)]
    struct Request {
        mode: i32,
        source: String,
    }
    let request: Request = serde_json::from_value(payload).map_err(|e| failure(e.to_string()))?;
    Ok(serde_json::json!({ "accepted": accepts(&request.source, request.mode) }))
}

fn orientation_inherited(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    #[derive(Deserialize)]
    #[serde(rename_all = "camelCase")]
    struct Request {
        mode: i32,
        category: String,
        source: String,
        frames_used: i32,
        requires_rotation_fix: bool,
    }
    let request: Request = serde_json::from_value(payload).map_err(|e| failure(e.to_string()))?;
    value(inherited_rejection(request.mode, &request.category, &request.source,
        request.frames_used, request.requires_rotation_fix))
}

fn orientation_visual(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    #[derive(Deserialize)]
    #[serde(rename_all = "camelCase")]
    struct Request {
        metadata_category: String,
        metadata_rotation: i32,
        content: Content,
        format_supports_rotation_fix: bool,
    }
    let request: Request = serde_json::from_value(payload).map_err(|e| failure(e.to_string()))?;
    let (category, source, fix, rotation, error) = decide_visual(&request.metadata_category,
        request.metadata_rotation, &request.content, request.format_supports_rotation_fix);
    Ok(serde_json::json!({
        "category": category,
        "orientationSource": source,
        "requiresRotationFix": fix,
        "targetRotation": rotation,
        "error": error,
    }))
}

fn valid_cache_entry(entry: &CacheEntry, mode: i32) -> bool {
    if mode != 1 { return false; }
    entry.category == "review"
        || (is_axis(&entry.category)
            && accepts(&entry.orientation_source, mode)
            && entry.frames_used >= if entry.requires_rotation_fix { 3 } else { 1 }
            && (entry.orientation_source != "onnx_corrects_metadata_v1" || entry.requires_rotation_fix))
}

fn orientation_group(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    #[derive(Deserialize, Default)]
    #[serde(rename_all = "camelCase", default)]
    struct Request { root: String, source: String, options: Options }
    let request: Request = serde_json::from_value(payload).map_err(|e| failure(e.to_string()))?;
    let eligible = is_video_path(&request.source) || is_image_path(&request.source);
    if !eligible {
        return value(serde_json::json!({ "included": false }));
    }
    match group_for(&request.root, &request.source, &request.options) {
        Some(group) => value(serde_json::json!({
            "included": true, "groupName": group.0, "groupFolder": group.1, "relativePath": group.2
        })),
        None => value(serde_json::json!({ "included": false })),
    }
}

fn orientation_cache_valid(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    #[derive(Deserialize, Default)]
    #[serde(rename_all = "camelCase", default)]
    struct Request { mode: i32, entry: CacheEntry }
    let request: Request = serde_json::from_value(payload).map_err(|e| failure(e.to_string()))?;
    value(serde_json::json!({ "valid": valid_cache_entry(&request.entry, request.mode) }))
}

fn orientation_plan(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    let request: OrientationPlanRequest = serde_json::from_value(payload).map_err(|e| failure(e.to_string()))?;
    let options = &request.options;
    let source = request.source.clone();
    let group = group_for(&request.root, &source, options)
        .ok_or_else(|| failure("素材不属于当前分组。"))?;
    let mut plan = default_plan();
    plan.source = source.clone();
    plan.group_name = group.0;
    plan.group_folder = group.1;
    plan.orientation_source = "metadata".to_owned();
    let current_len = request.current_length.unwrap_or(-1);
    let current_mtime = request.current_mtime_nanoseconds.unwrap_or(-1);
    let captured_len = request.captured_length.unwrap_or(current_len);
    let captured_mtime = request.captured_mtime_nanoseconds.unwrap_or(current_mtime);
    plan.source_length = captured_len;
    plan.source_mtime_nanoseconds = captured_mtime;
    let image = is_image_path(&source);
    let mut cache_put = false;
    if request.batch_state_changed {
        plan.category = "review".to_owned();
        plan.orientation_source = "source_changed_review".to_owned();
        plan.error = "source changed during identify; manual review required".to_owned();
    } else if let Some(inherited) = &request.inherited {
        plan.width = inherited.width;
        plan.height = inherited.height;
        plan.rotation = inherited.rotation;
        plan.display_width = inherited.display_width;
        plan.display_height = inherited.display_height;
        plan.visual_rotation = inherited.visual_rotation;
        plan.visual_score = inherited.visual_score;
        plan.frames_used = inherited.frames_used;
        plan.requires_rotation_fix = inherited.requires_rotation_fix;
        plan.target_rotation = inherited.target_rotation;
        plan.rotation_fixed = inherited.rotation_fixed;
        plan.category = if inherited.category.is_empty() { "review".to_owned() } else { inherited.category.clone() };
        plan.orientation_source = if inherited.orientation_source.is_empty() { "session_identify".to_owned() } else { inherited.orientation_source.clone() };
        plan.error = inherited.error.clone();
        if inherited.review || !(is_axis(&plan.category) || plan.category == "image") {
            plan.category = "review".to_owned();
        }
        if !image && plan.category != "review" {
            let rejection = inherited_rejection(options.orientation_mode, &plan.category, &plan.orientation_source,
                plan.frames_used, plan.requires_rotation_fix);
            if !rejection.is_empty() {
                plan.category = "review".to_owned();
                plan.error = rejection;
            }
        }
        if inherited.source_length < 0 || inherited.source_length != plan.source_length
            || inherited.source_mtime_nanoseconds != plan.source_mtime_nanoseconds
        {
            plan.category = "review".to_owned();
            plan.error = "source changed after session identify; manual review required".to_owned();
        }
    } else if image {
        plan.category = "image".to_owned();
        plan.orientation_source = "extension".to_owned();
    } else {
        let cache_ok = options.orientation_mode == 1
            && request.cache.as_ref().map(|entry| valid_cache_entry(entry, options.orientation_mode)).unwrap_or(false)
            && captured_len >= 0;
        if cache_ok {
            let cached = request.cache.as_ref().unwrap();
            plan.width = cached.width;
            plan.height = cached.height;
            plan.rotation = cached.rotation;
            plan.display_width = cached.display_width;
            plan.display_height = cached.display_height;
            plan.visual_rotation = cached.visual_rotation;
            plan.visual_score = cached.visual_score;
            plan.frames_used = cached.frames_used;
            plan.requires_rotation_fix = cached.requires_rotation_fix;
            plan.target_rotation = cached.target_rotation;
            plan.category = cached.category.clone();
            plan.orientation_source = cached.orientation_source.clone();
            plan.error = cached.error.clone();
            plan.ffprobe_processes = 0;
            plan.visual_milliseconds = 0.0;
        } else {
            let metadata = request.metadata.unwrap_or_default();
            plan.ffprobe_processes = if metadata.in_process { 0 } else { 1 };
            plan.width = metadata.width;
            plan.height = metadata.height;
            plan.rotation = metadata.rotation;
            plan.error = metadata.error.clone();
            plan.display_width = metadata.display_width;
            plan.display_height = metadata.display_height;
            if matches!(plan.rotation, 90 | 270) {
                std::mem::swap(&mut plan.display_width, &mut plan.display_height);
            }
            plan.category = classify(plan.display_width, plan.display_height).to_owned();
            if options.orientation_mode == 1 {
                let content = request.content.unwrap_or_default();
                plan.visual_milliseconds = request.visual_milliseconds;
                plan.frames_used = content.frames_used;
                plan.visual_rotation = content.rotation;
                plan.visual_score = (content.score * 100.0).round_ties_even() / 100.0;
                let mut visual_error = String::new();
                if content.sideways.is_none() {
                    let unavailable = content.error.starts_with("accurate mode unavailable:");
                    plan.category = "review".to_owned();
                    plan.orientation_source = if unavailable { "accurate_unavailable_review" } else { "visual_low_confidence_review" }.to_owned();
                    visual_error = format!("{}{}", if unavailable { "准确模式内容核查不可用，回退人工确认，原位保留；" } else { "内容核查拿不准，原位保留待人工确认；" }, content.error);
                } else if !content.error.is_empty() || plan.category == "unknown"
                    || !matches!(plan.rotation, 0 | 90 | 180 | 270)
                {
                    plan.category = "review".to_owned();
                    plan.orientation_source = "metadata_unknown_review".to_owned();
                    visual_error = if !content.error.is_empty() { content.error.clone() }
                        else { "invalid metadata dimensions or rotation; manual review required".to_owned() };
                } else {
                    let decision = decide_visual(&plan.category, plan.rotation, &content, request.format_supports_rotation_fix);
                    plan.category = decision.0;
                    plan.orientation_source = decision.1;
                    if decision.2 {
                        plan.requires_rotation_fix = true;
                        plan.target_rotation = decision.3;
                    }
                    if !decision.4.is_empty() { visual_error = decision.4; }
                }
                if !visual_error.is_empty() {
                    plan.error = format!("{}; {}", plan.error, visual_error).trim_matches(|c| c == ';' || c == ' ').to_owned();
                }
                let matches_current = plan.source_length >= 0 && current_len == plan.source_length
                    && current_mtime == plan.source_mtime_nanoseconds;
                // cache 表示旧命中项。首次识别也要写入，宿主另行检查是否有可写的模型缓存。
                cache_put = matches_current && metadata.error.is_empty()
                    && plan.orientation_source != "accurate_unavailable_review";
            } else {
                plan.ffprobe_processes = request.probe_processes;
            }
        }
    }
    if image {
        plan.width = None;
        plan.height = None;
        plan.display_width = None;
        plan.display_height = None;
        plan.rotation = 0;
        plan.orientation_source = "extension".to_owned();
        if plan.category != "review" { plan.category = "image".to_owned(); }
    }
    if !plan.error.is_empty() || plan.category == "unknown" { plan.category = "review".to_owned(); }
    plan.category_name = if plan.category == "image" {
        extension_of(&source).trim_start_matches('.').to_owned()
    } else { categories_name(&plan.category, options) };
    let batch = base_name(&plan.group_folder);
    let relative = Path::new(&source).strip_prefix(&plan.group_folder)
        .map(|p| p.to_string_lossy().into_owned())
        .unwrap_or_else(|_| Path::new(&source).file_name().map(|x| x.to_string_lossy().into_owned()).unwrap_or_default());
    plan.destination = Path::new(&plan.group_folder).join(format!("{}{}", batch, plan.category_name)).join(&relative).to_string_lossy().into_owned();
    plan.archive_destination = Some(Path::new(&plan.group_folder).join(format!("{}{}", batch, "原素材")).join(&relative).to_string_lossy().into_owned());
    let target_meta = std::fs::metadata(&plan.destination).ok();
    let target_directory_exists = request.target_directory_exists
        || target_meta.as_ref().map(|item| item.is_dir()).unwrap_or(false);
    let target_file_exists = request.target_file_exists
        || target_meta.as_ref().map(|item| item.is_file()).unwrap_or(false);
    let target_file_length = request.target_file_length
        .or_else(|| target_meta.as_ref().map(|item| item.len() as i64));
    if plan.category == "review" {
        let error = plan.error.clone();
        keep_for_review(&mut plan, Some(error));
        plan.archive_destination = None;
    } else if target_directory_exists {
        keep_for_review(&mut plan, Some("分类目标已被同名目录占用。".to_owned()));
    } else if target_file_exists {
        let source_len = request.current_length.unwrap_or(plan.source_length);
        plan.status = if target_file_length == Some(source_len) {
            "exists_same_size".to_owned()
        } else if options.skip_existing {
            "exists_different_size_skipped".to_owned()
        } else {
            "exists_different_size_not_copied".to_owned()
        };
    }
    plan.identify_milliseconds = request.identify_milliseconds;
    if options.orientation_mode == 1 { plan.visual_milliseconds = request.visual_milliseconds; }
    value(serde_json::json!({ "plan": plan, "cachePut": cache_put }))
}

// ---------- orientation execution state machine ----------

#[derive(Deserialize, Default)]
#[serde(rename_all = "camelCase", default)]
struct CopyPlanRequest {
    plan: Plan,
    options: Options,
    matches: bool,
    same_path: bool,
    target_exists: bool,
    fast_allowed: bool,
}

fn orientation_copy_plan(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    let request: CopyPlanRequest = serde_json::from_value(payload).map_err(|e| failure(e.to_string()))?;
    let mut plan = request.plan;
    let video = is_video_path(&plan.source);
    let mut action = "copy";
    if is_review_category(&plan.category) {
        let error = plan.error.clone();
        keep_for_review(&mut plan, Some(error));
        action = "return";
    } else if video && (!is_axis(&plan.category) || !accepts(&plan.orientation_source, request.options.orientation_mode)) {
        keep_for_review(&mut plan, Some("视频缺少当前策略的有效识别结论，原位保留待人工确认".to_owned()));
        action = "return";
    } else if !request.matches {
        keep_for_review(&mut plan, None);
        action = "return";
    } else if request.same_path {
        action = "same_path";
    } else if request.fast_allowed {
        if request.target_exists {
            keep_for_review(&mut plan, Some("分类目标已存在，未覆盖，源文件保留。".to_owned()));
            action = "return";
        } else {
            action = "fast_rename";
        }
    } else if request.target_exists {
        if plan.requires_rotation_fix && !plan.rotation_fixed {
            keep_for_review(&mut plan, Some("分类目标已存在，未覆盖；方向修正未执行，原件保留。".to_owned()));
            action = "return";
        } else {
            action = "existing_copy";
        }
    } else if plan.requires_rotation_fix && !plan.rotation_fixed {
        action = "rotate_then_copy";
    }
    value(serde_json::json!({ "plan": plan, "action": action }))
}

fn orientation_copy_renamed(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    #[derive(Deserialize, Default)]
    #[serde(rename_all = "camelCase", default)]
    struct Request {
        plan: Plan,
        error_code: i32,
        identity_ok: bool,
        source_exists: bool,
        win32_message: String,
    }
    let request: Request = serde_json::from_value(payload).map_err(|e| failure(e.to_string()))?;
    let mut plan = request.plan;
    if request.error_code == 0 {
        if !request.identity_ok || request.source_exists {
            return Err(failure("移动后文件身份发生变化，请保留清单核对。"));
        }
        plan.status = "moved".to_owned();
        plan.was_copied = true;
        plan.archive_destination = None;
        return value(serde_json::json!({ "plan": plan, "action": "done" }));
    }
    if request.error_code != 17 {
        keep_for_review(&mut plan, Some(format!("同盘移动失败，未覆盖目标，原件保留。{}", request.win32_message)));
        return value(serde_json::json!({ "plan": plan, "action": "return" }));
    }
    value(serde_json::json!({ "plan": plan, "action": "retry_copy" }))
}

fn orientation_copy_copied(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    #[derive(Deserialize, Default)]
    #[serde(rename_all = "camelCase", default)]
    struct Request { plan: Plan, verified: bool }
    let request: Request = serde_json::from_value(payload).map_err(|e| failure(e.to_string()))?;
    let mut plan = request.plan;
    if !request.verified {
        plan.status = "copy_verification_failed".to_owned();
        plan.error = "分类副本 SHA256 核验失败，保留 Pending，原件不动".to_owned();
        return value(serde_json::json!({ "plan": plan, "action": "throw" }));
    }
    plan.status = "copied".to_owned();
    plan.was_copied = true;
    value(serde_json::json!({ "plan": plan, "action": "done" }))
}

fn orientation_existing(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    #[derive(Deserialize, Default)]
    #[serde(rename_all = "camelCase", default)]
    struct Request { plan: Plan, delete_originals: bool, same_size: bool }
    let request: Request = serde_json::from_value(payload).map_err(|e| failure(e.to_string()))?;
    let mut plan = request.plan;
    let action;
    if request.same_size {
        plan.status = "exists_same_size".to_owned();
        action = if request.delete_originals { "done" } else { "archive" };
    } else {
        plan.status = "exists_different_size_not_copied".to_owned();
        action = "done";
    }
    value(serde_json::json!({ "plan": plan, "action": action }))
}

fn orientation_archive_decide(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    #[derive(Deserialize, Default)]
    #[serde(rename_all = "camelCase", default)]
    struct Request {
        plan: Plan,
        matches: bool,
        destination_exists: bool,
        verified_expected: bool,
        content_matches: bool,
    }
    let request: Request = serde_json::from_value(payload).map_err(|e| failure(e.to_string()))?;
    let mut plan = request.plan;
    if is_review_category(&plan.category) || plan.archive_destination.is_none() {
        return value(serde_json::json!({ "plan": plan, "action": "return" }));
    }
    if !request.matches || !request.destination_exists {
        plan.status = "archive_source_or_copy_unverified".to_owned();
        plan.error = "分类副本或原件状态无法确认，原件保留原位".to_owned();
        return value(serde_json::json!({ "plan": plan, "action": "return" }));
    }
    if !request.verified_expected && !request.content_matches {
        plan.status = "archive_existing_copy_content_mismatch".to_owned();
        plan.error = "分类副本 SHA256 不匹配，原件保留原位".to_owned();
        return value(serde_json::json!({ "plan": plan, "action": "return" }));
    }
    if !request.matches {
        keep_for_review(&mut plan, None);
        return value(serde_json::json!({ "plan": plan, "action": "return" }));
    }
    value(serde_json::json!({ "plan": plan, "action": "proceed" }))
}

fn orientation_archive_result(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    #[derive(Deserialize, Default)]
    #[serde(rename_all = "camelCase", default)]
    struct Request { plan: Plan, outcome: String, error: String }
    let request: Request = serde_json::from_value(payload).map_err(|e| failure(e.to_string()))?;
    let mut plan = request.plan;
    match request.outcome.as_str() {
        "success" => plan.status = "original_archived".to_owned(),
        "target_exists" => {
            plan.status = "archive_target_exists_source_kept".to_owned();
            plan.error = "原素材归置目标已存在，未覆盖，源文件保留".to_owned();
        }
        _ => {
            plan.status = "archive_failed".to_owned();
            plan.error = format!("原素材归置未确认完成，保留 Pending: {}", request.error);
        }
    }
    value(serde_json::json!({ "plan": plan }))
}

fn orientation_rotation_prepare(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    #[derive(Deserialize, Default)]
    #[serde(rename_all = "camelCase", default)]
    struct Request {
        plan: Plan,
        matches: bool,
        target_valid: bool,
        formatable: bool,
        original_rotation: i32,
        content_matches: bool,
    }
    let request: Request = serde_json::from_value(payload).map_err(|e| failure(e.to_string()))?;
    let mut plan = request.plan;
    if !request.matches {
        keep_for_review(&mut plan, None);
        return value(serde_json::json!({ "plan": plan, "action": "return" }));
    }
    if !matches!(plan.target_rotation, 0 | 90 | 180 | 270) || !request.formatable
        || request.original_rotation != plan.rotation
    {
        keep_for_review(&mut plan, Some("旋转标记已变化或格式不支持原位修正，原件保留待人工确认".to_owned()));
        return value(serde_json::json!({ "plan": plan, "action": "return" }));
    }
    if !request.target_valid || !request.content_matches {
        keep_for_review(&mut plan, Some("修正前文件内容发生变化，原件保留".to_owned()));
        return value(serde_json::json!({ "plan": plan, "action": "return" }));
    }
    value(serde_json::json!({ "plan": plan, "action": "proceed" }))
}

fn orientation_rotation_failed(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    #[derive(Deserialize, Default)]
    #[serde(rename_all = "camelCase", default)]
    struct Request { plan: Plan, restored: bool, error: String }
    let request: Request = serde_json::from_value(payload).map_err(|e| failure(e.to_string()))?;
    let mut plan = request.plan;
    if request.restored {
        keep_for_review(&mut plan, Some(format!("旋转修正失败，已恢复原旋转标记：{}", request.error)));
    } else {
        return Err(failure(format!("旋转修正结果无法确认，保留 Pending 供人工核对：{}", request.error)));
    }
    value(serde_json::json!({ "plan": plan, "action": "return" }))
}

fn orientation_rotation_applied(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    #[derive(Deserialize, Default)]
    #[serde(rename_all = "camelCase", default)]
    struct Request {
        plan: Plan,
        source_length: i64,
        source_mtime_nanoseconds: i64,
        current_length: i64,
        current_mtime_nanoseconds: i64,
    }
    let request: Request = serde_json::from_value(payload).map_err(|e| failure(e.to_string()))?;
    let mut plan = request.plan;
    plan.rotation = plan.target_rotation;
    if matches!(plan.rotation, 90 | 270) && plan.width.is_some() && plan.height.is_some() {
        plan.display_width = plan.height;
        plan.display_height = plan.width;
    } else {
        plan.display_width = plan.width;
        plan.display_height = plan.height;
    }
    plan.rotation_fixed = true;
    plan.source_length = request.source_length;
    plan.source_mtime_nanoseconds = request.source_mtime_nanoseconds;
    if request.source_length < 0 || request.current_length != request.source_length
        || request.current_mtime_nanoseconds != request.source_mtime_nanoseconds
    {
        keep_for_review(&mut plan, Some("旋转修正后源文件状态无法确认".to_owned()));
    }
    value(serde_json::json!({ "plan": plan }))
}

fn orientation_verify(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    #[derive(Deserialize, Default)]
    #[serde(rename_all = "camelCase", default)]
    struct Request {
        plan: Plan,
        source_exists: bool,
        destination_exists: bool,
        archive_exists: bool,
        source_length: Option<i64>,
        destination_length: Option<i64>,
        archive_length: Option<i64>,
        rotation_read_ok: bool,
        rotation: i32,
    }
    let request: Request = serde_json::from_value(payload).map_err(|e| failure(e.to_string()))?;
    let plan = request.plan;
    let source_ok = match plan.status.as_str() {
        "moved" => !request.source_exists && request.destination_exists && request.destination_length == Some(plan.source_length),
        "original_archived" => plan.archive_destination.is_some() && request.archive_exists && !request.source_exists
            && request.destination_exists && request.archive_length == request.destination_length,
        _ => request.destination_exists && request.source_exists && request.source_length == request.destination_length,
    };
    let rotation_ok = !plan.rotation_fixed
        || (request.destination_exists && request.rotation_read_ok && request.rotation == plan.target_rotation);
    value(serde_json::json!({ "ok": source_ok && rotation_ok }))
}

fn orientation_delete_decide(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    #[derive(Deserialize, Default)]
    #[serde(rename_all = "camelCase", default)]
    struct Request {
        plan: Plan,
        mode: i32,
        same_path: bool,
        matches: bool,
        destination_exists: bool,
        content_matches: bool,
    }
    let request: Request = serde_json::from_value(payload).map_err(|e| failure(e.to_string()))?;
    let mut plan = request.plan;
    let video = is_video_path(&plan.source);
    if is_review_category(&plan.category) {
        let error = plan.error.clone();
        keep_for_review(&mut plan, Some(error));
        return value(serde_json::json!({ "plan": plan, "action": "skip" }));
    }
    if !video {
        plan.status = "image_original_kept".to_owned();
        return value(serde_json::json!({ "plan": plan, "action": "skip" }));
    }
    if !accepts(&plan.orientation_source, request.mode) {
        keep_for_review(&mut plan, Some("视频缺少当前策略的有效识别结论，原位保留待人工确认".to_owned()));
        return value(serde_json::json!({ "plan": plan, "action": "skip" }));
    }
    if request.same_path {
        return value(serde_json::json!({ "plan": plan, "action": "skip" }));
    }
    if !request.matches || !request.destination_exists {
        return value(serde_json::json!({ "plan": plan, "action": "skip" }));
    }
    if !request.content_matches {
        plan.status = "delete_copy_content_mismatch".to_owned();
        plan.error = "分类副本 SHA256 不匹配，未删除原件".to_owned();
        return value(serde_json::json!({ "plan": plan, "action": "skip" }));
    }
    value(serde_json::json!({ "plan": plan, "action": "delete" }))
}

fn orientation_delete_result(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    #[derive(Deserialize, Default)]
    #[serde(rename_all = "camelCase", default)]
    struct Request { plan: Plan, outcome: String }
    let request: Request = serde_json::from_value(payload).map_err(|e| failure(e.to_string()))?;
    let mut plan = request.plan;
    let action = match request.outcome.as_str() {
        "deleted" => { plan.status = "original_deleted_after_verify".to_owned(); "deleted" }
        "verification_changed" => {
            plan.status = "delete_verification_changed".to_owned();
            plan.error = "删除前文件发生变化，未删除原件".to_owned();
            "skip"
        }
        _ => "skip",
    };
    value(serde_json::json!({ "plan": plan, "action": action }))
}

fn orientation_complete(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    #[derive(Deserialize, Default)]
    #[serde(rename_all = "camelCase", default)]
    struct Request { plans: Vec<Plan>, exit_code: i32, message: String }
    let request: Request = serde_json::from_value(payload).map_err(|e| failure(e.to_string()))?;
    let copied = request.plans.iter().filter(|p| p.was_copied).count() as i32;
    let skipped = request.plans.iter().filter(|p| !p.was_copied && p.category != "review").count() as i32;
    let review = request.plans.iter().filter(|p| p.category == "review").count() as i32;
    let mut status_counts: BTreeMap<String, i32> = BTreeMap::new();
    for plan in &request.plans { *status_counts.entry(plan.status.clone()).or_insert(0) += 1; }
    let mut summary: BTreeMap<String, BTreeMap<String, i32>> = BTreeMap::new();
    for plan in &request.plans {
        let group = summary.entry(plan.group_name.clone()).or_default();
        *group.entry(plan.category_name.clone()).or_insert(0) += 1;
    }
    let success = request.exit_code == 0;
    let message = if request.message.is_empty() {
        format!("方向整理{}：已分类 {}，跳过 {}，待确认 {}。", if success { "完成" } else { "未全部完成" }, copied, skipped, review)
    } else { request.message };
    value(serde_json::json!({
        "copied": copied, "skipped": skipped, "review": review, "success": success,
        "message": message, "statusCounts": status_counts, "summary": summary
    }))
}

// ---------- reports ----------

fn markdown_cell(value: &str) -> String {
    value.replace('|', "\\|").replace('\r', " ").replace('\n', " ").replace('`', "\\`")
}

fn report_extension(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    #[derive(Deserialize, Default)]
    #[serde(rename_all = "camelCase", default)]
    struct Request {
        root: String,
        dry_run: bool,
        cancelled: bool,
        success: bool,
        message: String,
        copied: i32,
        skipped: i32,
        review: i32,
        horizontal_count: i32,
        vertical_count: i32,
        square_count: i32,
        image_raw_count: i32,
        review_count: i32,
        location_record_failed: bool,
        location_record_path: String,
        report_path: String,
        outcomes: Vec<ExtensionOutcomeIn>,
        enumeration_errors: Vec<String>,
        generated_at: String,
        markdown_time: String,
    }
    let request: Request = serde_json::from_value(payload).map_err(|e| failure(e.to_string()))?;
    let outcomes: Vec<Value> = request.outcomes.iter().map(|item| {
        serde_json::json!({
            "extension": extension_of(&item.source), "source": item.source, "target": item.target,
            "copied": item.copied, "archive": item.archive, "move_method": item.move_method,
            "retained_copy": item.retained_copy, "cancelled": item.cancelled, "error": item.error
        })
    }).collect();
    let payload = serde_json::json!({
        "schema": "mediatools.sorter.report.v1",
        "kind": "extension",
        "generated_at": request.generated_at,
        "root": request.root,
        "dry_run": request.dry_run,
        "cancelled": request.cancelled,
        "success": request.success,
        "message": request.message,
        "undo_supported": !request.location_record_failed && request.copied > 0 && !request.location_record_path.is_empty(),
        "location_record_path": request.location_record_path,
        "undo_manifest_path": "",
        "summary": {
            "total": request.outcomes.len(),
            "copied": request.copied,
            "skipped": request.skipped,
            "review": request.review,
            "horizontal_count": request.horizontal_count,
            "vertical_count": request.vertical_count,
            "square_count": request.square_count,
            "image_raw_count": request.image_raw_count,
            "review_count": request.review_count
        },
        "outcomes": outcomes,
        "enumeration_errors": request.enumeration_errors
    });
    let json = serde_json::to_string_pretty(&payload).map_err(|e| failure(e.to_string()))?;
    let mut markdown = String::new();
    markdown.push_str("# 素材整理报告\n\n");
    markdown.push_str(&format!("- 时间：{}\n", request.markdown_time));
    markdown.push_str(&format!("- 目录：{}\n", markdown_cell(&request.root)));
    let state = if request.dry_run { "预览，未移动文件" } else if request.cancelled { "已取消" } else if request.success { "完成" } else { "未全部完成" };
    markdown.push_str(&format!("- 状态：{}\n", state));
    markdown.push_str(&format!("- 移动：{}；未移动：{}；失败/未完成：{}\n", request.copied, request.skipped, request.review));
    markdown.push_str(&format!("- 机器清单（JSON）：{}\n", markdown_cell(&request.report_path)));
    if !request.location_record_path.is_empty() {
        markdown.push_str(&format!("- 位置记录（JSON）：{}\n", markdown_cell(&request.location_record_path)));
    }
    markdown.push_str("\n| 后缀 | 文件 | 结果 | 移动方式 | 说明 |\n| --- | --- | --- | --- | --- |\n");
    for item in &request.outcomes {
        let result = if item.copied { "已移动" } else if item.cancelled { "已取消，未移动" }
            else if !item.error.is_empty() { "失败/保留" } else { "未移动" };
        markdown.push_str(&format!("| {} | {} | {} | {} | {} |\n",
            markdown_cell(&extension_of(&item.source)), markdown_cell(&item.source), result,
            markdown_cell(&item.move_method), markdown_cell(&item.error)));
    }
    for error in &request.enumeration_errors {
        markdown.push_str(&format!("| 目录 |  | 失败 |  | {} |\n", markdown_cell(error)));
    }
    value(serde_json::json!({ "json": json, "markdown": markdown }))
}

fn report_orientation(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    #[derive(Deserialize, Default)]
    #[serde(rename_all = "camelCase", default)]
    struct Request {
        root: String,
        options: Options,
        plans: Vec<Plan>,
        result_verified: i32,
        result_missing_or_bad: i32,
        result_deleted: i32,
        result_delete_skipped: i32,
        result_message: String,
        manifest_path: String,
        report_path: String,
        dry_run: bool,
        success: bool,
        generated_at: String,
        markdown_time: String,
    }
    let request: Request = serde_json::from_value(payload).map_err(|e| failure(e.to_string()))?;
    let copied = request.plans.iter().filter(|p| p.was_copied).count();
    let skipped = request.plans.iter().filter(|p| !p.was_copied && p.category != "review").count();
    let review = request.plans.iter().filter(|p| p.category == "review").count();
    let frames: i64 = request.plans.iter().map(|p| p.frames_used as i64).sum();
    let rotation_fixed = request.plans.iter().filter(|p| p.rotation_fixed).count();
    let visual_ms_sum: f64 = request.plans.iter().map(|p| p.visual_milliseconds).sum();
    let visual_ms = (visual_ms_sum * 100.0).round() / 100.0;
    let plans_json: Vec<Value> = request.plans.iter().map(|plan| serde_json::json!({
        "group_name": plan.group_name, "group_folder": plan.group_folder,
        "category": plan.category, "category_name": plan.category_name, "status": plan.status,
        "width": plan.width, "height": plan.height, "rotation": plan.rotation,
        "display_width": plan.display_width, "display_height": plan.display_height,
        "orientation_source": plan.orientation_source, "visual_rotation": plan.visual_rotation,
        "visual_score": plan.visual_score, "requires_rotation_fix": plan.requires_rotation_fix,
        "target_rotation": plan.target_rotation, "rotation_fixed": plan.rotation_fixed,
        "source": plan.source, "destination": plan.destination,
        "archive_destination": if plan.status == "original_archived" { plan.archive_destination.clone().unwrap_or_default() } else { String::new() },
        "error": plan.error, "frames_used": plan.frames_used, "was_copied": plan.was_copied,
        "review": plan.review, "source_length": plan.source_length,
        "source_mtime_nanoseconds": plan.source_mtime_nanoseconds,
        "identify_milliseconds": plan.identify_milliseconds, "visual_milliseconds": plan.visual_milliseconds,
        "ffprobe_processes": plan.ffprobe_processes
    })).collect();
    let body = serde_json::json!({
        "schema": "mediatools.sorter.report.v1",
        "kind": "orientation",
        "generated_at": request.generated_at,
        "root": request.root,
        "mode": if request.options.orientation_mode == 1 { "accurate" } else { "fast" },
        "workers": request.options.workers.clamp(1, 32),
        "direct_ml_requested": request.options.enable_direct_ml,
        "dry_run": request.dry_run,
        "success": request.success,
        "exit_code": if request.success { 0 } else { 1 },
        "message": request.result_message,
        "undo_supported": !request.dry_run && !request.manifest_path.is_empty(),
        "manifest_path": request.manifest_path,
        "summary": {
            "total": request.plans.len(), "copied": copied, "skipped": skipped, "review": review,
            "verified": request.result_verified, "missing_or_bad": request.result_missing_or_bad,
            "deleted": request.result_deleted, "delete_skipped": request.result_delete_skipped,
            "frames_used": frames, "rotation_fixed": rotation_fixed, "visual_milliseconds": visual_ms
        },
        "plans": plans_json
    });
    let json = serde_json::to_string_pretty(&body).map_err(|e| failure(e.to_string()))?;
    let mut markdown = String::new();
    markdown.push_str("# 方向整理报告\n\n");
    markdown.push_str(&format!("- 时间：{}\n", request.markdown_time));
    markdown.push_str(&format!("- 目录：{}\n", markdown_cell(&request.root)));
    let state = if request.dry_run { "预览，未移动文件" } else if request.result_missing_or_bad == 0 { "完成" } else { "未全部完成" };
    markdown.push_str(&format!("- 状态：{}\n", state));
    markdown.push_str(&format!("- 总计：{}；待确认：{}\n", request.plans.len(), review));
    markdown.push_str(&format!("- 实际抽帧：{} 帧\n", frames));
    if !request.dry_run {
        markdown.push_str(&format!("- 已删除原件：{}；跳过删除：{}\n", request.result_deleted, request.result_delete_skipped));
    }
    if request.plans.iter().any(|p| p.status == "moved") {
        markdown.push_str("- 快速同卷移动只按文件标识、时间和长度核对。撤销只恢复位置，不校验文件内容。\n");
    }
    markdown.push_str(&format!("- 机器清单（JSON）：{}\n", markdown_cell(&request.report_path)));
    if !request.dry_run && !request.manifest_path.is_empty() {
        markdown.push_str(&format!("- 撤销清单（JSON）：{}\n", markdown_cell(&request.manifest_path)));
    }
    markdown.push_str("\n| 分类 | 数量 | 文件 | 识别来源 | 抽帧数 | 说明 |\n| --- | ---: | --- | --- | ---: | --- |\n");
    // Preserve original grouping order (first appearance).
    let mut groups: Vec<String> = Vec::new();
    for plan in &request.plans {
        if !groups.contains(&plan.category_name) { groups.push(plan.category_name.clone()); }
    }
    for group in groups {
        let members: Vec<&Plan> = request.plans.iter().filter(|p| p.category_name == group).collect();
        markdown.push_str(&format!("| {} | {} |  |  |  |  |\n", markdown_cell(&group), members.len()));
        for plan in members {
            markdown.push_str(&format!("|  |  | {} | {} | {} | {} |\n",
                markdown_cell(&plan.source), markdown_cell(&plan.orientation_source),
                plan.frames_used, markdown_cell(&plan.error)));
        }
    }
    value(serde_json::json!({ "json": json, "markdown": markdown }))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn call(name: &str, payload: Value) -> Result<Value, ProcessingError> {
        let cancel = Cancellation::default();
        let op = OPERATIONS.iter().find(|(n, _)| *n == name).unwrap();
        (op.1)(payload, &[], &cancel)
    }

    #[test]
    fn naming_and_category_folder_follow_batch_rules() {
        assert_eq!(base_name("261207 - 副本"), "261207");
        assert_eq!(base_name("花絮 - 副本 (2)"), "花絮");
        let normalized = call("sortplan.naming.normalize", serde_json::json!({
            "horizontalFolderName": "  bad:name", "verticalFolderName": "竖版"
        })).unwrap();
        assert_eq!(normalized["horizontal"], "横版素材");
        assert_eq!(normalized["vertical"], "竖版");
        let skip = call("sortplan.extension.is_category_folder", serde_json::json!({
            "name": "261207arw", "batchName": "261207"
        })).unwrap();
        assert_eq!(skip["skip"], true);
        let skip2 = call("sortplan.extension.is_category_folder", serde_json::json!({
            "name": "normal", "batchName": "261207"
        })).unwrap();
        assert_eq!(skip2["skip"], false);
    }

    #[test]
    fn visual_conflict_requires_three_agreeing_high_confidence_frames() {
        let content = Content { sideways: Some(false), rotation: 0, score: 0.95, frames_used: 3, three_frames_agree: true, error: String::new() };
        let decision = decide_visual("horizontal", 90, &content, true);
        assert_eq!(decision.1, "onnx_corrects_metadata_v1");
        assert!(decision.2);
        let weak = Content { frames_used: 2, ..content };
        let rejected = decide_visual("horizontal", 90, &weak, true);
        assert_eq!(rejected.0, "review");
        assert_eq!(rejected.1, "visual_conflict_review");
    }

    #[test]
    fn orientation_plan_classifies_images_and_uses_metadata_policy() {
        let temp = std::env::temp_dir().join(format!("sortplan-test-{}", std::process::id()));
        let _ = std::fs::create_dir_all(&temp);
        let image = temp.join("a.jpg").to_string_lossy().into_owned();
        std::fs::write(&image, b"x").unwrap();
        let plan = call("sortplan.orientation.plan", serde_json::json!({
            "root": temp.to_string_lossy(), "source": image,
            "options": { "groupMode": 0, "orientationMode": 1, "dateFolderRegex": "^\\d{4,6}$" },
            "currentLength": 1, "currentMtimeNanoseconds": 123, "formatSupportsRotationFix": false
        })).unwrap();
        assert_eq!(plan["plan"]["category"], "image");
        assert_eq!(plan["plan"]["categoryName"], "jpg");
        assert!(plan["plan"]["destination"].as_str().unwrap().ends_with("a.jpg"));
        let _ = std::fs::remove_dir_all(temp);
    }

    #[test]
    fn first_accurate_result_populates_cache_only_for_unchanged_sources() {
        let mut request = serde_json::json!({
            "root": "C:/r", "source": "C:/r/a.mp4",
            "options": { "groupMode": 0, "orientationMode": 1 },
            "capturedLength": 1, "currentLength": 1,
            "capturedMtimeNanoseconds": 123, "currentMtimeNanoseconds": 123,
            "metadata": { "width": 1920, "height": 1080, "displayWidth": 1920, "displayHeight": 1080 },
            "content": { "sideways": false, "score": 0.865, "framesUsed": 1 }
        });
        let first = call("sortplan.orientation.plan", request.clone()).unwrap();
        assert_eq!(first["cachePut"], true);
        assert_eq!(first["plan"]["visualScore"], 0.86);
        request["currentMtimeNanoseconds"] = 124.into();
        let changed = call("sortplan.orientation.plan", request).unwrap();
        assert_eq!(changed["cachePut"], false);
    }

    #[test]
    fn copy_plan_keeps_review_and_declines_unsafe_video_sources() {
        let mut plan = default_plan();
        plan.source = "C:/r/a.mp4".to_owned();
        plan.category = "horizontal".to_owned();
        plan.orientation_source = "metadata".to_owned();
        let result = call("sortplan.orientation.copy.plan", serde_json::json!({
            "plan": plan, "options": { "orientationMode": 2 }, "matches": true, "samePath": false,
            "targetExists": false, "fastAllowed": false
        })).unwrap();
        assert_eq!(result["plan"]["status"], "manual_review_original_kept");
        assert!(result["plan"]["error"].as_str().unwrap().contains("视频缺少当前策略"));
    }

    #[test]
    fn delete_and_verify_decisions_preserve_verification_guards() {
        let mut plan = default_plan();
        plan.source = "C:/r/a.mp4".to_owned();
        plan.destination = "C:/r/dest/a.mp4".to_owned();
        plan.category = "horizontal".to_owned();
        plan.orientation_source = "metadata".to_owned();
        plan.source_length = 5;
        let decision = call("sortplan.orientation.delete.decide", serde_json::json!({
            "plan": plan, "mode": 0, "samePath": false, "matches": true,
            "destinationExists": true, "contentMatches": true
        })).unwrap();
        assert_eq!(decision["action"], "delete");
        let verified = call("sortplan.orientation.verify", serde_json::json!({
            "plan": plan, "sourceExists": true, "destinationExists": true, "archiveExists": false,
            "sourceLength": 5, "destinationLength": 5, "archiveLength": null,
            "rotationReadOk": false, "rotation": 0
        })).unwrap();
        assert_eq!(verified["ok"], true);
    }
}
