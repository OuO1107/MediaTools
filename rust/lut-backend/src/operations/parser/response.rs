use super::ordered_json::Val;
use super::url::{self, extension_of_path, is_web_url, normalize_url_key, parse_web_url, unescape_segment};
use serde::{Deserialize, Serialize};
use std::collections::{HashMap, HashSet};

pub const COVER_SCOPE_ROOT: &str = "root";
pub const COVER_SCOPE_ROOT_ID: &str = "root-id";
pub const COVER_SCOPE_ID: &str = "id";
pub const COVER_SCOPE_NON_ROOT: &str = "nonroot";
const URL_NAMES: &[&str] = &["download_url","downloadUrl","file_url","fileUrl","video_url","videoUrl","play_url","playUrl","original_url","originalUrl","url","src","source","link","image_url","imageUrl","image"];
const THUMB_NAMES: &[&str] = &["thumbnail_url","thumbnail","thumb_url","thumb","cover_url","cover","poster","preview","image_url","image"];
const NAME_NAMES: &[&str] = &["name","filename","file_name","title","description","desc","label"];
const QUALITY_NAMES: &[&str] = &["quality","resolution","definition","clarity","height"];
const BITRATE_NAMES: &[&str] = &["bitrate","bit_rate","bitRate","bandwidth","avg_bitrate","avgBitrate"];
const FORMAT_NAMES: &[&str] = &["format","extension","ext","mime_type","mimeType"];
const SIZE_NAMES: &[&str] = &["size","file_size","fileSize","filesize","content_length","contentLength"];
const VIDEO_EXTENSIONS: &[&str] = &[".mp4",".mov",".m4v",".webm",".mkv",".avi",".flv",".wmv",".ts",".m3u8",".3gp",".ogv"];

#[derive(Clone, Debug, Serialize, Deserialize, Default)]
#[serde(rename_all = "camelCase")]
pub struct MediaItem {
    #[serde(default)] pub group_key: String,
    #[serde(default)] pub cover_group_id: Option<String>,
    #[serde(default)] pub cover_group_scope: Option<String>,
    #[serde(default)] pub name: String,
    #[serde(default)] pub url: String,
    #[serde(default)] pub thumbnail_url: String,
    #[serde(rename = "type", default)] pub kind: String,
    #[serde(default)] pub quality: String,
    #[serde(default)] pub bitrate: String,
    #[serde(default)] pub format: String,
    #[serde(default)] pub size: String,
    #[serde(default)] pub id: Option<String>,
}

#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ParseResponse {
    pub title: String,
    pub text: String,
    pub additional_info: String,
    pub media_items: Vec<MediaItem>,
    pub summary: String,
    pub used_image_fallback: bool,
    pub fallback_reason: String,
}

