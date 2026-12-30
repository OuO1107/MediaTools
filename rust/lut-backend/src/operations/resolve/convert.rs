use super::jsonutil as ju;
use super::{check_media, check_output, isolated_root, normalize_path, test_path, timeline, xml};
use crate::media;
use crate::{Cancellation, ProcessingError};
use serde_json::{json, Value};
use std::collections::{HashMap, HashSet};
use std::fs;
use std::path::Path;
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::{Duration, SystemTime as StdSystemTime, UNIX_EPOCH};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) struct FrameRate {
    pub timebase: i32,
    pub ntsc: bool,
}

impl FrameRate {
    pub fn from_fps(fps: f64) -> Self {
        let nominal = (fps.round_ties_even() as i32).max(1);
        let ntsc = matches!(nominal, 24 | 30 | 48 | 60 | 120)
            && (fps - nominal as f64 * 1000.0 / 1001.0).abs() < 0.02;
        Self { timebase: nominal, ntsc }
    }
    pub fn drop_count(&self) -> i32 {
        if self.ntsc && (self.timebase == 30 || self.timebase == 60) {
            self.timebase / 15
        } else {
            0
        }
    }
    fn rational(&self, microseconds: i64) -> (i128, i128) {
        let numer = microseconds as i128 * self.timebase as i128;
        let denom = if self.ntsc { 1_001_000i128 } else { 1_000_000i128 };
        (numer, denom)
    }
    pub fn frames(&self, microseconds: i64) -> Result<i64, String> {
        let (numer, denom) = self.rational(microseconds);
        let q = numer.div_euclid(denom);
        let r = numer.rem_euclid(denom);
        let twice = r * 2;
        let rounded = if twice > denom || (twice == denom && q.rem_euclid(2) != 0) {
            q + 1
        } else {
            q
        };
        i64::try_from(rounded).map_err(|_| "帧数换算溢出。".to_string())
    }
    pub fn frames_floor(&self, microseconds: i64) -> Result<i64, String> {
        let (numer, denom) = self.rational(microseconds);
        i64::try_from(numer.div_euclid(denom)).map_err(|_| "帧数换算溢出。".to_string())
    }
    pub fn try_read_timecode(&self, text: &str) -> Option<i64> {
        let b = text.as_bytes();
        if !(b.len() == 11 || b.len() == 12) {
            return None;
        }
        if b[2] != b':' || b[5] != b':' || !(b[8] == b':' || b[8] == b';') {
            return None;
        }
        let digits_ok = |slice: &[u8]| slice.iter().all(|c| c.is_ascii_digit());
        if !digits_ok(&b[0..2]) || !digits_ok(&b[3..5]) || !digits_ok(&b[6..8]) || !digits_ok(&b[9..]) {
            return None;
        }
        let hours: i32 = text[0..2].parse().ok()?;
        let minutes: i32 = text[3..5].parse().ok()?;
        let seconds: i32 = text[6..8].parse().ok()?;
        let frames: i32 = text[9..].parse().ok()?;
        if hours >= 24 || minutes >= 60 || seconds >= 60 || frames >= self.timebase {
            return None;
        }
        let drop = if b[8] == b';' { self.drop_count() } else { 0 };
        if b[8] == b';' && (drop == 0 || (minutes % 10 != 0 && seconds == 0 && frames < drop)) {
            return None;
        }
        let total_minutes = hours * 60 + minutes;
        let frame = (total_minutes as i64 * 60 + seconds as i64) * self.timebase as i64
            + frames as i64
            - drop as i64 * (total_minutes as i64 - total_minutes as i64 / 10);
        Some(frame)
    }
}

#[derive(Clone)]
struct Material {
    kind: &'static str,
    section: String,
    name: String,
    path: Option<String>,
    duration: Option<i64>,
    raw: Value,
}

#[derive(Clone)]
struct MediaInfo {
    rate: Option<FrameRate>,
    has_audio: bool,
    channels: i32,
    sample_rate: i32,
    frames: Option<i64>,
    timecode: Option<i64>,
    source_df: bool,
    warning: String,
    video_duration: Option<i64>,
    audio_duration: Option<i64>,
}

impl Default for MediaInfo {
    fn default() -> Self {
        Self {
            rate: None,
            has_audio: false,
            channels: 0,
            sample_rate: 0,
            frames: None,
            timecode: None,
            source_df: false,
            warning: String::new(),
            video_duration: None,
            audio_duration: None,
        }
    }
}

#[derive(Clone)]
struct Clip {
    clip_id: String,
    kind: &'static str,
    track_index: i32,
    track_name: String,
    name: String,
    path: String,
    target_start: i64,
    target_duration: i64,
    source_start: i64,
    source_duration: i64,
    material: Option<Material>,
    media: MediaInfo,
}

#[derive(Clone)]
struct Marker {
    name: String,
    comment: String,
    start: i64,
    duration: i64,
}

struct Timeline {
    clips: Vec<Clip>,
    markers: Vec<Marker>,
    warnings: Vec<String>,
    draft_name: String,
    draft_path: String,
    width: i32,
    height: i32,
    fps: f64,
}

impl Timeline {
    fn rate(&self) -> FrameRate {
        FrameRate::from_fps(self.fps)
    }
    fn warn(&mut self, message: &str, track: &str, segment: &str) {
        let mut s = message.to_string();
        if !track.is_empty() {
            s.push_str(" | track=");
            s.push_str(track);
        }
        if !segment.is_empty() {
            s.push_str(" | segment=");
            s.push_str(segment);
        }
        self.warnings.push(s);
    }
}

struct ProbeState {
    ffprobe: String,
    isolated: bool,
    cache: HashMap<String, MediaInfo>,
    logs: Vec<String>,
}

impl ProbeState {
    fn new(ffprobe: String, isolated: bool, _log_to_callback: bool) -> Self {
        Self { ffprobe, isolated, cache: HashMap::new(), logs: Vec::new() }
    }
    fn cache_key(path: &str) -> String {
        path.to_ascii_lowercase()
    }
    fn get(&mut self, path: &str, cancel: &Cancellation) -> Result<MediaInfo, ProcessingError> {
        cancel.check()?;
        let key = Self::cache_key(path);
        if let Some(info) = self.cache.get(&key) {
            return Ok(info.clone());
        }
        let info = if self.ffprobe.is_empty() {
            MediaInfo { warning: "没有可用的本机 ffprobe".into(), ..Default::default() }
        } else {
            match self.probe(path, cancel) {
                Ok(info) => info,
                Err(ProcessingError::Cancelled) => return Err(ProcessingError::Cancelled),
                Err(ProcessingError::TimedOut) => MediaInfo {
                    warning: "ffprobe 探测失败：单个素材探测超时（15 秒）。".into(),
                    ..Default::default()
                },
                Err(ProcessingError::Failure(msg)) => {
                    if let Some(rest) = msg.strip_prefix("SPAWN|") {
                        self.ffprobe.clear();
                        MediaInfo { warning: format!("ffprobe 无法启动：{}", rest), ..Default::default() }
                    } else if let Some(rest) = msg.strip_prefix("PROBE|") {
                        MediaInfo { warning: format!("ffprobe 探测失败：{}", rest), ..Default::default() }
                    } else {
                        MediaInfo { warning: format!("ffprobe 探测失败：{}", msg), ..Default::default() }
                    }
                }
            }
        };
        cancel.check()?;
        if !info.warning.is_empty() {
            self.logs.push(format!("警告：{} | {}", info.warning, path));
        }
        self.cache.insert(key, info.clone());
        Ok(info)
    }
    fn probe(&mut self, path: &str, cancel: &Cancellation) -> Result<MediaInfo, ProcessingError> {
        let mut args: Vec<String> = Vec::new();
        if self.isolated {
            args.push("-protocol_whitelist".into());
            args.push("cache,pipe".into());
        }
        for a in [
            "-v", "error", "-of", "json", "-show_entries",
            "stream=codec_type,codec_tag_string,r_frame_rate,avg_frame_rate,nb_frames,duration,start_time,channels,sample_rate:stream_tags=timecode:format_tags=timecode",
        ] {
            args.push(a.to_string());
        }
        let input_bytes = if self.isolated {
            let full = check_media(path).map_err(|e| ProcessingError::Failure(format!("PROBE|{}", e)))?;
            Some(fs::read(&full).map_err(|e| ProcessingError::Failure(format!("PROBE|{}", e)))?)
        } else {
            None
        };
        args.push(if self.isolated { "cache:pipe:0".into() } else { path.to_string() });
        let output = match media::run_tool_with_input(
            &self.ffprobe,
            &args,
            input_bytes,
            Duration::from_secs(15),
            cancel,
        ) {
            Ok(o) => o,
            Err(ProcessingError::Failure(msg)) => {
                if msg.starts_with("无法启动") {
                    return Err(ProcessingError::Failure(format!("SPAWN|{}", msg)));
                }
                return Err(ProcessingError::Failure(format!("PROBE|{}", msg)));
            }
            Err(ProcessingError::TimedOut) => {
                return Err(ProcessingError::Failure("PROBE|单个素材探测超时（15 秒）。".into()))
            }
            Err(e) => return Err(e),
        };
        if !output.status.success() {
            let stderr = String::from_utf8_lossy(&output.stderr);
            let msg = ju::limit_unicode(stderr.trim(), 500);
            return Ok(MediaInfo { warning: format!("ffprobe 读取失败：{}", msg), ..Default::default() });
        }
        let stdout = String::from_utf8_lossy(&output.stdout);
        let root: Value = serde_json::from_str(&stdout)
            .map_err(|e| ProcessingError::Failure(format!("PROBE|{}", e)))?;
        Ok(read_streams(&root))
    }
}

