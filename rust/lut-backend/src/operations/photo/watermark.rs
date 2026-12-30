use super::layout::preset_file_path;
use super::model::*;
use super::state::is_within_test_root;
use super::workflow::move_file;
use crate::ProcessingError;
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::collections::{HashMap, HashSet};
use std::fs;
use std::os::windows::fs::MetadataExt;
use std::path::Path;

const OUTPUT_FOLDER: &str = "水印";
const EXTENSIONS: [&str; 9] = [".jpg", ".jpeg", ".png", ".bmp", ".tif", ".tiff", ".webp", ".heic", ".heif"];

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct QueueItemState {
    #[serde(default)]
    pub source_path: String,
    #[serde(default)]
    pub source_root: Option<String>,
    #[serde(default)]
    pub display_width: i32,
    #[serde(default)]
    pub display_height: i32,
    #[serde(default)]
    pub override_mode: i32,
    #[serde(default)]
    pub status: String,
}
impl QueueItemState {
    pub fn portrait(&self) -> bool {
        let detected = if self.display_width >= self.display_height { 1 } else { 2 };
        let chosen = if self.override_mode == 0 { detected } else { self.override_mode };
        chosen == 2
    }
    pub fn skipped(&self) -> bool {
        self.override_mode == 3
    }
}

fn placement_from_slot(slot: &WatermarkSlotState) -> LocalPlacementState {
    slot.placement()
}

