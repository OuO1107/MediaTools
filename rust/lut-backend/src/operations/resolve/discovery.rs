use super::jsonutil as ju;
use crate::ProcessingError;
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::collections::HashMap;
use std::fs;
use std::path::Path;
use std::sync::{Mutex, OnceLock};
use std::time::{Duration, Instant};

#[derive(Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct DraftDto {
    pub title: String,
    pub json_path: String,
    pub project_path: String,
    pub parent_timeline_path: String,
    pub output_directory: String,
    pub subtitle: String,
    pub is_sub_timeline: bool,
    pub modified_ticks: i64,
}

#[derive(Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct ProjectDto {
    pub name: String,
    pub path: String,
    pub drafts: Vec<DraftDto>,
    pub modified_ticks: i64,
}

struct ScanCache {
    scanned_at: Instant,
    root_stamp: u64,
    projects: Vec<ProjectDto>,
}

static SCAN_CACHE: OnceLock<Mutex<HashMap<String, ScanCache>>> = OnceLock::new();
static SCAN_GATE: OnceLock<Mutex<()>> = OnceLock::new();

fn scan_cache() -> &'static Mutex<HashMap<String, ScanCache>> {
    SCAN_CACHE.get_or_init(|| Mutex::new(HashMap::new()))
}
fn scan_gate() -> &'static Mutex<()> {
    SCAN_GATE.get_or_init(|| Mutex::new(()))
}

pub(crate) fn timeline_markers(path: &str) -> (usize, usize) {
    let normalized = path.replace('\\', "/");
    let mut root: Option<usize> = None;
    let mut parent: usize = 0;
    for candidate in ["/timelines/", "/subdraft/"] {
        if let Some(first) = find_ascii_ci(&normalized, candidate, 0) {
            root = Some(match root {
                Some(r) => r.min(first),
                None => first,
            });
            if let Some(last) = rfind_ascii_ci(&normalized, candidate) {
                parent = parent.max(last);
            }
        }
    }
    match root {
        Some(r) => (r, parent),
        None => (usize::MAX, usize::MAX),
    }
}

fn find_ascii_ci(hay: &str, needle: &str, from: usize) -> Option<usize> {
    let h = hay.as_bytes();
    let n = needle.as_bytes();
    if n.is_empty() || h.len() < n.len() {
        return None;
    }
    let mut i = from;
    while i + n.len() <= h.len() {
        if h[i..i + n.len()].iter().zip(n).all(|(a, b)| a.eq_ignore_ascii_case(b)) {
            return Some(i);
        }
        i += 1;
    }
    None
}

fn rfind_ascii_ci(hay: &str, needle: &str) -> Option<usize> {
    let h = hay.as_bytes();
    let n = needle.as_bytes();
    if n.is_empty() || h.len() < n.len() {
        return None;
    }
    let mut i = h.len() - n.len();
    loop {
        if h[i..i + n.len()].iter().zip(n).all(|(a, b)| a.eq_ignore_ascii_case(b)) {
            return Some(i);
        }
        if i == 0 {
            return None;
        }
        i -= 1;
    }
}

fn last_write_ticks(path: &Path) -> i64 {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        fs::metadata(path)
            .ok()
            .map(|m| m.last_write_time() as i64)
            .unwrap_or(0)
    }
    #[cfg(not(windows))]
    {
        let _ = path;
        0
    }
}

fn is_reparse(path: &Path) -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        fs::metadata(path)
            .map(|m| (m.file_attributes() & 0x400) != 0)
            .unwrap_or(false)
    }
    #[cfg(not(windows))]
    {
        let _ = path;
        false
    }
}

fn is_draft_name(path: &str) -> bool {
    let name = ju::file_name(path);
    name.eq_ignore_ascii_case("draft_content.json") || name.eq_ignore_ascii_case("draft_info.json")
}