fn tag_of(item: Option<&Value>) -> String {
    item.and_then(|i| ju::get(i, "tags"))
        .map(|t| ju::text(ju::get(t, "timecode")))
        .unwrap_or_default()
        .trim()
        .to_string()
}

fn duration_us(stream: Option<&Value>) -> Option<i64> {
    let seconds = stream.and_then(|s| ju::number(ju::get(s, "duration")))?;
    if seconds > 0.0 && seconds < 9e12 {
        let value = (seconds * 1_000_000.0).round_ties_even();
        if value >= i64::MIN as f64 && value <= i64::MAX as f64 {
            return Some(value as i64);
        }
    }
    None
}

fn read_streams(root: &Value) -> MediaInfo {
    let streams_owned = ju::get(root, "streams")
        .map(|v| ju::items(v).into_iter().cloned().collect::<Vec<Value>>())
        .unwrap_or_default();
    let video = streams_owned.iter().find(|item| ju::first_value(item, &["codec_type"]) == "video");
    let audio = streams_owned.iter().find(|item| ju::first_value(item, &["codec_type"]) == "audio");
    if video.is_none() && audio.is_none() {
        return MediaInfo { warning: "ffprobe 未找到音视频流".into(), ..Default::default() };
    }
    let mut rate: Option<FrameRate> = None;
    for field in ["r_frame_rate", "avg_frame_rate"] {
        let raw = video.map(|v| ju::first_value(v, &[field])).unwrap_or_default();
        let parts: Vec<&str> = raw.split('/').collect();
        if parts.len() == 2 {
            if let (Ok(n), Ok(d)) = (parts[0].parse::<i32>(), parts[1].parse::<i32>()) {
                if d > 0 {
                    let fps = n as f64 / d as f64;
                    if (1.0..=1000.0).contains(&fps) {
                        rate = Some(FrameRate::from_fps(fps));
                        break;
                    }
                }
            }
        }
    }
    let mut tc = tag_of(video);
    if tc.is_empty() {
        for s in &streams_owned {
            let t = tag_of(Some(s));
            if !t.is_empty() {
                tc = t;
                break;
            }
        }
    }
    if tc.is_empty() {
        tc = tag_of(ju::get(root, "format"));
    }
    let mut frame: Option<i64> = None;
    let mut warning = String::new();
    if rate.is_none() && video.is_some() {
        warning = "无法确定源帧率，按项目帧率换算，源时间码留空".into();
    } else if !tc.is_empty() {
        if let Some(r) = rate {
            if let Some(parsed) = r.try_read_timecode(&tc) {
                frame = Some(parsed);
            } else {
                warning = format!("无效源时间码，已留空：{}", ju::limit_unicode(&tc, 80));
            }
        } else {
            warning = format!("无效源时间码，已留空：{}", ju::limit_unicode(&tc, 80));
        }
    } else if streams_owned
        .iter()
        .any(|item| ju::first_value(item, &["codec_tag_string"]) == "tmcd")
    {
        warning = "素材含 tmcd 轨道，但未读到时间码，可能受探测寻址限制".into();
    }
    if let (Some(vs), Some(as_)) = (
        video.and_then(|v| ju::number(ju::get(v, "start_time"))),
        audio.and_then(|a| ju::number(ju::get(a, "start_time"))),
    ) {
        if (as_ - vs).abs() >= 0.000001 {
            let diff_ms = (as_ - vs) * 1000.0;
            let offset = if diff_ms >= 0.0 {
                format!("+{}", ju::fmt_trim(diff_ms, 3))
            } else {
                format!("-{}", ju::fmt_trim(-diff_ms, 3))
            };
            if !warning.is_empty() {
                warning.push('。');
            }
            warning.push_str(&format!(
                "容器音频相对视频起始偏移 {} ms，无法确认剪映是否已补偿。保留草稿入点和切点，不额外平移音频，请在达芬奇中核对同步。",
                offset
            ));
        }
    }
    let frames = ju::integer(video.and_then(|v| ju::get(v, "nb_frames")), 0);
    MediaInfo {
        rate,
        has_audio: audio.is_some(),
        channels: ju::integer(audio.and_then(|a| ju::get(a, "channels")), 0) as i32,
        sample_rate: ju::integer(audio.and_then(|a| ju::get(a, "sample_rate")), 0) as i32,
        frames: if frames > 0 { Some(frames) } else { None },
        timecode: frame,
        source_df: tc.contains(';'),
        warning,
        video_duration: duration_us(video),
        audio_duration: duration_us(audio),
    }
}

fn err_typed(kind: &str, msg: impl Into<String>) -> ProcessingError {
    ProcessingError::Failure(format!("{}|{}", kind, msg.into()))
}

fn is_draft_file_name(path: &str) -> bool {
    let name = ju::file_name(path);
    name.eq_ignore_ascii_case("draft_content.json") || name.eq_ignore_ascii_case("draft_info.json")
}

fn collect_drafts_in_dir(directory: &str, out: &mut Vec<String>) {
    // C# FindDraftInTree yields candidate files at current directory then recurses.
    for candidate in ["draft_content.json", "draft_info.json"] {
        let mut found = false;
        if let Ok(entries) = fs::read_dir(directory) {
            for entry in entries.flatten() {
                let name = entry.file_name().to_string_lossy().to_string();
                if !name.eq_ignore_ascii_case(candidate) {
                    continue;
                }
                let path = entry.path();
                if path.is_file() && !ju::is_reparse(&path) {
                    out.push(path.to_string_lossy().to_string());
                    found = true;
                }
            }
        }
        if found {
            break;
        }
    }
    if let Ok(entries) = fs::read_dir(directory) {
        let mut children: Vec<String> = entries
            .flatten()
            .map(|e| e.path())
            .filter(|p| p.is_dir() && !ju::is_reparse(p))
            .map(|p| p.to_string_lossy().to_string())
            .collect();
        children.sort();
        for child in children {
            collect_drafts_in_dir(&child, out);
        }
    }
}

pub(crate) fn find_draft(input: &str) -> Result<String, ProcessingError> {
    if isolated_root().is_some() {
        let draft = test_path(input, "草稿").map_err(|e| err_typed("INVALIDDATA", e))?;
        if !is_draft_file_name(&draft) || !Path::new(&draft).is_file() {
            return Err(err_typed("INVALIDDATA", "隔离转换只接受 TestRoot 内已有的 draft_content.json 或 draft_info.json。"));
        }
        if let Ok(meta) = fs::metadata(&draft) {
            if meta.len() > 64 * 1024 * 1024 {
                return Err(err_typed("INVALIDDATA", "草稿超过隔离读取上限。"));
            }
        }
        return Ok(draft);
    }
    let full = ju::full_path(input);
    let p = Path::new(&full);
    if p.is_file() {
        if ju::is_reparse(p) {
            return Err(err_typed("IO", format!("草稿文件是重解析点，拒绝跟随。{}", full)));
        }
        return Ok(full);
    }
    if !p.is_dir() {
        return Err(err_typed("NOTFOUND", format!("草稿目录不存在：{}", full)));
    }
    if ju::is_reparse(p) {
        return Err(err_typed("IO", format!("草稿目录是重解析点，拒绝跟随。{}", full)));
    }
    for candidate in ["draft_content.json", "draft_info.json"] {
        let direct = ju::path_combine(&full, candidate);
        if Path::new(&direct).is_file() {
            return Ok(direct);
        }
    }
    let mut matches = Vec::new();
    collect_drafts_in_dir(&full, &mut matches);
    matches.sort_by_key(|p| p.len());
    matches
        .into_iter()
        .next()
        .ok_or_else(|| err_typed("NOTFOUND", "没有找到 draft_content.json 或 draft_info.json"))
}

fn strip_json_text(value: &str) -> String {
    let trimmed = value.trim().to_string();
    if !(trimmed.starts_with('{') || trimmed.starts_with('[')) {
        return trimmed;
    }
    let Ok(root) = serde_json::from_str::<Value>(&trimmed) else { return trimmed };
    let mut collected: Vec<String> = Vec::new();
    collect_text(&root, &mut collected);
    let text = collected.join(" ").trim().to_string();
    if text.is_empty() { trimmed } else { text }
}

