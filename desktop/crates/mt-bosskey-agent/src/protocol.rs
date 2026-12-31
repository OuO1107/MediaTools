use std::collections::HashSet;

use serde::de::DeserializeOwned;
use serde::{Deserialize, Deserializer, Serialize};
use serde_json::Value;

use crate::error::AppError;

pub const MAX_FRAME: usize = 1024 * 1024;
pub const MAXIMUM_BINDINGS: usize = 64;
pub const MAXIMUM_CANDIDATES: usize = 128;
pub const MAX_DETAIL_UTF16: usize = 512;
pub const DATE_TIME_MAX_TICKS: i64 = 3_155_378_975_999_999_999;

pub fn cs_len(s: &str) -> usize {
    s.encode_utf16().count()
}

pub fn truncate_utf16(s: &str, maximum: usize) -> String {
    if cs_len(s) <= maximum {
        return s.to_string();
    }
    let mut used = 0usize;
    let mut out = String::new();
    for ch in s.chars() {
        let n = ch.len_utf16();
        if used + n > maximum {
            break;
        }
        used += n;
        out.push(ch);
    }
    out
}

pub fn new_guid_n() -> String {
    uuid::Uuid::new_v4().simple().to_string()
}

pub fn is_guid_n(value: &str) -> bool {
    value.len() == 32 && value.bytes().all(|b| b.is_ascii_hexdigit())
}

fn default_true() -> bool {
    true
}

fn is_false(b: &bool) -> bool {
    !*b
}

/// Distinguishes a missing JSON property (`Missing`), an explicit JSON null
/// (`Null`) and a present value (`Value`).
#[derive(Debug, Default)]
enum Nullable<T> {
    #[default]
    Missing,
    Null,
    Value(T),
}

impl<'de, T: DeserializeOwned> Deserialize<'de> for Nullable<T> {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct NullableVisitor<T>(std::marker::PhantomData<T>);
        impl<'de, T: DeserializeOwned> serde::de::Visitor<'de> for NullableVisitor<T> {
            type Value = Nullable<T>;
            fn expecting(&self, formatter: &mut std::fmt::Formatter) -> std::fmt::Result {
                formatter.write_str("an optional value")
            }
            fn visit_none<E: serde::de::Error>(self) -> Result<Self::Value, E> {
                Ok(Nullable::Null)
            }
            fn visit_unit<E: serde::de::Error>(self) -> Result<Self::Value, E> {
                Ok(Nullable::Null)
            }
            fn visit_some<D: Deserializer<'de>>(
                self,
                deserializer: D,
            ) -> Result<Self::Value, D::Error> {
                T::deserialize(deserializer).map(Nullable::Value)
            }
        }
        deserializer.deserialize_option(NullableVisitor(std::marker::PhantomData))
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct BossKeyChord {
    pub modifiers: u32,
    pub key: u32,
}

impl BossKeyChord {
    pub const fn default_chord() -> Self {
        Self {
            modifiers: 3,
            key: 0x48,
        }
    }

    pub fn is_valid(self) -> bool {
        if (self.modifiers & !15u32) != 0 || self.key < 8 || self.key > 0xFE {
            return false;
        }
        if matches!(
            self.key,
            0x10 | 0x11
                | 0x12
                | 0x1B
                | 0x5B
                | 0x5C
                | 0x7B
                | 0xA0
                | 0xA1
                | 0xA2
                | 0xA3
                | 0xA4
                | 0xA5
        ) {
            return false;
        }
        self.modifiers != 0 || (0x70..=0x87).contains(&self.key)
    }