fn collect(dir: &str, depth: i32, found: &mut Vec<String>) {
    if depth > 5 {
        return;
    }
    for candidate in ["draft_content.json", "draft_info.json"] {
        let mut added = false;
        if let Ok(entries) = fs::read_dir(dir) {
            let mut files: Vec<_> = entries.flatten().collect();
            files.sort_by_key(|e| e.file_name());
            for entry in files {
                let name = entry.file_name();
                let name = name.to_string_lossy();
                if !name.eq_ignore_ascii_case(candidate) {
                    continue;
                }
                let path = entry.path();
                if path.is_file() && !is_reparse(&path) {
                    found.push(path.to_string_lossy().to_string());
                    added = true;
                }
            }
        }
        if added {
            break;
        }
    }
    let mut children: Vec<String> = Vec::new();
    if let Ok(entries) = fs::read_dir(dir) {
        for entry in entries.flatten() {
            let path = entry.path();
            if !path.is_dir() || is_reparse(&path) {
                continue;
            }
            let name = entry.file_name().to_string_lossy().to_string();
            if is_skipped(&name) {
                continue;
            }
            children.push(path.to_string_lossy().to_string());
        }
    }
    children.sort();
    for child in children {
        collect(&child, depth + 1, found);
    }
}

fn is_skipped(name: &str) -> bool {
    name.eq_ignore_ascii_case("Resources")
        || name.eq_ignore_ascii_case("video")
        || name.eq_ignore_ascii_case("common_attachment")
}

fn read_sub_draft_config_name(config_path: &str) -> String {
    let p = Path::new(config_path);
    let Ok(meta) = fs::metadata(p) else { return String::new() };
    if meta.len() > 256 * 1024 {
        return String::new();
    }
    let Ok(text) = fs::read_to_string(p) else { return String::new() };
    let Ok(root) = serde_json::from_str::<Value>(&text) else { return String::new() };
    if let Some(Value::String(name)) = ju::get(&root, "name") {
        name.trim().to_string()
    } else {
        String::new()
    }
}

fn collect_timeline_names(element: &Value, names: &mut HashMap<String, String>) {
    match element {
        Value::Array(arr) => {
            for item in arr {
                collect_timeline_names(item, names);
            }
        }
        Value::Object(obj) => {
            if let (Some(Value::String(id)), Some(Value::String(name))) =
                (obj.get("id"), obj.get("name"))
            {
                names.entry(id.to_ascii_lowercase()).or_insert_with(|| name.clone());
            }
            for (_, value) in obj {
                collect_timeline_names(value, names);
            }
        }
        _ => {}
    }
}

fn read_sub_timeline_name(
    project_root: &str,
    directory: &str,
    folder_name: &str,
    timeline_names: &mut HashMap<String, HashMap<String, String>>,
    names_loaded: &mut HashMap<String, bool>,
) -> String {
    let key = project_root.to_ascii_lowercase();
    let names = timeline_names.entry(key.clone()).or_default();
    if !names_loaded.contains_key(&key) {
        names_loaded.insert(key, true);
        let project_json = ju::path_combine(&ju::path_combine(project_root, "Timelines"), "project.json");
        if let Ok(text) = fs::read_to_string(&project_json) {
            if let Ok(root) = serde_json::from_str::<Value>(&text) {
                collect_timeline_names(&root, names);
            }
        }
    }
    let lookup = folder_name.to_ascii_lowercase();
    if let Some(title) = names.get(&lookup) {
        return title.clone();
    }
    if !directory.is_empty() {
        let config = ju::path_combine(directory, "sub_draft_config.json");
        let sub_name = read_sub_draft_config_name(&config);
        if !sub_name.is_empty() {
            names.insert(lookup, sub_name.clone());
            return sub_name;
        }
    }
    folder_name.to_string()
}