fn collect_text(element: &Value, collected: &mut Vec<String>) {
    match element {
        Value::Object(obj) => {
            for (key, value) in obj {
                if matches!(
                    key.as_str(),
                    "content" | "text" | "words" | "caption" | "recognize_text" | "plain_text" | "original_text"
                ) {
                    if let Value::String(s) = value {
                        let t = s.trim();
                        if !t.is_empty() {
                            collected.push(t.to_string());
                        }
                        continue;
                    }
                }
                collect_text(value, collected);
            }
        }
        Value::Array(arr) => {
            for item in arr {
                collect_text(item, collected);
            }
        }
        _ => {}
    }
}

fn extract_text(segment: &Value, material: Option<&Material>) -> String {
    let mut texts: Vec<String> = Vec::new();
    let sources: Vec<&Value> = match material {
        Some(m) => vec![segment, &m.raw],
        None => vec![segment],
    };
    for element in sources {
        for key in ["content", "text", "words", "caption", "recognize_text", "plain_text", "original_text"] {
            let Some(value) = ju::get(element, key) else { continue };
            match value {
                Value::String(s) => {
                    let t = strip_json_text(s);
                    if !t.is_empty() {
                        texts.push(t);
                    }
                }
                Value::Array(_) | Value::Object(_) => collect_text(value, &mut texts),
                _ => {}
            }
        }
    }
    texts.join(" ").trim().to_string()
}

fn check_media_references(element: &Value, draft_dir: &str, cancel: &Cancellation) -> Result<(), ProcessingError> {
    match element {
        Value::Array(arr) => {
            for item in arr {
                check_media_references(item, draft_dir, cancel)?;
            }
        }
        Value::Object(obj) => {
            cancel.check()?;
            for (key, value) in obj {
                if matches!(
                    key.as_str(),
                    "path" | "file_path" | "filepath" | "source_path" | "src_path" | "local_path"
                        | "resource_path" | "material_path" | "origin_path" | "import_path"
                        | "video_path" | "audio_path" | "music_path" | "url"
                ) {
                    if let Value::String(s) = value {
                        normalize_path(s, draft_dir).map_err(|e| err_typed("INVALIDDATA", e))?;
                    }
                } else if value.is_object() || value.is_array() {
                    check_media_references(value, draft_dir, cancel)?;
                }
            }
        }
        _ => {}
    }
    Ok(())
}

fn scan_materials(draft: &Value, draft_dir: &str, cancel: &Cancellation) -> Result<HashMap<String, Material>, ProcessingError> {
    let mut materials = HashMap::new();
    let Some(Value::Object(root)) = ju::get(draft, "materials") else {
        return Ok(materials);
    };
    for (section, value) in root {
        for item in ju::items(value) {
            cancel.check()?;
            let material_id = ju::first_value(item, &["id", "material_id"]).trim().to_string();
            if material_id.is_empty() {
                continue;
            }
            let mut name = ju::first_string(
                item,
                &["name", "file_name", "filename", "display_name", "material_name", "text"],
            );
            let name = if let Some(n) = name.take() {
                ju::limit_unicode(&strip_json_text(&n), 120)
            } else {
                let media = timeline::find_media_path(item);
                if media.is_empty() {
                    String::new()
                } else {
                    media.replace('\\', "/").rsplit('/').next().unwrap_or("").to_string()
                }
            };
            let name = if name.is_empty() { material_id.clone() } else { name };
            let mut duration: Option<i64> = None;
            for key in ["duration", "duration_us", "total_duration", "source_duration"] {
                let candidate = ju::time(ju::get(item, key));
                if candidate > 0 {
                    duration = Some(candidate);
                    break;
                }
            }
            let path = normalize_path(&timeline::find_media_path(item), draft_dir)
                .map_err(|e| err_typed("INVALIDDATA", e))?;
            materials.insert(
                material_id,
                Material {
                    kind: ju::classify(section, item),
                    section: section.clone(),
                    name,
                    path,
                    duration,
                    raw: item.clone(),
                },
            );
        }
    }
    Ok(materials)
}