    pub fn to_display_string(self) -> String {
        let mut value = String::new();
        if (self.modifiers & 2) != 0 {
            value.push_str("Ctrl + ");
        }
        if (self.modifiers & 1) != 0 {
            value.push_str("Alt + ");
        }
        if (self.modifiers & 4) != 0 {
            value.push_str("Shift + ");
        }
        if (self.modifiers & 8) != 0 {
            value.push_str("Win + ");
        }
        let key = self.key;
        let primary = if (0x70..=0x87).contains(&key) {
            format!("F{}", key - 0x6F)
        } else if (0x60..=0x69).contains(&key) {
            format!("Num {}", key - 0x60)
        } else if (0x30..=0x39).contains(&key) || (0x41..=0x5A).contains(&key) {
            char::from_u32(key)
                .map(|c| c.to_string())
                .unwrap_or_default()
        } else {
            match key {
                0x08 => "Backspace".to_string(),
                0x09 => "Tab".to_string(),
                0x0D => "Enter".to_string(),
                0x20 => "Space".to_string(),
                0x21 => "PageUp".to_string(),
                0x22 => "PageDown".to_string(),
                0x23 => "End".to_string(),
                0x24 => "Home".to_string(),
                0x25 => "Left".to_string(),
                0x26 => "Up".to_string(),
                0x27 => "Right".to_string(),
                0x28 => "Down".to_string(),
                0x2D => "Insert".to_string(),
                0x2E => "Delete".to_string(),
                0x6A => "Num *".to_string(),
                0x6B => "Num +".to_string(),
                0x6C => "Num Separator".to_string(),
                0x6D => "Num -".to_string(),
                0x6E => "Num .".to_string(),
                0x6F => "Num /".to_string(),
                0xBA => ";".to_string(),
                0xBB => "=".to_string(),
                0xBC => ",".to_string(),
                0xBD => "-".to_string(),
                0xBE => ".".to_string(),
                0xBF => "/".to_string(),
                0xC0 => "`".to_string(),
                0xDB => "[".to_string(),
                0xDC => "\\".to_string(),
                0xDD => "]".to_string(),
                0xDE => "'".to_string(),
                _ => format!("VK 0x{key:02X}"),
            }
        };
        value.push_str(&primary);
        value
    }
}

impl Default for BossKeyChord {
    fn default() -> Self {
        Self::default_chord()
    }
}

impl Serialize for BossKeyChord {
    fn serialize<S: serde::Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        use serde::ser::SerializeStruct;
        let mut s = serializer.serialize_struct("BossKeyChord", 2)?;
        s.serialize_field("Modifiers", &self.modifiers)?;
        s.serialize_field("Key", &self.key)?;
        s.end()
    }
}

impl<'de> Deserialize<'de> for BossKeyChord {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        #[derive(Deserialize)]
        #[serde(rename_all = "PascalCase", deny_unknown_fields)]
        struct Raw {
            #[serde(default)]
            modifiers: u32,
            #[serde(default)]
            key: u32,
        }
        let raw = Raw::deserialize(deserializer)?;
        Ok(Self {
            modifiers: raw.modifiers,
            key: raw.key,
        })
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", deny_unknown_fields)]
pub struct BossKeyBinding {
    #[serde(default = "new_guid_n")]
    pub id: String,
    #[serde(default)]
    pub process_path: String,
    #[serde(default)]
    pub process_start_ticks: i64,
    #[serde(default)]
    pub process_id: i32,
    #[serde(default)]
    pub handle: i64,
    #[serde(default)]
    pub title: String,
    #[serde(default)]
    pub class_name: String,
    #[serde(default, skip_serializing_if = "is_false")]
    pub needs_reselection: bool,
}

impl Default for BossKeyBinding {
    fn default() -> Self {
        Self {
            id: new_guid_n(),
            process_path: String::new(),
            process_start_ticks: 0,
            process_id: 0,
            handle: 0,
            title: String::new(),
            class_name: String::new(),
            needs_reselection: false,
        }
    }
}

impl BossKeyBinding {
    pub fn process_name(&self) -> String {
        path_file_name(&self.process_path)
    }

