use crate::ProcessingError;
use serde::{Deserialize, Deserializer, Serialize};
use serde_json::Value;
use std::path::{Component, Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::{SystemTime, UNIX_EPOCH};

pub(crate) fn failure(message: impl Into<String>) -> ProcessingError {
    ProcessingError::Failure(message.into())
}

pub(crate) fn value<T: Serialize>(data: T) -> Result<Value, ProcessingError> {
    serde_json::to_value(data).map_err(|error| failure(error.to_string()))
}

pub(crate) fn parse<T: for<'de> Deserialize<'de>>(payload: Value) -> Result<T, ProcessingError> {
    serde_json::from_value(payload).map_err(|error| failure(error.to_string()))
}

pub(crate) fn de_f64_public<'de, D>(deserializer: D) -> Result<f64, D::Error>
where
    D: Deserializer<'de>,
{
    de_f64(deserializer)
}

fn de_f64<'de, D>(deserializer: D) -> Result<f64, D::Error>
where
    D: Deserializer<'de>,
{
    let raw = Value::deserialize(deserializer)?;
    match raw {
        Value::Number(number) => Ok(number.as_f64().unwrap_or(0.0)),
        Value::String(text) => match text.as_str() {
            "NaN" | "nan" => Ok(f64::NAN),
            "Infinity" | "+Infinity" | "∞" => Ok(f64::INFINITY),
            "-Infinity" | "-∞" => Ok(f64::NEG_INFINITY),
            _ => text.parse::<f64>().map_err(serde::de::Error::custom),
        },
        Value::Null => Ok(0.0),
        _ => Err(serde::de::Error::custom("expected number")),
    }
}

fn one() -> f64 {
    1.0
}
fn half() -> f64 {
    0.5
}
fn three() -> f64 {
    3.0
}
fn hundred() -> f64 {
    100.0
}
fn text_default() -> String {
    String::new()
}
fn black() -> String {
    "#000000".to_owned()
}
fn default_preset_name() -> String {
    "默认水印".to_owned()
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct Photo {
    #[serde(default = "text_default")]
    pub id: String,
    #[serde(default = "text_default")]
    pub source_path: String,
    #[serde(default, deserialize_with = "de_f64")]
    pub x: f64,
    #[serde(default, deserialize_with = "de_f64")]
    pub y: f64,
    #[serde(default, deserialize_with = "de_f64")]
    pub width: f64,
    #[serde(default, deserialize_with = "de_f64")]
    pub height: f64,
    #[serde(default)]
    pub pixel_width: i32,
    #[serde(default)]
    pub pixel_height: i32,
    #[serde(default, deserialize_with = "de_f64")]
    pub crop_aspect_ratio: f64,
    #[serde(default = "one", deserialize_with = "de_f64")]
    pub image_scale: f64,
    #[serde(default, deserialize_with = "de_f64")]
    pub image_offset_x: f64,
    #[serde(default, deserialize_with = "de_f64")]
    pub image_offset_y: f64,
    #[serde(default, deserialize_with = "de_f64")]
    pub rotation_degrees: f64,
}

impl Default for Photo {
    fn default() -> Self {
        Self {
            id: String::new(),
            source_path: String::new(),
            x: 0.0,
            y: 0.0,
            width: 0.0,
            height: 0.0,
            pixel_width: 0,
            pixel_height: 0,
            crop_aspect_ratio: 0.0,
            image_scale: 1.0,
            image_offset_x: 0.0,
            image_offset_y: 0.0,
            rotation_degrees: 0.0,
        }
    }
}

impl Photo {
    pub fn center_x(&self) -> f64 {
        self.x + self.width / 2.0
    }
    pub fn center_y(&self) -> f64 {
        self.y + self.height / 2.0
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct Bounds {
    #[serde(default, deserialize_with = "de_f64")]
    pub left: f64,
    #[serde(default, deserialize_with = "de_f64")]
    pub top: f64,
    #[serde(default, deserialize_with = "de_f64")]
    pub width: f64,
    #[serde(default, deserialize_with = "de_f64")]
    pub height: f64,
}

impl Bounds {
    pub fn right(&self) -> f64 {
        self.left + self.width
    }
    pub fn bottom(&self) -> f64 {
        self.top + self.height
    }
}

#[derive(Clone, Copy, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct LayoutOptions {
    #[serde(default)]
    pub mode: i32,
    #[serde(default)]
    pub output_width: i32,
    #[serde(default)]
    pub gap: i32,
    #[serde(default)]
    pub rows: i32,
    #[serde(default)]
    pub columns: i32,
}

impl Default for LayoutOptions {
    fn default() -> Self {
        Self {
            mode: 0,
            output_width: 0,
            gap: 0,
            rows: 0,
            columns: 0,
        }
    }
}

#[derive(Clone, Copy, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct ModeState {
    #[serde(default)]
    pub mode: i32,
    #[serde(default)]
    pub portrait: bool,
    #[serde(default)]
    pub gap: i32,
    #[serde(default)]
    pub rows: i32,
    #[serde(default)]
    pub columns: i32,
}

impl Default for ModeState {
    fn default() -> Self {
        Self {
            mode: 0,
            portrait: false,
            gap: 0,
            rows: 0,
            columns: 0,
        }
    }
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct PhotoWatermarkState {
    #[serde(default = "text_default")]
    pub source_path: String,
    #[serde(default = "half", deserialize_with = "de_f64")]
    pub split_ratio: f64,
    #[serde(default)]
    pub top_enabled: bool,
    #[serde(default)]
    pub bottom_enabled: bool,
    #[serde(default = "hundred", deserialize_with = "de_f64")]
    pub width_percent: f64,
    #[serde(default = "fifty", deserialize_with = "de_f64")]
    pub top_x_percent: f64,
    #[serde(default, deserialize_with = "de_f64")]
    pub top_y_percent: f64,
    #[serde(default = "fifty", deserialize_with = "de_f64")]
    pub bottom_x_percent: f64,
    #[serde(default = "hundred", deserialize_with = "de_f64")]
    pub bottom_y_percent: f64,
    #[serde(default = "one", deserialize_with = "de_f64")]
    pub opacity: f64,
}
fn fifty() -> f64 {
    50.0
}
impl Default for PhotoWatermarkState {
    fn default() -> Self {
        Self {
            source_path: String::new(),
            split_ratio: 0.5,
            top_enabled: false,
            bottom_enabled: false,
            width_percent: 100.0,
            top_x_percent: 50.0,
            top_y_percent: 0.0,
            bottom_x_percent: 50.0,
            bottom_y_percent: 100.0,
            opacity: 1.0,
        }
    }
}
impl PhotoWatermarkState {
    pub fn normalize(&mut self) {
        self.source_path = self.source_path.trim().to_owned();
        self.split_ratio = if self.split_ratio.is_finite() {
            self.split_ratio.clamp(0.05, 0.95)
        } else {
            0.5
        };
        self.width_percent = if self.width_percent.is_finite() {
            self.width_percent.clamp(5.0, 100.0)
        } else {
            100.0
        };
        self.top_x_percent = if self.top_x_percent.is_finite() {
            self.top_x_percent.clamp(0.0, 100.0)
        } else {
            50.0
        };
        self.top_y_percent = if self.top_y_percent.is_finite() {
            self.top_y_percent.clamp(0.0, 100.0)
        } else {
            0.0
        };
        self.bottom_x_percent = if self.bottom_x_percent.is_finite() {
            self.bottom_x_percent.clamp(0.0, 100.0)
        } else {
            50.0
        };
        self.bottom_y_percent = if self.bottom_y_percent.is_finite() {
            self.bottom_y_percent.clamp(0.0, 100.0)
        } else {
            100.0
        };
        self.opacity = if self.opacity.is_finite() {
            self.opacity.clamp(0.0, 1.0)
        } else {
            1.0
        };
    }
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct ExportSettingsState {
    #[serde(default)]
    pub format: i32,
    #[serde(default = "three", deserialize_with = "de_f64")]
    pub maximum_file_size_megabytes: f64,
    #[serde(default = "three_hundred")]
    pub ppi: i32,
    #[serde(default)]
    pub output_width: i32,
    #[serde(default = "black")]
    pub background_color_hex: String,
    #[serde(default)]
    pub transparent_background: bool,
    #[serde(default = "text_default")]
    pub output_directory: String,
    #[serde(default)]
    pub open_output_folder: bool,
}
fn three_hundred() -> i32 {
    300
}
impl Default for ExportSettingsState {
    fn default() -> Self {
        Self {
            format: 0,
            maximum_file_size_megabytes: 3.0,
            ppi: 300,
            output_width: 0,
            background_color_hex: "#000000".to_owned(),
            transparent_background: false,
            output_directory: String::new(),
            open_output_folder: false,
        }
    }
}
impl ExportSettingsState {
    pub fn normalize(&mut self) {
        if !(0..=1).contains(&self.format) {
            self.format = 0;
        }
        self.maximum_file_size_megabytes = if self.maximum_file_size_megabytes.is_finite() {
            self.maximum_file_size_megabytes.clamp(0.1, 100.0)
        } else {
            3.0
        };
        self.ppi = self.ppi.clamp(1, 2400);
        self.output_width = self.output_width.clamp(0, 16000);
        self.background_color_hex = if is_hex_color(&self.background_color_hex) {
            self.background_color_hex.to_uppercase()
        } else {
            "#000000".to_owned()
        };
        self.output_directory = self.output_directory.trim().to_owned();
    }
}

fn is_hex_color(value: &str) -> bool {
    let bytes = value.as_bytes();
    bytes.len() == 7 && bytes[0] == b'#' && bytes[1..].iter().all(|byte| byte.is_ascii_hexdigit())
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct LocalPlacementState {
    #[serde(default = "eight")]
    pub anchor: i32,
    #[serde(default = "twenty", deserialize_with = "de_f64")]
    pub scale_percent: f64,
    #[serde(default = "three", deserialize_with = "de_f64")]
    pub margin_percent: f64,
    #[serde(default, deserialize_with = "de_f64")]
    pub offset_x_percent: f64,
    #[serde(default, deserialize_with = "de_f64")]
    pub offset_y_percent: f64,
}
fn eight() -> i32 {
    8
}
fn twenty() -> f64 {
    20.0
}
impl Default for LocalPlacementState {
    fn default() -> Self {
        Self {
            anchor: 8,
            scale_percent: 20.0,
            margin_percent: 3.0,
            offset_x_percent: 0.0,
            offset_y_percent: 0.0,
        }
    }
}
impl LocalPlacementState {
    pub fn normalize(&mut self) {
        self.anchor = self.anchor.clamp(0, 8);
        self.scale_percent = if self.scale_percent.is_finite() {
            self.scale_percent.clamp(1.0, 100.0)
        } else {
            20.0
        };
        self.margin_percent = if self.margin_percent.is_finite() {
            self.margin_percent.clamp(0.0, 50.0)
        } else {
            3.0
        };
        self.offset_x_percent = if self.offset_x_percent.is_finite() {
            self.offset_x_percent.clamp(-100.0, 100.0)
        } else {
            0.0
        };
        self.offset_y_percent = if self.offset_y_percent.is_finite() {
            self.offset_y_percent.clamp(-100.0, 100.0)
        } else {
            0.0
        };
    }
}

fn slot_local_default() -> Option<LocalPlacementState> {
    Some(LocalPlacementState::default())
}
#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct WatermarkSlotState {
    #[serde(default)]
    pub pending_path: Option<String>,
    #[serde(default = "text_default")]
    pub cached_file_name: String,
    #[serde(default = "text_default")]
    pub original_file_name: String,
    #[serde(default)]
    pub width: i32,
    #[serde(default)]
    pub height: i32,
    #[serde(default = "slot_local_default")]
    pub local_placement: Option<LocalPlacementState>,
}
impl Default for WatermarkSlotState {
    fn default() -> Self {
        Self {
            pending_path: None,
            cached_file_name: String::new(),
            original_file_name: String::new(),
            width: 0,
            height: 0,
            local_placement: Some(LocalPlacementState::default()),
        }
    }
}
impl WatermarkSlotState {
    pub fn normalize(&mut self) {
        let placement = self.local_placement.get_or_insert_default();
        placement.normalize();
        self.original_file_name = file_name(&self.original_file_name);
        if !valid_name(&self.cached_file_name) || self.width <= 0 || self.height <= 0 {
            self.cached_file_name.clear();
        }
    }
    pub fn placement(&self) -> LocalPlacementState {
        self.local_placement.clone().unwrap_or_default()
    }
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct WatermarkPresetState {
    #[serde(default = "new_guid")]
    pub id: String,
    #[serde(default = "default_preset_name")]
    pub name: String,
    #[serde(default)]
    pub overlay_mode: i32,
    #[serde(default)]
    pub full_frame_fit: i32,
    #[serde(default = "one", deserialize_with = "de_f64")]
    pub opacity: f64,
    #[serde(default)]
    pub landscape_slot: Option<WatermarkSlotState>,
    #[serde(default)]
    pub portrait_slot: Option<WatermarkSlotState>,
}
impl Default for WatermarkPresetState {
    fn default() -> Self {
        Self {
            id: new_guid(),
            name: default_preset_name(),
            overlay_mode: 0,
            full_frame_fit: 0,
            opacity: 1.0,
            landscape_slot: Some(WatermarkSlotState::default()),
            portrait_slot: Some(WatermarkSlotState::default()),
        }
    }
}
impl WatermarkPresetState {
    pub fn normalize(&mut self) {
        self.name = if self.name.trim().is_empty() {
            default_preset_name()
        } else {
            self.name.trim().to_owned()
        };
        if !(0..=1).contains(&self.overlay_mode) {
            self.overlay_mode = 0;
        }
        if !(0..=1).contains(&self.full_frame_fit) {
            self.full_frame_fit = 0;
        }
        self.opacity = if self.opacity.is_finite() {
            self.opacity.clamp(0.0, 1.0)
        } else {
            1.0
        };
        self.landscape_slot.get_or_insert_default().normalize();
        self.portrait_slot.get_or_insert_default().normalize();
    }
    pub fn slot_opt(&self, portrait: bool) -> Option<&WatermarkSlotState> {
        if portrait {
            self.portrait_slot.as_ref()
        } else {
            self.landscape_slot.as_ref()
        }
    }
    pub fn is_legacy_default_only(&self) -> bool {
        let defaults = WatermarkPresetState {
            id: "cb09ac3f-aa54-4beb-867b-cde3bf123ed0".to_owned(),
            ..Default::default()
        };
        self.id.eq_ignore_ascii_case(&defaults.id)
            && self.name == defaults.name
            && self.overlay_mode == defaults.overlay_mode
            && self.full_frame_fit == defaults.full_frame_fit
            && self.opacity.to_bits() == 1.0_f64.to_bits()
            && slots_equal(self.landscape_slot.as_ref(), defaults.landscape_slot.as_ref())
            && slots_equal(self.portrait_slot.as_ref(), defaults.portrait_slot.as_ref())
    }
}
fn slots_equal(left: Option<&WatermarkSlotState>, right: Option<&WatermarkSlotState>) -> bool {
    match (left, right) {
        (None, None) => true,
        (Some(a), Some(b)) => {
            a.pending_path.is_none()
                && b.pending_path.is_none()
                && a.cached_file_name == b.cached_file_name
                && a.original_file_name == b.original_file_name
                && a.width == b.width
                && a.height == b.height
                && match (a.local_placement.as_ref(), b.local_placement.as_ref()) {
                    (None, None) => true,
                    (Some(x), Some(y)) => {
                        x.anchor == y.anchor
                            && x.scale_percent.to_bits() == y.scale_percent.to_bits()
                            && x.margin_percent.to_bits() == y.margin_percent.to_bits()
                            && x.offset_x_percent.to_bits() == y.offset_x_percent.to_bits()
                            && x.offset_y_percent.to_bits() == y.offset_y_percent.to_bits()
                    }
                    _ => false,
                }
        }
        _ => false,
    }
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct WatermarkOptionsState {
    #[serde(default = "text_default")]
    pub active_preset_id: String,
    #[serde(default)]
    pub presets: Vec<Option<WatermarkPresetState>>,
    #[serde(default)]
    pub use_custom_output_directory: bool,
    #[serde(default = "text_default")]
    pub custom_output_directory: String,
    #[serde(default)]
    pub output_format: i32,
    #[serde(default = "ninety_five")]
    pub jpeg_quality: i32,
    #[serde(default)]
    pub keep_metadata: bool,
    #[serde(default)]
    pub open_output_after_export: bool,
}
fn ninety_five() -> i32 {
    95
}
impl Default for WatermarkOptionsState {
    fn default() -> Self {
        Self {
            active_preset_id: String::new(),
            presets: Vec::new(),
            use_custom_output_directory: false,
            custom_output_directory: String::new(),
            output_format: 0,
            jpeg_quality: 95,
            keep_metadata: false,
            open_output_after_export: false,
        }
    }
}
impl WatermarkOptionsState {
    pub fn active(&self) -> Option<&WatermarkPresetState> {
        self.presets
            .iter()
            .filter_map(|item| item.as_ref())
            .find(|preset| preset.id.eq_ignore_ascii_case(&self.active_preset_id))
            .or_else(|| self.presets.iter().filter_map(|item| item.as_ref()).next())
    }
    pub fn normalize(&mut self) {
        let legacy_id = "cb09ac3f-aa54-4beb-867b-cde3bf123ed0";
        self.presets.retain(|item| match item {
            None => false,
            Some(preset) => !(preset.id.eq_ignore_ascii_case(legacy_id) && preset.is_legacy_default_only()),
        });
        let mut seen: Vec<String> = Vec::new();
        for preset in self.presets.iter_mut().flatten() {
            let key = normalize_guid(&preset.id);
            if key.is_empty() || seen.iter().any(|item| item.eq_ignore_ascii_case(&key)) {
                preset.id = new_guid();
            }
            seen.push(normalize_guid(&preset.id));
            preset.normalize();
        }
        self.active_preset_id = self.active().map(|preset| preset.id.clone()).unwrap_or_default();
        self.jpeg_quality = self.jpeg_quality.clamp(60, 100);
        self.custom_output_directory = self.custom_output_directory.trim().to_owned();
        if !(0..=2).contains(&self.output_format) {
            self.output_format = 0;
        }
    }
}

static GUID_COUNTER: AtomicU64 = AtomicU64::new(1);
pub(crate) fn new_guid() -> String {
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_nanos() as u64)
        .unwrap_or(0);
    let counter = GUID_COUNTER.fetch_add(1, Ordering::Relaxed);
    let pid = std::process::id() as u64;
    let mut seed = nanos ^ (counter.wrapping_mul(0x9E3779B97F4A7C15)) ^ pid.rotate_left(17);
    let mut next = || {
        seed = seed.wrapping_add(0x9E3779B97F4A7C15);
        let mut z = seed;
        z = (z ^ (z >> 30)).wrapping_mul(0xBF58476D1CE4E5B9);
        z = (z ^ (z >> 27)).wrapping_mul(0x94D049BB133111EB);
        z ^ (z >> 31)
    };
    let high = next();
    let low = next();
    let mut bytes = [0u8; 16];
    bytes[..8].copy_from_slice(&high.to_be_bytes());
    bytes[8..].copy_from_slice(&low.to_be_bytes());
    bytes[6] = (bytes[6] & 0x0F) | 0x40;
    bytes[8] = (bytes[8] & 0x3F) | 0x80;
    let hex: String = bytes.iter().map(|b| format!("{b:02x}")).collect();
    format!(
        "{}-{}-{}-{}-{}",
        &hex[0..8],
        &hex[8..12],
        &hex[12..16],
        &hex[16..20],
        &hex[20..32]
    )
}
pub(crate) fn normalize_guid(value: &str) -> String {
    value
        .chars()
        .filter(|c| c.is_ascii_hexdigit())
        .flat_map(|c| c.to_lowercase())
        .collect()
}
pub(crate) fn valid_name(name: &str) -> bool {
    name.len() == 36
        && name.ends_with(".png")
        && name.as_bytes()[..32].iter().all(|b| b.is_ascii_hexdigit())
}

pub(crate) fn file_name(value: &str) -> String {
    value
        .rsplit(['\\', '/'])
        .next()
        .unwrap_or("")
        .to_owned()
}
pub(crate) fn file_stem(value: &str) -> String {
    let name = file_name(value);
    match name.rfind('.') {
        Some(index) if index > 0 => name[..index].to_owned(),
        _ => name,
    }
}
pub(crate) fn extension(value: &str) -> String {
    let name = file_name(value);
    match name.rfind('.') {
        Some(index) if index > 0 => name[index..].to_owned(),
        _ => String::new(),
    }
}
pub(crate) fn parent_path(value: &str) -> String {
    let trimmed = value.trim_end_matches(['\\', '/']);
    if trimmed.is_empty() {
        return String::new();
    }
    // Keep drive roots like C:\ intact.
    if trimmed.len() == 2 && trimmed.as_bytes()[1] == b':' {
        return format!("{trimmed}\\");
    }
    match trimmed.rfind(['\\', '/']) {
        Some(0) => trimmed[..1].to_owned(),
        Some(2) if trimmed.as_bytes()[1] == b':' => trimmed[..3].to_owned(),
        Some(index) => trimmed[..index].to_owned(),
        None => String::new(),
    }
}
pub(crate) fn combine(left: &str, right: &str) -> String {
    if left.is_empty() {
        return right.to_owned();
    }
    if right.is_empty() {
        return left.to_owned();
    }
    if left.ends_with('\\') || left.ends_with('/') {
        format!("{left}{right}")
    } else {
        format!("{left}\\{right}")
    }
}
pub(crate) fn absolute_path(value: &str) -> Result<PathBuf, ProcessingError> {
    std::path::absolute(Path::new(value)).map_err(|error| failure(error.to_string()))
}
pub(crate) fn path_text(path: &Path) -> String {
    path.to_string_lossy().into_owned()
}
pub(crate) fn trim_ending_separator(value: &str) -> String {
    let mut result = value.to_owned();
    while result.len() > 1 && (result.ends_with('\\') || result.ends_with('/')) {
        let bytes = result.as_bytes();
        if bytes.len() == 3 && bytes[1] == b':' {
            break;
        }
        result.pop();
    }
    result
}
pub(crate) fn relative_path(root: &str, target: &str) -> String {
    let root = trim_ending_separator(root);
    let target = trim_ending_separator(target);
    let root_norm = root.replace('/', "\\");
    let target_norm = target.replace('/', "\\");
    if root_norm.eq_ignore_ascii_case(&target_norm) {
        return ".".to_owned();
    }
    let root_parts: Vec<&str> = root_norm.split('\\').collect();
    let target_parts: Vec<&str> = target_norm.split('\\').collect();
    let mut common = 0;
    while common < root_parts.len()
        && common < target_parts.len()
        && root_parts[common].eq_ignore_ascii_case(target_parts[common])
    {
        common += 1;
    }
    // Different drive or UNC share: .NET returns the absolute target path.
    if common <= 1 && (root_parts.first().map(|p| p.to_ascii_lowercase()) != target_parts.first().map(|p| p.to_ascii_lowercase())) {
        return target_norm;
    }
    let mut parts: Vec<String> = Vec::new();
    for _ in common..root_parts.len() {
        parts.push("..".to_owned());
    }
    for part in target_parts.iter().skip(common) {
        parts.push((*part).to_owned());
    }
    if parts.is_empty() {
        ".".to_owned()
    } else {
        parts.join("\\")
    }
}
pub(crate) fn normalize_full(path: &str) -> Result<String, ProcessingError> {
    let absolute = absolute_path(path)?;
    let mut parts: Vec<Component<'_>> = Vec::new();
    for component in absolute.components() {
        match component {
            Component::CurDir => {}
            Component::ParentDir => {
                if matches!(parts.last(), Some(Component::Normal(_))) {
                    parts.pop();
                }
            }
            other => parts.push(other),
        }
    }
    let rebuilt: PathBuf = parts.iter().collect();
    Ok(path_text(&rebuilt))
}