fn build_timeline(
    draft: &Value,
    draft_path: &str,
    options: &ExportOptions,
    probe: &mut ProbeState,
    cancel: &Cancellation,
) -> Result<Timeline, ProcessingError> {
    let draft_dir = ju::parent_dir(draft_path).unwrap_or_default();
    let materials = scan_materials(draft, &draft_dir, cancel)?;
    let resolution = timeline::resolve_resolution(draft, Some(draft_path));
    let mut draft_name = ju::first_value(draft, &["draft_name", "name"]);
    if draft_name.is_empty() {
        draft_name = ju::file_name(&draft_dir);
    }
    let mut timeline = Timeline {
        clips: Vec::new(),
        markers: Vec::new(),
        warnings: Vec::new(),
        draft_name,
        draft_path: draft_path.to_string(),
        width: options.width.unwrap_or_else(|| resolution.map(|r| r.0).unwrap_or(1920)),
        height: options.height.unwrap_or_else(|| resolution.map(|r| r.1).unwrap_or(1080)),
        fps: options.fps.unwrap_or_else(|| ju::project_fps(draft)),
    };
    let Some(tracks) = ju::get(draft, "tracks") else {
        return Err(err_typed("INVALIDDATA", "草稿缺少顶层 tracks 列表。"));
    };
    let Some(tracks) = tracks.as_array() else {
        return Err(err_typed("INVALIDDATA", "草稿缺少顶层 tracks 列表。"));
    };
    let mut track_index = 0i32;
    let mut disabled = 0i32;
    let mut damaged = 0i32;
    let mut warned_media: HashSet<String> = HashSet::new();
    let mut unsupported_compound: Option<String> = None;
    for track in tracks {
        track_index += 1;
        cancel.check()?;
        if !track.is_object() {
            damaged += 1;
            continue;
        }
        if !ju::enabled(track) {
            disabled += 1;
            continue;
        }
        let mut track_name = ju::first_value(track, &["name", "id"]);
        if track_name.is_empty() {
            track_name = format!("Track {}", track_index);
        }
        let Some(segments_val) = ju::get(track, "segments") else {
            if !timeline::is_empty_track(track) {
                damaged += 1;
            }
            continue;
        };
        let Some(segments) = segments_val.as_array() else {
            if !timeline::is_empty_track(track) {
                damaged += 1;
            }
            continue;
        };
        let mut segment_index = 0i32;
        for segment in segments {
            segment_index += 1;
            cancel.check()?;
            if !segment.is_object() {
                damaged += 1;
                continue;
            }
            if !ju::enabled(segment) {
                disabled += 1;
                continue;
            }
            let mut material_id = ju::material_reference(segment);
            let refs = ju::get(segment, "extra_material_refs");
            if material_id.is_none() {
                if let Some(Value::Array(ref_arr)) = refs {
                    for r in ref_arr {
                        if let Value::String(s) = r {
                            let id = s.trim();
                            if let Some(m) = materials.get(id) {
                                if m.kind == "video" || m.kind == "audio" {
                                    material_id = Some(id.to_string());
                                    break;
                                }
                            }
                        }
                    }
                }
            }
            let material = material_id.as_ref().and_then(|id| materials.get(id)).cloned();
            let raw_type = ju::first_value(track, &["type", "track_type"]);
            let mut kind = ju::classify(&raw_type, &Value::Null);
            if kind == "other" {
                if let Some(m) = material.as_ref() {
                    kind = m.kind;
                }
            }
            if kind == "audio" && !options.include_audio_tracks {
                continue;
            }
            let mut target = ju::range(segment, "target_timerange");
            let mut source = ju::range(segment, "source_timerange");
            let mut segment_id = ju::first_value(segment, &["id"]);
            if segment_id.is_empty() {
                segment_id = format!("t{}s{}", track_index, segment_index);
            }
            let target_end = target.0.checked_add(target.1).ok_or_else(|| err_typed("OVERFLOW", "时间线时间范围溢出。"))?;
            if target.0 < 0 && target_end > 0 {
                timeline.warn("已裁掉序列起点之前的内容。", &track_name, &segment_id);
                source.0 = source.0.checked_sub(target.0).ok_or_else(|| err_typed("OVERFLOW", "时间线时间范围溢出。"))?;
                if source.1 > 0 {
                    source.1 = source.1.checked_add(target.0).unwrap_or(i64::MIN).max(0);
                }
                target = (0, target_end);
            }
            let rate = timeline.rate();
            if target_end <= 0
                || target.1 <= 0
                || rate.frames(target_end).map_err(|e| err_typed("OVERFLOW", e))?
                    <= rate.frames(target.0).map_err(|e| err_typed("OVERFLOW", e))?
            {
                damaged += 1;
                timeline.warn("跳过无有效时长或不足一个可用帧的片段。", &track_name, &segment_id);
                continue;
            }
            let mut name = material
                .as_ref()
                .map(|m| m.name.clone())
                .unwrap_or_else(|| ju::first_value(segment, &["name"]));
            if name.is_empty() {
                name = segment_id.clone();
            }
            let path = match material.as_ref() {
                Some(m) => m.path.clone(),
                None => normalize_path(&timeline::find_media_path(segment), &draft_dir)
                    .map_err(|e| err_typed("INVALIDDATA", e))?,
            };
            let mut clip = Clip {
                clip_id: segment_id.clone(),
                kind,
                track_index,
                track_name: track_name.clone(),
                name: name.clone(),
                path: path.clone().unwrap_or_default(),
                target_start: target.0,
                target_duration: target.1,
                source_start: source.0,
                source_duration: source.1,
                material: material.clone(),
                media: MediaInfo::default(),
            };
            if kind == "video" || kind == "audio" {
                let audible = ju::audible(track)
                    && ju::audible(segment)
                    && material.as_ref().map(|m| ju::audible(&m.raw)).unwrap_or(true);
                if kind == "audio" && !audible {
                    disabled += 1;
                    continue;
                }
                let mut compound = ju::is_compound(segment)
                    || material.as_ref().map(|m| {
                        ju::is_compound(&m.raw) || ju::effect_label(&m.section) == "复合片段"
                    }).unwrap_or(false);
                if !compound {
                    if let Some(Value::Array(ref_arr)) = refs {
                        compound = ref_arr.iter().any(|r| match r {
                            Value::String(s) => materials
                                .get(s)
                                .map(|m| ju::effect_label(&m.section) == "复合片段")
                                .unwrap_or(false),
                            _ => false,
                        });
                    }
                }
                if compound {
                    let detail = format!(
                        "无法等效还原复合片段内部的轨道和效果。{}",
                        if clip.path.is_empty() {
                            "缺少独立媒体，请单独转换子草稿。"
                        } else {
                            "仅引用关联媒体，请核对剪辑。"
                        }
                    );
                    if unsupported_compound.is_none() {
                        unsupported_compound = Some(format!("{} / {} · {}", track_name, segment_id, detail));
                    }
                    timeline.warn(&detail, &track_name, &segment_id);
                    if options.include_markers {
                        timeline.markers.push(Marker {
                            name: "未还原：复合片段".into(),
                            start: target.0,
                            duration: target.1,
                            comment: format!("{} | track={} | segment={}", detail, track_name, segment_id),
                        });
                    }
                    if clip.path.is_empty() {
                        continue;
                    }
                }
                if clip.path.is_empty() {
                    damaged += 1;
                    timeline.warn(&format!("片段缺少可读媒体路径：{}", name), &track_name, &segment_id);
                    if options.include_markers && material.is_some() {
                        timeline.markers.push(Marker {
                            name: "缺少媒体路径".into(),
                            start: target.0,
                            duration: target.1,
                            comment: format!("{} / {} / {}", track_name, segment_id, name),
                        });
                    }
                    continue;
                }
                let media_info = probe.get(&clip.path, cancel)?;
                clip.media = media_info.clone();
                if !media_info.warning.is_empty() && warned_media.insert(clip.path.to_ascii_lowercase()) {
                    timeline.warn(&format!("{} | {}", media_info.warning, clip.path), &track_name, &segment_id);
                }
                if kind == "audio" && !media_info.has_audio {
                    damaged += 1;
                    timeline.warn(&format!("未确认音频流，已跳过独立音频：{}", name), &track_name, &segment_id);
                    continue;
                }
                let mut losses: Vec<String> = Vec::new();
                let mut add_loss = |l: &str| {
                    let s = l.to_string();
                    if !losses.contains(&s) {
                        losses.push(s);
                    }
                };
                if matches!(ju::get(segment, "reverse"), Some(Value::Bool(true)))
                    || matches!(ju::get(segment, "is_reverse"), Some(Value::Bool(true)))
                {
                    add_loss("倒放");
                }
                let source_diff = (source.1 as f64 - target.1 as f64).abs();
                let speed_loss = source.1 != 0 && source_diff > (1_000_000.0 / timeline.fps).round()
                    || ju::number(ju::get(segment, "speed"))
                        .map(|s| (s - 1.0).abs() > 0.0001)
                        .unwrap_or(false);
                if speed_loss {
                    add_loss("变速");
                }
                if let Some(Value::Array(ref_arr)) = refs {
                    for r in ref_arr {
                        if let Value::String(s) = r {
                            if let Some(extra) = materials.get(s) {
                                let label = ju::effect_label(&extra.section);
                                if label == "变速"
                                    && ju::number(ju::get(&extra.raw, "speed")) == Some(1.0)
                                    && !ju::truthy(ju::get(&extra.raw, "curve_speed"))
                                {
                                    continue;
                                }
                                if !label.is_empty() && label != "复合片段" {
                                    add_loss(label);
                                }
                            }
                        }
                    }
                }
                let losses = losses;
                for label in &losses {
                    timeline.warn(&format!("未还原剪映{}", label), &track_name, &segment_id);
                    if options.include_markers {
                        timeline.markers.push(Marker {
                            name: format!("未还原：{}", label),
                            start: target.0,
                            duration: target.1,
                            comment: format!("{} | track={} | segment={}", label, track_name, segment_id),
                        });
                    }
                }
                timeline.clips.push(clip.clone());
                if options.include_video_audio && kind == "video" && audible && media_info.has_audio {
                    timeline.clips.push(Clip {
                        clip_id: format!("{}_audio", segment_id),
                        kind: "audio",
                        track_index: 10000 + track_index,
                        track_name: format!("Audio from {}", track_name),
                        name: format!("{} audio", name),
                        path: clip.path.clone(),
                        target_start: target.0,
                        target_duration: target.1,
                        source_start: source.0,
                        source_duration: source.1,
                        material: clip.material.clone(),
                        media: media_info,
                    });
                }
            } else {
                let marker_name = match kind {
                    "text" => "Jianying text".to_string(),
                    "sticker" => "Jianying sticker".to_string(),
                    "effect" => "Jianying effect".to_string(),
                    _ => format!("Unsupported {}", kind),
                };
                timeline.warn(
                    &format!("Unsupported Jianying item preserved as marker: {}", marker_name),
                    &track_name,
                    &segment_id,
                );
                if options.include_markers {
                    let text = extract_text(segment, material.as_ref());
                    let comment = ju::limit_unicode(if text.is_empty() { &name } else { &text }, 500);
                    timeline.markers.push(Marker {
                        name: marker_name,
                        start: target.0,
                        duration: target.1,
                        comment,
                    });
                }
            }
        }
    }
    if timeline.clips.is_empty() && timeline.markers.is_empty() {
        if let Some(compound) = unsupported_compound {
            return Err(err_typed("INVALIDDATA", format!("{} 没有可导出内容。", compound)));
        }
        let msg = if damaged > 0 {
            "草稿轨道或片段损坏，没有可导出内容。"
        } else if disabled > 0 {
            "草稿中的片段已全部禁用或静音，没有可导出内容。"
        } else {
            "空时间线：没有可导出的片段或标记。"
        };
        return Err(err_typed("INVALIDDATA", msg));
    }
    if damaged > 0 {
        timeline.warn(&format!("已跳过 {} 个无效轨道或片段。", damaged), "", "");
    }
    Ok(timeline)
}

fn clean_text(value: &str) -> String {
    value
        .chars()
        .filter(|c| {
            let code = *c as u32;
            !(code <= 0x08 || code == 0x0B || code == 0x0C || (0x0E..=0x1F).contains(&code))
        })
        .collect()
}

fn txt(name: &str, value: impl std::fmt::Display) -> xml::Elem {
    xml::Elem::text(name, clean_text(&value.to_string()))
}

fn rate_elem(rate: FrameRate) -> xml::Elem {
    xml::Elem::new("rate")
        .child(txt("timebase", rate.timebase))
        .child(txt("ntsc", if rate.ntsc { "TRUE" } else { "FALSE" }))
}

fn video_sample(timeline: &Timeline, rate: FrameRate) -> xml::Elem {
    xml::Elem::new("samplecharacteristics")
        .child(rate_elem(rate))
        .child(txt("width", timeline.width))
        .child(txt("height", timeline.height))
        .child(txt("anamorphic", "FALSE"))
        .child(txt("pixelaspectratio", "square"))
        .child(txt("fielddominance", "none"))
}

fn audio_sample(sample_rate: i32) -> xml::Elem {
    xml::Elem::new("samplecharacteristics")
        .child(txt("depth", 16))
        .child(txt("samplerate", if sample_rate > 0 { sample_rate } else { 48000 }))
}

fn file_url(path: &str) -> String {
    if path.starts_with("http://") || path.starts_with("https://") {
        return path.to_string();
    }
    let normalized = path.replace('\\', "/");
    let quoted = normalized
        .split('/')
        .map(|part| super::percent_encode_uri_part(part).replace("%3A", ":"))
        .collect::<Vec<_>>()
        .join("/");
    if normalized.starts_with("//") {
        format!("file://localhost{}", quoted)
    } else {
        format!("file://localhost/{}", quoted)
    }
}

