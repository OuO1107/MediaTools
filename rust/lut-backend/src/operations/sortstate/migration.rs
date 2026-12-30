use super::paths::{self, Context, LEGACY_BATCHES, LEGACY_LOCATIONS, LEGACY_REPORTS};
use super::win;
use std::fs;
use std::path::Path;

fn exists_any(path: &str) -> bool { win::attrs_raw(path).is_some() }
fn is_dir(path: &str) -> bool { win::attrs_raw(path).map(|a| (a & win::FILE_ATTRIBUTE_DIRECTORY) != 0).unwrap_or(false) }

fn move_file(source: &str, destination: &str) -> Result<(), String> {
    if Path::new(destination).is_file() { return Err(format!("目标已存在：{destination}")); }
    match fs::rename(source, destination) {
        Ok(()) => Ok(()),
        Err(rename_error) => {
            if Path::new(destination).is_file() { return Err(rename_error.to_string()); }
            fs::copy(source, destination).map_err(|e| e.to_string())?;
            win::clear_readonly(source)?;
            fs::remove_file(source).map_err(|e| e.to_string())?;
            Ok(())
        }
    }
}

fn move_directory(source: &str, destination: &str) -> Result<(), String> {
    match fs::rename(source, destination) {
        Ok(()) => Ok(()),
        Err(rename_error) => {
            if Path::new(destination).is_dir() { return Err(rename_error.to_string()); }
            fs::create_dir_all(destination).map_err(|e| e.to_string())?;
            let entries = fs::read_dir(source).map_err(|e| e.to_string())?;
            for entry in entries {
                let entry = entry.map_err(|e| e.to_string())?;
                let entry_path = entry.path().to_string_lossy().into_owned();
                let name = entry.file_name().to_string_lossy().into_owned();
                let target = win::combine(destination, &name);
                if exists_any(&target) { return Err(format!("目标已存在：{target}")); }
                if is_dir(&entry_path) { move_directory(&entry_path, &target)?; }
                else { move_file(&entry_path, &target)?; }
            }
            fs::remove_dir(source).map_err(|e| e.to_string())?;
            Ok(())
        }
    }
}

pub(crate) fn try_migrate(ctx: &Context, root: &str) -> (String, Vec<String>) {
    if root.chars().all(char::is_whitespace) || !Path::new(root).is_dir() {
        return (String::new(), Vec::new());
    }
    let mappings = [
        (LEGACY_BATCHES, "batches"),
        (LEGACY_REPORTS, "reports"),
        (LEGACY_LOCATIONS, "locations"),
    ];
    let mut notes: Vec<String> = Vec::new();
    let mut logs: Vec<String> = Vec::new();
    for (legacy, state_name) in mappings {
        let source = win::combine(root, legacy);
        if !Path::new(&source).is_dir() { continue; }
        let mut attempt = || -> Result<(), String> {
            let target = paths::state_directory(ctx, root, state_name).map_err(|e| e.message().to_owned())?;
            fs::create_dir_all(&target).map_err(|e| e.to_string())?;
            let mut entries: Vec<(String, String)> = Vec::new();
            for entry in fs::read_dir(&source).map_err(|e| e.to_string())? {
                let entry = entry.map_err(|e| e.to_string())?;
                let path = entry.path().to_string_lossy().into_owned();
                let name = entry.file_name().to_string_lossy().into_owned();
                entries.push((name, path));
            }
            let mut moved = 0usize;
            let mut skipped = 0usize;
            for (name, entry_path) in &entries {
                let destination = win::combine(&target, name);
                if exists_any(&destination) { skipped += 1; continue; }
                let result = if is_dir(entry_path) { move_directory(entry_path, &destination) } else { move_file(entry_path, &destination) };
                match result {
                    Ok(()) => moved += 1,
                    Err(message) => {
                        skipped += 1;
                        notes.push(format!("旧目录 {legacy} 中的 {name} 未能迁移：{message}"));
                    }
                }
            }
            let remaining = fs::read_dir(&source).map(|mut d| d.next().is_some()).unwrap_or(true);
            if !remaining {
                if let Err(error) = fs::remove_dir(&source) {
                    notes.push(format!("空目录 {legacy} 未能移除：{error}"));
                }
            }
            let summary = format!("旧整理目录 {legacy} 已迁出素材盘：移动 {moved} 项{}。",
                if skipped > 0 { format!("，{skipped} 项因同名或失败原地保留") } else { String::new() });
            notes.push(summary.clone());
            logs.push(summary);
            Ok(())
        };
        if let Err(message) = attempt() {
            let note = format!("旧整理目录 {legacy} 迁移失败，已原地保留：{message}");
            notes.push(note.clone());
            logs.push(note);
        }
    }
    (notes.join(" "), logs)
}