fn build_draft(
    json_path: &str,
    timeline_names: &mut HashMap<String, HashMap<String, String>>,
    names_loaded: &mut HashMap<String, bool>,
) -> DraftDto {
    let modified_ticks = last_write_ticks(Path::new(json_path));
    let (marker, parent) = timeline_markers(json_path);
    let dir = ju::parent_dir(json_path).unwrap_or_default();
    let (title, project_path, parent_timeline_path, subtitle, is_sub) = if marker != usize::MAX {
        let project_root = json_path[..marker].to_string();
        let parent_timeline = json_path[..parent].to_string();
        let folder_name = ju::file_name(&dir);
        let title = read_sub_timeline_name(
            &project_root, &dir, &folder_name, timeline_names, names_loaded,
        );
        (title, project_root, parent_timeline, "子时间线".to_string(), true)
    } else {
        let project_path = dir.clone();
        let title = {
            let n = ju::file_name(&dir);
            if n.is_empty() { json_path.to_string() } else { n }
        };
        (title, project_path, String::new(), "主草稿".to_string(), false)
    };
    let output_directory = ju::path_combine(&project_path, "resolve_output");
    DraftDto {
        title,
        json_path: json_path.to_string(),
        project_path,
        parent_timeline_path,
        output_directory,
        subtitle,
        is_sub_timeline: is_sub,
        modified_ticks,
    }
}

fn scan_core(root: &str) -> Vec<ProjectDto> {
    let mut draft_files: Vec<String> = Vec::new();
    if Path::new(root).is_file() && is_draft_name(root) {
        draft_files.push(root.to_string());
    } else if Path::new(root).is_dir() {
        collect(root, 0, &mut draft_files);
    } else {
        return Vec::new();
    }
    let mut map: HashMap<String, ProjectDto> = HashMap::new();
    let mut order: Vec<String> = Vec::new();
    let mut timeline_names: HashMap<String, HashMap<String, String>> = HashMap::new();
    let mut names_loaded: HashMap<String, bool> = HashMap::new();
    for file in &draft_files {
        let entry = build_draft(file, &mut timeline_names, &mut names_loaded);
        let key = entry.project_path.to_ascii_lowercase();
        if !map.contains_key(&key) {
            let name = {
                let n = ju::file_name(&entry.project_path);
                if n.is_empty() { entry.project_path.clone() } else { n }
            };
            let project = ProjectDto {
                name,
                path: entry.project_path.clone(),
                drafts: Vec::new(),
                modified_ticks: 0,
            };
            map.insert(key.clone(), project);
            order.push(key.clone());
        }
        let project = map.get_mut(&key).unwrap();
        if entry.modified_ticks > project.modified_ticks {
            project.modified_ticks = entry.modified_ticks;
        }
        project.drafts.push(entry);
    }
    let mut projects: Vec<ProjectDto> = order
        .into_iter()
        .filter_map(|k| map.remove(&k))
        .collect();
    projects.sort_by(|a, b| b.modified_ticks.cmp(&a.modified_ticks));
    projects
}

pub(crate) fn scan(root: &str, refresh: bool) -> Result<Value, ProcessingError> {
    let key = ju::full_path(root);
    let _gate = scan_gate().lock().unwrap_or_else(|e| e.into_inner());
    let stamp = last_write_ticks(Path::new(&key)) as u64;
    if !refresh {
        let cache = scan_cache().lock().unwrap_or_else(|e| e.into_inner());
        if let Some(cached) = cache.get(&key.to_ascii_lowercase()) {
            if cached.root_stamp == stamp && cached.scanned_at.elapsed() < Duration::from_secs(8) {
                return Ok(json!({
                    "reused": true,
                    "projects": cached.projects,
                    "log": format!("复用草稿扫描结果（{} 个工程），跳过重复全盘扫描。", cached.projects.len())
                }));
            }
        }
    }
    let projects = scan_core(&key);
    let log = format!("扫描到 {} 个工程，{} 条时间线。", projects.len(), projects.iter().map(|p| p.drafts.len()).sum::<usize>());
    {
        let mut cache = scan_cache().lock().unwrap_or_else(|e| e.into_inner());
        cache.insert(
            key.to_ascii_lowercase(),
            ScanCache {
                scanned_at: Instant::now(),
                root_stamp: stamp,
                projects: projects.clone(),
            },
        );
    }
    Ok(json!({ "reused": false, "projects": projects, "log": log }))
}