fn add_file_definition(
    file: &mut xml::Elem,
    clip: &Clip,
    timeline: &Timeline,
    rate: FrameRate,
    file_frames: i64,
) {
    file.push(txt("name", &clip.name));
    file.push(txt("pathurl", file_url(&clip.path)));
    file.push(rate_elem(rate));
    file.push(txt("duration", file_frames));
    if let Some(frame) = clip.media.timecode {
        let tc = xml::Elem::new("timecode")
            .child(rate_elem(rate))
            .child(txt("string", xml::fmt_timecode((rate.timebase, rate.ntsc), frame, clip.media.source_df)))
            .child(txt("frame", frame))
            .child(txt("displayformat", if clip.media.source_df { "DF" } else { "NDF" }));
        file.push(tc);
    }
    let mut media = xml::Elem::new("media");
    if clip.kind == "video" || clip.media.rate.is_some() {
        media.push(xml::Elem::new("video").child(video_sample(timeline, rate)));
    }
    if clip.media.has_audio {
        media.push(
            xml::Elem::new("audio")
                .child(txt("channelcount", if clip.media.channels > 0 { clip.media.channels } else { 2 }))
                .child(audio_sample(clip.media.sample_rate)),
        );
    }
    file.push(media);
}

fn source_range(
    clip: &Clip,
    timeline: &mut Timeline,
    rate: FrameRate,
    target_frames: i64,
) -> Result<(i64, i64, i64), ProcessingError> {
    let media = &clip.media;
    let location = format!("轨道 {} 的片段 {}（{}）", clip.track_name, clip.clip_id, clip.name);
    let duration = media
        .video_duration
        .or(media.audio_duration)
        .or(clip.material.as_ref().and_then(|m| m.duration));
    let file_frames = match media.frames {
        Some(f) => f,
        None => match duration {
            Some(d) => rate.frames(d).map_err(|e| err_typed("OVERFLOW", e))?,
            None => 0,
        },
    };
    if file_frames <= 0 {
        return Err(err_typed("INVALIDDATA", format!("{} 无法确定素材时长，不能核验源出点。", location)));
    }
    let limit = if clip.kind == "audio" {
        if let Some(audio_us) = media.audio_duration {
            let f = rate.frames(audio_us).map_err(|e| err_typed("OVERFLOW", e))?;
            file_frames.min(f)
        } else {
            file_frames
        }
    } else {
        file_frames
    };
    let mut source_in = rate.frames(clip.source_start).map_err(|e| err_typed("OVERFLOW", e))?;
    let abs_end_add = clip
        .source_start
        .checked_add(clip.target_duration)
        .ok_or_else(|| err_typed("OVERFLOW", "时间线时间范围溢出。"))?;
    let absolute_end = rate.frames(abs_end_add).map_err(|e| err_typed("OVERFLOW", e))?;
    let timeline_rate = timeline.rate();
    let mut source_out = if rate == timeline_rate {
        source_in.checked_add(target_frames).ok_or_else(|| err_typed("OVERFLOW", "帧数换算溢出。"))?
    } else {
        (source_in + 1).max(absolute_end)
    };
    let requested_end = if clip.source_duration > 0 {
        let add = clip
            .source_start
            .checked_add(clip.source_duration)
            .ok_or_else(|| err_typed("OVERFLOW", "时间线时间范围溢出。"))?;
        rate.frames(add).map_err(|e| err_typed("OVERFLOW", e))?
    } else {
        absolute_end
    };
    if limit == file_frames
        && source_out == limit + 1
        && absolute_end == limit
        && requested_end == limit
        && rate == timeline_rate
        && source_in > 0
        && rate.frames_floor(clip.source_start).map_err(|e| err_typed("OVERFLOW", e))? == source_in - 1
    {
        source_in -= 1;
        source_out -= 1;
        timeline.warn(
            "源末帧边界舍入：源入点向下取整一帧，保留完整目标时长。",
            &clip.track_name,
            &clip.clip_id,
        );
    }
    if source_in < 0 || source_in >= limit || requested_end > limit || source_out > limit {
        return Err(err_typed(
            "INVALIDDATA",
            format!(
                "{} 源区间越界：需要 [{}, {})，{}素材仅 {} 帧。无法保留完整目标段，未发布。",
                location,
                source_in,
                requested_end.max(source_out),
                if clip.kind == "audio" { "音频" } else { "视频" },
                limit
            ),
        ));
    }
    Ok((source_in, source_out, file_frames))
}

fn build_xml(timeline: &mut Timeline, cancel: &Cancellation) -> Result<xml::Elem, ProcessingError> {
    let rate = timeline.rate();
    let mut sequence = xml::Elem::new("sequence").attr("id", "sequence-1");
    sequence.push(txt("name", &timeline.draft_name));
    let mut duration: i64 = 0;
    for clip in &timeline.clips {
        let end = clip
            .target_start
            .checked_add(clip.target_duration)
            .ok_or_else(|| err_typed("OVERFLOW", "时间线时间范围溢出。"))?;
        let f = rate.frames(end).map_err(|e| err_typed("OVERFLOW", e))?;
        duration = duration.max(f);
    }
    for marker in &timeline.markers {
        let end = marker
            .start
            .checked_add(marker.duration)
            .ok_or_else(|| err_typed("OVERFLOW", "时间线时间范围溢出。"))?;
        let f = rate.frames(end).map_err(|e| err_typed("OVERFLOW", e))?;
        duration = duration.max(f);
    }
    sequence.push(txt("duration", duration));
    sequence.push(rate_elem(rate));
    sequence.push(
        xml::Elem::new("timecode")
            .child(rate_elem(rate))
            .child(txt("string", "00:00:00:00"))
            .child(txt("frame", 0))
            .child(txt("displayformat", "NDF")),
    );
    let mut markers: Vec<&Marker> = timeline.markers.iter().collect();
    markers.sort_by_key(|m| m.start);
    for marker in markers {
        let start = rate.frames(marker.start).map_err(|e| err_typed("OVERFLOW", e))?;
        let end = rate
            .frames(
                marker
                    .start
                    .checked_add(marker.duration)
                    .ok_or_else(|| err_typed("OVERFLOW", "时间线时间范围溢出。"))?,
            )
            .map_err(|e| err_typed("OVERFLOW", e))?;
        sequence.push(
            xml::Elem::new("marker")
                .child(txt("name", &marker.name))
                .child(txt("comment", &marker.comment))
                .child(txt("in", start))
                .child(txt("out", end)),
        );
    }
    let mut video_media = xml::Elem::new("video");
    video_media.push(xml::Elem::new("format").child(video_sample(timeline, rate)));
    let mut audio_media = xml::Elem::new("audio");
    audio_media.push(txt("numOutputChannels", 2));
    audio_media.push(xml::Elem::new("format").child(audio_sample(48000)));
    sequence.push(xml::Elem::new("media").child(video_media).child(audio_media));

    // We need to append tracks into video/audio nodes inside sequence media. Rebuild via path.
    let clips_snapshot: Vec<Clip> = timeline.clips.clone();
    let mut file_paths: Vec<String> = clips_snapshot.iter().map(|c| c.path.clone()).collect();
    file_paths.sort();
    file_paths.dedup();
    let mut file_ids: HashMap<String, String> = HashMap::new();
    for (idx, p) in file_paths.iter().enumerate() {
        file_ids.insert(p.clone(), format!("file-{}", idx + 1));
    }
    let mut emitted: HashMap<String, i64> = HashMap::new();
    let mut clip_number = 0i64;
    let mut tracks_by_kind: [( &str, Vec<xml::Elem>); 2] = [("video", Vec::new()), ("audio", Vec::new())];
    for (kind_idx, kind) in ["video", "audio"].iter().enumerate() {
        let mut groups: Vec<(i32, Vec<&Clip>)> = Vec::new();
        for clip in clips_snapshot.iter().filter(|c| c.kind == *kind) {
            if let Some((_, list)) = groups.iter_mut().find(|(idx, _)| *idx == clip.track_index) {
                list.push(clip);
            } else {
                groups.push((clip.track_index, vec![clip]));
            }
        }
        groups.sort_by_key(|(idx, _)| *idx);
        for (_, mut group) in groups {
            group.sort_by(|a, b| {
                a.target_start
                    .cmp(&b.target_start)
                    .then_with(|| a.clip_id.cmp(&b.clip_id))
            });
            let mut track = xml::Elem::new("track");
            if *kind == "audio" {
                track.push(txt("enabled", "TRUE"));
                track.push(txt("locked", "FALSE"));
            }
            for clip in group {
                cancel.check()?;
                let start = rate.frames(clip.target_start).map_err(|e| err_typed("OVERFLOW", e))?;
                let end_us = clip
                    .target_start
                    .checked_add(clip.target_duration)
                    .ok_or_else(|| err_typed("OVERFLOW", "时间线时间范围溢出。"))?;
                let end = rate.frames(end_us).map_err(|e| err_typed("OVERFLOW", e))?;
                let source_rate = clip.media.rate.unwrap_or(rate);
                let (source_in, source_out, file_frames) = source_range(clip, timeline, source_rate, end - start)?;
                clip_number += 1;
                let mut clip_item = xml::Elem::new("clipitem").attr("id", format!("clipitem-{}", clip_number));
                clip_item.push(txt("name", &clip.name));
                clip_item.push(txt("enabled", "TRUE"));
                clip_item.push(txt("duration", file_frames));
                clip_item.push(rate_elem(source_rate));
                clip_item.push(txt("start", start));
                clip_item.push(txt("end", end));
                clip_item.push(txt("in", source_in));
                clip_item.push(txt("out", source_out));
                let file_id = file_ids.get(&clip.path).cloned().unwrap_or_default();
                let mut file_elem = xml::Elem::new("file").attr("id", &file_id);
                if !emitted.contains_key(&file_id) {
                    add_file_definition(&mut file_elem, clip, timeline, source_rate, file_frames);
                    emitted.insert(file_id.clone(), file_frames);
                } else if emitted.get(&file_id).copied() != Some(file_frames) {
                    return Err(err_typed(
                        "INVALIDDATA",
                        format!(
                            "轨道 {} 的片段 {} 同一素材时长声明不一致，未发布。",
                            clip.track_name, clip.clip_id
                        ),
                    ));
                }
                clip_item.push(file_elem);
                clip_item.push(
                    xml::Elem::new("sourcetrack")
                        .child(txt("mediatype", kind))
                        .child(txt("trackindex", 1)),
                );
                track.push(clip_item);
            }
            tracks_by_kind[kind_idx].1.push(track);
        }
        if tracks_by_kind[kind_idx].1.is_empty() {
            tracks_by_kind[kind_idx].1.clear();
        }
    }
    // Append tracks to the media/video/audio elements: sequence children end with media.
    if let Some(xml::Node::Elem(media)) = sequence.children.last_mut() {
        for (idx, _kind) in ["video", "audio"].iter().enumerate() {
            if let Some(xml::Node::Elem(container)) = media.children.get_mut(idx) {
                for track in tracks_by_kind[idx].1.drain(..) {
                    container.push(track);
                }
            }
        }
    }
    Ok(xml::Elem::new("xmeml").attr("version", "5").child(sequence))
}