fn first_string(node: &Val, names: &[&str]) -> Option<String> {
    for name in names {
        if let Some(v) = node.get(name) {
            match v { Val::Str(s) => return Some(s.clone()), Val::Num(n) => return Some(n.clone()), _ => {} }
        }
    }
    None
}
fn normalize_name(value: &str) -> String { value.replace(['_', '-'], "").to_ascii_lowercase() }
fn looks_like_url_field(name: &str) -> bool {
    let n = normalize_name(name);
    ["url","src","link","download","play","file","video","image","original"].iter().any(|k| n.contains(k))
}
fn is_thumbnail_field(name: &str) -> bool { ["thumb","cover","poster","preview","thumbnail"].iter().any(|k| name.contains(k)) }
fn is_metadata_field(name: &str) -> bool {
    matches!(name, "name"|"filename"|"title"|"description"|"desc"|"label"|"quality"|"resolution"|"definition"|"clarity"|"height"|"format"|"extension"|"ext"|"size"|"filesize"|"mime"|"mimetype"|"type"|"id"|"duration"|"width"|"bitrate"|"bandwidth"|"avgbitrate")
}
fn is_known_top_level(name: &str) -> bool {
    matches!(name.to_ascii_lowercase().as_str(), "videos"|"video"|"images"|"audios"|"audio"|"title"|"text")
}
pub fn is_collection_indexed_group_key(group_key: &str) -> bool {
    let t = group_key.trim();
    if !t.is_empty() && t.chars().all(|c| c.is_ascii_digit()) { return true; }
    let l = t.to_ascii_lowercase();
    l.starts_with("videos:") || l.starts_with("video:") || l.starts_with("images:") || l.starts_with("image:")
}
pub fn get_result_group_key(item: &MediaItem) -> String {
    let key = if item.group_key.trim().is_empty() { item.id.clone().unwrap_or_default() } else { item.group_key.clone() };
    format!("{}:{}", item.kind, key)
}
fn get_url_extension(uri: &str) -> String {
    let path = url::url_path(uri);
    let ext = extension_of_path(&path).trim_start_matches('.').to_ascii_lowercase();
    if ext.is_empty() || ext.len() > 8 { String::new() } else { ext }
}
fn infer_kind(hint: &str, uri: Option<&str>) -> String {
    let n = normalize_name(hint);
    if ["image","photo","picture","图片"].iter().any(|k| n.contains(k)) { return "图片".into(); }
    if ["video","影片","视频"].iter().any(|k| n.contains(k)) { return "视频".into(); }
    let ext = uri.map(get_url_extension).unwrap_or_default();
    if matches!(ext.as_str(), "jpg"|"jpeg"|"png"|"gif"|"webp"|"bmp"|"avif") { return "图片".into(); }
    if matches!(ext.as_str(), "mp4"|"mov"|"m4v"|"webm"|"mkv"|"avi") { return "视频".into(); }
    if ["audio","音频"].iter().any(|k| n.contains(k)) { return "音频".into(); }
    if matches!(ext.as_str(), "mp3"|"m4a"|"aac"|"wav"|"flac"|"ogg"|"opus") { return "音频".into(); }
    "其他".into()
}
fn normalize_size(value: Option<&str>) -> String {
    let Some(raw) = value else { return String::new(); };
    let trimmed = raw.trim();
    if trimmed.is_empty() { return String::new(); }
    let Ok(bytes) = trimmed.parse::<i64>() else { return trimmed.to_string(); };
    if bytes < 0 { return trimmed.to_string(); }
    let units = ["B","KB","MB","GB","TB"];
    let mut amount = bytes as f64;
    let mut unit = 0usize;
    while amount >= 1024.0 && unit < 4 { amount /= 1024.0; unit += 1; }
    let formatted = if unit == 0 { format!("{:.0}", amount) } else { format_round2(amount) };
    format!("{formatted} {}", units[unit])
}
pub fn format_round2(value: f64) -> String {
    let rounded = (value * 100.0).round() / 100.0;
    let mut s = format!("{:.2}", rounded);
    while s.ends_with('0') { s.pop(); }
    if s.ends_with('.') { s.pop(); }
    s
}
pub fn is_valid_cover_url(candidate: Option<&str>, excluded: Option<&HashSet<String>>, allow_isolated: bool) -> bool {
    let Some(c) = candidate else { return false; };
    let trimmed = c.trim();
    if trimmed.is_empty() { return false; }
    let mut is_remote = false;
    let mut uri_for_ext = trimmed.to_string();
    if let Some(web) = parse_web_url(trimmed) { is_remote = true; uri_for_ext = web; }
    else if !allow_isolated { return false; }
    if !is_remote {
        let lower = trimmed.to_ascii_lowercase();
        if !lower.starts_with("file://") { return false; }
        let local = trimmed[7..].replace("%20", " ").replace('/', "\\");
        let local_trim = local.trim_start_matches('\\');
        let path = if local_trim.len() >= 2 && local_trim.as_bytes().get(1) == Some(&b':') { local_trim.to_string() } else { local };
        if !std::path::Path::new(&path).exists() { return false; }
        uri_for_ext = path.replace('\\', "/");
    }
    if let Some(ex) = excluded {
        let key = normalize_url_key(trimmed).to_ascii_lowercase();
        if ex.iter().any(|v| v.to_ascii_lowercase() == key) { return false; }
    }
    let path = url::url_path(&uri_for_ext);
    let ext = extension_of_path(&path);
    if !ext.is_empty() && VIDEO_EXTENSIONS.iter().any(|e| e.eq_ignore_ascii_case(&format!(".{ext}"))) { return false; }
    true
}
pub fn collect_video_url_set(items: &[MediaItem]) -> HashSet<String> {
    let mut set = HashSet::new();
    for item in items {
        if item.kind == "视频" && !item.url.trim().is_empty() { set.insert(normalize_url_key(&item.url).to_ascii_lowercase()); }
    }
    set
}
fn find_media_uri(value: &Val) -> Option<String> {
    let props = value.obj()?;
    for name in URL_NAMES {
        if let Some(v) = value.get(name) { if let Some(s) = v.as_str() { if let Some(u) = parse_web_url(s) { return Some(u); } } }
    }
    for (name, v) in props {
        if looks_like_url_field(name) && !is_thumbnail_field(&normalize_name(name)) {
            if let Some(s) = v.as_str() { if let Some(u) = parse_web_url(s) { return Some(u); } }
        }
    }
    None
}
struct Builder { items: Vec<MediaItem>, seen: HashSet<String> }
impl Builder {
    fn add_item(&mut self, uri: String, hint: &str, group: &str, name_fallback: &str, source: Option<&Val>, forced_kind: Option<&str>, raw_identity: Option<&str>, is_root_collection: bool) {
        if !self.seen.insert(uri.clone()) { return; }
        let name = source.and_then(|n| first_string(n, NAME_NAMES));
        let quality = source.and_then(|n| first_string(n, QUALITY_NAMES));
        let bitrate = source.and_then(|n| first_string(n, BITRATE_NAMES));
        let mut format = source.and_then(|n| first_string(n, FORMAT_NAMES));
        let size = source.and_then(|n| first_string(n, SIZE_NAMES));
        let thumb = source.and_then(|n| first_string(n, THUMB_NAMES));
        let name = if name.as_deref().map(|s| s.trim().is_empty()).unwrap_or(true) { name_fallback.to_string() } else { name.unwrap() };
        if format.as_deref().map(|s| s.trim().is_empty()).unwrap_or(true) { format = Some(get_url_extension(&uri)); }
        let kind = forced_kind.map(|s| s.to_string()).unwrap_or_else(|| infer_kind(hint, Some(&uri)));
        let display_name = if name.trim().is_empty() {
            let path = url::url_path(&uri);
            let segments: Vec<&str> = path.split('/').filter(|s| !s.is_empty()).collect();
            if let Some(last) = segments.last() { unescape_segment(last) } else { kind.clone() }
        } else { name.trim().to_string() };
        let mut normalized_thumb: Option<String> = None;
        if kind == "视频" {
            let mut self_urls = HashSet::new(); self_urls.insert(normalize_url_key(&uri).to_ascii_lowercase());
            if let Some(t) = thumb.as_deref() { if is_valid_cover_url(Some(t), Some(&self_urls), false) { normalized_thumb = Some(t.trim().to_string()); } }
        } else if let Some(t) = thumb.as_deref() { if is_web_url(t) { normalized_thumb = Some(t.trim().to_string()); } }
        let trimmed_identity = raw_identity.map(|s| s.trim()).filter(|s| !s.is_empty()).map(|s| s.to_string());
        let cover_scope = if is_root_collection { if trimmed_identity.is_none() { COVER_SCOPE_ROOT } else { COVER_SCOPE_ROOT_ID } } else if trimmed_identity.is_none() { COVER_SCOPE_NON_ROOT } else { COVER_SCOPE_ID };
        let thumb_url = normalized_thumb.unwrap_or_else(|| if kind == "图片" { uri.clone() } else { String::new() });
        self.items.push(MediaItem { group_key: group.to_string(), cover_group_id: trimmed_identity, cover_group_scope: Some(cover_scope.to_string()), url: uri, name: display_name, thumbnail_url: thumb_url, kind,
            quality: quality.map(|s| s.trim().to_string()).unwrap_or_default(), bitrate: bitrate.map(|s| s.trim().to_string()).unwrap_or_default(), format: format.map(|s| s.trim().to_string()).unwrap_or_default(), size: normalize_size(size.as_deref()), id: None });
    }
    fn collect(&mut self, value: &Val, hint: &str, group: &str, name_fallback: &str, forced_kind: Option<&str>, depth: usize, raw_identity: Option<&str>, is_root: bool) {
        if depth > 32 { return; }
        match value {
            Val::Str(s) => { if forced_kind.is_some() || looks_like_url_field(hint) { if let Some(uri) = parse_web_url(s) { self.add_item(uri, hint, group, name_fallback, None, forced_kind, raw_identity, is_root); } } }
            Val::Arr(v) => for child in v { self.collect(child, hint, group, name_fallback, forced_kind, depth + 1, raw_identity, is_root); },
            Val::Obj(props) => {
                if let Some(uri) = find_media_uri(value) { self.add_item(uri, hint, group, name_fallback, Some(value), forced_kind, raw_identity, is_root); }
                for (name, child) in props {
                    let normalized = normalize_name(name);
                    if is_thumbnail_field(&normalized) || is_metadata_field(&normalized) { continue; }
                    match child {
                        Val::Obj(_) | Val::Arr(_) => { let kind = forced_kind.map(|s| s.to_string()).unwrap_or_else(|| infer_kind(name, None)); self.collect(child, name, group, name_fallback, Some(&kind), depth + 1, raw_identity, is_root); }
                        Val::Str(s) => { if is_web_url(s) && (forced_kind.is_some() || looks_like_url_field(name)) { let kind = forced_kind.map(|s| s.to_string()).unwrap_or_else(|| infer_kind(name, None)); self.collect(child, name, group, name_fallback, Some(&kind), depth + 1, raw_identity, is_root); } }
                        _ => {}
                    }
                }
            }
            _ => {}
        }
    }
}
fn get_identity(item: &Val) -> Option<String> { first_string(item, &["video_id","videoId","media_id","mediaId","item_id","itemId","id"]).map(|s| s.trim().to_string()).filter(|s| !s.is_empty()) }
fn add_root_collection(builder: &mut Builder, value: &Val, kind: &str, prefix: &str) {
    let is_root = kind == "视频" || kind == "图片";
    match value {
        Val::Arr(elements) => {
            let identities: Vec<Option<String>> = elements.iter().map(get_identity).collect();
            let mut counts: HashMap<String, usize> = HashMap::new();
            for id in identities.iter().flatten() { *counts.entry(id.to_ascii_lowercase()).or_insert(0) += 1; }
            for (index, element) in elements.iter().enumerate() {
                let identity = identities[index].as_deref();
                let group = match identity { Some(id) if counts.get(&id.to_ascii_lowercase()).copied().unwrap_or(0) > 1 => format!("{prefix}:{id}"), _ => format!("{prefix}:{index}") };
                builder.collect(element, prefix, &group, "", Some(kind), 0, identity, is_root);
            }
        }
        Val::Obj(_) | Val::Str(_) => { let identity = if matches!(value, Val::Obj(_)) { get_identity(value) } else { None }; builder.collect(value, prefix, &format!("{prefix}:single"), "", Some(kind), 0, identity.as_deref(), is_root); }
        _ => {}
    }
}
pub fn parse_data(data: &Val) -> ParseResponse {
    let raw_title = first_string(data, &["title"]).unwrap_or_default();
    let title = raw_title.split("|||").next().unwrap_or("").trim().to_string();
    let text = first_string(data, &["text"]).unwrap_or_default();
    let mut builder = Builder { items: Vec::new(), seen: HashSet::new() };
    for (name, kind, prefix) in [("videos","视频","videos"),("video","视频","video"),("images","图片","images"),("audios","音频","audios"),("audio","音频","audio")] {
        if let Some(v) = data.get(name) { add_root_collection(&mut builder, v, kind, prefix); }
    }
    let mut details = Vec::new();
    if let Some(props) = data.obj() {
        for (name, value) in props {
            if is_known_top_level(name) { continue; }
            let group = format!("extra:{name}");
            match value {
                Val::Obj(_) | Val::Arr(_) => builder.collect(value, name, &group, "", None, 0, None, false),
                Val::Str(s) if is_web_url(s) => builder.collect(value, name, &group, "", None, 0, None, false),
                _ => {}
            }
            details.push(format!("{name}: {}", value.to_text()));
        }
    }
    let mut items = builder.items;
    super::cover::apply_image_cover_fallbacks(&mut items, false);
    let count_type = |t: &str| items.iter().filter(|i| i.kind == t).count();
    let summary = format!("{} 项素材 · 视频 {} · 图片 {} · 音频 {}", items.len(), count_type("视频"), count_type("图片"), count_type("音频"));
    ParseResponse { title, text, additional_info: details.join("\r\n"), media_items: items, summary, used_image_fallback: false, fallback_reason: String::new() }
}
pub fn parse_text(json: &str) -> Result<ParseResponse, String> { Ok(parse_data(&super::ordered_json::parse(json)?)) }
