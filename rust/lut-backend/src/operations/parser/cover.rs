use super::response::{collect_video_url_set, get_result_group_key, is_collection_indexed_group_key, is_valid_cover_url, MediaItem, COVER_SCOPE_ID, COVER_SCOPE_NON_ROOT, COVER_SCOPE_ROOT, COVER_SCOPE_ROOT_ID};
use regex::Regex;
use std::collections::{HashMap, HashSet};
use std::sync::OnceLock;

const VIDEO_FORMAT_NAMES: &[&str] = &["mp4","mov","m4v","webm","mkv","avi","flv","wmv","ts","m3u8","3gp","ogv"];
#[derive(Clone, Copy, PartialEq, Eq)]
enum IdentityKind { Unknown, RootUntagged, ExplicitId, NonRoot }
fn read_cover_identity(item: &MediaItem) -> (IdentityKind, String, bool) {
    let raw_scope = item.cover_group_scope.as_deref().unwrap_or("").trim();
    if raw_scope.is_empty() { return (IdentityKind::Unknown, String::new(), false); }
    let raw_id = item.cover_group_id.as_deref().unwrap_or("").trim();
    if raw_scope.eq_ignore_ascii_case(COVER_SCOPE_ROOT_ID) { if raw_id.is_empty() { return (IdentityKind::Unknown, String::new(), false); } return (IdentityKind::ExplicitId, raw_id.to_string(), true); }
    if raw_scope.eq_ignore_ascii_case(COVER_SCOPE_ID) { if raw_id.is_empty() { return (IdentityKind::Unknown, String::new(), false); } return (IdentityKind::ExplicitId, raw_id.to_string(), false); }
    if raw_scope.eq_ignore_ascii_case(COVER_SCOPE_ROOT) { if !raw_id.is_empty() { return (IdentityKind::Unknown, String::new(), false); } return (IdentityKind::RootUntagged, String::new(), true); }
    if raw_scope.eq_ignore_ascii_case(COVER_SCOPE_NON_ROOT) { if !raw_id.is_empty() { return (IdentityKind::Unknown, String::new(), false); } return (IdentityKind::NonRoot, String::new(), false); }
    (IdentityKind::Unknown, String::new(), false)
}
fn has_video_format(item: &MediaItem) -> bool {
    if item.format.trim().is_empty() { return false; }
    let normalized = item.format.trim().trim_start_matches('.').to_ascii_lowercase();
    VIDEO_FORMAT_NAMES.contains(&normalized.as_str()) || normalized.starts_with("video/")
}
fn quality_score(quality: &str) -> i32 {
    if quality.trim().is_empty() { return 0; }
    let text = quality.trim();
    static PAIR: OnceLock<Regex> = OnceLock::new();
    let pair = PAIR.get_or_init(|| Regex::new(r"(?i)([0-9]{2,5})\s*[xX×]\s*([0-9]{2,5})").unwrap());
    if let Some(c) = pair.captures(text) {
        if let (Ok(a), Ok(b)) = (c[1].parse::<i32>(), c[2].parse::<i32>()) { return a.max(b); }
    }
    static NUM: OnceLock<Regex> = OnceLock::new();
    let num = NUM.get_or_init(|| Regex::new(r"(?i)([0-9]+(?:\.[0-9]+)?)\s*[KkPp]?").unwrap());
    if let Some(c) = num.captures(text) {
        if let Ok(mut value) = c[1].parse::<f64>() {
            if c.get(0).map(|m| m.as_str().trim_end().to_ascii_lowercase().ends_with('k')).unwrap_or(false) { value *= 1000.0; }
            return value.round().clamp(0.0, i32::MAX as f64) as i32;
        }
    }
    let lower = text.to_ascii_lowercase();
    let has = |keys: &[&str]| keys.iter().any(|k| text.contains(k) || lower.contains(k));
    if has(&["原图","original","source"]) { return 10000; }
    if has(&["超清","uhd"]) { return 4000; }
    if has(&["高清","fhd","hd","无水印"]) { return 1080; }
    if has(&["标清","sd"]) { return 480; }
    if has(&["缩略","预览","低清","thumb","preview","small","low"]) { return -100; }
    0
}
fn bitrate_score(bitrate: &str) -> f64 {
    if bitrate.trim().is_empty() { return 0.0; }
    static RE: OnceLock<Regex> = OnceLock::new();
    let re = RE.get_or_init(|| Regex::new(r"(?i)([0-9]+(?:\.[0-9]+)?)\s*([KMG]?)").unwrap());
    let Some(c) = re.captures(bitrate) else { return 0.0; };
    let Ok(value) = c[1].parse::<f64>() else { return 0.0; };
    match c[2].to_ascii_uppercase().as_str() { "K" => value * 1_000.0, "M" => value * 1_000_000.0, "G" => value * 1_000_000_000.0, _ => value }
}
#[derive(Clone)]
struct Candidate { url: String, is_primary: bool, quality: i32, bitrate: f64, order: usize }
fn pick_best(candidates: &[Candidate]) -> Option<String> {
    candidates.iter().min_by(|a, b| b.quality.cmp(&a.quality).then(b.is_primary.cmp(&a.is_primary)).then(b.bitrate.partial_cmp(&a.bitrate).unwrap_or(std::cmp::Ordering::Equal)).then(a.order.cmp(&b.order))).map(|c| c.url.clone())
}
#[derive(Default, Clone)]
struct ImageState { has_non_root: bool, has_root_untagged: bool, has_explicit_id: bool, has_unknown: bool }
struct VideoGroup { result_key: String, group_key: String, has_root_untagged: bool, has_non_root: bool, has_unknown: bool, is_root_collection: bool, explicit_ids: Vec<String>, variants: Vec<MediaItem> }
pub fn resolve_fallback_thumbnail_map(items: &[MediaItem], allow_isolated: bool) -> Vec<(String, String)> {
    if items.is_empty() { return Vec::new(); }
    let video_urls = collect_video_url_set(items);
    let mut all_explicit_video_ids: HashSet<String> = HashSet::new();
    let mut video_groups: Vec<VideoGroup> = Vec::new();
    for item in items {
        if item.kind != "视频" { continue; }
        let result_key = get_result_group_key(item);
        let idx = match video_groups.iter().position(|g| g.result_key == result_key) {
            Some(i) => i,
            None => { video_groups.push(VideoGroup { result_key: result_key.clone(), group_key: item.group_key.trim().to_string(), has_root_untagged: false, has_non_root: false, has_unknown: false, is_root_collection: true, explicit_ids: Vec::new(), variants: Vec::new() }); video_groups.len() - 1 }
        };
        let g = &mut video_groups[idx];
        g.variants.push(item.clone());
        let (kind, id, is_root) = read_cover_identity(item);
        match kind {
            IdentityKind::Unknown => { g.has_unknown = true; g.is_root_collection = false; }
            IdentityKind::ExplicitId => { if !g.explicit_ids.iter().any(|x| x.eq_ignore_ascii_case(&id)) { g.explicit_ids.push(id.clone()); } all_explicit_video_ids.insert(id); if !is_root { g.is_root_collection = false; } }
            IdentityKind::RootUntagged => g.has_root_untagged = true,
            IdentityKind::NonRoot => { g.has_non_root = true; g.is_root_collection = false; }
        }
    }
    if video_groups.is_empty() { return Vec::new(); }
    let mut exact_group_kinds: HashMap<String, ImageState> = HashMap::new();
    let mut identities_with_any_image: HashSet<String> = HashSet::new();
    let mut has_any_explicit_image_id = false;
    let mut has_any_unknown_image = false;
    let mut by_exact_non_root: HashMap<String, Vec<Candidate>> = HashMap::new();
    let mut by_exact_root: HashMap<String, Vec<Candidate>> = HashMap::new();
    let mut by_shared_identity: HashMap<String, Vec<Candidate>> = HashMap::new();
    let mut unpaired_root_images: Vec<Candidate> = Vec::new();
    for (index, item) in items.iter().enumerate() {
        if item.kind != "图片" { continue; }
        let (image_kind, image_id, _) = read_cover_identity(item);
        if image_kind == IdentityKind::ExplicitId { has_any_explicit_image_id = true; identities_with_any_image.insert(image_id.to_ascii_lowercase()); }
        else if image_kind == IdentityKind::Unknown { has_any_unknown_image = true; }
        let group_key = item.group_key.trim().to_string();
        let can_match = !group_key.is_empty() && !is_collection_indexed_group_key(&group_key);
        if can_match {
            let state = exact_group_kinds.entry(group_key.to_ascii_lowercase()).or_default();
            match image_kind { IdentityKind::NonRoot => state.has_non_root = true, IdentityKind::RootUntagged => state.has_root_untagged = true, IdentityKind::ExplicitId => state.has_explicit_id = true, IdentityKind::Unknown => state.has_unknown = true }
        }
        let candidate = if !has_video_format(item) && is_valid_cover_url(Some(&item.url), Some(&video_urls), allow_isolated) {
            Some(Candidate { url: item.url.trim().to_string(), is_primary: true, quality: quality_score(&item.quality), bitrate: bitrate_score(&item.bitrate), order: index })
        } else if is_valid_cover_url(Some(&item.thumbnail_url), Some(&video_urls), allow_isolated) {
            Some(Candidate { url: item.thumbnail_url.trim().to_string(), is_primary: false, quality: quality_score(&item.quality), bitrate: bitrate_score(&item.bitrate), order: index })
        } else { None };
        let Some(candidate) = candidate else { continue; };
        if can_match {
            if image_kind == IdentityKind::NonRoot { by_exact_non_root.entry(group_key.to_ascii_lowercase()).or_default().push(candidate.clone()); }
            else if image_kind == IdentityKind::RootUntagged { by_exact_root.entry(group_key.to_ascii_lowercase()).or_default().push(candidate.clone()); }
        }
        if image_kind == IdentityKind::ExplicitId { by_shared_identity.entry(image_id.to_ascii_lowercase()).or_default().push(candidate.clone()); }
        if image_kind == IdentityKind::RootUntagged { unpaired_root_images.push(candidate); }
    }
    let mut map: Vec<(String, String)> = Vec::new();
    let put = |map: &mut Vec<(String, String)>, key: &str, val: Option<String>| {
        if let Some(v) = val { if !v.is_empty() && !map.iter().any(|(k, _)| k == key) { map.push((key.to_string(), v)); } }
    };
    for group in &video_groups {
        if group.variants.iter().any(|i| is_valid_cover_url(Some(&i.thumbnail_url), Some(&video_urls), allow_isolated)) { continue; }
        if group.has_unknown || group.explicit_ids.len() > 1 || (group.explicit_ids.len() == 1 && (group.has_root_untagged || group.has_non_root)) || (group.has_root_untagged && group.has_non_root) { continue; }
        let explicit_video_id = if group.explicit_ids.len() == 1 { Some(group.explicit_ids[0].to_ascii_lowercase()) } else { None };
        if let Some(ref id) = explicit_video_id {
            if identities_with_any_image.contains(id) {
                let best = by_shared_identity.get(id).and_then(|v| pick_best(v));
                put(&mut map, &group.result_key, best);
                continue;
            }
            if group.is_root_collection && !has_any_explicit_image_id && !has_any_unknown_image && all_explicit_video_ids.len() == 1 && video_groups.len() == 1 {
                put(&mut map, &group.result_key, pick_best(&unpaired_root_images));
            }
            continue;
        }
        let gk = group.group_key.to_ascii_lowercase();
        if !group.group_key.is_empty() && !is_collection_indexed_group_key(&group.group_key) {
            if let Some(state) = exact_group_kinds.get(&gk) {
                if group.has_non_root {
                    if !state.has_unknown && !state.has_root_untagged && !state.has_explicit_id && state.has_non_root { put(&mut map, &group.result_key, by_exact_non_root.get(&gk).and_then(|v| pick_best(v))); }
                    continue;
                }
                if group.has_root_untagged {
                    if !state.has_unknown && !state.has_non_root && !state.has_explicit_id && state.has_root_untagged { put(&mut map, &group.result_key, by_exact_root.get(&gk).and_then(|v| pick_best(v))); }
                    continue;
                }
                continue;
            }
        }
        let can_root = group.is_root_collection && group.has_root_untagged && !group.has_non_root && !group.has_unknown && !has_any_explicit_image_id && !has_any_unknown_image;
        if can_root { put(&mut map, &group.result_key, pick_best(&unpaired_root_images)); }
    }
    map
}
pub fn apply_image_cover_fallbacks(items: &mut [MediaItem], allow_isolated: bool) {
    if items.is_empty() { return; }
    let map = resolve_fallback_thumbnail_map(items, allow_isolated);
    if map.is_empty() { return; }
    let video_urls = collect_video_url_set(items);
    let keys: Vec<String> = items.iter().filter(|i| i.kind == "视频" && !is_valid_cover_url(Some(&i.thumbnail_url), Some(&video_urls), allow_isolated)).map(get_result_group_key).collect();
    for key in keys {
        if let Some(item) = items.iter_mut().find(|i| i.kind == "视频" && !is_valid_cover_url(Some(&i.thumbnail_url), Some(&video_urls), allow_isolated) && get_result_group_key(i) == key) {
            if let Some((_, v)) = map.iter().find(|(k, _)| *k == key) { if !v.trim().is_empty() { item.thumbnail_url = v.clone(); } }
        }
    }
}