fn write_report(timeline: &Timeline, xml_path: &str, report_path: &str) -> Result<(), ProcessingError> {
    let video_count = timeline.clips.iter().filter(|c| c.kind == "video").count();
    let audio_count = timeline.clips.iter().filter(|c| c.kind == "audio").count();
    let mut lines = vec![
        "Jianying to Resolve conversion report".to_string(),
        "=".repeat(40),
        format!("Draft: {}", timeline.draft_name),
        format!("Draft JSON: {}", timeline.draft_path),
        format!("XML: {}", xml_path),
        format!(
            "Timeline: {}x{} @ {} fps",
            timeline.width,
            timeline.height,
            timeline.fps
        ),
        format!("Video clips: {}", video_count),
        format!("Audio clips: {}", audio_count),
        format!("Markers: {}", timeline.markers.len()),
        format!("Warnings: {}", timeline.warnings.len()),
        String::new(),
        "Notes:".to_string(),
        "- DF 优先使用支持丢帧的各自帧率。NDF 补偿按同一绝对帧号重算显示时间码，不另加容器音频偏移。".into(),
        "- Import the XML in DaVinci Resolve with File > Import Timeline > Import AAF/EDL/XML.".into(),
        "- If Resolve asks to relink media, point it to the original素材 folders.".into(),
        "- Jianying effects, transitions, stickers, masks, AI captions styling, and templates are not fully portable.".into(),
        String::new(),
    ];
    if !timeline.warnings.is_empty() {
        lines.push("Warnings:".into());
        for w in &timeline.warnings {
            lines.push(format!("- {}", w));
        }
    }
    check_output(report_path, Some(".report.txt")).map_err(|e| err_typed("INVALIDDATA", e))?;
    let text = format!("{}\n", lines.join("\n"));
    fs::write(report_path, text.as_bytes()).map_err(|e| err_typed("IO", e.to_string()))
}

struct ExportOptions {
    fps: Option<f64>,
    width: Option<i32>,
    height: Option<i32>,
    include_video_audio: bool,
    include_audio_tracks: bool,
    include_markers: bool,
}

impl Default for ExportOptions {
    fn default() -> Self {
        Self {
            fps: None,
            width: None,
            height: None,
            include_video_audio: true,
            include_audio_tracks: true,
            include_markers: true,
        }
    }
}

fn parse_options(payload: &Value) -> ExportOptions {
    let mut o = ExportOptions::default();
    if let Some(opt) = payload.get("options").and_then(|v| v.as_object()) {
        o.fps = opt.get("fps").and_then(|v| v.as_f64());
        o.width = opt.get("width").and_then(|v| v.as_i64()).map(|v| v as i32);
        o.height = opt.get("height").and_then(|v| v.as_i64()).map(|v| v as i32);
        if let Some(v) = opt.get("includeVideoAudio").and_then(|v| v.as_bool()) {
            o.include_video_audio = v;
        }
        if let Some(v) = opt.get("includeAudioTracks").and_then(|v| v.as_bool()) {
            o.include_audio_tracks = v;
        }
        if let Some(v) = opt.get("includeMarkers").and_then(|v| v.as_bool()) {
            o.include_markers = v;
        }
    }
    o
}

fn validate_options(options: &ExportOptions) -> Result<(), ProcessingError> {
    if let Some(fps) = options.fps {
        if !fps.is_finite() || fps <= 0.0 {
            return Err(err_typed("ARG", "帧率必须是正数。 (Parameter 'options')"));
        }
    }
    if options.width.map(|w| w <= 0).unwrap_or(false)
        || options.height.map(|h| h <= 0).unwrap_or(false)
    {
        return Err(err_typed("ARG", "时间线宽高必须是正整数。 (Parameter 'options')"));
    }
    Ok(())
}

fn export_core(
    draft_json: &str,
    output_xml: &str,
    report_path: &str,
    options: &ExportOptions,
    probe: &mut ProbeState,
    original_draft: Option<&str>,
    published_xml: Option<&str>,
    cancel: &Cancellation,
) -> Result<(Value, Vec<String>), ProcessingError> {
    cancel.check()?;
    let draft_path = find_draft(draft_json)?;
    let output_xml = if output_xml.is_empty() {
        let dir = ju::parent_dir(&draft_path).unwrap_or_default();
        ju::path_combine(&dir, &format!("{}_resolve.xml", ju::file_name(&dir)))
    } else {
        ju::full_path(output_xml)
    };
    let report_path = if report_path.is_empty() {
        let mut p = std::path::PathBuf::from(&output_xml);
        p.set_extension("report.txt");
        p.to_string_lossy().to_string()
    } else {
        ju::full_path(report_path)
    };
    check_output(&output_xml, Some(".xml")).map_err(|e| err_typed("INVALIDDATA", e))?;
    check_output(&report_path, Some(".report.txt")).map_err(|e| err_typed("INVALIDDATA", e))?;
    validate_options(options)?;
    let text = fs::read_to_string(&draft_path).map_err(|e| err_typed("IO", e.to_string()))?;
    let root: Value = serde_json::from_str(&text).map_err(|e| err_typed("JSON", format!("JSON 解析失败：{}", e)))?;
    if !root.is_object() {
        return Err(err_typed("INVALIDDATA", "draft_content.json 不是 JSON 对象。"));
    }
    let draft_dir = ju::parent_dir(&draft_path).unwrap_or_default();
    let isolated = isolated_root().is_some();
    if isolated {
        check_media_references(&root, &draft_dir, cancel)?;
    }
    let mut timeline = build_timeline(
        &root,
        original_draft.unwrap_or(&draft_path),
        options,
        probe,
        cancel,
    )?;
    let xml_doc = build_xml(&mut timeline, cancel)?;
    if let Some(dir) = ju::parent_dir(&output_xml) {
        fs::create_dir_all(&dir).map_err(|e| err_typed("IO", e.to_string()))?;
    }
    check_output(&output_xml, Some(".xml")).map_err(|e| err_typed("INVALIDDATA", e))?;
    xml::save_xml(&xml_doc, &output_xml).map_err(|e| err_typed("IO", e))?;
    cancel.check()?;
    write_report(
        &timeline,
        published_xml.unwrap_or(&output_xml),
        &report_path,
    )?;
    let video_clips = timeline.clips.iter().filter(|c| c.kind == "video").count();
    let audio_clips = timeline.clips.iter().filter(|c| c.kind == "audio").count();
    let logs: Vec<String> = probe.logs.drain(..).collect();
    let result = json!({
        "xmlPath": output_xml, "reportPath": report_path,
        "videoClips": video_clips, "audioClips": audio_clips,
        "markers": timeline.markers.len(), "warnings": timeline.warnings.len(),
        "width": timeline.width, "height": timeline.height, "fps": timeline.fps,
        "logs": logs
    });
    Ok((result, logs))
}

pub(crate) fn op_export(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let draft_json = payload.get("draftJson").and_then(|v| v.as_str()).unwrap_or("");
    let output_xml = payload.get("outputXml").and_then(|v| v.as_str()).unwrap_or("");
    let report_path = payload.get("reportPath").and_then(|v| v.as_str()).unwrap_or("");
    let options = parse_options(&payload);
    let isolated = isolated_root().is_some();
    let ffprobe = payload.get("ffprobePath").and_then(|v| v.as_str()).unwrap_or("").to_string();
    let original_draft = payload.get("originalDraft").and_then(|v| v.as_str());
    let published_xml = payload.get("publishedXml").and_then(|v| v.as_str());
    let mut probe = ProbeState::new(ffprobe, isolated, false);
    let (result, logs) = export_core(
        draft_json, output_xml, report_path, &options, &mut probe, original_draft, published_xml, cancel,
    )?;
    for line in &logs {
        cancel.report(&json!({ "type": "log", "message": line }))?;
    }
    Ok(json!({ "result": result, "logs": logs }))
}