pub(crate) fn calculate_rect(item: &QueueItemState, preset: &WatermarkPresetState) -> Result<(i32, i32, i32, i32), ProcessingError> {
    let portrait = item.portrait();
    let Some(slot) = preset.slot_opt(portrait) else {
        return Err(failure("图片或水印尺寸无效。"));
    };
    if slot.width <= 0 || slot.height <= 0 || item.display_width <= 0 || item.display_height <= 0 {
        return Err(failure("图片或水印尺寸无效。"));
    }
    let placement = placement_from_slot(slot);
    let horizontal = item.display_width as f64 / slot.width as f64;
    let vertical = item.display_height as f64 / slot.height as f64;
    let local = preset.overlay_mode == 1;
    let scale = if local {
        (horizontal * placement.scale_percent / 100.0).min(vertical)
    } else if preset.full_frame_fit == 1 {
        horizontal.max(vertical)
    } else {
        horizontal.min(vertical)
    };
    let mark_width = ((slot.width as f64 * scale).round_ties_even() as i32).max(1);
    let mark_height = ((slot.height as f64 * scale).round_ties_even() as i32).max(1);
    let position = |length: i32, size: i32, anchor: i32, offset: f64| -> i32 {
        if !local {
            return (length - size) / 2;
        }
        let margin = length as f64 * placement.margin_percent / 100.0;
        let origin = match anchor {
            0 => margin,
            1 => (length - size) as f64 / 2.0,
            _ => length as f64 - size as f64 - margin,
        };
        let value = (origin + offset * length as f64 / 100.0).clamp(0.0, (length - size) as f64);
        value.round_ties_even() as i32
    };
    let x = position(
        item.display_width,
        mark_width,
        placement.anchor % 3,
        placement.offset_x_percent,
    );
    let y = position(
        item.display_height,
        mark_height,
        placement.anchor / 3,
        placement.offset_y_percent,
    );
    Ok((x, y, mark_width, mark_height))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CalculateRequest {
    item: QueueItemState,
    preset: WatermarkPresetState,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct RectResponse {
    x: i32,
    y: i32,
    width: i32,
    height: i32,
}
pub(crate) fn calculate_layout(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: CalculateRequest = parse(payload)?;
    let (x, y, width, height) = calculate_rect(&request.item, &request.preset)?;
    value(RectResponse { x, y, width, height })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct DragRequest {
    placement: LocalPlacementState,
    #[serde(default, deserialize_with = "de_f64_public")]
    delta_x: f64,
    #[serde(default, deserialize_with = "de_f64_public")]
    delta_y: f64,
    #[serde(default, deserialize_with = "de_f64_public")]
    view_width: f64,
    #[serde(default, deserialize_with = "de_f64_public")]
    view_height: f64,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct PlacementResponse {
    placement: LocalPlacementState,
}
pub(crate) fn apply_drag_delta(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: DragRequest = parse(payload)?;
    let mut placement = request.placement;
    if request.view_width > 0.0 && request.view_height > 0.0 {
        placement.offset_x_percent =
            (placement.offset_x_percent + 100.0 * request.delta_x / request.view_width).clamp(-100.0, 100.0);
        placement.offset_y_percent =
            (placement.offset_y_percent + 100.0 * request.delta_y / request.view_height).clamp(-100.0, 100.0);
    }
    value(PlacementResponse { placement })
}

// ---------- preset / options normalization ----------

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct PlacementRequest {
    placement: LocalPlacementState,
}
pub(crate) fn normalize_placement(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: PlacementRequest = parse(payload)?;
    let mut placement = request.placement;
    placement.normalize();
    value(PlacementResponse { placement })
}

pub(crate) fn normalize_slot(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: SlotResponseRequest = parse(payload)?;
    let mut slot = request.slot;
    slot.normalize();
    value(SlotResponse { slot })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SlotResponseRequest {
    slot: WatermarkSlotState,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct PresetRequest {
    preset: WatermarkPresetState,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct PresetResponse {
    preset: WatermarkPresetState,
}
pub(crate) fn normalize_preset(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: PresetRequest = parse(payload)?;
    let mut preset = request.preset;
    preset.normalize();
    value(PresetResponse { preset })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct OptionsRequest {
    options: WatermarkOptionsState,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct OptionsResponse {
    options: WatermarkOptionsState,
}
pub(crate) fn normalize_options(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: OptionsRequest = parse(payload)?;
    let mut options = request.options;
    options.normalize();
    value(OptionsResponse { options })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct NameRequest {
    #[serde(default)]
    name: Option<String>,
}
#[derive(Serialize)]
struct BoolResponse {
    value: bool,
}
pub(crate) fn valid_preset_name(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: NameRequest = parse(payload)?;
    value(BoolResponse {
        value: request.name.as_deref().map(valid_name).unwrap_or(false),
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct FolderRequest {
    id: String,
    base_root: String,
}
#[derive(Serialize)]
struct FolderResponse {
    folder: String,
}
pub(crate) fn preset_folder(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: FolderRequest = parse(payload)?;
    let base = trim_ending_separator(&request.base_root);
    value(FolderResponse {
        folder: combine(&base, &normalize_guid(&request.id)),
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct FilePathRequest {
    preset: WatermarkPresetState,
    portrait: bool,
    base_root: String,
}
#[derive(Serialize)]
struct FilePathResponse {
    path: String,
}
pub(crate) fn preset_file_path_handler(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: FilePathRequest = parse(payload)?;
    value(FilePathResponse {
        path: preset_file_path(&request.preset, request.portrait, &request.base_root),
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ReadyRequest {
    preset: WatermarkPresetState,
    portrait: bool,
    base_root: String,
}
pub(crate) fn preset_ready(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: ReadyRequest = parse(payload)?;
    let path = preset_file_path(&request.preset, request.portrait, &request.base_root);
    value(BoolResponse {
        value: Path::new(&path).is_file(),
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SelectValidateRequest {
    path: String,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct SelectPathResponse {
    file_name: String,
}
pub(crate) fn select_validate(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: SelectValidateRequest = parse(payload)?;
    if !extension(&request.path).eq_ignore_ascii_case(".png") {
        return Err(failure("请选择带透明区域的 PNG 水印。"));
    }
    value(SelectPathResponse {
        file_name: file_name(&request.path),
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SlotSelectedRequest {
    slot: WatermarkSlotState,
    path: String,
    width: i32,
    height: i32,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct SlotResponse {
    slot: WatermarkSlotState,
}
pub(crate) fn slot_selected(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: SlotSelectedRequest = parse(payload)?;
    let mut slot = request.slot;
    slot.pending_path = Some(request.path.clone());
    slot.cached_file_name.clear();
    slot.original_file_name = file_name(&request.path);
    slot.width = request.width;
    slot.height = request.height;
    value(SlotResponse { slot })
}

// ---------- cached presets ----------

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CachePlanRequest {
    draft: WatermarkPresetState,
    name: String,
    base_root: String,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct CachePlanResponse {
    saved: WatermarkPresetState,
    landscape_path: String,
    portrait_path: String,
}
pub(crate) fn cache_plan(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: CachePlanRequest = parse(payload)?;
    let landscape_path = preset_file_path(&request.draft, false, &request.base_root);
    let portrait_path = preset_file_path(&request.draft, true, &request.base_root);
    if !Path::new(&landscape_path).is_file() || !Path::new(&portrait_path).is_file() {
        return Err(failure("请先配齐横版和竖版水印。"));
    }
    let mut saved = request.draft;
    saved.id = new_guid();
    saved.name = request.name;
    value(CachePlanResponse {
        saved,
        landscape_path,
        portrait_path,
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ImportBeginRequest {
    preset_id: String,
    base_root: String,
    source_path: String,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ImportBeginResponse {
    name: String,
    destination: String,
    temporary: String,
}
pub(crate) fn import_begin(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: ImportBeginRequest = parse(payload)?;
    let folder = combine(
        &trim_ending_separator(&request.base_root),
        &normalize_guid(&request.preset_id),
    );
    fs::create_dir_all(&folder).map_err(|error| failure(error.to_string()))?;
    let name = format!("{}.png", normalize_guid(&new_guid()));
    let destination = combine(&folder, &name);
    let temporary = format!("{destination}.part");
    // Copy into a private temp file; the caller validates it before commit.
    if let Err(error) = fs::copy(&request.source_path, &temporary) {
        let _ = fs::remove_file(&temporary);
        return Err(failure(error.to_string()));
    }
    value(ImportBeginResponse {
        name,
        destination,
        temporary,
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ImportCommitRequest {
    temporary: String,
    destination: String,
}
pub(crate) fn import_commit(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: ImportCommitRequest = parse(payload)?;
    move_file(&request.temporary, &request.destination, false).map_err(failure)?;
    value(json!({}))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CleanupFileRequest {
    temporary: String,
}
pub(crate) fn import_cleanup(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: CleanupFileRequest = parse(payload)?;
    match fs::remove_file(&request.temporary) {
        Ok(()) => {}
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
        Err(error) => return Err(failure(error.to_string())),
    }
    value(json!({}))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct RemoveCacheRequest {
    preset: WatermarkPresetState,
    base_root: String,
}
pub(crate) fn remove_cache(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: RemoveCacheRequest = parse(payload)?;
    for portrait in [false, true] {
        let Some(slot) = request.preset.slot_opt(portrait) else {
            continue;
        };
        if !valid_name(&slot.cached_file_name) {
            continue;
        }
        let folder = combine(
            &trim_ending_separator(&request.base_root),
            &normalize_guid(&request.preset.id),
        );
        if !Path::new(&folder).is_dir() {
            continue;
        }
        if let Ok(metadata) = fs::symlink_metadata(&folder) {
            if metadata.file_attributes() & 0x400 != 0 {
                continue;
            }
        }
        fs::remove_file(combine(&folder, &slot.cached_file_name)).map_err(|error| failure(error.to_string()))?;
        if let Ok(mut entries) = fs::read_dir(&folder) {
            if entries.next().is_none() {
                fs::remove_dir(&folder).map_err(|error| failure(error.to_string()))?;
            }
        }
    }
    value(json!({}))
}

// ---------- output paths / expansion / publishing ----------

fn is_output_folder(name: &str) -> bool {
    name == OUTPUT_FOLDER || name == "已加水印"
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ExpandRequest {
    #[serde(default)]
    inputs: Vec<String>,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ExpandedEntry {
    path: String,
    root: Option<String>,
}
#[derive(Serialize)]
struct ExpandResponse {
    entries: Vec<ExpandedEntry>,
}
pub(crate) fn expand(payload: Value, _binary: &[u8], cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: ExpandRequest = parse(payload)?;
    let mut seen: HashSet<String> = HashSet::new();
    let mut entries = Vec::new();
    for input in request.inputs {
        if input.trim().is_empty() {
            continue;
        }
        let full = normalize_full(&input)?;
        let root = trim_ending_separator(&full);
        if root.split('\\').any(is_output_folder) {
            continue;
        }
        let mut pending: Vec<String> = vec![root.clone()];
        while let Some(path) = pending.pop() {
            cancel.check()?;
            if !seen.insert(path.to_lowercase()) {
                continue;
            }
            let path_obj = Path::new(&path);
            if path_obj.is_dir() {
                if is_output_folder(&file_name(&path)) {
                    continue;
                }
                let Ok(read_dir) = fs::read_dir(path_obj) else {
                    continue;
                };
                let mut children = Vec::new();
                for entry in read_dir.flatten() {
                    cancel.check()?;
                    if let Ok(metadata) = entry.metadata() {
                        if metadata.file_attributes() & 0x400 != 0 {
                            continue;
                        }
                    }
                    children.push(path_text(&entry.path()));
                }
                for child in children {
                    pending.push(child);
                }
            } else if EXTENSIONS
                .iter()
                .any(|candidate| candidate.eq_ignore_ascii_case(&extension(&path)))
                && path_obj.is_file()
            {
                entries.push(ExpandedEntry {
                    root: if path == root { None } else { Some(root.clone()) },
                    path,
                });
            }
        }
    }
    value(ExpandResponse { entries })
}

fn destination_impl(item: &QueueItemState, options: &WatermarkOptionsState, test_root: &Option<String>) -> Result<String, ProcessingError> {
    let parent = parent_path(&item.source_path);
    let mut directory = combine(&parent, OUTPUT_FOLDER);
    if options.use_custom_output_directory {
        let custom = &options.custom_output_directory;
        if !Path::new(custom).is_absolute() {
            return Err(failure("请先选择输出文件夹。"));
        }
        let relative = match &item.source_root {
            None => String::new(),
            Some(root) => relative_path(root, &parent),
        };
        if Path::new(&relative).has_root() || relative.split('\\').any(|part| part == "..") {
            return Err(failure("文件不在所选目录内。"));
        }
        let combined = if relative.is_empty() {
            custom.clone()
        } else {
            combine(custom, &relative)
        };
        directory = normalize_full(&combined)?;
    }
    if let Some(root) = test_root {
        if !is_within_test_root(&directory, root) {
            return Err(failure("测试模式只允许写入测试目录。"));
        }
    }
    let source_ext = extension(&item.source_path);
    let ext = match options.output_format {
        1 => ".jpg".to_owned(),
        2 => ".png".to_owned(),
        _ if source_ext.eq_ignore_ascii_case(".webp")
            || source_ext.eq_ignore_ascii_case(".heic")
            || source_ext.eq_ignore_ascii_case(".heif") =>
        {
            ".png".to_owned()
        }
        _ => source_ext,
    };
    Ok(combine(&directory, &format!("{}{}", file_stem(&item.source_path), ext)))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct DestinationRequest {
    item: QueueItemState,
    options: WatermarkOptionsState,
    #[serde(default)]
    test_root: Option<String>,
}
#[derive(Serialize)]
struct DestinationResponse {
    path: String,
}
pub(crate) fn destination(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: DestinationRequest = parse(payload)?;
    value(DestinationResponse {
        path: destination_impl(&request.item, &request.options, &request.test_root)?,
    })
}

fn publish_impl(temporary: &str, target: &str) -> Result<String, String> {
    let parent = parent_path(target);
    let stem = combine(&parent, &file_stem(target));
    let ext = extension(target);
    for index in 0usize.. {
        let candidate = if index == 0 {
            target.to_owned()
        } else {
            format!("{stem}_{index}{ext}")
        };
        if Path::new(&candidate).exists() {
            continue;
        }
        match move_file(temporary, &candidate, false) {
            Ok(()) => return Ok(candidate),
            Err(error) => {
                if Path::new(&candidate).exists() {
                    continue;
                }
                return Err(error);
            }
        }
    }
    unreachable!()
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct PublishRequest {
    temporary: String,
    target: String,
}
#[derive(Serialize)]
struct PublishedResponse {
    published: String,
}
pub(crate) fn publish(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: PublishRequest = parse(payload)?;
    value(PublishedResponse {
        published: publish_impl(&request.temporary, &request.target).map_err(failure)?,
    })
}

// ---------- export planning ----------

#[derive(Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct PendingItem {
    pub item_index: usize,
    pub source_path: String,
    pub temporary: String,
    pub target: String,
    pub extension: String,
}

#[derive(Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct RenderRequestItem {
    index: i32,
    source_path: String,
    watermark_path: String,
    output_path: String,
    extension: String,
    quality: i32,
    keep_metadata: bool,
    opacity: f64,
    x: i64,
    y: i64,
    width: i64,
    height: i64,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ExportPlanRequest {
    #[serde(default)]
    items: Vec<QueueItemState>,
    options: WatermarkOptionsState,
    base_root: String,
    #[serde(default)]
    test_root: Option<String>,
    batch: bool,
    #[serde(default = "one_parallel")]
    max_degree_of_parallelism: i32,
}
fn one_parallel() -> i32 {
    1
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ExportPlanResponse {
    pending: Vec<PendingItem>,
    request: Vec<RenderRequestItem>,
    staging_directories: Vec<String>,
    parallelism: i32,
}

fn cleanup_empty_stage_dirs(directories: &[String]) {
    for directory in directories.iter().rev() {
        let _ = fs::remove_dir(directory);
    }
}

pub(crate) fn export_plan(payload: Value, _binary: &[u8], cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: ExportPlanRequest = parse(payload)?;
    let Some(preset) = request.options.active() else {
        return Err(failure("请先导入水印。"));
    };
    if preset.opacity <= 0.0 {
        return Err(failure("请提高水印不透明度。"));
    }
    let mut landscape = false;
    let mut portrait = false;
    let mut parallelism = request.max_degree_of_parallelism.clamp(1, 2);
    for item in &request.items {
        cancel.check()?;
        if item.skipped() {
            continue;
        }
        if item.portrait() {
            portrait = true;
        } else {
            landscape = true;
        }
        if (item.display_width as i64) * (item.display_height as i64) > 12_000_000 {
            parallelism = 1;
        }
    }
    let ready = |portrait_side: bool| -> bool {
        let path = preset_file_path(preset, portrait_side, &request.base_root);
        Path::new(&path).is_file()
    };
    if (landscape && !ready(false)) || (portrait && !ready(true)) {
        return Err(failure("缺少对应方向的水印，请先补齐或跳过。"));
    }
    if request.batch {
        let mut pending: Vec<PendingItem> = Vec::new();
        let mut staging_directories: Vec<String> = Vec::new();
        let mut staging_by_folder: HashMap<String, String> = HashMap::new();
        let mut outcome: Result<(), ProcessingError> = Ok(());
        for (item_index, item) in request.items.iter().enumerate() {
            if let Err(error) = cancel.check() {
                outcome = Err(error);
                break;
            }
            if item.skipped() {
                continue;
            }
            let target = match destination_impl(item, &request.options, &request.test_root) {
                Ok(value) => value,
                Err(error) => {
                    outcome = Err(error);
                    break;
                }
            };
            let folder = parent_path(&target);
            let key = folder.to_lowercase();
            let stage_directory = if let Some(existing) = staging_by_folder.get(&key) {
                existing.clone()
            } else {
                if let Err(error) = fs::create_dir_all(&folder) {
                    outcome = Err(failure(error.to_string()));
                    break;
                }
                let stage = combine(&folder, &format!(".mts-watermark-{}", normalize_guid(&new_guid())));
                if let Err(error) = fs::create_dir_all(&stage) {
                    outcome = Err(failure(error.to_string()));
                    break;
                }
                staging_by_folder.insert(key, stage.clone());
                staging_directories.push(stage.clone());
                stage
            };
            let ext = extension(&target).to_lowercase();
            let temp = combine(
                &stage_directory,
                &format!("{:05}-{}{}", pending.len(), normalize_guid(&new_guid()), ext),
            );
            pending.push(PendingItem {
                item_index,
                source_path: item.source_path.clone(),
                temporary: temp,
                target,
                extension: ext,
            });
        }
        if let Err(error) = outcome {
            cleanup_empty_stage_dirs(&staging_directories);
            return Err(error);
        }
        let mut render_request = Vec::new();
        for (index, entry) in pending.iter().enumerate() {
            let item = &request.items[entry.item_index];
            let rect = match calculate_rect(item, preset) {
                Ok(rect) => rect,
                Err(error) => {
                    cleanup_empty_stage_dirs(&staging_directories);
                    return Err(error);
                }
            };
            render_request.push(RenderRequestItem {
                index: index as i32,
                source_path: item.source_path.clone(),
                watermark_path: preset_file_path(preset, item.portrait(), &request.base_root),
                output_path: entry.temporary.clone(),
                extension: entry.extension.clone(),
                quality: request.options.jpeg_quality,
                keep_metadata: request.options.keep_metadata,
                opacity: preset.opacity,
                x: rect.0 as i64,
                y: rect.1 as i64,
                width: rect.2 as i64,
                height: rect.3 as i64,
            });
        }
        return value(ExportPlanResponse {
            pending,
            request: render_request,
            staging_directories,
            parallelism,
        });
    }
    let mut pending = Vec::new();
    let mut previous_directory: Option<String> = None;
    for (item_index, item) in request.items.iter().enumerate() {
        if let Err(error) = cancel.check() {
            return Err(error);
        }
        if item.skipped() {
            continue;
        }
        let target = destination_impl(item, &request.options, &request.test_root)?;
        let folder = parent_path(&target);
        if previous_directory.as_deref() != Some(folder.as_str()) {
            fs::create_dir_all(&folder).map_err(|error| failure(error.to_string()))?;
        }
        previous_directory = Some(folder.clone());
        let temporary = combine(&folder, &format!(".{}.part", normalize_guid(&new_guid())));
        let ext = extension(&target).to_lowercase();
        pending.push(PendingItem {
            item_index,
            source_path: item.source_path.clone(),
            temporary,
            target,
            extension: ext,
        });
    }
    value(ExportPlanResponse {
        pending,
        request: Vec::new(),
        staging_directories: Vec::new(),
        parallelism,
    })
}

#[derive(Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct OutcomeData {
    #[serde(default)]
    index: i32,
}
#[derive(Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct RenderOutcome {
    #[serde(default)]
    index: i32,
    #[serde(default)]
    ok: bool,
    #[serde(default)]
    cancelled: bool,
    #[serde(default)]
    timed_out: bool,
    #[serde(default)]
    error: Option<String>,
    #[serde(default)]
    data: Option<OutcomeData>,
    #[serde(default)]
    validation_error: bool,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct OutcomesRequest {
    #[serde(default)]
    pending: Vec<PendingItem>,
    #[serde(default)]
    outcomes: Vec<Option<RenderOutcome>>,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ProgressEntry {
    index: usize,
    source_path: String,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct FailureEntry {
    source_path: String,
    error: String,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct OutcomesResponse {
    successful: Vec<ProgressEntry>,
    failures: Vec<FailureEntry>,
}

fn try_delete(path: &str) {
    if Path::new(path).exists() {
        let _ = fs::remove_file(path);
    }
}

pub(crate) fn apply_outcomes(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: OutcomesRequest = parse(payload)?;
    let mut by_index: HashMap<i32, RenderOutcome> = HashMap::new();
    for outcome in request.outcomes {
        let Some(outcome) = outcome else {
            return Err(failure("水印后端返回的结果无效。"));
        };
        if outcome.index < 0 || outcome.index as usize >= request.pending.len() || by_index.contains_key(&outcome.index) {
            return Err(failure("水印后端返回的结果无效。"));
        }
        by_index.insert(outcome.index, outcome);
    }
    if by_index.len() != request.pending.len() {
        return Err(failure("水印后端返回的结果不完整。"));
    }
    if by_index.values().any(|outcome| outcome.cancelled) {
        return Err(ProcessingError::Cancelled);
    }
    let mut successful = Vec::new();
    let mut failures = Vec::new();
    for (index, entry) in request.pending.iter().enumerate() {
        let outcome = by_index.remove(&(index as i32)).expect("validated outcome");
        if !outcome.ok || outcome.data.is_none() {
            failures.push(FailureEntry {
                source_path: entry.source_path.clone(),
                error: outcome.error.unwrap_or_else(|| "水印处理失败。".to_owned()),
            });
            try_delete(&entry.temporary);
            continue;
        }
        successful.push(ProgressEntry {
            index,
            source_path: entry.source_path.clone(),
        });
    }
    value(OutcomesResponse { successful, failures })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct PublishPlannedRequest {
    #[serde(default)]
    pending: Vec<PendingItem>,
    #[serde(default)]
    successful_indices: Vec<usize>,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct OutputEntry {
    source_path: String,
    path: String,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct PublishPlannedResponse {
    outputs: Vec<OutputEntry>,
    failures: Vec<FailureEntry>,
}
pub(crate) fn publish_planned(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: PublishPlannedRequest = parse(payload)?;
    let mut outputs = Vec::new();
    let mut failures = Vec::new();
    for index in request.successful_indices {
        let Some(entry) = request.pending.get(index) else {
            continue;
        };
        match publish_impl(&entry.temporary, &entry.target) {
            Ok(path) => outputs.push(OutputEntry {
                source_path: entry.source_path.clone(),
                path,
            }),
            Err(error) => {
                failures.push(FailureEntry {
                    source_path: entry.source_path.clone(),
                    error,
                });
                try_delete(&entry.temporary);
            }
        }
    }
    value(PublishPlannedResponse { outputs, failures })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct OutputCleanupRequest {
    #[serde(default)]
    files: Vec<String>,
    #[serde(default)]
    directories: Vec<String>,
}
#[derive(Serialize)]
struct OutputCleanupFailure {
    path: String,
    message: String,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct OutputCleanupResponse {
    failures: Vec<OutputCleanupFailure>,
}
pub(crate) fn output_cleanup(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: OutputCleanupRequest = parse(payload)?;
    let mut failures = Vec::new();
    for path in &request.files {
        if Path::new(path).exists() {
            if let Err(error) = fs::remove_file(path) {
                if error.kind() != std::io::ErrorKind::NotFound {
                    failures.push(OutputCleanupFailure {
                        path: path.clone(),
                        message: error.to_string(),
                    });
                }
            }
        }
    }
    for directory in &request.directories {
        if Path::new(directory).exists() {
            if let Err(error) = fs::remove_dir(directory) {
                failures.push(OutputCleanupFailure {
                    path: directory.clone(),
                    message: error.to_string(),
                });
            }
        }
    }
    value(OutputCleanupResponse { failures })
}