    pub fn is_valid(&self) -> bool {
        is_guid_n(&self.id)
            && self.process_id > 0
            && self.process_start_ticks > 0
            && self.process_start_ticks <= DATE_TIME_MAX_TICKS
            && self.handle >= 0
            && !self.process_path.trim().is_empty()
            && cs_len(&self.process_path) <= 1024
            && !self.process_path.contains('\0')
            && cs_len(&self.title) <= 512
            && cs_len(&self.class_name) > 0
            && cs_len(&self.class_name) <= 256
    }
}

/// Mirrors `System.IO.Path.GetFileName` on Windows.
pub fn path_file_name(path: &str) -> String {
    if path.is_empty() {
        return String::new();
    }
    let chars: Vec<char> = path.chars().collect();
    let mut start = 0usize;
    for (i, c) in chars.iter().enumerate() {
        if matches!(*c, '\\' | '/' | ':') {
            start = i + 1;
        }
    }
    if start >= chars.len() {
        return String::new();
    }
    chars[start..].iter().collect()
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", deny_unknown_fields)]
pub struct BossKeyOptions {
    #[serde(default = "default_true")]
    pub restore_on_exit: bool,
    #[serde(default)]
    pub hide_self: bool,
    #[serde(default)]
    pub hide_tray: bool,
    #[serde(default = "default_true")]
    pub match_by_process_name: bool,
    #[serde(default = "default_true")]
    pub pause_media: bool,
}

impl Default for BossKeyOptions {
    fn default() -> Self {
        Self {
            restore_on_exit: true,
            hide_self: false,
            hide_tray: false,
            match_by_process_name: true,
            pause_media: true,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", deny_unknown_fields)]
pub struct BossKeyPreset {
    #[serde(default = "new_guid_n")]
    pub id: String,
    #[serde(default)]
    pub name: String,
    #[serde(default)]
    pub target_windows: Vec<BossKeyBinding>,
}

impl Default for BossKeyPreset {
    fn default() -> Self {
        Self {
            id: new_guid_n(),
            name: String::new(),
            target_windows: Vec::new(),
        }
    }
}

impl BossKeyPreset {
    pub fn is_valid(&self) -> bool {
        is_guid_n(&self.id)
            && !self.name.trim().is_empty()
            && cs_len(self.name.trim()) <= 40
            && !self.name.contains('\0')
    }
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "PascalCase")]
pub struct BossKeyPacket {
    pub version: i32,
    pub id: i32,
    pub kind: String,
    pub modifiers: u32,
    pub key: u32,
    pub registered: bool,
    pub suspended: bool,
    pub hidden: bool,
    pub ok: bool,
    pub error: i32,
    pub detail: String,
    pub bindings: Vec<BossKeyBinding>,
    pub presets: Vec<BossKeyPreset>,
    pub selected_preset_id: String,
    pub candidates: Vec<BossKeyBinding>,
    pub options: BossKeyOptions,
    pub hidden_count: i32,
    #[serde(skip_serializing_if = "is_false")]
    pub more_candidates: bool,
}

impl Default for BossKeyPacket {
    fn default() -> Self {
        Self {
            version: 2,
            id: 0,
            kind: String::new(),
            modifiers: 0,
            key: 0,
            registered: false,
            suspended: false,
            hidden: false,
            ok: false,
            error: 0,
            detail: String::new(),
            bindings: Vec::new(),
            presets: Vec::new(),
            selected_preset_id: String::new(),
            candidates: Vec::new(),
            options: BossKeyOptions::default(),
            hidden_count: 0,
            more_candidates: false,
        }
    }
}

impl BossKeyPacket {
    pub fn chord(&self) -> BossKeyChord {
        BossKeyChord {
            modifiers: self.modifiers,
            key: self.key,
        }
    }

    pub fn with_chord(mut self, chord: BossKeyChord) -> Self {
        self.modifiers = chord.modifiers;
        self.key = chord.key;
        self
    }

    pub fn validate_bindings(bindings: &[BossKeyBinding], maximum: usize) -> Result<(), AppError> {
        if bindings.len() > maximum || bindings.iter().any(|b| !b.is_valid()) {
            return Err(AppError::invalid_data("绑定窗口清单无效或超过上限。"));
        }
        let mut seen = HashSet::with_capacity(bindings.len());
        for b in bindings {
            if !seen.insert(b.id.as_str()) {
                return Err(AppError::invalid_data("绑定窗口清单无效或超过上限。"));
            }
        }
        Ok(())
    }

    pub fn validate(&self) -> Result<(), AppError> {
        self.validate_fields()?;
        if matches!(self.kind.as_str(), "hello" | "configure" | "status") {
            let _ = encode_json(self)?;
        }
        Ok(())
    }

    pub fn validate_fields(&self) -> Result<(), AppError> {
        let generic = || AppError::invalid_data("老板键协议版本、命令或字段无效。");
        if self.version != 2
            || self.id < 0
            || cs_len(&self.detail) > MAX_DETAIL_UTF16
            || self.hidden_count < 0
            || self.hidden_count > 65
            || !matches!(
                self.kind.as_str(),
                "hello"
                    | "ping"
                    | "apply"
                    | "suspend"
                    | "resume"
                    | "toggle"
                    | "restore"
                    | "stop"
                    | "configure"
                    | "enumerate"
                    | "foreground"
                    | "status"
            )
        {
            return Err(generic());
        }
        if matches!(self.kind.as_str(), "apply" | "hello" | "status") && !self.chord().is_valid() {
            return Err(generic());
        }
        Self::validate_bindings(&self.bindings, MAXIMUM_BINDINGS)?;
        if self.presets.len() > MAXIMUM_BINDINGS || self.presets.iter().any(|p| !p.is_valid()) {
            return Err(AppError::invalid_data("老板键场景预设无效或超过上限。"));
        }
        for preset in &self.presets {
            Self::validate_bindings(&preset.target_windows, MAXIMUM_BINDINGS)?;
        }
        let mut preset_ids = HashSet::new();
        let mut preset_names = HashSet::new();
        for preset in &self.presets {
            if !preset_ids.insert(preset.id.as_str()) {
                return Err(AppError::invalid_data(
                    "老板键场景名称重复或当前场景不存在。",
                ));
            }
            let key = preset.name.trim().to_uppercase();
            if !preset_names.insert(key) {
                return Err(AppError::invalid_data(
                    "老板键场景名称重复或当前场景不存在。",
                ));
            }
        }
        if !self.selected_preset_id.is_empty()
            && !self.presets.iter().any(|p| p.id == self.selected_preset_id)
        {
            return Err(AppError::invalid_data(
                "老板键场景名称重复或当前场景不存在。",
            ));
        }
        Self::validate_bindings(&self.candidates, MAXIMUM_CANDIDATES)?;
        if self.more_candidates
            && (self.candidates.is_empty() || self.candidates.len() >= MAXIMUM_CANDIDATES)
        {
            return Err(AppError::invalid_data("窗口分页数据无效。"));
        }
        if self.kind != "status" && !self.candidates.is_empty() {
            return Err(AppError::invalid_data("请求不能伪造候选窗口列表。"));
        }
        if !matches!(self.kind.as_str(), "hello" | "configure" | "status")
            && (!self.bindings.is_empty()
                || !self.presets.is_empty()
                || !self.selected_preset_id.is_empty())
        {
            return Err(AppError::invalid_data("此命令不能修改绑定清单。"));
        }
        Ok(())
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase", deny_unknown_fields)]
struct RawBinding {
    #[serde(default)]
    id: Nullable<String>,
    #[serde(default)]
    process_path: Nullable<String>,
    #[serde(default)]
    process_start_ticks: Nullable<i64>,
    #[serde(default)]
    process_id: Nullable<i32>,
    #[serde(default)]
    handle: Nullable<i64>,
    #[serde(default)]
    title: Nullable<String>,
    #[serde(default)]
    class_name: Nullable<String>,
    #[serde(default)]
    needs_reselection: Nullable<bool>,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase", deny_unknown_fields)]
struct RawPreset {
    #[serde(default)]
    id: Nullable<String>,
    #[serde(default)]
    name: Nullable<String>,
    #[serde(default)]
    target_windows: Nullable<Vec<RawBinding>>,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase", deny_unknown_fields)]
struct RawOptions {
    #[serde(default)]
    restore_on_exit: Nullable<bool>,
    #[serde(default)]
    hide_self: Nullable<bool>,
    #[serde(default)]
    hide_tray: Nullable<bool>,
    #[serde(default)]
    match_by_process_name: Nullable<bool>,
    #[serde(default)]
    pause_media: Nullable<bool>,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase", deny_unknown_fields)]
struct RawPacket {
    #[serde(default)]
    version: Nullable<i32>,
    #[serde(default)]
    id: Nullable<i32>,
    #[serde(default)]
    kind: Nullable<String>,
    #[serde(default)]
    modifiers: Nullable<u32>,
    #[serde(default)]
    key: Nullable<u32>,
    #[serde(default)]
    registered: Nullable<bool>,
    #[serde(default)]
    suspended: Nullable<bool>,
    #[serde(default)]
    hidden: Nullable<bool>,
    #[serde(default)]
    ok: Nullable<bool>,
    #[serde(default)]
    error: Nullable<i32>,
    #[serde(default)]
    detail: Nullable<String>,
    #[serde(default)]
    bindings: Nullable<Vec<RawBinding>>,
    #[serde(default)]
    presets: Nullable<Vec<RawPreset>>,
    #[serde(default)]
    selected_preset_id: Nullable<String>,
    #[serde(default)]
    candidates: Nullable<Vec<RawBinding>>,
    #[serde(default)]
    options: Nullable<RawOptions>,
    #[serde(default)]
    hidden_count: Nullable<i32>,
    #[serde(default)]
    more_candidates: Nullable<bool>,
}

fn convert_binding(raw: RawBinding) -> Result<BossKeyBinding, AppError> {
    let invalid = || AppError::invalid_data("绑定窗口清单无效或超过上限。");
    let id = match raw.id {
        Nullable::Missing => new_guid_n(),
        Nullable::Null => return Err(invalid()),
        Nullable::Value(v) => v,
    };
    let field_str = |v: Nullable<String>| -> Result<String, AppError> {
        match v {
            Nullable::Missing => Ok(String::new()),
            Nullable::Null => Err(invalid()),
            Nullable::Value(s) => Ok(s),
        }
    };
    let field_i64 = |v: Nullable<i64>| -> Result<i64, AppError> {
        match v {
            Nullable::Missing => Ok(0),
            Nullable::Null => Err(invalid()),
            Nullable::Value(n) => Ok(n),
        }
    };
    let field_i32 = |v: Nullable<i32>| -> Result<i32, AppError> {
        match v {
            Nullable::Missing => Ok(0),
            Nullable::Null => Err(invalid()),
            Nullable::Value(n) => Ok(n),
        }
    };
    let field_bool = |v: Nullable<bool>| -> Result<bool, AppError> {
        match v {
            Nullable::Missing => Ok(false),
            Nullable::Null => Err(invalid()),
            Nullable::Value(b) => Ok(b),
        }
    };
    Ok(BossKeyBinding {
        id,
        process_path: field_str(raw.process_path)?,
        process_start_ticks: field_i64(raw.process_start_ticks)?,
        process_id: field_i32(raw.process_id)?,
        handle: field_i64(raw.handle)?,
        title: field_str(raw.title)?,
        class_name: field_str(raw.class_name)?,
        needs_reselection: field_bool(raw.needs_reselection)?,
    })
}

fn convert_preset(raw: RawPreset) -> Result<BossKeyPreset, AppError> {
    let invalid_preset = || AppError::invalid_data("老板键场景预设无效或超过上限。");
    let id = match raw.id {
        Nullable::Missing => new_guid_n(),
        Nullable::Null => return Err(invalid_preset()),
        Nullable::Value(v) => v,
    };
    let name = match raw.name {
        Nullable::Missing => String::new(),
        Nullable::Null => return Err(invalid_preset()),
        Nullable::Value(v) => v,
    };
    let target_windows = match raw.target_windows {
        Nullable::Missing => Vec::new(),
        Nullable::Null => return Err(invalid_preset()),
        Nullable::Value(list) => list
            .into_iter()
            .map(convert_binding)
            .collect::<Result<Vec<_>, _>>()?,
    };
    Ok(BossKeyPreset {
        id,
        name,
        target_windows,
    })
}

fn nullable_or<T>(value: Nullable<T>, default: T) -> Result<T, AppError> {
    match value {
        Nullable::Missing => Ok(default),
        Nullable::Null => Err(AppError::invalid_data("老板键协议版本、命令或字段无效。")),
        Nullable::Value(v) => Ok(v),
    }
}

fn convert_options(raw: RawOptions) -> Result<BossKeyOptions, AppError> {
    let defaults = BossKeyOptions::default();
    Ok(BossKeyOptions {
        restore_on_exit: nullable_or(raw.restore_on_exit, defaults.restore_on_exit)?,
        hide_self: nullable_or(raw.hide_self, defaults.hide_self)?,
        hide_tray: nullable_or(raw.hide_tray, defaults.hide_tray)?,
        match_by_process_name: nullable_or(
            raw.match_by_process_name,
            defaults.match_by_process_name,
        )?,
        pause_media: nullable_or(raw.pause_media, defaults.pause_media)?,
    })
}

impl RawPacket {
    fn into_packet(self) -> Result<BossKeyPacket, AppError> {
        let generic = || AppError::invalid_data("老板键协议版本、命令或字段无效。");
        let version = match self.version {
            Nullable::Value(v) => v,
            _ => return Err(generic()),
        };
        let detail = match self.detail {
            Nullable::Missing => String::new(),
            Nullable::Null => return Err(generic()),
            Nullable::Value(v) => v,
        };
        let options = match self.options {
            Nullable::Missing => BossKeyOptions::default(),
            Nullable::Null => return Err(generic()),
            Nullable::Value(v) => convert_options(v)?,
        };
        let selected_preset_id = match self.selected_preset_id {
            Nullable::Missing => String::new(),
            Nullable::Null => return Err(generic()),
            Nullable::Value(v) => v,
        };
        let bindings = match self.bindings {
            Nullable::Missing => Vec::new(),
            Nullable::Null => return Err(AppError::invalid_data("绑定窗口清单无效或超过上限。")),
            Nullable::Value(list) => list
                .into_iter()
                .map(convert_binding)
                .collect::<Result<Vec<_>, _>>()?,
        };
        let presets = match self.presets {
            Nullable::Missing => Vec::new(),
            Nullable::Null => return Err(AppError::invalid_data("老板键场景预设无效或超过上限。")),
            Nullable::Value(list) => list
                .into_iter()
                .map(convert_preset)
                .collect::<Result<Vec<_>, _>>()?,
        };
        let candidates = match self.candidates {
            Nullable::Missing => Vec::new(),
            Nullable::Null => return Err(AppError::invalid_data("绑定窗口清单无效或超过上限。")),
            Nullable::Value(list) => list
                .into_iter()
                .map(convert_binding)
                .collect::<Result<Vec<_>, _>>()?,
        };
        let kind = match self.kind {
            Nullable::Missing | Nullable::Null => String::new(),
            Nullable::Value(v) => v,
        };
        Ok(BossKeyPacket {
            version,
            id: nullable_or(self.id, 0)?,
            kind,
            modifiers: nullable_or(self.modifiers, 0)?,
            key: nullable_or(self.key, 0)?,
            registered: nullable_or(self.registered, false)?,
            suspended: nullable_or(self.suspended, false)?,
            hidden: nullable_or(self.hidden, false)?,
            ok: nullable_or(self.ok, false)?,
            error: nullable_or(self.error, 0)?,
            detail,
            bindings,
            presets,
            selected_preset_id,
            candidates,
            options,
            hidden_count: nullable_or(self.hidden_count, 0)?,
            more_candidates: nullable_or(self.more_candidates, false)?,
        })
    }
}

impl<'de> Deserialize<'de> for BossKeyPacket {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        let raw = RawPacket::deserialize(deserializer)?;
        raw.into_packet().map_err(serde::de::Error::custom)
    }
}

fn parse_json<T: DeserializeOwned>(bytes: &[u8]) -> Result<T, AppError> {
    serde_json::from_slice::<T>(bytes)
        .map_err(|e| AppError::new("System.Text.Json.JsonException", e.to_string()))
}

pub fn encode_json(packet: &BossKeyPacket) -> Result<Vec<u8>, AppError> {
    let bytes = serde_json::to_vec(packet)
        .map_err(|e| AppError::new("System.Text.Json.JsonException", e.to_string()))?;
    if bytes.len() > MAX_FRAME {
        return Err(AppError::invalid_data(
            "老板键消息超过 1 MiB，请减少场景或绑定窗口后重试。",
        ));
    }
    Ok(bytes)
}

pub fn decode_body(bytes: &[u8]) -> Result<BossKeyPacket, AppError> {
    let raw: RawPacket = parse_json(bytes)?;
    let packet = raw.into_packet()?;
    packet.validate_fields()?;
    Ok(packet)
}

pub fn validate_configuration(
    bindings: &[BossKeyBinding],
    options: &BossKeyOptions,
    presets: &[BossKeyPreset],
    selected_preset_id: &str,
    chord: BossKeyChord,
) -> Result<(), AppError> {
    let packet = BossKeyPacket {
        id: i32::MAX,
        kind: "configure".to_string(),
        modifiers: chord.modifiers,
        key: chord.key,
        bindings: bindings.to_vec(),
        options: options.clone(),
        presets: presets.to_vec(),
        selected_preset_id: selected_preset_id.to_string(),
        ..BossKeyPacket::default()
    };
    packet.validate()
}

pub fn encode_status_pages(status: &BossKeyPacket) -> Result<Vec<Vec<u8>>, AppError> {
    if status.kind != "status" || status.more_candidates {
        return Err(AppError::invalid_data("无效的老板键回复。"));
    }
    status.validate_fields()?;
    let candidates = &status.candidates;
    const PAGE_SIZE: usize = 16;
    let mut pages = Vec::new();
    let mut offset = 0usize;
    loop {
        let start = offset.min(candidates.len());
        let end = (offset + PAGE_SIZE).min(candidates.len());
        let mut page = status.clone();
        page.candidates = candidates[start..end].to_vec();
        page.more_candidates = offset + PAGE_SIZE < candidates.len();
        page.validate_fields()?;
        pages.push(encode_json(&page)?);
        if !page.more_candidates {
            break;
        }
        offset += PAGE_SIZE;
    }
    Ok(pages)
}

/// Test helper mirroring `BossKeyWire.ReadStatusAsync` validation semantics.
pub fn parse_test_packet(json: &str) -> Result<BossKeyPacket, String> {
    let raw: RawPacket = serde_json::from_str(json).map_err(|e| e.to_string())?;
    let packet = raw.into_packet().map_err(|e| e.message)?;
    packet.validate_fields().map_err(|e| e.message)?;
    Ok(packet)
}

#[allow(dead_code)]
fn _assert_value_send(_: Value) {}

#[cfg(test)]
mod tests {
    use super::*;

    fn binding(id: &str) -> BossKeyBinding {
        BossKeyBinding {
            id: id.to_string(),
            process_path: "C:\\Windows\\notepad.exe".to_string(),
            process_start_ticks: 123456789,
            process_id: 42,
            handle: 100,
            title: "Test".to_string(),
            class_name: "Notepad".to_string(),
            needs_reselection: false,
        }
    }

    #[test]
    fn chord_validation_matches() {
        assert!(BossKeyChord::default().is_valid());
        assert!(
            BossKeyChord {
                modifiers: 0,
                key: 0x70
            }
            .is_valid()
        );
        assert!(
            !BossKeyChord {
                modifiers: 0,
                key: 0x41
            }
            .is_valid()
        );
        assert!(
            !BossKeyChord {
                modifiers: 16,
                key: 0x48
            }
            .is_valid()
        );
        assert!(
            !BossKeyChord {
                modifiers: 2,
                key: 0x5B
            }
            .is_valid()
        );
        assert_eq!(
            BossKeyChord::default().to_display_string(),
            "Ctrl + Alt + H"
        );
    }

    #[test]
    fn packet_roundtrip_pascal_case() {
        let json = r#"{"Version":2,"Id":1,"Kind":"hello","Modifiers":3,"Key":72}"#;
        let packet = parse_test_packet(json).unwrap();
        assert_eq!(packet.options, BossKeyOptions::default());
        let encoded = encode_json(&packet).unwrap();
        let text = String::from_utf8(encoded).unwrap();
        assert!(text.contains("\"Version\":2"));
        assert!(!text.contains("\"MoreCandidates\""));
        let back = decode_body(text.as_bytes()).unwrap();
        assert_eq!(back.id, 1);
    }

    #[test]
    fn unknown_field_rejected() {
        let json = r#"{"Version":2,"Id":1,"Kind":"ping","Extra":1}"#;
        assert!(parse_test_packet(json).is_err());
    }

    #[test]
    fn null_collections_use_chinese_validation_messages() {
        let json = r#"{"Version":2,"Id":1,"Kind":"ping","Bindings":null}"#;
        assert_eq!(
            parse_test_packet(json).unwrap_err(),
            "绑定窗口清单无效或超过上限。"
        );
        let json = r#"{"Version":2,"Id":1,"Kind":"ping","Presets":null}"#;
        assert_eq!(
            parse_test_packet(json).unwrap_err(),
            "老板键场景预设无效或超过上限。"
        );
        let json = r#"{"Version":2,"Id":1,"Kind":"ping","Options":null}"#;
        assert_eq!(
            parse_test_packet(json).unwrap_err(),
            "老板键协议版本、命令或字段无效。"
        );
    }

    #[test]
    fn request_cannot_carry_candidates() {
        let json = format!(
            r#"{{"Version":2,"Id":1,"Kind":"ping","Candidates":[{}]}}"#,
            serde_json::to_string(&binding("0123456789abcdef0123456789abcdef")).unwrap()
        );
        assert_eq!(
            parse_test_packet(&json).unwrap_err(),
            "请求不能伪造候选窗口列表。"
        );
    }

    #[test]
    fn status_pagination() {
        let mut cands = Vec::new();
        for i in 0..33 {
            let mut b = binding(&format!("{i:032x}"));
            b.process_id = i + 1;
            cands.push(b);
        }
        let status = BossKeyPacket {
            id: 7,
            kind: "status".to_string(),
            modifiers: 3,
            key: 0x48,
            candidates: cands,
            ..BossKeyPacket::default()
        };
        let pages = encode_status_pages(&status).unwrap();
        assert_eq!(pages.len(), 3);
        let p0: BossKeyPacket = serde_json::from_slice(&pages[0]).unwrap();
        assert_eq!(p0.candidates.len(), 16);
        assert!(p0.more_candidates);
        let p1: BossKeyPacket = serde_json::from_slice(&pages[1]).unwrap();
        assert_eq!(p1.candidates.len(), 16);
        assert!(p1.more_candidates);
        let p2: BossKeyPacket = serde_json::from_slice(&pages[2]).unwrap();
        assert_eq!(p2.candidates.len(), 1);
        assert!(!p2.more_candidates);
        assert!(
            !String::from_utf8(pages[2].clone())
                .unwrap()
                .contains("MoreCandidates")
        );
    }

    #[test]
    fn invalid_more_candidates() {
        let json =
            r#"{"Version":2,"Id":1,"Kind":"status","Modifiers":3,"Key":72,"MoreCandidates":true}"#;
        assert_eq!(parse_test_packet(json).unwrap_err(), "窗口分页数据无效。");
    }
}