// ------------------------- Full plaintext conversion pipeline -------------------------

#[repr(C)]
struct WinSystemTime {
    year: u16,
    month: u16,
    day_of_week: u16,
    day: u16,
    hour: u16,
    minute: u16,
    second: u16,
    milliseconds: u16,
}

unsafe extern "system" {
    fn GetLocalTime(lp_system_time: *mut WinSystemTime);
}

static GUID_COUNTER: AtomicU64 = AtomicU64::new(0x1234_5678);

fn local_timestamp() -> String {
    let mut st = WinSystemTime {
        year: 0, month: 0, day_of_week: 0, day: 0, hour: 0, minute: 0, second: 0, milliseconds: 0,
    };
    unsafe {
        GetLocalTime(&mut st);
    }
    format!(
        "{:04}{:02}{:02}-{:02}{:02}{:02}",
        st.year, st.month, st.day, st.hour, st.minute, st.second
    )
}

fn new_batch_id() -> String {
    let nanos = StdSystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_nanos())
        .unwrap_or(0);
    let counter = GUID_COUNTER.fetch_add(1, Ordering::Relaxed) as u128;
    let pid = std::process::id() as u128;
    let mut x = nanos ^ (counter << 64) ^ (pid << 32) ^ 0x9e3779b97f4a7c15u128;
    x ^= x >> 33;
    x = x.wrapping_mul(0xff51afd7ed558ccdu128);
    x ^= x >> 33;
    x = x.wrapping_mul(0xc4ceb9fe1a85ec53u128);
    x ^= x >> 33;
    format!("{:032x}", x)
}

fn is_plain_json(path: &str) -> bool {
    let Ok(text) = fs::read_to_string(path) else { return false };
    serde_json::from_str::<Value>(&text).is_ok()
}

fn stats_for_summary(stats: Option<&Value>) -> Value {
    // 未勾选的输出在内存中为 null，旧版摘要文件用空对象表示。
    let Some(Value::Object(stats)) = stats else { return json!({}) };
    json!({
        "expanded": stats.get("expanded").and_then(|v| v.as_i64()).unwrap_or(0),
        "timecodes": stats.get("timecodes").and_then(|v| v.as_i64()).unwrap_or(0),
        "clips": stats.get("clips").and_then(|v| v.as_i64()).unwrap_or(0),
        "video": stats.get("video").and_then(|v| v.as_i64()).unwrap_or(0),
        "audio": stats.get("audio").and_then(|v| v.as_i64()).unwrap_or(0),
        "paths": stats.get("paths").and_then(|v| v.as_i64()).unwrap_or(0),
        "missing": stats.get("missing").and_then(|v| v.as_i64()).unwrap_or(0),
        "missing_sample": stats.get("missingSample").cloned().unwrap_or_else(|| json!([]))
    })
}

#[test]
fn summary_distinguishes_unselected_output_from_zero_clips() {
    assert_eq!(stats_for_summary(None), json!({}));
    assert_eq!(stats_for_summary(Some(&Value::Null)), json!({}));
    let selected = stats_for_summary(Some(&json!({"clips": 0, "missingSample": ["片段.mp4"]})));
    assert_eq!(selected["clips"], 0);
    assert_eq!(selected["missing_sample"], json!(["片段.mp4"]));
}

fn pretty_json(value: &Value) -> String {
    serde_json::to_string_pretty(value).unwrap_or_else(|_| "{}".into())
}

struct RunState<'a> {
    cancel: &'a Cancellation,
    logs_callback: bool,
}

impl<'a> RunState<'a> {
    fn emit_log(&self, message: &str) -> Result<(), ProcessingError> {
        if self.logs_callback {
            self.cancel.report(&json!({ "type": "log", "message": message }))?;
        }
        Ok(())
    }
    fn progress(&self, percent: i32, message: &str) -> Result<(), ProcessingError> {
        self.cancel.check()?;
        self.cancel.report(&json!({ "type": "progress", "percent": percent, "message": message }))?;
        self.cancel.check()?;
        Ok(())
    }
}

struct RunContext {
    staging: String,
    owned_files: Vec<String>,
    outputs: Vec<String>,
    draft_name: String,
}

impl RunContext {
    fn stage(&mut self, suffix: &str, publish: bool) -> Result<String, ProcessingError> {
        let file = ju::path_combine(&self.staging, &format!("{}{}", self.draft_name, suffix));
        check_output(&file, None).map_err(|e| err_typed("INVALIDDATA", e))?;
        self.owned_files.push(file.clone());
        if publish {
            self.outputs.push(file.clone());
        }
        Ok(file)
    }
    fn published(&self, version: &str, file: &str) -> String {
        ju::path_combine(version, &ju::file_name(file))
    }
}

fn cleanup_staging(directory: &str, owned: &[String], state: &RunState) {
    if !Path::new(directory).is_dir() {
        return;
    }
    for path in owned {
        let result: Result<(), String> = (|| {
            check_output(path, None)?;
            if ju::is_reparse(Path::new(directory)) {
                return Ok(());
            }
            if Path::new(path).exists() {
                fs::remove_file(path).map_err(|e| e.to_string())?;
            }
            Ok(())
        })();
        if let Err(msg) = result {
            let _ = state.emit_log(&format!("警告：临时文件清理失败：{}", msg));
        }
    }
    let result: Result<(), String> = (|| {
        check_output(directory, None)?;
        fs::remove_dir(directory).map_err(|e| e.to_string())?;
        Ok(())
    })();
    if let Err(msg) = result {
        let _ = state.emit_log(&format!("警告：临时目录未清理：{}；{}", directory, msg));
    }
}

fn run_conversion_inner(payload: &Value, cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let state = RunState { cancel, logs_callback: true };
    // Inputs
    let input_path = payload.get("inputPath").and_then(|v| v.as_str()).unwrap_or("");
    let output_dir_req = payload.get("outputDirectory").and_then(|v| v.as_str()).unwrap_or("");
    let output_types_raw = payload.get("outputTypes").and_then(|v| v.as_str()).unwrap_or("");
    let ffprobe_req = payload.get("ffprobePath").and_then(|v| v.as_str()).unwrap_or("").to_string();
    let options = parse_options(payload);
    if input_path.trim().is_empty() {
        return Err(err_typed("ARG", "请先选择一条时间线。"));
    }
    cancel.check()?;
    let mut output_types: HashSet<String> = HashSet::new();
    for item in output_types_raw.split(',') {
        let t = item.trim();
        if !t.is_empty() {
            output_types.insert(t.to_string());
        }
    }
    if output_types.is_empty() {
        output_types.insert("audio_df".into());
    }
    let mut unknown: Vec<String> = output_types
        .iter()
        .filter(|t| !matches!(t.as_str(), "audio_df" | "audio_comp" | "video_df"))
        .cloned()
        .collect();
    unknown.sort();
    if !unknown.is_empty() {
        return Err(err_typed("ARG", format!("未知输出类型：{}", unknown.join(", "))));
    }
    let draft_json = find_draft(input_path)?;
    let draft_directory = ju::parent_dir(&draft_json).unwrap_or_default();
    let draft_name = if is_draft_file_name(&draft_json) {
        ju::file_name(&draft_directory)
    } else {
        Path::new(&draft_json)
            .file_stem()
            .and_then(|s| s.to_str())
            .unwrap_or("")
            .to_string()
    };
    let isolated = isolated_root().is_some();
    let output_directory = if output_dir_req.is_empty() {
        if isolated {
            ju::path_combine(&isolated_root().unwrap(), "TimelineOutput")
        } else {
            draft_directory.clone()
        }
    } else {
        ju::full_path(output_dir_req)
    };
    check_output(&output_directory, None).map_err(|e| err_typed("INVALIDDATA", e))?;
    let batch = new_batch_id();
    let version = ju::path_combine(
        &output_directory,
        &format!("{}_{}_{}", draft_name, local_timestamp(), &batch[..8]),
    );
    let staging = ju::path_combine(&output_directory, &format!(".resolve-work-{}", batch));
    check_output(&version, None).map_err(|e| err_typed("INVALIDDATA", e))?;
    check_output(&staging, None).map_err(|e| err_typed("INVALIDDATA", e))?;
    if Path::new(&staging).exists() {
        return Err(err_typed("IO", "临时目录已存在，请重试。"));
    }
    let mut ctx = RunContext {
        staging,
        owned_files: Vec::new(),
        outputs: Vec::new(),
        draft_name,
    };
    let mut summary = json!({
        "draft": draft_json,
        "decrypted": draft_json,
        "final_xml": "", "backup_xml": "", "pure_video_xml": "", "report": "",
        "final_stats": null, "backup_stats": null, "video_stats": null
    });
    let result: Result<(), ProcessingError> = (|| {
        state.progress(5, "读取草稿...")?;
        if isolated {
            state.emit_log("隔离转换只解析明文 JSON，不加载剪映组件。")?;
        } else if is_plain_json(&draft_json) {
            state.emit_log("草稿是明文 JSON。")?;
        }
        // Plaintext path only: if not plain JSON, leave for frozen encrypted branch; native caller handles.
        if !is_plain_json(&draft_json) {
            return Err(err_typed("ENCRYPTED", "草稿已加密。"));
        }
        let mut probe = ProbeState::new(ffprobe_req.clone(), isolated, true);
        let needs_audio = output_types.contains("audio_df") || output_types.contains("audio_comp");
        let export_base = |working_json: &str, xml: &str, report: &str, include_audio: bool,
                           probe: &mut ProbeState, original: &str, published: &str,
                           ctx: &mut RunContext, state: &RunState|
         -> Result<(), ProcessingError> {
            let mut base_opts = ExportOptions {
                fps: options.fps,
                width: options.width,
                height: options.height,
                include_video_audio: include_audio && options.include_video_audio,
                include_audio_tracks: include_audio,
                include_markers: options.include_markers,
            };
            if !include_audio {
                base_opts.include_audio_tracks = false;
                base_opts.include_video_audio = false;
            }
            let (result, logs) = export_core(
                working_json, xml, report, &base_opts, probe, Some(original), Some(published), cancel,
            )?;
            for line in logs {
                state.emit_log(&line)?;
            }
            let clips = result["videoClips"].as_i64().unwrap_or(0) + result["audioClips"].as_i64().unwrap_or(0);
            state.emit_log(&format!(
                "基础 XML 已生成；片段 {}，标记 {}，警告 {}。",
                clips,
                result["markers"].as_i64().unwrap_or(0),
                result["warnings"].as_i64().unwrap_or(0)
            ))?;
            if result["warnings"].as_i64().unwrap_or(0) > 0 {
                state.emit_log(&format!(
                    "警告：存在未完整迁移的内容，详见报告：{}",
                    ju::file_name(report)
                ))?;
            }
            let _ = ctx;
            Ok(())
        };
        if needs_audio {
            state.progress(35, "生成基础 XML...")?;
            let base_xml = ctx.stage("_resolve_base.xml", false)?;
            let report = ctx.stage("_resolve.report.txt", true)?;
            let df = if output_types.contains("audio_df") {
                Some(ctx.stage("_resolve_带音频_DF最终版.xml", true)?)
            } else {
                None
            };
            let comp = if output_types.contains("audio_comp") {
                Some(ctx.stage("_resolve_带音频_偏移补偿备用.xml", true)?)
            } else {
                None
            };
            let published_report = ctx.published(&version, &report);
            summary["report"] = json!(published_report);
            let primary_xml = df.as_ref().or(comp.as_ref()).unwrap();
            let published_xml = ctx.published(&version, primary_xml);
            export_base(&draft_json, &base_xml, &report, true, &mut probe, &draft_json, &published_xml, &mut ctx, &state)?;
            if let Some(df_path) = df {
                state.progress(55, "写入达芬奇媒体路径与源时间码...")?;
                summary["final_xml"] = json!(ctx.published(&version, &df_path));
                let (stats, logs) = xml::patch(&base_xml, &df_path, true, cancel)?;
                for line in logs {
                    state.emit_log(&line)?;
                }
                summary["final_stats"] = stats;
            }
            if let Some(comp_path) = comp {
                state.progress(70, "生成偏移补偿备用 XML...")?;
                summary["backup_xml"] = json!(ctx.published(&version, &comp_path));
                let (stats, logs) = xml::patch(&base_xml, &comp_path, false, cancel)?;
                for line in logs {
                    state.emit_log(&line)?;
                }
                summary["backup_stats"] = stats;
            }
            let _ = fs::remove_file(&base_xml);
        }
        if output_types.contains("video_df") {
            state.progress(80, "生成纯视频 XML...")?;
            let base_xml = ctx.stage("_resolve_video_base.xml", false)?;
            let report = ctx.stage("_resolve_video.report.txt", true)?;
            let video = ctx.stage("_resolve_纯视频测试.xml", true)?;
            summary["pure_video_xml"] = json!(ctx.published(&version, &video));
            if !needs_audio {
                let published_report = ctx.published(&version, &report);
                summary["report"] = json!(published_report);
            }
            let published_video = ctx.published(&version, &video);
            export_base(&draft_json, &base_xml, &report, false, &mut probe, &draft_json, &published_video, &mut ctx, &state)?;
            let (stats, logs) = xml::patch(&base_xml, &video, true, cancel)?;
            for line in logs {
                state.emit_log(&line)?;
            }
            summary["video_stats"] = stats;
            let _ = fs::remove_file(&base_xml);
        }
        state.progress(90, "写出转换摘要...")?;
        let summary_path = ctx.stage("_resolve_summary.json", true)?;
        check_output(&summary_path, Some("_resolve_summary.json")).map_err(|e| err_typed("INVALIDDATA", e))?;
        let summary_payload = json!({
            "draft": summary["draft"].clone(),
            "decrypted": summary["decrypted"].clone(),
            "final_xml": summary["final_xml"].clone(),
            "backup_xml": summary["backup_xml"].clone(),
            "pure_video_xml": summary["pure_video_xml"].clone(),
            "report": summary["report"].clone(),
            "final_stats": stats_for_summary(summary.get("final_stats")),
            "backup_stats": stats_for_summary(summary.get("backup_stats")),
            "video_stats": stats_for_summary(summary.get("video_stats"))
        });
        fs::write(&summary_path, pretty_json(&summary_payload).as_bytes())
            .map_err(|e| err_typed("IO", e.to_string()))?;
        let mut sizes: Vec<(String, u64)> = Vec::new();
        for file in &ctx.outputs {
            let len = fs::metadata(file).map(|m| m.len()).map_err(|e| err_typed("IO", e.to_string()))?;
            sizes.push((file.clone(), len));
        }
        state.progress(95, "核对本次产物...")?;
        for (file, expected) in &sizes {
            check_output(file, None).map_err(|e| err_typed("INVALIDDATA", e))?;
            let actual = fs::metadata(file).map(|m| m.len()).map_err(|e| err_typed("IO", e.to_string()))?;
            if actual == 0 || actual != *expected {
                return Err(err_typed(
                    "INVALIDDATA",
                    format!("本次产物为空或已被修改：{}", ju::file_name(file)),
                ));
            }
        }
        let entries = fs::read_dir(&ctx.staging).map_err(|e| err_typed("IO", e.to_string()))?.count();
        if entries != ctx.outputs.len() {
            return Err(err_typed("IO", "临时目录包含未预期的文件，未发布。"));
        }
        cancel.check()?;
        fs::rename(&ctx.staging, &version).map_err(|e| err_typed("IO", e.to_string()))?;
        Ok(())
    })();

    match result {
        Ok(()) => {
            let summary_path = ctx.published(&version, &ctx.outputs.last().cloned().unwrap_or_default());
            // outputs last is summary because summary staged last (video outputs before summary; if budget? yes).
            let final_xml = summary["final_xml"].as_str().unwrap_or("");
            let backup_xml = summary["backup_xml"].as_str().unwrap_or("");
            let pure_video = summary["pure_video_xml"].as_str().unwrap_or("");
            let recommend = if !final_xml.is_empty() {
                final_xml.to_string()
            } else if !backup_xml.is_empty() {
                backup_xml.to_string()
            } else {
                pure_video.to_string()
            };
            let mut completion_delivered = true;
            if state.emit_log("转换完成。").is_err() {
                completion_delivered = false;
            }
            if completion_delivered && state.emit_log(&format!("推荐导入：{}", recommend)).is_err() {
                completion_delivered = false;
            }
            if completion_delivered && state.progress(100, "转换完成").is_err() {
                completion_delivered = false;
            }
            Ok(json!({
                "outputDirectory": version,
                "summaryPath": summary_path,
                "summary": summary,
                "message": format!("转换完成：{}", version),
                "completionDelivered": completion_delivered
            }))
        }
        Err(ProcessingError::Cancelled) => {
            cleanup_staging(&ctx.staging, &ctx.owned_files, &state);
            Err(ProcessingError::Cancelled)
        }
        Err(ProcessingError::Failure(msg)) => {
            cleanup_staging(&ctx.staging, &ctx.owned_files, &state);
            // Return plain message as failure to C# wrapper
            if let Some(rest) = msg.split_once('|').map(|(_, r)| r) {
                Err(ProcessingError::Failure(rest.to_string()))
            } else {
                Err(ProcessingError::Failure(msg))
            }
        }
        Err(ProcessingError::TimedOut) => {
            cleanup_staging(&ctx.staging, &ctx.owned_files, &state);
            Err(ProcessingError::TimedOut)
        }
    }
}

pub(crate) fn op_run_conversion(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    run_conversion_inner(&payload, cancel)
}
